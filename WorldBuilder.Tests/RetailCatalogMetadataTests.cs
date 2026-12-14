using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class RetailCatalogMetadataTests : IDisposable {
    private readonly string _root = Directory.CreateTempSubdirectory("acme-catalog-").FullName;

    [Fact]
    public void TemplatesFollowRowsAcrossSplitsAndNeverCopyStorageAddresses() {
        const uint first = 0x12340100;
        using (var writer = DefaultDatReaderWriter.CreateEmpty(_root)) {
            var cell = writer.Cell();
            for (uint i = 0; i < 150; i++) {
                var template = new DatBTreeFile {
                    Id = first + i, Version = (ushort)(10 + i), Iteration = (int)i - 7,
                    Flags = 0, Date = 123456 + i, Offset = uint.MaxValue, Size = 9
                };
                Assert.True(cell.TryWriteFileBytes(first + i, [1, 2, 3], 2, template));
                template.Version = ushort.MaxValue;
            }
            writer.SetIteration(DatArchive.Cell, 2073);
            Assert.True(cell.Tree.TryGetFile(first, out var staged));
            Assert.Equal(10, staged.Version);
            writer.Flush();
            Assert.True(cell.Tree.TryGetFile(first + 149, out var flushed));
            Assert.Equal(159, flushed.Version);
            Assert.Equal(123605u, flushed.Date);
            Assert.True(cell.TryWriteFileBytes(first, new byte[4600], 4600, staged));
        }
        using var reader = new DefaultDatReaderWriter(_root, DatAccessType.Read);
        var tree = reader.Cell().Tree;
        Assert.True(tree.TryGetFile(first, out var firstRow));
        Assert.Equal(4600u, firstRow.Size);
        Assert.Equal(-7, firstRow.Iteration);
        var all = tree.ToDictionary(row => row.Id);
        for (uint i = 0; i < 150; i++) {
            var row = all[first + i];
            Assert.Equal((ushort)(10 + i), row.Version);
            Assert.Equal((int)i - 7, row.Iteration);
            Assert.Equal(123456 + i, row.Date);
            Assert.Equal(i == 0 ? 4600u : 2u, row.Size);
            Assert.InRange(row.Offset, 0x400u, uint.MaxValue - 1);
        }
        firstRow.Version = 500;
        Assert.True(tree.TryGetFile(first, out var again));
        Assert.Equal(10, again.Version);
    }

    [Fact]
    public void PortalReplacementsAndPruningPreserveTemplatesAndIterationList() {
        const uint copied = 0x05000041, replaced = 0x05000042, removed = 0x05000043;
        var templates = new Dictionary<uint, DatBTreeFile> {
            [copied] = new() { Id = copied, Version = 7, Iteration = 33, Date = 444 },
            [replaced] = new() { Id = replaced, Version = 9, Iteration = 44, Date = 888 }
        };
        byte[] iterations = [75, 0, 0, 0, 181, 255, 255, 255, 1, 0, 0, 0, 14, 15, 16, 17];
        using (var writer = DefaultDatReaderWriter.CreateEmpty(_root)) {
            var portal = writer.Portal();
            Assert.True(portal.TryWriteFileBytes(DatRecordTable.IterationId, iterations, iterations.Length, 75));
            Assert.True(portal.TryWriteFileBytes(copied, [1], 1, 1));
            Assert.True(portal.TryWriteFileBytes(removed, [2], 1, 1));
            Assert.True(LegacyDatPortalCatalogDeduplicator.TryReplacePortalFile(writer, portal, copied, 75, templates));
            Assert.True(LegacyDatPortalCatalogDeduplicator.TryReplacePortalPayload(portal, replaced, [3], 75, templates));
            Assert.Equal(2, DatCatalog.RebuildKeepSet(portal, DatArchive.Portal, new HashSet<uint> { copied, replaced }));
        }
        using var reader = new DefaultDatReaderWriter(_root, DatAccessType.Read);
        var rows = reader.Portal().Tree.ToDictionary(row => row.Id);
        Assert.DoesNotContain(removed, rows.Keys);
        foreach (var (id, template) in templates) {
            Assert.Equal(template.Version, rows[id].Version);
            Assert.Equal(template.Iteration, rows[id].Iteration);
            Assert.Equal(template.Date, rows[id].Date);
        }
        Assert.True(reader.Portal().TryGetFileBytes(DatRecordTable.IterationId, out var original));
        Assert.Equal(iterations, original);
    }

    [Fact]
    public void TypedTemplateIsAppliedToTheActualDestinationArchive() {
        const uint id = 0x0600F100;
        using (var writer = DefaultDatReaderWriter.CreateEmpty(_root)) {
            var surface = new RenderSurface { Id = id, Width = 1, Height = 1,
                Format = (uint)PixelFormat.PFID_A8R8G8B8, SourceData = [0, 0, 255, 255] };
            Assert.True(writer.TryWriteFileBytes(DatArchive.Highres, id, DatNativeRecords.Pack(surface), 1));
            var template = new DatBTreeFile { Version = 9, Iteration = 120, Date = 6789 };
            Assert.True(writer.HighRes().TryWriteFile(surface, template));
        }
        using var reader = new DefaultDatReaderWriter(_root, DatAccessType.Read);
        Assert.False(reader.Portal().HasFile(id));
        Assert.True(reader.HighRes().Tree.TryGetFile(id, out var row));
        Assert.Equal(9, row.Version);
        Assert.Equal(120, row.Iteration);
        Assert.Equal(6789u, row.Date);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
