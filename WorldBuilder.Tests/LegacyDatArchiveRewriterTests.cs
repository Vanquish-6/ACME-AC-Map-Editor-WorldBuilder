using System.Buffers.Binary;
using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class LegacyDatArchiveRewriterTests {
    const int BlockSize = 1024;
    const int HeaderOffset = 0x12C;

    [Fact]
    public void AddGrowShrinkAndEmptyRecords_PreserveUnrelatedBytesAndHeader() {
        using var fixture = new ArchiveFixture();
        byte[] original = File.ReadAllBytes(fixture.Path);
        byte[] grown = Enumerable.Range(0, 3100).Select(i => (byte)(i % 251)).ToArray();
        var patches = new Dictionary<uint, byte[]> {
            [10] = grown,
            [20] = [7],
            [40] = [1, 2, 3, 4],
            [50] = [],
        };

        var result = LegacyDatArchiveRewriter.Apply(fixture.Path, patches);

        Assert.Equal(2, result.AddedRecords);
        Assert.Equal(2, result.ReplacedRecords);
        byte[] exported = File.ReadAllBytes(fixture.Path);
        Assert.Equal(exported.Length, result.FileLength);
        Assert.Equal(result.RootOffset, U32(exported, HeaderOffset + 28));
        Assert.Equal((uint)exported.Length, U32(exported, HeaderOffset + 8));
        for (int i = 0; i < original.Length; i++) {
            if (i is >= HeaderOffset + 8 and < HeaderOffset + 12 or >= HeaderOffset + 28 and < HeaderOffset + 32) continue;
            Assert.Equal(original[i], exported[i]);
        }
        using var database = new LegacyDatDatabase(fixture.Path, isCellDatabase: false);
        Assert.Equal(541, database.Iteration);
        Assert.Equal(new uint[] { 10, 20, 30, 40, 50 }, database.FileIds.Order().ToArray());
        foreach (var (id, bytes) in patches) {
            Assert.True(database.TryReadFileBytes(id, out byte[]? read));
            Assert.Equal(bytes, read);
        }
        Assert.True(database.TryReadFileBytes(30, out byte[]? retained));
        Assert.Equal(new byte[] { 30, 31, 32 }, retained);
        Assert.Empty(Directory.GetFiles(fixture.Directory, "*.tmp"));
    }

    [Fact]
    public void ThousandsOfAddedRecords_CreateBalancedSearchableNativeDirectory() {
        using var fixture = new ArchiveFixture();
        var patches = Enumerable.Range(100, 4000).ToDictionary(i => (uint)i, i => BitConverter.GetBytes(i));

        LegacyDatArchiveRewriter.Apply(fixture.Path, patches);

        using var database = new LegacyDatDatabase(fixture.Path, isCellDatabase: false);
        Assert.Equal(4003, database.FileIds.Count());
        foreach (var (id, expected) in patches) {
            Assert.True(database.TryReadFileBytes(id, out byte[]? read));
            Assert.Equal(expected, read);
        }
        byte[] raw = File.ReadAllBytes(fixture.Path);
        var leafDepths = new HashSet<int>();
        Assert.Equal(4003, InspectNativeTree(raw, U32(raw, HeaderOffset + 28), true, 0, leafDepths));
        Assert.Single(leafDepths);
        Assert.True(leafDepths.Single() >= 2);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void OlderDirectoryVersion_IsRejectedWithoutChangingTarget(uint version) {
        using var fixture = new ArchiveFixture();
        fixture.ChangeHeader(HeaderOffset + 12, version);
        byte[] original = File.ReadAllBytes(fixture.Path);

        Assert.Throws<InvalidDataException>(() => LegacyDatArchiveRewriter.Apply(fixture.Path,
            new Dictionary<uint, byte[]> { [40] = [1] }));

        Assert.Equal(original, File.ReadAllBytes(fixture.Path));
        Assert.Empty(Directory.GetFiles(fixture.Directory, "*.tmp"));
    }

    [Theory]
    [InlineData("retail")]
    [InlineData("size")]
    [InlineData("block")]
    [InlineData("cycle")]
    [InlineData("short-record")]
    public void InvalidArchive_IsRejectedBeforePublication(string defect) {
        using var fixture = new ArchiveFixture();
        byte[] broken = File.ReadAllBytes(fixture.Path);
        switch (defect) {
            case "retail": Put(broken, 0x140, 0x5442); break;
            case "size": Put(broken, HeaderOffset + 8, uint.MaxValue); break;
            case "block": Put(broken, HeaderOffset + 4, 512); break;
            case "cycle":
                for (int i = 0; i < 4; i++) Put(broken, BlockSize + 4 + i * 4, BlockSize);
                break;
            case "short-record": Put(broken, BlockSize + 4 + 62 * 4 + 4 + 8, 2048); break;
        }
        File.WriteAllBytes(fixture.Path, broken);

        Assert.Throws<InvalidDataException>(() => LegacyDatArchiveRewriter.Apply(fixture.Path,
            new Dictionary<uint, byte[]> { [40] = [1, 2] }));

        Assert.Equal(broken, File.ReadAllBytes(fixture.Path));
        Assert.Empty(Directory.GetFiles(fixture.Directory, "*.tmp"));
    }

    [Fact]
    public void EmptyBatch_DoesNotRewriteArchive() {
        using var fixture = new ArchiveFixture();
        byte[] original = File.ReadAllBytes(fixture.Path);
        var result = LegacyDatArchiveRewriter.Apply(fixture.Path, new Dictionary<uint, byte[]>());
        Assert.Equal(0, result.AddedRecords);
        Assert.Equal(0, result.ReplacedRecords);
        Assert.Equal(original, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void LeafDirectory_StaleUnusedBranchesAreNotTraversed() {
        using var fixture = new ArchiveFixture();
        byte[] raw = File.ReadAllBytes(fixture.Path);
        // Original client archives retain stale branch slots on leaf nodes.
        // Only branch0 determines whether those slots are meaningful.
        Put(raw, BlockSize + 4 + 4, BlockSize);
        File.WriteAllBytes(fixture.Path, raw);

        LegacyDatArchiveRewriter.Apply(fixture.Path, new Dictionary<uint, byte[]> { [40] = [1] });

        using var database = new LegacyDatDatabase(fixture.Path, isCellDatabase: false);
        Assert.Equal(new uint[] { 10, 20, 30, 40 }, database.FileIds.Order().ToArray());
    }

    [Fact]
    public void OriginalClientArchiveCopy_AllowsNewAndResizedRecordsAndReopens() {
        var disc = System.Environment.GetEnvironmentVariable("ACME_DM_DISC_DAT");
        if (string.IsNullOrWhiteSpace(disc)) return;
        var sourcePath = Path.Combine(disc, "portal.dat");
        if (!File.Exists(sourcePath)) return;
        using var fixture = new ArchiveFixture();
        File.Copy(sourcePath, fixture.Path, overwrite: true);
        byte[] originalSetup;
        uint[] originalIds;
        using (var database = new LegacyDatDatabase(fixture.Path, isCellDatabase: false)) {
            Assert.True(database.TryReadFileBytes(0x02000A95, out originalSetup!));
            originalIds = database.FileIds.Order().ToArray();
        }
        byte[] resized = originalSetup.Concat(new byte[] { 1, 2, 3, 4 }).ToArray();
        const uint newId = 0xEEFF0001;
        var patches = new Dictionary<uint, byte[]> { [0x02000A95] = resized, [newId] = [8, 9, 10] };

        var result = LegacyDatArchiveRewriter.Apply(fixture.Path, patches);

        Assert.Equal(1, result.AddedRecords);
        Assert.Equal(1, result.ReplacedRecords);
        using var rewritten = new LegacyDatDatabase(fixture.Path, isCellDatabase: false);
        Assert.Equal(originalIds.Append(newId).Order().ToArray(), rewritten.FileIds.Order().ToArray());
        Assert.True(rewritten.TryReadFileBytes(0x02000A95, out byte[]? read));
        Assert.Equal(resized, read);
        Assert.True(rewritten.TryReadFileBytes(newId, out read));
        Assert.Equal(new byte[] { 8, 9, 10 }, read);
        // The existing reader can read the final directory sector without spilling
        // into a nonexistent following sector (DM node payload is 984 bytes).
        Assert.Equal(result.FileLength - BlockSize, result.RootOffset);
    }

    [Fact]
    public void LegacyWriter_AddsNewAnimationAndMotionTableRecords() {
        using var fixture = new ArchiveFixture();
        File.Copy(fixture.Path, Path.Combine(fixture.Directory, "cell.dat"), overwrite: true);

        const uint animationId = 0x03FEF101;
        const uint motionTableId = 0x09FEF101;
        var animation = new Animation {
            Id = animationId,
            Flags = 0,
            NumParts = 1,
            NumFrames = 1,
            PartFrames = [new AnimationPartFrame {
                Frames = [new Frame { Origin = new Vector3(1, 2, 3), Orientation = Quaternion.Identity }],
                Hooks = [],
            }],
        };
        var motion = new MotionTable {
            Id = motionTableId,
            DefaultStyle = 0x8000003D,
            StyleDefaultsEntries = [new MapEntry<uint, uint> { Key = 0x8000003D, Value = 0x41000003 }],
            CyclesEntries = [new MapEntry<uint, MotionData> {
                Key = 0x003D0003,
                Value = new MotionData {
                    Bitfield = 0,
                    PhysicsFlags = 0,
                    Anims = [new AnimData { AnimId = animationId, LowFrame = 0, HighFrame = -1, Framerate = 30 }],
                    Velocity = [0, 0, 0],
                    Omega = [0, 0, 0],
                },
            }],
        };

        using (var writer = new LegacyDatSameSizeWriter(fixture.Directory)) {
            Assert.True(writer.TrySave(animation));
            Assert.True(writer.TrySave(motion));
            Assert.True(writer.ContainsFile(DatArchive.Portal, animationId));
            Assert.True(writer.ContainsFile(DatArchive.Portal, motionTableId));
            writer.Flush();
            Assert.Empty(writer.Failures);
        }

        using var portal = new LegacyDatDatabase(fixture.Path, isCellDatabase: false);
        Assert.True(portal.TryReadFileBytes(animationId, out byte[]? animationBytes));
        Assert.True(portal.TryReadFileBytes(motionTableId, out byte[]? motionBytes));
        var decodedAnimation = DatNativeRecords.Unpack<Animation>(animationBytes!);
        var decodedMotion = DatNativeRecords.Unpack<MotionTable>(motionBytes!);
        Assert.Equal(animationId, decodedAnimation.Id);
        Assert.Equal(new Vector3(1, 2, 3), decodedAnimation.PartFrames.Single().Frames.Single().Origin);
        Assert.Equal(motionTableId, decodedMotion.Id);
        Assert.Equal(animationId, decodedMotion.CyclesEntries.Single().Value.Anims.Single().AnimId);
    }

    static int InspectNativeTree(byte[] raw, uint offset, bool root, int depth, HashSet<int> leafDepths) {
        int at = checked((int)offset + 4);
        int count = checked((int)U32(raw, at + 62 * 4));
        Assert.InRange(count, root ? 1 : 30, 61);
        bool leaf = U32(raw, at) == 0;
        if (leaf) leafDepths.Add(depth);
        int total = count;
        for (int i = 0; i < count; i++) {
            uint id = U32(raw, at + 62 * 4 + 4 + i * 12);
            if (i > 0) Assert.True(U32(raw, at + 62 * 4 + 4 + (i - 1) * 12) < id);
        }
        if (!leaf)
            for (int i = 0; i <= count; i++)
                total += InspectNativeTree(raw, U32(raw, at + i * 4), false, depth + 1, leafDepths);
        return total;
    }

    static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
    static void Put(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);

    sealed class ArchiveFixture : IDisposable {
        public string Directory { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"acme-dm-rewrite-{Guid.NewGuid():N}");
        public string Path => System.IO.Path.Combine(Directory, "portal.dat");
        public ArchiveFixture() {
            System.IO.Directory.CreateDirectory(Directory);
            byte[] raw = new byte[BlockSize * 5];
            for (int i = 0; i < BlockSize; i++) raw[i] = (byte)(i % 239);
            Put(raw, HeaderOffset, 0x5442);
            Put(raw, HeaderOffset + 4, BlockSize);
            Put(raw, HeaderOffset + 8, (uint)raw.Length);
            Put(raw, HeaderOffset + 12, 541);
            Put(raw, HeaderOffset + 16, 0);
            Put(raw, HeaderOffset + 20, 0);
            Put(raw, HeaderOffset + 24, 0);
            Put(raw, HeaderOffset + 28, BlockSize);
            Put(raw, BlockSize + 4 + 62 * 4, 3);
            for (int i = 0; i < 3; i++) {
                int entry = BlockSize + 4 + 62 * 4 + 4 + i * 12;
                uint id = (uint)((i + 1) * 10);
                Put(raw, entry, id);
                Put(raw, entry + 4, (uint)((i + 2) * BlockSize));
                Put(raw, entry + 8, 3);
                raw[(i + 2) * BlockSize + 4] = (byte)id;
                raw[(i + 2) * BlockSize + 5] = (byte)(id + 1);
                raw[(i + 2) * BlockSize + 6] = (byte)(id + 2);
            }
            File.WriteAllBytes(Path, raw);
        }
        public void ChangeHeader(int offset, uint value) {
            byte[] raw = File.ReadAllBytes(Path);
            Put(raw, offset, value);
            File.WriteAllBytes(Path, raw);
        }
        public void Dispose() {
            string resolved = System.IO.Path.GetFullPath(Directory);
            if (resolved.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                && System.IO.Path.GetFileName(resolved).StartsWith("acme-dm-rewrite-", StringComparison.Ordinal))
                System.IO.Directory.Delete(resolved, recursive: true);
        }
    }
}
