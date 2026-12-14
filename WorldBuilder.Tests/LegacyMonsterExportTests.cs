using System.Buffers.Binary;
using System.Numerics;
using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;
using WorldBuilder.Shared.Models;

namespace WorldBuilder.Tests;

public class LegacyMonsterExportTests {
    [Fact]
    public async Task ExportAfterReopeningProject_LoadsSavedModelsWithoutOpeningMonsterBuilder() {
        string directory = Path.Combine(Path.GetTempPath(), $"acme-model-reopen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try {
            string source = Path.Combine(directory, "source");
            Directory.CreateDirectory(source);
            WriteArchive(Path.Combine(source, "portal.dat"), 0x0E000055, [9, 8, 7]);
            byte[] landblock = new byte[252];
            BinaryPrimitives.WriteUInt32LittleEndian(landblock, 0x1234FFFF);
            WriteArchive(Path.Combine(source, "cell.dat"), 0x1234FFFF, landblock);
            string projectPath = Path.Combine(directory, "model.wbproj");
            using var created = Project.Create("Model export", projectPath, source)!;
            var mesh = Triangle();
            var session = MonsterSession.FromRecords(new Setup { Id = 0x02000001, NumParts = 1, Parts = [mesh.Id] },
                new Dictionary<uint, GfxObj> { [mesh.Id] = mesh });
            session.CloneNewIds([mesh.Id], [0x02000001]);
            uint surface = session.AddSolidSurface("Red", 0xFFFF0000, []);
            session.PaintParts(surface, null);
            var portal = new PortalDatDocument(NullLogger.Instance);
            session.Publish(portal, DatProjectMode.LegacyPreTod);
            var options = new DbContextOptionsBuilder<DocumentDbContext>()
                .UseSqlite($"Data Source={created.DatabasePath};Pooling=False").Options;
            using (var context = new DocumentDbContext(options)) {
                await context.Database.EnsureCreatedAsync();
                using var storage = new DocumentStorageService(context, NullLogger<DocumentStorageService>.Instance);
                await storage.CreateDocumentAsync(PortalDatDocument.DocumentId, nameof(PortalDatDocument), portal.SaveToProjection());
            }
            using var reopened = Project.FromDisk(projectPath)!;
            using (var context = new DocumentDbContext(options)) {
                using var storage = new DocumentStorageService(context, NullLogger<DocumentStorageService>.Instance);
                using var manager = new DocumentManager(storage, NullLogger<DocumentManager>.Instance) { Dats = reopened.DatReaderWriter };
                manager.SetCacheDirectory(Path.Combine(directory, "cache"));
                reopened.DocumentManager = manager;
                Assert.Empty(manager.ActiveDocs);
                string export = Path.Combine(directory, "export");
                Assert.True(reopened.ExportDats(export, 0));
                using var archive = new LegacyDatDatabase(Path.Combine(export, "portal.dat"), false);
                Assert.Contains(session.WorkingSetup!.Id, archive.FileIds);
                Assert.Contains(session.WorkingSetup.Parts[0], archive.FileIds);
                Assert.Contains(surface, archive.FileIds);
                using var original = new LegacyDatDatabase(Path.Combine(reopened.BaseDatDirectory, "portal.dat"), false);
                Assert.DoesNotContain(session.WorkingSetup.Id, original.FileIds);

                reopened.OnExportCustomTextures = (_, _) => throw new IOException("Missing custom image");
                string failedExport = Path.Combine(directory, "failed-export");
                var failure = Assert.Throws<InvalidOperationException>(() => reopened.ExportDats(failedExport, 0));
                Assert.Contains("not committed", failure.Message);
                Assert.Empty(Directory.GetFileSystemEntries(failedExport));
                Assert.Throws<InvalidOperationException>(() => reopened.ExportDats(export, 0));
                using var retained = new LegacyDatDatabase(Path.Combine(export, "portal.dat"), false);
                Assert.Contains(session.WorkingSetup.Id, retained.FileIds);
                Assert.Throws<InvalidOperationException>(() => reopened.ExportDats(reopened.BaseDatDirectory, 0));
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task PublishedTexturedModel_SurvivesProjectReloadAndNativeArchiveReopen() {
        string directory = Path.Combine(Path.GetTempPath(), $"acme-model-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try {
            byte[] untouched = [9, 8, 7, 6];
            WriteArchive(Path.Combine(directory, "portal.dat"), 0x0E000055, untouched);
            WriteArchive(Path.Combine(directory, "cell.dat"), 0x1234FFFF, new byte[252]);
            var setup = new Setup { Id = 0x02000001, NumParts = 1, Parts = [0x01000001] };
            var mesh = Triangle();
            var session = MonsterSession.FromRecords(setup, new Dictionary<uint, GfxObj> { [mesh.Id] = mesh });
            session.CloneNewIds([mesh.Id], [setup.Id]);
            uint surfaceId = session.AddTexture("Generated atlas", [0, 0, 255, 255, 0, 255, 0, 255], 2, 1, [], [], []);
            session.PaintParts(surfaceId, null);
            var document = new PortalDatDocument(NullLogger.Instance);
            session.Publish(document, DatProjectMode.LegacyPreTod);
            var reloaded = new PortalDatDocument(NullLogger.Instance);
            Assert.True(reloaded.LoadFromProjection(document.SaveToProjection()));

            using (var writer = new LegacyDatSameSizeWriter(directory)) {
                Assert.True(await reloaded.SaveToDats(writer));
                Assert.True(writer.ContainsFile(DatArchive.Portal, session.WorkingSetup!.Id));
                Assert.True(writer.TryGet<GfxObj>(session.WorkingSetup.Parts[0], out var pendingMesh));
                Assert.Equal(3, pendingMesh.VertexArray.Vertices.Count);
                Assert.Empty(writer.Failures);
                writer.Flush();
            }

            using var archive = new LegacyDatDatabase(Path.Combine(directory, "portal.dat"), false);
            Assert.True(archive.TryReadFileBytes(0x0E000055, out var original));
            Assert.Equal(untouched, original);
            Assert.True(archive.TryReadFileBytes(session.WorkingSetup!.Id, out var setupBytes));
            Assert.True(LegacyDatDecoders.TryDecodeLegacySetup(setupBytes!, out var exportedSetup));
            Assert.Equal(session.WorkingSetup.Parts, exportedSetup!.Parts);
            Assert.True(archive.TryReadFileBytes(exportedSetup.Parts[0], out var meshBytes));
            Assert.True(LegacyDatDecoders.TryDecodeGfxObj(meshBytes!, LegacyDatVersion.DarkMajesty, out var exportedMesh));
            Assert.Equal(surfaceId, Assert.Single(exportedMesh!.Surfaces));
            Assert.True(archive.TryReadFileBytes(surfaceId, out var surfaceBytes));
            Assert.True(LegacyDatDecoders.TryDecodeLegacySurface(surfaceBytes!, out var exportedSurface));
            Assert.True(archive.TryReadFileBytes(exportedSurface!.OrigTextureId, out var image));
            Assert.Equal(7u, BinaryPrimitives.ReadUInt32LittleEndian(image!.AsSpan(4))); // Native RGB565.
            Assert.DoesNotContain(archive.FileIds, id => id >> 24 == 0x06);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void Deduplication_PreservesDifferentUvsWithEqualXor() {
        var mesh = Triangle();
        GfxObjMesh.ReplaceTriangles(mesh,
            [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.Zero, Vector3.UnitX, Vector3.UnitY],
            [], [new(0, 1), Vector2.Zero, Vector2.Zero, new(1, 0), Vector2.Zero, Vector2.Zero], [], [0x08000001], true);
        Assert.NotEqual(mesh.Polygons[0].VertexIds[0], mesh.Polygons[1].VertexIds[0]);
    }

    [Fact]
    public void OversizedImport_FailsWithoutReplacingTheWorkingMesh() {
        var mesh = Triangle();
        var before = mesh.VertexArray;
        Assert.Throws<InvalidOperationException>(() => GfxObjMesh.ReplaceTriangles(mesh,
            new Vector3[65537 * 3], [], [], [], [0x08000001], true));
        Assert.Same(before, mesh.VertexArray);
        Assert.Single(mesh.Polygons);
    }

    static GfxObj Triangle() {
        var mesh = new GfxObj { Id = 0x01000001, Flags = (uint)GfxObjFlags.HasDrawing, Surfaces = [0x08000001] };
        mesh.VertexArray = new VertexArray { VertexType = VertexType.CSWVertexType, Vertices = new() {
            [0] = new SWVertex { Origin = Vector3.Zero, Normal = Vector3.UnitZ, UVs = [new()] },
            [1] = new SWVertex { Origin = Vector3.UnitX, Normal = Vector3.UnitZ, UVs = [new()] },
            [2] = new SWVertex { Origin = Vector3.UnitY, Normal = Vector3.UnitZ, UVs = [new()] },
        } };
        mesh.Polygons = new() { [0] = GfxObjMesh.Triangle(0, 1, 2, 0) };
        GfxObjMesh.Commit(mesh, topologyChanged: true);
        return mesh;
    }

    static void WriteArchive(string path, uint id, byte[] record) {
        byte[] file = new byte[3072];
        void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(offset), value);
        U32(0x12C, 0x5442); U32(0x130, 1024); U32(0x134, (uint)file.Length);
        U32(0x138, 541); U32(0x148, 1024);
        int count = 1024 + 4 + 62 * 4;
        U32(count, 1); U32(count + 4, id); U32(count + 8, 2048); U32(count + 12, (uint)record.Length);
        record.CopyTo(file, 2052);
        File.WriteAllBytes(path, file);
    }
}
