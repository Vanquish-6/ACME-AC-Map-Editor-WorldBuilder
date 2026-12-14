using System.Buffers.Binary;
using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class LegacyDatCellArchiveTests {
    const uint TerrainId = 0x1234FFFF;
    const uint InfoId = 0x1234FFFE;
    const uint CellId = 0x12340100;

    [Fact]
    public void NestedBPnN_NormalizesBothChildrenInOnePass() {
        PhysicsBSPNode Leaf() => new() { Type = BSPNodeType.Leaf };
        var branch = new PhysicsBSPNode {
            Type = BSPNodeType.BPnN, PosNode = Leaf(), NegNode = Leaf(),
        };
        var root = new PhysicsBSPNode { Type = BSPNodeType.BPnN, PosNode = branch, NegNode = Leaf() };
        var mesh = new GfxObj { PhysicsBSP = new PhysicsBSPTree { Root = root } };
        LegacyBspRetailNormalizer.NormalizeForRetail(mesh);
        Assert.Equal(BSPNodeType.BPIN, root.Type);
        Assert.Equal(BSPNodeType.BPIN, branch.Type);
    }

    static byte[] Triangle() {
        var mesh = new GfxObj {
            Id = 0x01000001, Flags = 2, Surfaces = [0x08000001],
            VertexArray = new VertexArray {
                Vertices = new Dictionary<ushort, SWVertex> {
                    [0] = new() { Origin = Vector3.Zero, Normal = Vector3.UnitZ, UVs = [new()] },
                    [1] = new() { Origin = Vector3.UnitX, Normal = Vector3.UnitZ, UVs = [new()] },
                    [2] = new() { Origin = Vector3.UnitY, Normal = Vector3.UnitZ, UVs = [new()] },
                },
            },
            Polygons = new Dictionary<ushort, Polygon> {
                [0] = new() { VertexIds = [0, 1, 2], PosUVIndices = [0, 0, 0], PosSurface = 0 },
            }
        };
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(mesh, out var native, out var error), error);
        return native;
    }

    [Fact]
    public void ExistingInvalidUv_AllowedOnlyForAnUnmodifiedDonor() {
        using var fixture = new CellFixture();
        byte[] source = Triangle();
        const uint meshId = 0x01000001;
        // Header, vertex array, sort center, polygon count, polygon header, vertex IDs.
        const int firstUv = 16 + 8 + (3 * 36) + 12 + 4 + 12 + 6;
        source[firstUv] = 1; // vertex zero has only UV 0
        using var writer = new LegacyDatSameSizeWriter(fixture.Directory);
        Assert.True(writer.TryWriteFileBytes(DatArchive.Portal, meshId, source));
        writer.Flush();
        Assert.True(writer.TryGet<GfxObj>(meshId, out var donor));
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(donor, out _, out string? error));
        Assert.Contains("UV index", error);
        Assert.True(writer.TrySave(donor));
        donor.VertexArray.Vertices[1].Origin = 2 * Vector3.UnitX;
        Assert.False(writer.TrySave(donor));
        Assert.True(writer.TryGetFileBytes(DatArchive.Portal, meshId, out var unchanged));
        Assert.Equal(source, unchanged);
    }

    [Fact]
    public void RepaintingMesh_PreservesOriginalDrawingTree_WhileMovingVerticesRebuildsIt() {
        using var fixture = new CellFixture();
        const uint meshId = 0x01000001;
        byte[] native = Triangle();
        // Give the donor a distinct (valid) drawing split distance the
        // automatically generated BPIN tree cannot reproduce.
        Assert.Equal(0x4250494Eu, Read(native, native.Length - 60));
        Put(native, native.Length - 44, BitConverter.SingleToUInt32Bits(8000f));
        using var writer = new LegacyDatSameSizeWriter(fixture.Directory);
        Assert.True(writer.TryWriteFileBytes(DatArchive.Portal, meshId, native));
        Assert.True(writer.TryGet<GfxObj>(meshId, out var donor));
        Assert.True(writer.TrySave(donor));
        Assert.True(writer.TryGetFileBytes(DatArchive.Portal, meshId, out var unchanged));
        Assert.Equal(native, unchanged);
        donor.Surfaces[0] = 0x08000005;
        Assert.True(writer.TrySave(donor));
        Assert.True(writer.TryGetFileBytes(DatArchive.Portal, meshId, out var retextured));
        Put(native, 12, 0x08000005);
        Assert.Equal(native, retextured);
        donor.VertexArray.Vertices[1].Origin = 2 * Vector3.UnitX;
        Assert.True(writer.TrySave(donor));
        Assert.True(writer.TryGet<GfxObj>(meshId, out var rebuilt));
        Assert.Equal(2 * Vector3.UnitX, rebuilt.VertexArray.Vertices[1].Origin);
    }

    [Fact]
    public void AnimationAndMotion_RejectCrossTypeOverwrites() {
        using var fixture = new CellFixture();
        using var writer = new LegacyDatSameSizeWriter(fixture.Directory);
        Assert.False(writer.TrySave(new Animation { Id = 0x02000001 }));
        Assert.False(writer.TrySave(new MotionTable { Id = 0x03000001 }));
        Assert.Empty(writer.ListFileIds(DatArchive.Portal));
        Assert.Equal(2, writer.Failures.Count);
    }

    [Fact]
    public void DormantInfo_ExplicitNoOpDoesNotEnableOutdoorObjects() {
        using var fixture = new CellFixture();
        using var writer = new LegacyDatSameSizeWriter(fixture.Directory);
        var info = new LandBlockInfo { Id = InfoId, NumCells = 1 };
        Assert.True(writer.TryWriteFileBytes(DatArchive.Cell, info.Id, DatNativeRecords.Pack(info)));
        Assert.True(writer.TrySave(info));
        Assert.True(writer.TryGetLandblock(TerrainId, out var terrain));
        Assert.False(terrain.HasObjects);
    }

    [Fact]
    public void ChangingMotionDefault_PreservesOriginalMapOrder() {
        using var fixture = new CellFixture();
        var motion = new MotionTable {
            Id = 0x09000001, DefaultStyle = 0x8000003C,
            StyleDefaultsEntries = [
                new() { Key = 0x8000003C, Value = 0x41000003 },
                new() { Key = 0x8000003D, Value = 0x41000004 },
            ],
        };
        byte[] source = DatNativeRecords.Pack(motion);
        // DM archives can store these entries in arbitrary bucket order.
        byte[] first = source[12..20];
        source[20..28].CopyTo(source, 12);
        first.CopyTo(source, 20);
        using var writer = new LegacyDatSameSizeWriter(fixture.Directory);
        Assert.True(writer.TryWriteFileBytes(DatArchive.Portal, motion.Id, source));
        Assert.True(writer.TryGet<MotionTable>(motion.Id, out var donor));
        donor.DefaultStyle = 0x8000003D;
        Assert.True(writer.TrySave(donor));
        Assert.True(writer.TryGetFileBytes(DatArchive.Portal, motion.Id, out var updated));
        Put(source, 4, donor.DefaultStyle);
        Assert.Equal(source, updated);
    }

    [Fact]
    public void DungeonAddition_IsVisibleToWriterBeforeFlush_AndNativeReaderAfterFlush() {
        using var fixture = new CellFixture();
        var cell = new EnvCell {
            Id = CellId, EnvironmentId = 0x0D000011, CellStructure = 3,
            Surfaces = [0x08000042, 0x43, 0x44],
            VisibleCells = [0x0100],
            PositionOriginArray = [1, 2, 3],
        };
        using (var writer = new LegacyDatSameSizeWriter(fixture.Directory)) {
            Assert.True(writer.TrySave(cell));
            Assert.True(writer.TrySave(new LandBlockInfo { Id = InfoId, NumCells = 1 }));
            Assert.True(writer.ContainsFile(DatArchive.Cell, CellId));
            Assert.Contains(InfoId, writer.ListFileIds(DatArchive.Cell));
            Assert.True(writer.TryGet<EnvCell>(CellId, out var staged));
            Assert.Equal(0x11u, staged.EnvironmentId);
            Assert.Equal(0x42u, staged.Surfaces[0]);
            using (var onDisk = new LegacyDatDatabase(fixture.Path, isCellDatabase: true)) {
                Assert.Equal(TerrainId, Assert.Single(onDisk.FileIds));
            }
            writer.Flush();
            Assert.Empty(writer.Failures);
        }
        using (var reader = new LegacyDatReader(fixture.Directory)) {
            Assert.True(reader.TryGetLandblock(TerrainId, out var terrain));
            Assert.True(terrain.HasObjects);
            Assert.Equal(74, terrain.Height[0]);
            Assert.True(reader.TryGet<LandBlockInfo>(InfoId, out var info));
            Assert.Equal(1u, info.NumCells);
            Assert.True(reader.TryGet<EnvCell>(CellId, out var reopened));
            Assert.Equal(CellId, reopened.IdEcho);
            Assert.Equal(cell.PositionOriginArray, reopened.PositionOriginArray);
            Assert.Equal(cell.VisibleCells, reopened.VisibleCells);
            Assert.True(reader.TryGetFileBytes(DatArchive.Cell, CellId, out var raw));
            Assert.Equal(0u, Read(raw!, 0)); // Flags precede ID on DM
            Assert.Equal(CellId, Read(raw!, 4));
            Assert.Equal(0x00030011u, Read(raw!, 20)); // Three surface IDs, then alignment
        }

        using (var writer = new LegacyDatSameSizeWriter(fixture.Directory)) {
            Assert.True(writer.TryGet<EnvCell>(CellId, out var changed));
            changed.VisibleCells = Enumerable.Range(0x100, 400).Select(x => (ushort)x).ToList();
            Assert.True(writer.TrySave(changed));
            writer.Flush();
        }
        using var afterResize = new LegacyDatReader(fixture.Directory);
        Assert.True(afterResize.TryGet<EnvCell>(CellId, out var resized));
        Assert.Equal(400, resized.VisibleCells.Count);
        Assert.Equal((ushort)0x28F, resized.VisibleCells[^1]);
        Assert.True(afterResize.TryGetFileBytes(DatArchive.Cell, TerrainId, out var original));
        Assert.Equal(0xA6, original![251]);
    }

    [Fact]
    public void TerrainOnlyChange_DoesNotRelocateDirectoryOrChangeAdjacentBytes() {
        using var fixture = new CellFixture();
        using (var writer = new LegacyDatSameSizeWriter(fixture.Directory)) {
            Assert.True(writer.TryGetLandblock(TerrainId, out var terrain));
            terrain.Height[80] = 100;
            Assert.True(writer.TrySaveLandblock(terrain));
            writer.Flush();
        }
        byte[] expected = fixture.Original.ToArray();
        expected[0x804 + 170 + 80] = 100;
        Assert.Equal(expected, File.ReadAllBytes(fixture.Path));
    }

    [Fact]
    public void MultipleDirectoryLevels_MultiSectorRecordsAndNodes_AreReadable() {
        using var fixture = new CellFixture();
        var additions = Enumerable.Range(0, 2100).ToDictionary(i => CellId + (uint)i,
            i => Enumerable.Range(0, i % 620).Select(x => (byte)(x + i)).ToArray());
        var result = LegacyDatArchiveRewriter.Apply(fixture.Path, additions);
        Assert.Equal(2100, result.AddedRecords);
        Assert.Equal(result.FileLength - 1024, result.RootOffset);
        using var native = new LegacyDatReader(fixture.Directory);
        Assert.Equal(2101, native.ListFileIds(DatArchive.Cell).Length);
        foreach (var (id, expected) in additions) {
            Assert.True(native.TryGetFileBytes(DatArchive.Cell, id, out var actual));
            Assert.Equal(expected, actual);
        }
    }

    [Theory]
    [InlineData("short")]
    [InlineData("cycle")]
    [InlineData("misaligned")]
    [InlineData("past-end")]
    public void BadRecordLink_NeverSpillsIntoFollowingSector(string damage) {
        using var fixture = new CellFixture();
        byte[] broken = fixture.Original.ToArray();
        Put(broken, 0x50C, 300);
        Put(broken, 0x800, damage switch {
            "cycle" => 0x800u, "misaligned" => 0x901u, "past-end" => 0x1200u, _ => 0u,
        });
        File.WriteAllBytes(fixture.Path, broken);
        using (var db = new LegacyDatDatabase(fixture.Path, true, writable: true)) {
            Assert.Throws<InvalidDataException>(() => db.TryReadFileBytes(TerrainId, out _));
            Assert.Throws<InvalidDataException>(() => db.TryOverwriteSameSize(TerrainId, new byte[300]));
        }
        Assert.Throws<InvalidDataException>(() => LegacyDatArchiveRewriter.Apply(fixture.Path,
            new Dictionary<uint, byte[]> { [CellId] = [1] }));
        Assert.Equal(broken, File.ReadAllBytes(fixture.Path));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("neighbor")]
    [InlineData("free-list")]
    [InlineData("unmarked")]
    [InlineData("free-cycle")]
    public void ConflictingSectorOwnership_AbortsBeforePublication(string damage) {
        using var fixture = new CellFixture();
        var broken = fixture.Original.ToArray();
        switch (damage) {
            case "directory": Put(broken, 0x508, 0x700); break;
            case "neighbor":
                Put(broken, 0x4FC, 2);
                Put(broken, 0x510, TerrainId + 1);
                Put(broken, 0x514, 0x800);
                Put(broken, 0x518, 4);
                break;
            case "free-list": Put(broken, 0x508, 0x900); break;
            case "unmarked": Put(broken, 0x900, 0); break;
            case "free-cycle": Put(broken, 0x900, 0x80000900); break;
        }
        File.WriteAllBytes(fixture.Path, broken);
        Assert.Throws<InvalidDataException>(() => LegacyDatArchiveRewriter.Apply(fixture.Path,
            new Dictionary<uint, byte[]> { [TerrainId] = new byte[252] }));
        Assert.Equal(broken, File.ReadAllBytes(fixture.Path));
        Assert.Empty(Directory.GetFiles(fixture.Directory, "*.tmp"));
    }

    [Fact]
    public void InvalidCellEdits_RejectTruncationAndReservedIds() {
        using var fixture = new CellFixture();
        using (var writer = new LegacyDatSameSizeWriter(fixture.Directory)) {
            Assert.False(writer.TrySave(new EnvCell { Id = TerrainId }));
            Assert.False(writer.TrySave(new EnvCell { Id = 0x12340022 }));
            Assert.False(writer.TrySave(new EnvCell { Id = CellId, Surfaces = [0x00010001] }));
            Assert.False(writer.TrySave(new EnvCell { Id = CellId, EnvironmentId = 0x00010001 }));
            Assert.False(writer.TrySave(new EnvCell { Id = CellId, StaticObjects = [new Stab()] }));
            Assert.False(writer.TrySave(new EnvCell { Id = CellId, VisibleCells = new ushort[65536].ToList() }));
            Assert.False(writer.TrySave(new LandBlockInfo { Id = TerrainId }));
            Assert.False(writer.ContainsFile(DatArchive.Cell, CellId));
            Assert.Equal(7, writer.Failures.Count);
        }
        Assert.Equal(fixture.Original, File.ReadAllBytes(fixture.Path));
    }

    static uint Read(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
    static void Put(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);

    // Independent fixture. A 984-byte node spans four 256-byte cell sectors.
    // Its count occupies the final four bytes of sector one. Entries start
    // immediately after the next sector's link. One free sector follows terrain.
    sealed class CellFixture : IDisposable {
        public string Directory { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"acme-dm-cell-{Guid.NewGuid():N}");
        public string Path => System.IO.Path.Combine(Directory, "cell.dat");
        public byte[] Original { get; } = new byte[0xA00];
        public CellFixture() {
            System.IO.Directory.CreateDirectory(Directory);
            byte[] portal = new byte[0x800];
            Put(portal, 0x12C, 0x5442);
            Put(portal, 0x130, 0x400);
            Put(portal, 0x134, 0x800);
            Put(portal, 0x138, 541);
            Put(portal, 0x148, 0x400);
            File.WriteAllBytes(System.IO.Path.Combine(Directory, "portal.dat"), portal);
            Put(Original, 0x12C, 0x5442);
            Put(Original, 0x130, 0x100);
            Put(Original, 0x134, (uint)Original.Length);
            Put(Original, 0x138, 375);
            Put(Original, 0x13C, 0x900);
            Put(Original, 0x140, 0x900);
            Put(Original, 0x144, 1);
            Put(Original, 0x148, 0x400);
            Put(Original, 0x400, 0x500);
            Put(Original, 0x500, 0x600);
            Put(Original, 0x600, 0x700);
            Put(Original, 0x4FC, 1);
            Put(Original, 0x504, TerrainId);
            Put(Original, 0x508, 0x800);
            Put(Original, 0x50C, 252);
            Put(Original, 0x804, TerrainId);
            Original[0x804 + 170] = 74;
            Original[0x804 + 251] = 0xA6;
            Put(Original, 0x900, 0x80000000);
            File.WriteAllBytes(Path, Original);
        }
        public void Dispose() {
            if (System.IO.Path.GetFullPath(Directory).StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                && System.IO.Path.GetFileName(Directory).StartsWith("acme-dm-cell-", StringComparison.Ordinal))
                System.IO.Directory.Delete(Directory, recursive: true);
        }
    }
}
