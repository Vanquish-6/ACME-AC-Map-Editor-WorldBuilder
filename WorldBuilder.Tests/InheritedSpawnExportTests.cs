using Acme.Dat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Models;

namespace WorldBuilder.Tests;

// The project copy and staged export occupy nearly 3 GB. Run apart from other DAT fixtures.
[CollectionDefinition(nameof(InheritedSpawnExportTests), DisableParallelization = true)]
public sealed class InheritedSpawnExportCollection { }

[Collection(nameof(InheritedSpawnExportTests))]
public sealed class InheritedSpawnExportTests {
    const uint CharGenId = LegacyDatCharGenMapper.CharGenId;

    [ClientDatRoundTripTests.Fixture("ACME_EOR_DAT")]
    public async Task RoadEditPreservesAndReportsInheritedMissingDungeonSpawns() {
        var work = Directory.CreateTempSubdirectory("acme-inherited-spawns-");
        try {
            string path = Path.Combine(work.FullName, "spawns.wbproj");
            string export = Path.Combine(work.FullName, "export");
            var (expectedCharGen, affectedCell) = CreateProjectWithMissingSpawns(path);

            using var project = Project.FromDisk(path)!;
            var strict = RetailClientDatExportValidator.Validate(project.BaseDatDirectory);
            Assert.False(strict.IsValid);
            Assert.Contains(strict.Errors, e => e.Contains("20 dungeon") && e.Contains("LandBlockInfo"));
            Assert.Contains(strict.Warnings, w => w.Contains("1 outdoor") && w.Contains("LandBlockInfo"));
            Assert.Contains(strict.Warnings, w => w.Contains("20 dungeon") && w.Contains("EnvCell"));

            using var db = new DocumentDbContext(new DbContextOptionsBuilder<DocumentDbContext>()
                .UseSqlite($"Data Source={project.DatabasePath};Pooling=False").Options);
            await db.Database.EnsureCreatedAsync();
            using var storage = new DocumentStorageService(db, NullLogger<DocumentStorageService>.Instance);
            using var manager = new DocumentManager(storage, NullLogger<DocumentManager>.Instance) { Dats = project.DatReaderWriter };
            project.DocumentManager = manager;
            manager.SetCacheDirectory(Path.Combine(work.FullName, "cache"));

            const ushort block = 0x8080;
            var terrain = await manager.GetOrCreateDocumentAsync<TerrainDocument>("terrain");
            var entries = terrain!.GetLandblockInternal(block)!;
            entries[40] = entries[40] with { Road = (byte)(entries[40].Road ^ 1) };
            terrain.TerrainData.Landblocks[block] = entries.Select(e => e.ToUInt()).ToArray();

            int iteration = project.DatReaderWriter.GetIteration(DatArchive.Portal);
            var warnings = new List<string>();
            Assert.True(project.ExportDats(export, iteration, onWarning: warnings.Add));
            Assert.Contains(warnings, w => w.Contains("20"));
            string manifest = File.ReadAllText(Path.Combine(export, "worldbuilder_export_manifest.txt"));
            Assert.Contains(affectedCell.ToString("X8"), manifest);

            using var after = new DefaultDatReaderWriter(export, DatAccessType.Read, FileCachingStrategy.Never, IndexCachingStrategy.OnDemand);
            Assert.True(after.TryGetFileBytes(DatArchive.Portal, CharGenId, out var actualCharGen));
            Assert.Equal(expectedCharGen, actualCharGen);
            Assert.True(after.TryGetLandblock(((uint)block << 16) | 0xFFFFu, out var edited));
            Assert.Equal(entries[40].Road, ((TerrainInfo)edited.Terrain[40]).Road);
        }
        finally {
            work.Delete(recursive: true);
        }
    }

    [ClientDatRoundTripTests.Fixture("ACME_EOR_DAT")]
    public async Task RepairAllTutorialStartsPreservesHeritagesAndCoordinatesAfterExport() {
        var work = Directory.CreateTempSubdirectory("acme-repaired-spawns-");
        try {
            string path = Path.Combine(work.FullName, "spawns.wbproj");
            string export = Path.Combine(work.FullName, "export");
            var (brokenBytes, _) = CreateProjectWithMissingSpawns(path);
            using var project = Project.FromDisk(path)!;
            var reader = project.DatReaderWriter;
            using var seed = new DefaultDatReaderWriter(System.Environment.GetEnvironmentVariable("ACME_EOR_DAT")!, DatAccessType.Read);
            Assert.True(seed.TryGet<CharGen>(CharGenId, out var stock));
            var draft = DatNativeRecords.Unpack<CharGen>(brokenBytes);
            var expected = DatNativeRecords.Unpack<CharGen>(brokenBytes);

            // Give each town one known working destination for all of its broken slots.
            // Start with stale coordinates so changing only the cell ID cannot pass.
            int repaired = 0;
            for (int i = 0; i < draft.StartingAreas.Count; i++) {
                var target = stock.StartingAreas[i].Locations.First();
                if ((ushort)target.CellId != 0x01AD) continue;
                Assert.Null(CharGenStartCleanup.Validate(reader, target.CellId, target.Frame.Origin));
                foreach (var location in draft.StartingAreas[i].Locations)
                    location.OriginArray = [11, 22, 33];
                var preview = CharGenStartCleanup.Inspect(reader, draft, i);
                Assert.Equal(5, preview.Issues.Count);
                repaired += CharGenStartCleanup.Replace(reader, draft, preview, target.CellId, target.Frame.Origin);
                foreach (var location in expected.StartingAreas[i].Locations) {
                    location.CellId = target.CellId;
                    location.OriginArray = target.OriginArray.ToArray();
                }
            }
            Assert.Equal(20, repaired);

            using var db = new DocumentDbContext(new DbContextOptionsBuilder<DocumentDbContext>()
                .UseSqlite($"Data Source={project.DatabasePath};Pooling=False").Options);
            await db.Database.EnsureCreatedAsync();
            using var storage = new DocumentStorageService(db, NullLogger<DocumentStorageService>.Instance);
            using var manager = new DocumentManager(storage, NullLogger<DocumentManager>.Instance) { Dats = reader };
            project.DocumentManager = manager;
            manager.SetCacheDirectory(Path.Combine(work.FullName, "cache"));
            using var portal = new PortalDatDocument(NullLogger.Instance);
            portal.SetEntry(CharGenId, draft);
            await storage.CreateDocumentAsync(PortalDatDocument.DocumentId, portal.Type, portal.SaveToProjection());
            var warnings = new List<string>();
            Assert.True(project.ExportDats(export, reader.GetIteration(DatArchive.Portal), onWarning: warnings.Add));
            Assert.Empty(warnings);

            using var after = new DefaultDatReaderWriter(export, DatAccessType.Read);
            Assert.True(after.TryGet<CharGen>(CharGenId, out var saved));
            for (int i = 0; i < saved.StartingAreas.Count; i++)
                Assert.Empty(CharGenStartCleanup.Inspect(after, saved, i).Issues);
            // Exact packed data covers XYZ, headings, untouched outdoor starts and all heritage references.
            Assert.Equal(DatNativeRecords.Pack(expected), DatNativeRecords.Pack(saved));
            Assert.True(reader.TryGetFileBytes(DatArchive.Portal, CharGenId, out var original));
            Assert.Equal(brokenBytes, original);
        }
        finally {
            work.Delete(recursive: true);
        }
    }

    static (byte[] charGen, uint affectedCell) CreateProjectWithMissingSpawns(string path) {
        string source = System.Environment.GetEnvironmentVariable("ACME_EOR_DAT")!;
        string portalPath;
        byte[] bytes;
        uint affectedCell;
        using (var copy = Project.Create("spawns", path, source)!) {
            Assert.Equal(DatProjectMode.Retail, copy.DatMode);
            portalPath = Path.Combine(copy.BaseDatDirectory, "client_portal.dat");
            var reader = copy.DatReaderWriter;
            Assert.True(reader.TryGet<CharGen>(CharGenId, out var charGen));
            var locations = charGen.StartingAreas.SelectMany(a => a.Locations).ToArray();
            Assert.Equal(21, locations.Length);
            Assert.Equal(20, locations.Count(p => (ushort)p.CellId == 0x01AD));

            // Keep all landblocks present and preserve the EOR cell numbers. Only the
            // dungeon interiors and static-object tables are absent on these blocks.
            var ids = reader.ListFileIds(DatArchive.Cell).ToHashSet();
            var blocks = Enumerable.Range(0x4000, 0x4000).Select(i => (uint)i << 16)
                .Where(b => ids.Contains(b | 0xFFFFu) && !ids.Contains(b | 0xFFFEu) && !ids.Contains(b | 0x01ADu))
                .Take(locations.Length).ToArray();
            Assert.Equal(locations.Length, blocks.Length);
            for (int i = 0; i < locations.Length; i++)
                locations[i].CellId = blocks[i] | (locations[i].CellId & 0xFFFFu);
            affectedCell = locations.First(p => (ushort)p.CellId == 0x01AD).CellId;
            bytes = DatNativeRecords.Pack(charGen);
        }

        // Patch only the disposable project copy, with its native reader closed.
        using var portal = new LegacyDatDatabase(portalPath, isCellDatabase: false, writable: true);
        Assert.True(portal.TryOverwriteSameSize(CharGenId, bytes));
        return (bytes, affectedCell);
    }
}
