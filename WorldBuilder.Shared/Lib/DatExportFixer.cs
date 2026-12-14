using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace WorldBuilder.Shared.Lib {
    /// <summary>
    /// Fixes two incompatibilities between Chorizite.DatReaderWriter and typical DAT loaders:
    ///
    /// 1. Free block allocation: Chorizite assumes free blocks are contiguous
    ///    (FirstFreeBlock += BlockSize), but the retail DAT format uses a linked
    ///    list. If the copied DAT's free blocks aren't contiguous, Chorizite will
    ///    allocate in-use blocks, corrupting B-tree nodes and file data.
    ///    Fix: before opening the DAT, reset FreeCount=0 so all new allocations
    ///    come from file expansion at the end.
    ///
    /// 2. Leaf node branch sentinels: Chorizite writes 0xCDCDCDCD for unused
    ///    branch slots in non-empty leaf nodes. Loaders check Branches[0]!=0 to
    ///    detect internal nodes, so it misidentifies leaves as internal nodes
    ///    and tries to traverse phantom children.
    ///    Fix: after writing, repair only confirmed leaf markers at branch[0].
    /// </summary>
    public static class DatExportFixer {
        public readonly record struct DatBTreeReadCompatibilityIssues(
            int NodesWithInvalidFileCount,
            int NodesWithBranch0Sentinel,
            int ActiveBranchSentinels,
            int ActiveBranchInvalidOffsets) {
            public int TotalIssues =>
                NodesWithInvalidFileCount
                + NodesWithBranch0Sentinel
                + ActiveBranchSentinels
                + ActiveBranchInvalidOffsets;

            public bool HasIssues => TotalIssues > 0;
        }

        private const int HEADER_OFFSET = 320;

        private const int OFF_MAGIC      = HEADER_OFFSET + 0;
        private const int OFF_BLOCKSIZE  = HEADER_OFFSET + 4;
        private const int OFF_FILESIZE   = HEADER_OFFSET + 8;
        private const int OFF_FREE_HEAD  = HEADER_OFFSET + 20;
        private const int OFF_FREE_TAIL  = HEADER_OFFSET + 24;
        private const int OFF_FREE_COUNT = HEADER_OFFSET + 28;
        private const int OFF_ROOT_BLOCK = HEADER_OFFSET + 32;

        private const int EXPECTED_MAGIC = 0x00005442;

        private const int MAX_BRANCHES = 62;
        private const int MAX_FILES = 61;
        private const int FILE_ENTRY_SIZE = 24;
        private const int NODE_HEADER_SIZE = MAX_BRANCHES * 4 + 4;

        private const uint SENTINEL = 0xCDCDCDCD;

        /// <summary>
        /// Patches the DAT header so that FreeCount=0, forcing Chorizite to
        /// allocate all new blocks via file expansion (safe, contiguous space).
        /// Must be called BEFORE opening the file with DatReaderWriter.
        /// </summary>
        public static void PatchFreeBlocksBeforeExport(string datPath) {
            if (!File.Exists(datPath)) return;

            using var fs = new FileStream(datPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (fs.Length < HEADER_OFFSET + 80) return;

            var buf = new byte[4];

            fs.Position = OFF_MAGIC;
            fs.ReadExactly(buf, 0, 4);
            int magic = BinaryPrimitives.ReadInt32LittleEndian(buf);
            if (magic != EXPECTED_MAGIC) return;

            fs.Position = OFF_FILESIZE;
            fs.ReadExactly(buf, 0, 4);
            int fileSize = BinaryPrimitives.ReadInt32LittleEndian(buf);

            BinaryPrimitives.WriteInt32LittleEndian(buf, fileSize);
            fs.Position = OFF_FREE_HEAD;
            fs.Write(buf, 0, 4);

            fs.Position = OFF_FREE_TAIL;
            fs.Write(buf, 0, 4);

            BinaryPrimitives.WriteInt32LittleEndian(buf, 0);
            fs.Position = OFF_FREE_COUNT;
            fs.Write(buf, 0, 4);

            fs.Flush();

            Console.WriteLine($"[DatExportFixer] Patched free blocks in {Path.GetFileName(datPath)}: FreeHead={fileSize:X8}, FreeTail={fileSize:X8}, FreeCount=0");
        }

        /// <summary>
        /// Unsafe for Slim merge / retail overlay exports: the btree walk underestimates used extent and
        /// clips live payloads. Do not call from the conversion pipeline.
        /// </summary>
        [Obsolete("Truncating retail DATs corrupts btree payloads. Use SyncHeaderFileSize only.", error: true)]
        public static bool TryTruncateToUsedExtent(string datPath, Action<string>? onProgress = null) {
            if (!File.Exists(datPath)) {
                return false;
            }

            if (!TryComputeUsedByteExtent(datPath, out int usedExtent, out int blockSize)) {
                return false;
            }

            using var fs = new FileStream(datPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            long physical = fs.Length;
            int padded = AlignUp(usedExtent, blockSize);
            int newSize = Math.Max(padded, HEADER_OFFSET + 80);

            if (newSize >= physical) {
                return false;
            }

            Span<byte> sizeBytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(sizeBytes, newSize);
            fs.Position = OFF_FILESIZE;
            fs.Write(sizeBytes);
            fs.SetLength(newSize);
            fs.Flush();

            onProgress?.Invoke(
                $"Truncated {Path.GetFileName(datPath)} from {physical / (1024 * 1024):N0} MB to {newSize / (1024 * 1024):N1} MB (logical extent 0x{usedExtent:X8}).");
            return true;
        }

        internal static bool TryComputeUsedByteExtent(string datPath, out int usedExtent, out int blockSize) {
            usedExtent = 0;
            blockSize = 0;

            using var fs = new FileStream(datPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < HEADER_OFFSET + 80) {
                return false;
            }

            var headerBuf = new byte[80];
            fs.Position = HEADER_OFFSET;
            fs.ReadExactly(headerBuf, 0, 80);

            int magic = BinaryPrimitives.ReadInt32LittleEndian(headerBuf.AsSpan(0, 4));
            if (magic != EXPECTED_MAGIC) {
                return false;
            }

            blockSize = BinaryPrimitives.ReadInt32LittleEndian(headerBuf.AsSpan(4, 4));
            int rootBlock = BinaryPrimitives.ReadInt32LittleEndian(headerBuf.AsSpan(32, 4));
            if (blockSize <= 4 || rootBlock <= 0) {
                return false;
            }

            usedExtent = HEADER_OFFSET;
            int nodeDataSize = NODE_HEADER_SIZE + MAX_FILES * FILE_ENTRY_SIZE;
            var nodeBuf = new byte[nodeDataSize];
            var visited = new HashSet<int>();
            var stack = new Stack<int>();
            stack.Push(rootBlock);

            while (stack.Count > 0) {
                int nodeOffset = stack.Pop();
                if (nodeOffset <= 0 || nodeOffset >= fs.Length || !visited.Add(nodeOffset)) {
                    continue;
                }

                usedExtent = Math.Max(usedExtent, nodeOffset + EstimateBlockChainBytes(fs, blockSize, nodeOffset, nodeDataSize));

                try {
                    Array.Clear(nodeBuf);
                    ReadBlockChain(fs, blockSize, nodeOffset, nodeBuf, nodeDataSize);
                }
                catch {
                    continue;
                }

                int fileCount = BinaryPrimitives.ReadInt32LittleEndian(nodeBuf.AsSpan(MAX_BRANCHES * 4, 4));
                if (fileCount > 0 && fileCount <= MAX_FILES) {
                    for (int i = 0; i < fileCount; i++) {
                        int entryOffset = NODE_HEADER_SIZE + (i * FILE_ENTRY_SIZE);
                        uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(nodeBuf.AsSpan(entryOffset + 8, 4));
                        uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(nodeBuf.AsSpan(entryOffset + 12, 4));
                        if (dataOffset > 0 && dataSize > 0) {
                            long end = (long)dataOffset + dataSize;
                            if (end <= int.MaxValue) {
                                usedExtent = Math.Max(usedExtent, (int)end);
                            }
                        }
                    }
                }

                uint first = BinaryPrimitives.ReadUInt32LittleEndian(nodeBuf);
                if (first is 0 or SENTINEL || fileCount < 0 || fileCount > MAX_FILES) continue;
                for (int i = 0; i <= fileCount; i++) {
                    int child = BinaryPrimitives.ReadInt32LittleEndian(nodeBuf.AsSpan(i * 4));
                    if (ValidSector(fs, blockSize, child)) stack.Push(child);
                }
            }
            return usedExtent > HEADER_OFFSET;
        }

        static int EstimateBlockChainBytes(FileStream fs, int blockSize, int startBlock, int bytesToRead) {
            int dataPerBlock = Math.Max(4, blockSize - 4);
            int blocks = Math.Max(1, (bytesToRead + dataPerBlock - 1) / dataPerBlock);
            return blocks * blockSize;
        }

        static int AlignUp(int value, int alignment) {
            if (alignment <= 0) {
                return value;
            }

            int remainder = value % alignment;
            return remainder == 0 ? value : value + (alignment - remainder);
        }

        /// <summary>
        /// Only branch[0] classifies a leaf. Retail archives can contain stale offsets
        /// or 0xCDCDCDCD in every other unused slot. Never follow or clear those slots.
        /// </summary>
        public static int CountLeafBranchSentinels(string datPath) =>
            InspectReadCompatibility(datPath).NodesWithBranch0Sentinel;

        public static void FixLeafBranchSentinels(string datPath) {
            if (!File.Exists(datPath)) return;
            using var fs = new FileStream(datPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var leaves = new List<int>();
            var issues = InspectReadCompatibility(fs, leaves);
            if (issues.TotalIssues != leaves.Count)
                throw new InvalidDataException($"Cannot repair {Path.GetFileName(datPath)}. Invalid catalog nodes or sector links were found.");

            // The first pointer is immediately after the four-byte sector link.
            // Never rewrite a node chain, even when only one leaf needs repair.
            if (leaves.Count == 0) return;
            Span<byte> zero = stackalloc byte[4];
            zero.Clear();
            foreach (int offset in leaves) {
                fs.Position = (long)offset + 4;
                fs.Write(zero);
            }
            fs.Flush();
            Console.WriteLine($"[DatExportFixer] Repaired {leaves.Count} leaf markers in {Path.GetFileName(datPath)}");
        }

        public static DatBTreeReadCompatibilityIssues InspectReadCompatibility(string datPath) {
            if (!File.Exists(datPath)) return default;
            using var fs = new FileStream(datPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return InspectReadCompatibility(fs);
        }

        static DatBTreeReadCompatibilityIssues InspectReadCompatibility(FileStream fs, List<int>? leaves = null) {
            if (fs.Length < HEADER_OFFSET + 80) return default;
            Span<byte> header = stackalloc byte[80];
            fs.Position = HEADER_OFFSET;
            fs.ReadExactly(header);
            if (BinaryPrimitives.ReadInt32LittleEndian(header) != EXPECTED_MAGIC) return default;
            int blockSize = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            int rootBlock = BinaryPrimitives.ReadInt32LittleEndian(header[32..]);
            if (!ValidSector(fs, blockSize, rootBlock))
                return new DatBTreeReadCompatibilityIssues(0, 0, 0, 1);

            int invalidCounts = 0, leafSentinels = 0, activeSentinels = 0, invalidOffsets = 0;
            var visitedSectors = new HashSet<int>();
            var stack = new Stack<int>();
            stack.Push(rootBlock);
            var node = new byte[NODE_HEADER_SIZE + MAX_FILES * FILE_ENTRY_SIZE];
            while (stack.TryPop(out int offset)) {
                try {
                    ReadBlockChain(fs, blockSize, offset, node, node.Length, visitedSectors);
                }
                catch (InvalidDataException) {
                    invalidOffsets++;
                    continue;
                }
                int count = BinaryPrimitives.ReadInt32LittleEndian(node.AsSpan(MAX_BRANCHES * 4));
                if (count < 0 || count > MAX_FILES) {
                    invalidCounts++;
                    continue;
                }

                uint first = BinaryPrimitives.ReadUInt32LittleEndian(node);
                if (first == 0) continue;
                if (first == SENTINEL) {
                    leafSentinels++;
                    // A real child paired with a missing first branch is ambiguous.
                    // Refuse the write rather than turning an internal node into a leaf.
                    for (int i = 1; i <= count; i++) {
                        uint branch = BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(i * 4));
                        if (branch is 0 or SENTINEL) continue;
                        invalidOffsets++;
                        break;
                    }
                    leaves?.Add(offset);
                    continue;
                }

                for (int i = 0; i <= count; i++) {
                    int child = BinaryPrimitives.ReadInt32LittleEndian(node.AsSpan(i * 4));
                    if (child == unchecked((int)SENTINEL)) activeSentinels++;
                    else if (!ValidSector(fs, blockSize, child)) invalidOffsets++;
                    else stack.Push(child);
                }
            }
            return new DatBTreeReadCompatibilityIssues(invalidCounts, leafSentinels, activeSentinels, invalidOffsets);
        }

        private static bool ValidSector(FileStream fs, int blockSize, int offset) =>
            blockSize >= 8 && offset >= HEADER_OFFSET + 80 && offset % blockSize == 0 && offset <= fs.Length - blockSize;

        private static void ReadBlockChain(FileStream fs, int blockSize, int startBlock,
            byte[] buffer, int bytesToRead, HashSet<int>? visitedSectors = null) {
            visitedSectors ??= new HashSet<int>();
            int current = startBlock;
            Span<byte> link = stackalloc byte[4];
            for (int position = 0; position < bytesToRead;) {
                if (!ValidSector(fs, blockSize, current) || !visitedSectors.Add(current))
                    throw new InvalidDataException($"Invalid or reused catalog sector 0x{current:X8}.");
                fs.Position = current;
                fs.ReadExactly(link);
                int length = Math.Min(blockSize - link.Length, bytesToRead - position);
                fs.ReadExactly(buffer.AsSpan(position, length));
                position += length;
                current = BinaryPrimitives.ReadInt32LittleEndian(link);
            }
        }
    }
}
