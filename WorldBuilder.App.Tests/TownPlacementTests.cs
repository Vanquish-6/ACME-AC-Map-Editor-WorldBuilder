using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using System.Numerics;
using WorldBuilder.Editors.Landscape.WorldGen;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using Xunit.Abstractions;

namespace WorldBuilder.App.Tests;

public sealed class TownPlacementTests(ITestOutputHelper output) {
    [Fact]
    public void PlacementsRetainBothBuildingFamiliesAndRejectBadReferences() {
        using var doc = new LandblockDocument(NullLogger.Instance);
        Assert.Equal(0, doc.AddStaticObject(new StaticObject { Id = 0x01000010, IsSetup = true }));
        Assert.False(doc.GetStaticObject(0).IsSetup);
        doc.UpdateStaticObject(0, new StaticObject { Id = 0x02000001 });
        Assert.True(doc.GetStaticObject(0).IsSetup);
        Assert.Equal(-1, doc.AddStaticObject(new StaticObject { Id = 0x06000001 }));
        Assert.Single(doc.GetStaticObjects());
    }

    public sealed class ClientAttribute : FactAttribute {
        public ClientAttribute(string variable) {
            if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(variable))) Skip = $"Set {variable} to run.";
        }
    }

    [Client("ACME_DM_DAT")]
    public Task NativeTownDarkMajesty() => Check("ACME_DM_DAT", DatProjectMode.LegacyPreTod);

    [Client("ACME_EOR_DAT")]
    public Task NativeTownRetail() => Check("ACME_EOR_DAT", DatProjectMode.Retail);

    async Task Check(string variable, DatProjectMode mode) {
        var root = Directory.CreateTempSubdirectory("acme-town-").FullName;
        try {
            string source = System.Environment.GetEnvironmentVariable(variable)!;
            using IDatReaderWriter reader = mode == DatProjectMode.Retail
                ? new DefaultDatReaderWriter(source, DatAccessType.Read) : new LegacyDatReader(source);
            Assert.True(reader.TryGet<Region>(0x13000000, out var region));
            var plan = WorldGenerator.Generate(new WorldGeneratorParams {
                StartX = 100, StartY = 100, Width = 20, Height = 20,
                TownSize = 2, TownCount = 5, Seed = 936872
            }, reader, region)!;
            Assert.NotEmpty(plan.BuildingPlacements);
            var site = plan.BuildingPlacements.Where(pair => !reader.ContainsFile(DatArchive.Cell, ((uint)pair.Key << 16) | 0xFFFE))
                .OrderByDescending(p => p.Value.Count).First();
            uint prefix = (uint)site.Key << 16;
            using var doc = new LandblockDocument(NullLogger.Instance) { Id = $"landblock_{site.Key:X4}" };
            foreach (var b in site.Value)
                Assert.True(doc.AddStaticObject(new StaticObject {
                    Id = b.ModelId, Origin = b.WorldPosition, Orientation = b.Orientation, Scale = Vector3.One
                }) >= 0);
            var decor = plan.DecorationPlacements.GetValueOrDefault(site.Key) ?? [];
            foreach (var obj in decor) Assert.True(doc.AddStaticObject(obj) >= 0);
            foreach (string name in DatProjectModeInfo.GetRequiredFiles(mode))
                File.Copy(Path.Combine(source, name), Path.Combine(root, name));
            using (IDatReaderWriter writer = mode == DatProjectMode.Retail
                ? new DefaultDatReaderWriter(root, DatAccessType.ReadWrite) : new LegacyDatSameSizeWriter(root)) {
                Assert.True(await doc.SaveToDats(writer));
                writer.Flush();
            }
            using IDatReaderWriter saved = mode == DatProjectMode.Retail
                ? new DefaultDatReaderWriter(root, DatAccessType.Read) : new LegacyDatReader(root);
            Assert.True(saved.TryGetLandblock(prefix | 0xFFFF, out var terrain) && terrain.HasObjects);
            Assert.True(saved.TryGet<LandBlockInfo>(prefix | 0xFFFE, out var info));
            Assert.Equal(site.Value.Select(p => p.ModelId), info.Buildings.Select(b => b.ModelId));
            Assert.Equal(decor.Select(o => o.Id), info.Objects.Select(o => o.Id));
            Assert.True(info.NumCells > 0);
            for (uint i = 0; i < info.NumCells; i++)
                Assert.True(saved.TryGet<EnvCell>(prefix | (0x100 + i), out _));
            output.WriteLine($"Generated {plan.Towns.Count} towns, {plan.TotalBuildingsPlaced} buildings, {plan.TotalDecorationsPlaced} decorations. Reopened block {site.Key:X4} with {info.Buildings.Count} buildings, {info.Objects.Count} decorations and {info.NumCells} interiors.");
        }
        finally { Directory.Delete(root, true); }
    }
}
