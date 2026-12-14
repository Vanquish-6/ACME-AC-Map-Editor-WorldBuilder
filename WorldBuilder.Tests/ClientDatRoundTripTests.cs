using Acme.Dat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Models;
using Xunit.Abstractions;

namespace WorldBuilder.Tests;

/// <summary>Opt-in tests. Never open the supplied DATs for writing.</summary>
public sealed class ClientDatRoundTripTests(ITestOutputHelper output) {
    public sealed class FixtureAttribute : FactAttribute {
        public FixtureAttribute(string variable) {
            if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable(variable)))
                Skip = $"Set {variable} to a complete client DAT directory to run.";
        }
    }

    [Fixture("ACME_EOR_DAT")]
    public Task Retail() => Check("ACME_EOR_DAT", DatProjectMode.Retail);

    [Fixture("ACME_DM_DAT")]
    public Task DarkMajesty() => Check("ACME_DM_DAT", DatProjectMode.LegacyPreTod);

    async Task Check(string variable, DatProjectMode mode) {
        string source = System.Environment.GetEnvironmentVariable(variable)!;
        string work = Path.Combine(Path.GetTempPath(), $"acme-roundtrip-{Guid.NewGuid():N}");
        try {
            string export = Path.Combine(work, "export");
            using var project = Project.Create("audit", Path.Combine(work, "audit.wbproj"), source)!;
            Assert.Equal(mode, project.DatMode);
            using var db = new DocumentDbContext(new DbContextOptionsBuilder<DocumentDbContext>()
                .UseSqlite($"Data Source={project.DatabasePath};Pooling=False").Options);
            await db.Database.EnsureCreatedAsync();
            using var storage = new DocumentStorageService(db, NullLogger<DocumentStorageService>.Instance);
            using var manager = new DocumentManager(storage, NullLogger<DocumentManager>.Instance) { Dats = project.DatReaderWriter };
            project.DocumentManager = manager;
            manager.SetCacheDirectory(Path.Combine(work, "cache"));
            var before = project.DatReaderWriter;
            int iteration = before.GetIteration(DatArchive.Portal);
            Assert.True(project.ExportDats(export, iteration, output.WriteLine));
            foreach (var name in DatProjectModeInfo.GetRequiredFiles(mode)) {
                using var a = File.OpenRead(Path.Combine(source, name));
                using var b = File.OpenRead(Path.Combine(export, name));
                Assert.Equal(a.Length, b.Length);
                var left = new byte[65536];
                var right = new byte[left.Length];
                while (a.Position < a.Length) {
                    int count = a.Read(left);
                    b.ReadExactly(right, 0, count);
                    Assert.True(left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count)), name);
                }
                output.WriteLine($"{name} unchanged, {a.Length:N0} bytes");
            }
            // Edit one interior road value. No change to elevation, neighboring
            // blocks, portals, static positions or iteration is expected.
            var terrain = await manager.GetOrCreateDocumentAsync<TerrainDocument>("terrain");
            const ushort block = 0x8080;
            const uint target = ((uint)block << 16) | 0xFFFFu;
            var entries = terrain!.GetLandblockInternal(block)!;
            entries[40] = entries[40] with { Road = (byte)(entries[40].Road ^ 1) };
            terrain.TerrainData.Landblocks[block] = entries.Select(e => e.ToUInt()).ToArray();
            Assert.True(before.TryGetFileBytes(DatArchive.Cell, target, out var expected));
            expected![8 + 40 * 2] ^= 1;
            Assert.True(project.ExportDats(export, iteration, output.WriteLine));
            using (IDatReaderWriter after = mode == DatProjectMode.Retail
                ? new DefaultDatReaderWriter(export, DatAccessType.Read, FileCachingStrategy.Never, IndexCachingStrategy.OnDemand)
                : new LegacyDatReader(export)) {
                Assert.True(after.TryGetLandblock(target, out var lb));
                Assert.Equal(entries[40].Road, ((TerrainInfo)lb.Terrain[40]).Road);
                int failures = 0;
                foreach (var name in DatProjectModeInfo.GetRequiredFiles(mode)) {
                    var archive = name switch {
                        "cell.dat" or "client_cell_1.dat" => DatArchive.Cell,
                        "client_local_English.dat" => DatArchive.Local,
                        "client_highres.dat" => DatArchive.Highres,
                        _ => DatArchive.Portal
                    };
                    var ids = before.ListFileIds(archive);
                    using var independent = new LegacyDatDatabase(Path.Combine(export, name), archive == DatArchive.Cell);
                    var unique = ids.ToHashSet();
                    Assert.NotEmpty(ids);
                    Assert.Equal(unique.Count, ids.Length);
                    var actual = after.ListFileIds(archive);
                    Assert.Equal(ids.Length, actual.Length);
                    Assert.True(unique.SetEquals(actual) && unique.SetEquals(independent.FileIds), name);
                    int mismatches = 0;
                    long bytes = 0;
                    foreach (var id in ids) {
                        if (!before.TryGetFileBytes(archive, id, out var original)
                            || !after.TryGetFileBytes(archive, id, out var saved)
                            || !independent.TryReadFileBytes(id, out var raw)
                            || !raw.AsSpan().SequenceEqual(saved)
                            || !raw.AsSpan().SequenceEqual(archive == DatArchive.Cell && id == target ? expected : original)) {
                            if (++mismatches <= 10) output.WriteLine($"{name} mismatch 0x{id:X8}");
                        }
                        bytes += original?.Length ?? 0;
                    }
                    failures += mismatches;
                    output.WriteLine($"{name} {ids.Length:N0} records, {bytes:N0} bytes, {mismatches} mismatches");
                }
                Assert.Equal(0, failures);
            }

            // Use a saved but closed dungeon, just as after a project restart.
            // Use the fixture's first empty outdoor block with no interiors.
            var donor = new DungeonDocument(NullLogger.Instance);
            donor.SetLandblockKey(0x01D9);
            donor.ReloadFromDat(before);
            if (donor.Cells.Count == 0) {
                output.WriteLine("No 01D9 template on this client revision. Skipping the separate clone exercise.");
                return;
            }
            var occupied = before.ListFileIds(DatArchive.Cell).Where(id => (id & 0xFFFF) != 0xFFFF)
                .Select(id => (ushort)(id >> 16)).ToHashSet();
            ushort targetBlock = before.ListFileIds(DatArchive.Cell).Where(id => (id & 0xFFFF) == 0xFFFF)
                .Select(id => (ushort)(id >> 16)).First(k => k > 0x1000 && k != block && !occupied.Contains(k));
            var copy = new DungeonDocument(NullLogger.Instance);
            copy.SetLandblockKey(targetBlock);
            Assert.True(copy.CopyFrom(donor));
            await storage.CreateDocumentAsync(copy.Id, copy.Type, copy.SaveToProjection());
            Assert.False(manager.ActiveDocs.ContainsKey(copy.Id));
            Assert.True(project.ExportDats(export, iteration, output.WriteLine));
            using IDatReaderWriter reopened = mode == DatProjectMode.Retail
                ? new DefaultDatReaderWriter(export, DatAccessType.Read)
                : new LegacyDatReader(export);
            var restored = new DungeonDocument(NullLogger.Instance);
            restored.SetLandblockKey(targetBlock);
            restored.ReloadFromDat(reopened);
            Assert.True(reopened.TryGetLandblock(((uint)targetBlock << 16) | 0xFFFF, out var terrainBlock));
            Assert.True(terrainBlock.HasObjects);
            Assert.Equal(copy.Cells.Count, restored.Cells.Count);
            Assert.Equal(copy.Cells.Sum(c => c.StaticObjects.Count), restored.Cells.Sum(c => c.StaticObjects.Count));
            Assert.Equal(copy.Cells.Select(c => c.CellPortals.Count), restored.Cells.Select(c => c.CellPortals.Count));
            Assert.DoesNotContain(restored.ValidateComprehensive(), v => v.Severity == DungeonDocument.ValidationSeverity.Error);
            output.WriteLine($"Reopened dungeon 0x{targetBlock:X4}, {restored.Cells.Count} cells, {restored.Cells.Sum(c => c.StaticObjects.Count)} statics.");
        }
        finally {
            if (Directory.Exists(work)) Directory.Delete(work, true);
        }
    }
}
