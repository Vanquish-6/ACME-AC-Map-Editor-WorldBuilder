using System;
using System.Collections.Generic;
using System.Numerics;
using System.Linq;
using WorldBuilder.Shared.Documents;

namespace WorldBuilder.Editors.Landscape.WorldGen {
    public record WorldGeneratorParams {
        public int Seed { get; init; } = 0;
        public bool FullWorld { get; init; } = false;
        public int StartX { get; init; } = 0;
        public int StartY { get; init; } = 0;
        public int Width { get; init; } = 20;
        public int Height { get; init; } = 20;
        public int ContinentCount { get; init; } = 1;
        public int IslandCount { get; init; } = 0;
        public float LandCoverage { get; init; } = 0.5f;
        public float Roughness { get; init; } = 0.5f;
        public int TownCount { get; init; } = 5;
        /// <summary>Minimum centre distance in landblocks. Zero adapts to the requested density.</summary>
        public float TownSpacing { get; init; }
        /// <summary>Automatic (-1), hamlet (0), village (1), town (2) or city (3).</summary>
        public int TownSize { get; init; } = -1;
        public BiomePalette Biomes { get; init; } = BiomePalette.Temperate;
        public float Humidity { get; init; }
        public float BiomeScale { get; init; } = 1f;
        public int SeaLevelIndex { get; init; } = 20;
        public float MountainScale { get; init; } = 1.0f;
        public bool GenerateRoads { get; init; } = true;
        public bool GenerateBuildings { get; init; } = true;
        /// <summary>
        /// If true, only building models that appear in retail-style town landblocks (from the loaded cell.dat) are used.
        /// Stricter catalog; pair with a full retail DAT for best results.
        /// </summary>
        public bool RetailTownBuildingsOnly { get; init; } = false;
    }

    public class TownSite {
        public string Name { get; init; } = "";
        public int CenterLbX { get; init; }
        public int CenterLbY { get; init; }
        public Vector3 WorldCenter { get; set; }
        public float Radius { get; init; }
        public int Size { get; init; } // 0=hamlet, 1=village, 2=town, 3=city
        public int BuildingCount { get; set; }

        public string SizeLabel => Size switch {
            0 => "Hamlet", 1 => "Village", 2 => "Town", 3 => "City", _ => "Settlement"
        };
    }

    public class PlannedBuilding {
        public uint ModelId { get; init; }
        public Vector3 WorldPosition { get; init; }
        public Quaternion Orientation { get; init; }
        /// <summary>Settlement this building belongs to (for CSV / teleloc export).</summary>
        public string TownName { get; init; } = "";
    }

    public class WorldGeneratorResult {
        public int Seed { get; init; }
        public bool ReplaceTownObjects { get; set; }
        public IEnumerable<ushort> SettlementBlocks => BuildingPlacements.Keys.Union(DecorationPlacements.Keys);
        public Dictionary<ushort, Dictionary<byte, uint>> TerrainChanges { get; init; } = new();
        public Dictionary<ushort, List<PlannedBuilding>> BuildingPlacements { get; init; } = new();
        public Dictionary<ushort, List<StaticObject>> DecorationPlacements { get; init; } = new();
        public List<TownSite> Towns { get; init; } = new();
        public int TotalVerticesModified { get; set; }
        public int TotalBuildingsPlaced { get; set; }
        public int TotalDecorationsPlaced { get; set; }
        public int TotalRoadVertices { get; set; }

        /// <summary>Keep shared perimeter vertices intact and verify every target before applying the plan.</summary>
        public void PrepareForApply(WorldGeneratorParams p, Func<ushort, TerrainEntry[]?> loadTerrain) {
            int left = p.FullWorld ? 0 : p.StartX, bottom = p.FullWorld ? 0 : p.StartY;
            int right = p.FullWorld ? 253 : left + p.Width - 1;
            int top = p.FullWorld ? 253 : bottom + p.Height - 1;
            foreach (var key in SettlementBlocks)
                if (!TerrainChanges.ContainsKey(key))
                    throw new InvalidOperationException($"Settlement block {key:X4} is outside the generated terrain.");
            foreach (var (key, entries) in TerrainChanges) {
                int x = key >> 8, y = key & 255;
                if (x < left || x > right || y < bottom || y > top)
                    throw new InvalidOperationException($"Landblock {key:X4} is outside the selection.");
                var original = loadTerrain(key);
                if (original?.Length != 81)
                    throw new InvalidOperationException($"No base terrain for landblock {key:X4}. Select a smaller region.");
                if (x != left && x != right && y != bottom && y != top) continue;
                for (byte i = 0; i < 81; i++) {
                    if ((x == left && i / 9 == 0) || (x == right && i / 9 == 8) ||
                        (y == bottom && i % 9 == 0) || (y == top && i % 9 == 8))
                        entries[i] = original[i].ToUInt();
                }
            }
        }
    }
}
