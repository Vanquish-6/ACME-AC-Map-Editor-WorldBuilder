using System.Buffers.Binary;

namespace WorldBuilder.Shared.Lib;

/// <summary>
/// Adds or replaces raw records in exported Dark Majesty portal and cell archives.
/// Edits are applied to a temporary copy. Same-size edits reuse their validated
/// chains, while new or resized records and their replacement directory are appended.
/// This does not encode records or convert retail payloads into legacy payloads.
/// </summary>
public sealed class LegacyDatArchiveRewriter {
    const int HeaderOffset = 0x12C;
    const int HeaderSize = 0x400;
    readonly int BlockSize;
    int PayloadSize => BlockSize - sizeof(uint);

    LegacyDatArchiveRewriter(FileStream source) {
        source.Position = HeaderOffset + 4;
        Span<byte> size = stackalloc byte[4];
        if (source.Length < HeaderSize) throw new InvalidDataException("Missing legacy DAT header.");
        source.ReadExactly(size);
        BlockSize = BinaryPrimitives.ReadUInt32LittleEndian(size) switch {
            0x400 => 0x400, // portal.dat
            0x100 => 0x100, // cell.dat (one 984-byte node occupies four sectors)
            _ => throw new InvalidDataException("Unsupported legacy DAT sector size."),
        };
    }
    const int MaxEntries = 61;
    const int Degree = 31;
    const int NodeSize = 62 * sizeof(uint) + sizeof(uint) + MaxEntries * 12;
    const uint Magic = 0x5442;
    const uint InvalidOffset = 0xCDCDCDCD;

    public sealed record Result(int AddedRecords, int ReplacedRecords, long FileLength, uint RootOffset);

    /// <summary>
    /// Applies a batch to an existing export copy. Callers must close readers/writers
    /// on the target first. Only the 0x12C, 256/1024-byte-block, 61-entry client directory
    /// format is supported; older directories and retail archives are rejected.
    /// </summary>
    public static Result Apply(string targetPath, IReadOnlyDictionary<uint, byte[]> patches) {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(patches);
        string target = Path.GetFullPath(targetPath);
        // Own the caller's bytes for the duration of validation and publication.
        var ownedPatches = patches.OrderBy(pair => pair.Key).ToDictionary(
            pair => pair.Key,
            pair => (pair.Value ?? throw new ArgumentException("A patched record cannot be null.", nameof(patches))).ToArray());
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
        Result result;
        try {
            using (var source = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                result = new LegacyDatArchiveRewriter(source).Rewrite(source, temporary, ownedPatches);
            }
            // Same-directory replacement: a failure before this point leaves the export untouched.
            if (ownedPatches.Count != 0) File.Move(temporary, target, overwrite: true);
            return result;
        }
        finally {
            // The only cleanup target is the exact temporary file created above.
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    Result Rewrite(FileStream source, string temporary, Dictionary<uint, byte[]> patches) {
        var original = ReadSnapshot(source);
        if (patches.Count == 0)
            return new Result(0, 0, source.Length, original.RootOffset);

        int added = 0;
        var relocated = new Dictionary<uint, Entry>();
        long finalLength = source.Length;
        foreach (var (id, bytes) in patches) {
            if (!original.Entries.TryGetValue(id, out var entry)) added++;
            else if (entry.Size == bytes.Length) continue;
            relocated.Add(id, new Entry(id, checked((uint)finalLength), checked((uint)bytes.Length)));
            finalLength = CheckedAppendLength(finalLength, bytes.Length);
        }

        Node? root = null;
        if (relocated.Count != 0) {
            var entries = new SortedDictionary<uint, Entry>(original.Entries);
            foreach (var (id, entry) in relocated) entries[id] = entry;
            root = BuildTree(entries.Values);
            long nodeBytes = ((NodeSize + PayloadSize - 1) / PayloadSize) * BlockSize;
            finalLength = checked(finalLength + CountNodes(root) * nodeBytes);
            CheckLength(finalLength);
        }

        using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        source.Position = 0;
        source.CopyTo(output);
        foreach (var (id, bytes) in patches) {
            if (relocated.TryGetValue(id, out var target)) {
                if (AppendChain(output, bytes) != target.Offset)
                    throw new InvalidDataException($"Legacy record 0x{id:X8} has an unexpected allocation.");
            }
            else {
                // ReadSnapshot validated these sectors are not shared with any other record.
                TransferChain(output, original.Entries[id].Offset, bytes, writing: true);
            }
        }

        uint newRoot = original.RootOffset;
        if (root != null) {
            newRoot = AppendNode(output, root);
            WriteU32(output, HeaderOffset + 8, checked((uint)output.Length));
            WriteU32(output, HeaderOffset + 28, newRoot);
        }
        output.Flush(flushToDisk: true);
        var rewritten = ReadSnapshot(output);
        Verify(original, rewritten, patches, output);
        if (output.Length != finalLength)
            throw new InvalidDataException("The rewritten archive length does not match the validated allocation plan.");
        return new Result(added, patches.Count - added, output.Length, newRoot);
    }

    Snapshot ReadSnapshot(FileStream stream) {
        if (stream.Length < HeaderSize || stream.Length > int.MaxValue || stream.Length % BlockSize != 0)
            throw new InvalidDataException("A Dark Majesty archive must have a block-aligned length within its 32-bit file-size field.");
        byte[] header = new byte[HeaderSize];
        stream.Position = 0;
        stream.ReadExactly(header);
        uint At(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(offset, 4));
        if (At(HeaderOffset) != Magic || At(0x140) == Magic || At(HeaderOffset + 4) != BlockSize)
            throw new InvalidDataException("Expected a Dark Majesty 0x12C header.");
        // Iterations <=8 use the older 37-branch directory, not the client baseline's 62-branch layout.
        if (At(HeaderOffset + 12) <= 8 || At(HeaderOffset + 12) > int.MaxValue)
            throw new InvalidDataException("The older legacy directory version is not supported by this writer.");
        if (At(HeaderOffset + 8) != stream.Length)
            throw new InvalidDataException("The archive's declared size does not match the file length.");
        uint root = At(HeaderOffset + 28);
        var entries = new Dictionary<uint, Entry>();
        var used = new bool[stream.Length / BlockSize];
        ReadNode(stream, root, null, null, entries, used, 0);
        foreach (var entry in entries.Values) {
            if (entry.Size != 0 || entry.Offset != 0)
                CheckChain(stream, entry.Offset, Math.Max(entry.Size, 1u), used);
        }

        // DM marks free links with the high bit, including the terminating link.
        uint free = At(HeaderOffset + 16), tail = At(HeaderOffset + 20), count = At(HeaderOffset + 24);
        if (count > used.Length) throw new InvalidDataException("Invalid legacy free list length.");
        for (uint i = 0; i < count; i++) {
            if (i == count - 1 && free != tail)
                throw new InvalidDataException("The legacy free list tail does not match its header.");
            uint link = ClaimSector(stream, free, used);
            if ((link & 0x80000000u) == 0) throw new InvalidDataException("Unmarked legacy free sector.");
            free = link & 0x7FFFFFFFu;
        }
        if (free != 0 || (count == 0 && tail != 0))
            throw new InvalidDataException("The legacy free list does not match its declared length.");
        return new Snapshot(header, root, entries);
    }

    void ReadNode(FileStream stream, uint offset, uint? lower, uint? upper,
        Dictionary<uint, Entry> entries, bool[] used, int depth) {
        if (depth > 32)
            throw new InvalidDataException("The legacy directory exceeds the maximum depth.");
        byte[] raw = new byte[NodeSize];
        TransferChain(stream, offset, raw, writing: false, used: used);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(62 * 4, 4));
        if (count > MaxEntries)
            throw new InvalidDataException("A legacy directory node contains more than 61 entries.");
        var nodeEntries = new Entry[count];
        uint? previous = lower;
        for (int i = 0; i < count; i++) {
            int at = 62 * 4 + 4 + i * 12;
            var entry = new Entry(
                BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at + 4, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at + 8, 4)));
            if ((previous.HasValue && entry.Id <= previous.Value) || (upper.HasValue && entry.Id >= upper.Value)
                || !entries.TryAdd(entry.Id, entry))
                throw new InvalidDataException("The legacy directory contains unsorted, duplicate, or out-of-range record IDs.");
            nodeEntries[i] = entry;
            previous = entry.Id;
        }
        uint firstBranch = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(0, 4));
        // Native BTree treats branch0==0 as a leaf; its remaining slots can
        // contain stale pointers and must not be traversed.
        if (firstBranch == 0) return;
        for (int i = 0; i <= count; i++) {
            uint child = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(i * 4, 4));
            if (child is 0 or InvalidOffset)
                throw new InvalidDataException("An internal legacy directory node is missing a child.");
            ReadNode(stream, child, i == 0 ? lower : nodeEntries[i - 1].Id,
                i == count ? upper : nodeEntries[i].Id, entries, used, depth + 1);
        }
    }

    uint ClaimSector(FileStream stream, uint offset, bool[]? used) {
        if (offset < HeaderSize || offset % BlockSize != 0 || (long)offset + BlockSize > stream.Length)
            throw new InvalidDataException($"Invalid legacy sector pointer 0x{offset:X8}.");
        if (used != null) {
            int index = (int)offset / BlockSize;
            if (used[index]) throw new InvalidDataException($"Shared or cyclic legacy sector 0x{offset:X8}.");
            used[index] = true;
        }
        Span<byte> link = stackalloc byte[4];
        stream.Position = offset;
        stream.ReadExactly(link);
        return BinaryPrimitives.ReadUInt32LittleEndian(link);
    }

    void CheckChain(FileStream stream, uint offset, long size, bool[] used) {
        for (; size > 0; size -= PayloadSize)
            offset = ClaimSector(stream, offset, used);
        if (offset != 0) throw new InvalidDataException("A legacy record exceeds its declared chain length.");
    }

    void TransferChain(FileStream stream, uint offset, Span<byte> bytes, bool writing, bool[]? used = null) {
        if (bytes.IsEmpty) return;
        while (!bytes.IsEmpty) {
            offset = ClaimSector(stream, offset, used);
            int take = Math.Min(PayloadSize, bytes.Length);
            if (writing) stream.Write(bytes[..take]);
            else stream.ReadExactly(bytes[..take]);
            bytes = bytes[take..];
        }
        if (offset != 0) throw new InvalidDataException("A legacy chain exceeds its declared size.");
    }

    // Offsets have a free-sector marker in their most significant bit.
    static void CheckLength(long length) {
        if (length > int.MaxValue)
            throw new InvalidDataException("The rewritten legacy archive would exceed its 31-bit sector address space.");
    }

    long CheckedAppendLength(long length, int size) {
        long blocks = Math.Max(1, ((long)size + PayloadSize - 1) / PayloadSize);
        long result = checked(length + blocks * BlockSize);
        CheckLength(result);
        return result;
    }

    uint AppendChain(FileStream stream, ReadOnlySpan<byte> bytes) {
        long end = CheckedAppendLength(stream.Length, bytes.Length);
        uint start = checked((uint)stream.Length);
        long blocks = (end - stream.Length) / BlockSize;
        byte[] sector = new byte[BlockSize];
        int consumed = 0;
        stream.Position = stream.Length;
        for (long i = 0; i < blocks; i++) {
            Array.Clear(sector);
            uint next = i + 1 < blocks ? checked((uint)(start + (i + 1) * BlockSize)) : 0;
            BinaryPrimitives.WriteUInt32LittleEndian(sector, next);
            int take = Math.Min(PayloadSize, bytes.Length - consumed);
            bytes.Slice(consumed, take).CopyTo(sector.AsSpan(4));
            stream.Write(sector);
            consumed += take;
        }
        return start;
    }

    // DM admin 1.0.68 BTree::AllocateEmptyNode 0x0058EB00 stores 0x3D8 bytes.
    // BTree::SplitNodeExec 0x0058EB70 promotes slot30 and retains30 entries on each side.
    static Node BuildTree(IEnumerable<Entry> entries) {
        Node root = new();
        foreach (var entry in entries) {
            if (root.Entries.Count == MaxEntries) {
                Node newRoot = new();
                newRoot.Children.Add(root);
                SplitChild(newRoot, 0);
                root = newRoot;
            }
            Insert(root, entry);
        }
        return root;
    }

    static void Insert(Node node, Entry entry) {
        int index = node.Entries.Count;
        while (index > 0 && entry.Id < node.Entries[index - 1].Id) index--;
        if (node.Children.Count == 0) {
            node.Entries.Insert(index, entry);
            return;
        }
        if (node.Children[index].Entries.Count == MaxEntries) {
            SplitChild(node, index);
            if (entry.Id > node.Entries[index].Id) index++;
        }
        Insert(node.Children[index], entry);
    }

    static void SplitChild(Node parent, int index) {
        Node left = parent.Children[index];
        Node right = new();
        Entry median = left.Entries[Degree - 1];
        right.Entries.AddRange(left.Entries.Skip(Degree));
        left.Entries.RemoveRange(Degree - 1, left.Entries.Count - (Degree - 1));
        if (left.Children.Count != 0) {
            right.Children.AddRange(left.Children.Skip(Degree));
            left.Children.RemoveRange(Degree, left.Children.Count - Degree);
        }
        parent.Entries.Insert(index, median);
        parent.Children.Insert(index + 1, right);
    }

    static long CountNodes(Node node) => 1 + node.Children.Sum(CountNodes);

    uint AppendNode(FileStream stream, Node node) {
        byte[] raw = new byte[NodeSize];
        for (int i = 0; i < node.Children.Count; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(i * 4, 4), AppendNode(stream, node.Children[i]));
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(62 * 4, 4), checked((uint)node.Entries.Count));
        for (int i = 0; i < node.Entries.Count; i++) {
            int at = 62 * 4 + 4 + i * 12;
            Entry entry = node.Entries[i];
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at, 4), entry.Id);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at + 4, 4), entry.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(at + 8, 4), entry.Size);
        }
        return AppendChain(stream, raw);
    }

    static void WriteU32(FileStream stream, int offset, uint value) {
        Span<byte> raw = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, value);
        stream.Position = offset;
        stream.Write(raw);
    }

    void Verify(Snapshot original, Snapshot rewritten, Dictionary<uint, byte[]> patches, FileStream stream) {
        for (int i = 0; i < original.Header.Length; i++) {
            if (i is >= HeaderOffset + 8 and < HeaderOffset + 12 or >= HeaderOffset + 28 and < HeaderOffset + 32) continue;
            if (original.Header[i] != rewritten.Header[i])
                throw new InvalidDataException("An unrelated legacy header byte changed during export.");
        }
        if (rewritten.Entries.Count != original.Entries.Keys.Union(patches.Keys).Count())
            throw new InvalidDataException("The rebuilt legacy directory lost or duplicated records.");
        foreach (var (id, entry) in original.Entries) {
            if (!patches.ContainsKey(id) && (!rewritten.Entries.TryGetValue(id, out var retained) || entry != retained))
                throw new InvalidDataException($"Unchanged legacy record 0x{id:X8} did not retain its original sector and size.");
        }
        foreach (var (id, bytes) in patches) {
            if (!rewritten.Entries.TryGetValue(id, out var entry) || entry.Size != bytes.Length)
                throw new InvalidDataException($"Patched legacy record 0x{id:X8} is missing or has the wrong size.");
            byte[] read = new byte[bytes.Length];
            TransferChain(stream, entry.Offset, read, writing: false);
            if (!read.AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException($"Patched legacy record 0x{id:X8} failed read-back verification.");
        }
    }

    readonly record struct Entry(uint Id, uint Offset, uint Size);
    sealed record Snapshot(byte[] Header, uint RootOffset, Dictionary<uint, Entry> Entries);
    sealed class Node {
        public List<Entry> Entries { get; } = [];
        public List<Node> Children { get; } = [];
    }
}
