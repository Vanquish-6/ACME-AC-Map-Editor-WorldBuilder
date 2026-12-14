using System;
using System.Collections.Generic;
using System.Linq;
using Acme.Dat;
using static Acme.Dat.TerrainTextureType;

namespace WorldBuilder.Editors.Landscape.WorldGen {
    public readonly record struct BiomeBand(TerrainTextureType Dry, TerrainTextureType Normal, TerrainTextureType Wet) {
        public TerrainTextureType Pick(float moisture) => moisture < .35f ? Dry : moisture < .65f ? Normal : Wet;
    }

    public sealed record BiomePalette(BiomeBand Lowlands, BiomeBand Midlands, BiomeBand Highlands) {
        public static readonly BiomePalette Temperate = new(
            new(PatchyDirt, PatchyGrassland, MarshSparseSwamp),
            new(PackedDirt, Grassland, LushGrass),
            new(SedimentaryRock, SemiBarrenRock, BarrenRock));

        public static readonly IReadOnlyDictionary<string, BiomePalette> Presets = new Dictionary<string, BiomePalette> {
            ["Temperate"] = Temperate,
            ["Desert"] = new(new(SandYellow, SandGrey, PatchyDirt), new(SandRockStrewn, SandYellow, PackedDirt),
                new(BarrenRock, SedimentaryRock, SemiBarrenRock)),
            ["Wetlands"] = new(new(MudRichDirt, MarshSparseSwamp, MarshSparseSwamp), new(PatchyGrassland, LushGrass, MarshSparseSwamp),
                new(PatchyDirt, Grassland, LushGrass)),
            ["Alpine"] = new(new(PatchyGrassland, Grassland, LushGrass), new(SemiBarrenRock, Snow, Snow),
                new(BarrenRock, Snow, Ice)),
            ["Volcanic"] = new(new(SandGrey, PackedDirt, MudRichDirt), new(SedimentaryRock, BarrenRock, ObsidianPlain),
                new(BarrenRock, ObsidianPlain, ObsidianPlain))
        };

        // Fall back to the original land slots when a legacy project only has a placeholder region.
        // Additional terrain slots must be present in the loaded DAT, and road is a separate flag.
        public static TerrainTextureType[] AvailableLandTypes(Region region) {
            var available = region.LandSurf?.TexMerge.TerrainDesc.Select(d => d.TerrainType).ToHashSet();
            return Enum.GetValues<TerrainTextureType>()
                .Where(t => (int)t is >= 0 and <= 15 || ((int)t is 21 or >= 24 and <= 31 &&
                    available?.Contains(t) == true && (int)t < region.TerrainTypes.Count))
                .ToArray();
        }
    }

    public static class BiomeMapper {
        public static void Assign(
            float[,] elevation, float[,] moisture, float seaLevelNorm,
            out byte[,] terrainTypes, out byte[,] sceneryIndices,
            int width, int height, BiomePalette? palette = null, Region? region = null) {

            palette ??= BiomePalette.Temperate;
            terrainTypes = new byte[width, height];
            sceneryIndices = new byte[width, height];
            for (int x = 0; x < width; x++) {
                for (int y = 0; y < height; y++) {
                    float raw = elevation[x, y];
                    float m = moisture[x, y];
                    var type = Classify(raw, m, seaLevelNorm, palette);
                    int index = (int)type;
                    if ((uint)index >= 32) throw new ArgumentException($"Invalid terrain slot {index}.");
                    terrainTypes[x, y] = (byte)type;
                    // Each terrain has its own list of scenery indices. Some DM records have none.
                    int scenery = type switch {
                        PackedDirt or PatchyDirt or MudRichDirt => 1,
                        Grassland or PatchyGrassland => 2,
                        MarshSparseSwamp or LushGrass or ForestFloor or Moss or DarkMoss => 3,
                        _ => 0
                    };
                    if (region != null && (index >= region.TerrainTypes.Count ||
                        scenery >= region.TerrainTypes[index].SceneTypeIndices.Count))
                        scenery = 0;
                    sceneryIndices[x, y] = (byte)scenery;
                }
            }
        }

        private static TerrainTextureType Classify(float raw, float m, float seaLevel, BiomePalette palette) {
            if (raw <= seaLevel) {
                float depth = seaLevel > 0 ? raw / seaLevel : 0;
                if (depth < .3f || (depth < .6f && m < .5f)) return WaterDeepSea;
                return depth >= .6f && m >= .7f ? WaterRunning : WaterShallowSea;
            }

            // Keep the shoreline and summit bands intact when editing inland biomes.
            float e = .1f + (raw - seaLevel) / (1f - seaLevel) * .9f;
            if (e < .18f) return m < .4f ? SandYellow : m < .7f ? SandGrey : SandRockStrewn;
            if (e < .35f) return palette.Lowlands.Pick(m);
            if (e < .55f) return palette.Midlands.Pick(m);
            if (e < .75f) return palette.Highlands.Pick(m);
            if (e < .90f) return m < .5f ? BarrenRock : Snow;
            return m < .5f ? Snow : Ice;
        }
    }
}
