using Acme.Dat;
using WorldBuilder.Editors.Landscape.WorldGen;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using static Acme.Dat.TerrainTextureType;

namespace WorldBuilder.App.Tests;

public sealed class WorldGenerationTests {
    private static readonly float[] Heights = Enumerable.Range(0, 256).Select(i => 2f * i).ToArray();

    private static WorldGeneratorResult Generate(WorldGeneratorParams p) {
        var region = new Region { LandDefs = new LandDefs { LandHeightTable = Heights } };
        // Terrain-only generation must never try to read buildings or edit a live DAT.
        return WorldGenerator.Generate(p with { GenerateBuildings = false }, null!, region)!;
    }

    private static float[,] Flat(WorldGeneratorParams p) {
        var elevation = new float[p.Width * 8 + 1, p.Height * 8 + 1];
        for (int x = 0; x < elevation.GetLength(0); x++)
            for (int y = 0; y < elevation.GetLength(1); y++)
                elevation[x, y] = .35f;
        return elevation;
    }

    [Fact]
    public void SavedBiomesRetainClimateWithoutOverwritingOtherPalettes() {
        string root = Path.Combine(Path.GetTempPath(), $"acme-biomes-{Guid.NewGuid():N}");
        var choices = BiomePalette.AvailableLandTypes(new Region());
        var biome = new ProjectBiome("Reed Marsh", BiomePalette.Temperate with {
            Lowlands = new(PatchyDirt, Grassland, MarshSparseSwamp)
        }, .25, 1.5m);
        try {
            biome.Save(root, choices);
            Assert.Equal(biome, ProjectBiome.Load(root, choices, out int bad).Last());
            Assert.Equal(0, bad);
            Assert.Throws<InvalidDataException>(() => (biome with { Name = "REED MARSH" }).Save(root, choices));
            Assert.Throws<InvalidDataException>(() => (biome with { Name = "Alpine" }).Save(root, choices));
            Assert.Throws<InvalidDataException>(() => (biome with { Name = "Invalid", Scale = 0m }).Save(root, choices));
            var options = ProjectBiome.Load(root, choices.Where(c => c != Grassland).ToArray(), out bad);
            Assert.Equal(1, bad);
            Assert.DoesNotContain(biome, options);
            Assert.Single(Directory.GetFiles(Path.Combine(root, "biome-presets")));
        }
        finally {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MoistureEndpointsAndCustomBiomesKeepWaterAndPeaks() {
        var palette = BiomePalette.Temperate with { Midlands = new(ObsidianPlain, SandGrey, LushGrass) };
        float[,] heights = { { .01f, .12f, .45f, .45f, .45f, 1f } };
        float[,] moisture = { { 1f, 0f, 0f, .50f, 1f, 1f } };
        BiomeMapper.Assign(heights, moisture, .1f, out var types, out var scenery, 1, 6, palette);
        Assert.Equal(new[] { WaterDeepSea, SandYellow, ObsidianPlain, SandGrey, LushGrass, Ice },
            types.Cast<byte>().Select(v => (TerrainTextureType)v));
        Assert.Equal(3, scenery[0, 4]);
        BiomeMapper.Assign(heights, moisture, .1f, out _, out var missing, 1, 6, palette, new Region());
        Assert.All(missing.Cast<byte>(), v => Assert.Equal(0, v));
    }

    [Fact]
    public void AdditionalTerrainSlotsMustExistInTheLoadedRegion() {
        var region = new Region {
            TerrainTypes = Enumerable.Range(0, 32).Select(_ => new TerrainType()).ToList(),
            LandSurf = new LandSurf { TexMerge = new TexMerge {
                TerrainDesc = [new() { TerrainType = ForestFloor }, new() { TerrainType = RoadType }]
            } }
        };
        var options = BiomePalette.AvailableLandTypes(region);
        Assert.Contains(ForestFloor, options);
        Assert.DoesNotContain(Volcano1, options);
        Assert.DoesNotContain(RoadType, options);
        Assert.DoesNotContain(WaterDeepSea, options);
    }

    [Fact]
    public void LargeSeedsRetainLocalVariationAndRepeatablePackedTerrain() {
        var p = new WorldGeneratorParams { Seed = 936872, StartX = 110, StartY = 90, Width = 14, Height = 18 };
        var moisture = HeightMapGenerator.GenerateMoisture(p, new SimplexNoise(p.Seed), 81, 81);
        Assert.True(moisture.Cast<float>().Distinct().Count() > 1000);
        var a = Generate(p);
        var b = Generate(p);
        Assert.Equal(p.Seed, a.Seed);
        Assert.Equal(a.Towns.Select(t => (t.Name, t.WorldCenter)), b.Towns.Select(t => (t.Name, t.WorldCenter)));
        Assert.Equal(p.Width * p.Height, a.TerrainChanges.Count);
        foreach (var (key, vertices) in a.TerrainChanges) {
            Assert.Equal(vertices.ToArray(), b.TerrainChanges[key].ToArray());
            Assert.Equal(81, vertices.Count);
            if ((key >> 8) < p.StartX + p.Width - 1)
                for (byte y = 0; y < 9; y++)
                    Assert.Equal(vertices[(byte)(72 + y)], a.TerrainChanges[(ushort)(key + 256)][y]);
        }
    }

    [Fact]
    public void TownSpacingAndSizeApplyToOffsetSelections() {
        var p = new WorldGeneratorParams { StartX = 105, StartY = 165, TownCount = 5, TownSize = 1, TownSpacing = 8 };
        var towns = TownPlacer.Place(Flat(p), new byte[161, 161], p, .1f, Heights, new Random(2));
        Assert.Equal(p.TownCount, towns.Count);
        Assert.Equal(towns.Count, towns.Select(t => t.Name).Distinct().Count());
        foreach (var a in towns) {
            Assert.Equal("Village", a.SizeLabel);
            foreach (var b in towns.Where(b => b != a))
                Assert.True(Math.Pow(a.CenterLbX - b.CenterLbX, 2) + Math.Pow(a.CenterLbY - b.CenterLbY, 2) >= 64);
        }
    }

    [Fact]
    public void RoadsConnectEachIslandSeparatelyAndMatchSharedEdges() {
        var p = new WorldGeneratorParams { StartX = 100, StartY = 200, Width = 6, Height = 8 };
        var elevation = Flat(p);
        for (int y = 0; y < elevation.GetLength(1); y++) elevation[24, y] = 0;
        TownSite Town(int x, int y) => new() { CenterLbX = x + p.StartX, CenterLbY = y + p.StartY };
        var roads = RoadGenerator.Generate([Town(2, 1), Town(3, 1), Town(2, 6), Town(3, 6)], elevation, .1f, p, new Random(1));
        Assert.NotEmpty(roads);
        foreach (var (block, v) in roads) {
            int x = ((block >> 8) - p.StartX) * 8 + v / 9;
            int y = ((block & 255) - p.StartY) * 8 + v % 9;
            Assert.InRange(x, 1, p.Width * 8 - 1);
            Assert.InRange(y, 1, p.Height * 8 - 1);
            Assert.True(elevation[x, y] > .1f);
            if (v % 9 == 8) Assert.Contains(((ushort)(block + 1), (byte)(v - 8)), roads);
        }
        foreach (var x in new[] { 2, 3 })
            Assert.Contains(((ushort)(((x + p.StartX) << 8) | (p.StartY + 4)), (byte)40), roads);
    }

    [Fact]
    public void PreviewKeepsExistingBoundaryAndRejectsUnwritableBlocks() {
        var p = new WorldGeneratorParams { Seed = 23, Width = 3, Height = 4, StartX = 5, StartY = 8 };
        var plan = Generate(p);
        var existing = Enumerable.Repeat(new TerrainEntry(2, 4, 3, 90), 81).ToArray();
        plan.PrepareForApply(p, _ => existing);
        Assert.False(plan.ReplaceTownObjects);
        Assert.Equal(existing[0].ToUInt(), plan.TerrainChanges[0x0508][0]);
        Assert.Equal(existing[80].ToUInt(), plan.TerrainChanges[0x070b][80]);
        Assert.NotEqual(existing[40].ToUInt(), plan.TerrainChanges[0x0609][40]);
        Assert.Throws<InvalidOperationException>(() => plan.PrepareForApply(p, _ => null));
        plan.BuildingPlacements.Add(0x070c, [new PlannedBuilding()]);
        Assert.Throws<InvalidOperationException>(() => plan.PrepareForApply(p, _ => existing));
    }

    [Fact]
    public void InvalidRegionsAndClimatesAreRejectedBeforeGeneration() {
        var p = new WorldGeneratorParams();
        Assert.Throws<ArgumentException>(() => Generate(p with { StartX = 242 }));
        Assert.Throws<ArgumentException>(() => Generate(p with { BiomeScale = 0 }));
        Assert.Throws<ArgumentException>(() => Generate(p with { TownSpacing = float.NaN }));
    }
}
