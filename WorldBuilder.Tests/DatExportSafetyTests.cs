using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class DatExportSafetyTests : IDisposable {
    readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
        $"acme-safe-{Guid.NewGuid():N}")).FullName;

    [Fact]
    public void FailedPublicationRestoresBothGenerationsAndLeavesUnrelatedFilesAlone() {
        string destination = Path.Combine(root, "client");
        using var batch = new DatExportBatch(destination, Path.Combine(root, "base"));
        File.WriteAllText(Path.Combine(destination, "notes.txt"), "keep");
        foreach (var name in new[] { "portal.dat", "cell.dat", "language.dat" }) {
            File.WriteAllText(Path.Combine(batch.Stage, name), "new");
            File.WriteAllText(Path.Combine(destination, name), "old");
        }
        var files = Directory.GetFiles(batch.Stage);
        string blocker = Path.Combine(destination, Path.GetFileName(files[^1]));
        File.Delete(blocker);
        Directory.CreateDirectory(blocker);
        Assert.ThrowsAny<IOException>(batch.Publish);
        foreach (var file in files[..^1])
            Assert.Equal("old", File.ReadAllText(Path.Combine(destination, Path.GetFileName(file))));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(destination, "notes.txt")));
    }

    [Fact]
    public void BaseDirectoryCannotBeTheDestination() =>
        Assert.Throws<InvalidOperationException>(() => new DatExportBatch(Path.Combine(root, "."), root));

    [Fact]
    public void FullLengthAndShortWritesReachCorrectArchivesAndSurviveReopen() {
        const uint clip = 0x03FF1001;
        const uint motion = 0x09FF1001;
        const uint image = 0x0600F100;
        byte[] data = [1, 2, 3, 4, 5, 6, 7];
        var checks = new DatExportChecksumTargets();
        using (var writer = DefaultDatReaderWriter.CreateEmpty(root)) {
            writer.RecordWritten = checks.RecordWrite;
            Assert.True(writer.TryWriteFileBytes(clip, data, 5, 1));
            Assert.True(writer.TryWriteFileBytes(motion, data, data.Length, 1));
            Assert.True(writer.Cell().TryWriteFileBytes(clip, data, 6, 1));
            Assert.False(writer.TryWriteFileBytes(clip, data, 5, 1));
            Assert.False(writer.TryWriteFileBytes(DatArchive.Cell, clip, data, -1, 1));
            Assert.False(writer.TryWriteFileBytes(DatArchive.Cell, clip, data, data.Length + 1, 1));
            var surface = new RenderSurface { Id = image, Width = 1, Height = 1,
                Format = (uint)PixelFormat.PFID_A8R8G8B8, SourceData = [0, 0, 255, 255] };
            Assert.True(writer.TryWriteFileBytes(DatArchive.Highres, image, DatNativeRecords.Pack(surface), 1));
            surface.SourceData[0] = 32;
            Assert.True(writer.TrySave(surface, 2));
            writer.SetIteration(DatArchive.Portal, 2073);
            writer.Flush();
        }
        using var reader = new DefaultDatReaderWriter(root, DatAccessType.Read);
        Assert.True(reader.TryGetFileBytes(clip, out var shortened));
        Assert.Equal(data[..5], shortened);
        Assert.True(reader.Cell().TryGetFileBytes(clip, out var cell));
        Assert.Equal(data[..6], cell);
        Assert.True(reader.Portal().TryGetFileBytes(motion, out var original));
        Assert.Equal(data, original);
        Assert.True(reader.Portal().TryGetFileBytes(DatRecordTable.IterationId, out var iteration));
        Assert.Equal(2073, reader.GetIteration(DatArchive.Portal));
        Assert.True(RetailClientDatExportValidator.ValidIteration(iteration));
        Assert.False(reader.Portal().HasFile(image));
        Assert.True(reader.TryGet<RenderSurface>(image, out var restored));
        Assert.Equal(32, restored.SourceData[0]);
        var report = DatExportChecksumValidator.ValidateExportDirectory(root, checks);
        Assert.True(report.WarningCount == 0, string.Join(" ", report.Lines));
        checks.RecordWrite(DatArchive.Cell, clip, data);
        var mismatch = DatExportChecksumValidator.ValidateExportDirectory(root, checks);
        Assert.Contains(mismatch.Lines, line => line.Contains("saved payload differs"));
    }

    [Fact]
    public void RenamedArchivePersistsEditsOnlyToTheSelectedPath() {
        const uint id = 0x06001000;
        using (var writer = DefaultDatReaderWriter.CreateEmpty(root)) {
            Assert.True(writer.TryWriteFileBytes(DatArchive.Portal, id, [1, 2], 1));
            writer.Flush();
        }
        var path = Path.Combine(root, "edited.dat");
        File.Copy(Path.Combine(root, "client_portal.dat"), path);
        string scratch;
        using (var copy = new PortalDatabase(path, DatAccessType.ReadWrite)) {
            scratch = copy.DatDirectory;
            Assert.True(copy.TryWriteFileBytes(id, [3, 4], 2, 2));
            copy.Flush();
        }
        Assert.False(Directory.Exists(scratch));
        using var reopened = new PortalDatabase(path, DatAccessType.Read);
        Assert.True(reopened.TryGetFileBytes(id, out var modified));
        Assert.Equal(new byte[] { 3, 4 }, modified);
        using var original = new DefaultDatReaderWriter(root, DatAccessType.Read);
        Assert.True(original.TryGetFileBytes(id, out var saved));
        Assert.Equal(new byte[] { 1, 2 }, saved);
    }

    [Fact]
    public void InvalidProjectionsCannotDiscardPublishedAssets() {
        var portal = new PortalDatDocument(NullLogger.Instance);
        portal.SetLegacyPortalFile(0x06000001, [1, 2, 3]);
        Assert.False(portal.LoadFromProjection([42]));
        Assert.Single(portal.GetLegacyPortalFiles());
        Assert.False(new LayoutDatDocument(NullLogger.Instance).LoadFromProjection([42]));
    }

    [Fact]
    public void EnvironmentCellsExcludeMetadataAndOutdoorCells() {
        uint[] ids = [0x11220001, 0x11220040, 0x11220100, 0x1122FFFD, 0x1122FFFE, 0x1122FFFF, DatRecordTable.IterationId];
        Assert.Equal(ids[2..4], DatRecordTable.FilterIds(typeof(EnvCell), ids));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1048576)]
    [InlineData(2097155)]
    public void FileChecksumMatchesClientForPartialAndWholeChunks(int size) {
        var bytes = new byte[size];
        new Random(479).NextBytes(bytes);
        Assert.Equal(PortalChecksum.CalcChecksum32(bytes), PortalChecksum.CalcStreamChecksum32(new MemoryStream(bytes)));
    }

    public void Dispose() => Directory.Delete(root, true);
}
