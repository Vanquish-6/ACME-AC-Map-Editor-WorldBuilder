using System;
using System.Collections.Generic;
using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using static WorldBuilder.Shared.Lib.TerrainHeightSampler;

namespace WorldBuilder.Editors.Landscape.WorldGen {
    public static class BuildingPlacer {
        private static readonly float[] CardinalYaws = { 0f, MathF.PI / 2f, MathF.PI, 3f * MathF.PI / 2f };

        private enum BuildingRole { TownHall, Tavern, Shop, House, Workshop, Temple, Barracks, Warehouse, Farm }

        private record struct PlotInfo(float X, float Y, float Yaw, BuildingRole Role);

        private static readonly Dictionary<BuildingRole, (int min, int max)> CityLayout = new() {
            { BuildingRole.TownHall,  (1, 1) },
            { BuildingRole.Tavern,    (2, 3) },
            { BuildingRole.Temple,    (1, 2) },
            { BuildingRole.Shop,      (6, 10) },
            { BuildingRole.Workshop,  (4, 6) },
            { BuildingRole.Barracks,  (1, 2) },
            { BuildingRole.Warehouse, (2, 4) },
            { BuildingRole.House,     (12, 20) },
            { BuildingRole.Farm,      (3, 5) },
        };

        private static readonly Dictionary<BuildingRole, (int min, int max)> TownLayout = new() {
            { BuildingRole.TownHall,  (1, 1) },
            { BuildingRole.Tavern,    (1, 2) },
            { BuildingRole.Temple,    (1, 1) },
            { BuildingRole.Shop,      (3, 6) },
            { BuildingRole.Workshop,  (2, 4) },
            { BuildingRole.Warehouse, (1, 2) },
            { BuildingRole.House,     (8, 14) },
            { BuildingRole.Farm,      (2, 4) },
        };

        private static readonly Dictionary<BuildingRole, (int min, int max)> VillageLayout = new() {
            { BuildingRole.Tavern,    (1, 1) },
            { BuildingRole.Shop,      (1, 3) },
            { BuildingRole.Workshop,  (1, 2) },
            { BuildingRole.House,     (4, 8) },
            { BuildingRole.Farm,      (1, 3) },
        };

        private static readonly Dictionary<BuildingRole, (int min, int max)> HamletLayout = new() {
            { BuildingRole.House,     (3, 5) },
            { BuildingRole.Farm,      (1, 2) },
            { BuildingRole.Shop,      (0, 1) },
        };

        public record struct PlaceResult(
            Dictionary<ushort, List<PlannedBuilding>> Buildings,
            Dictionary<ushort, List<StaticObject>> Decorations,
            int TotalBuildings,
            int TotalDecorations
        );

        public static PlaceResult Place(
            List<TownSite> towns, float[,] elevation, float[] landHeightTable,
            float seaLevelNorm, WorldGeneratorParams p, IDatReaderWriter dats, Random rng,
            HashSet<(ushort, byte)>? roads = null) {

            var townBuildingIds = new List<uint>(BuildingAnalyzer.GetTownBuildings(dats, p.RetailTownBuildingsOnly));
            townBuildingIds.Sort();
            var buildings = new Dictionary<ushort, List<PlannedBuilding>>();
            var decorations = new Dictionary<ushort, List<StaticObject>>();
            if (townBuildingIds.Count == 0)
                return new PlaceResult(buildings, decorations, 0, 0);

            var decorationIds = TownDecorationCatalog.GetDecorations(dats);
            int totalBuildings = 0, totalDecorations = 0;
            var occupied = new List<(float x, float y)>();
            var plans = new List<(TownSite town, List<PlotInfo> plots)>();
            foreach (var town in towns) {
                var layout = town.Size switch {
                    3 => CityLayout,
                    2 => TownLayout,
                    1 => VillageLayout,
                    _ => HamletLayout
                };

                var plots = GeneratePlots(town, layout, rng, elevation, seaLevelNorm, p, roads, occupied);
                plans.Add((town, plots));
            }

            // Level all pads before sampling decoration heights. Pads never share vertices.
            foreach (var (town, plots) in plans) {
                foreach (var plot in plots) {
                    float bz = FlattenTerrainAtPlot(plot.X, plot.Y, elevation, landHeightTable, p);
                    uint modelId = townBuildingIds[rng.Next(townBuildingIds.Count)];
                    var blueprint = BuildingBlueprintCache.GetBlueprint(modelId, dats);
                    var orientation = blueprint != null
                        ? blueprint.DonorOrientation
                        : Quaternion.CreateFromAxisAngle(Vector3.UnitZ, plot.Yaw);
                    AddBuilding(buildings, plot.X, plot.Y, bz, modelId, orientation, town.Name);
                    totalBuildings++;
                }
                town.BuildingCount = plots.Count;
            }

            foreach (var (town, plots) in plans) {
                var center = town.WorldCenter;
                center.Z = SampleTerrainHeight(center.X, center.Y, elevation, landHeightTable, p);
                town.WorldCenter = center;
                foreach (var plot in plots) {
                    if (decorationIds.Count > 0) {
                        int decorCount = plot.Role switch {
                            BuildingRole.TownHall => rng.Next(3, 6),
                            BuildingRole.Tavern => rng.Next(2, 4),
                            BuildingRole.Shop or BuildingRole.Workshop => rng.Next(1, 3),
                            BuildingRole.Warehouse => rng.Next(2, 4),
                            BuildingRole.Farm => rng.Next(1, 3),
                            BuildingRole.House => rng.Next(1, 2),
                            _ => rng.Next(1, 2)
                        };

                        for (int d = 0; d < decorCount; d++) {
                            float decorDist = 18f + (float)(rng.NextDouble() * 10f);
                            float decorAngle = (float)(rng.NextDouble() * Math.PI * 2.0);
                            float dx = plot.X + MathF.Cos(decorAngle) * decorDist;
                            float dy = plot.Y + MathF.Sin(decorAngle) * decorDist;
                            if (!CanPlace(dx, dy, elevation, seaLevelNorm, p, roads, 0)) continue;
                            float dz = SampleTerrainHeight(dx, dy, elevation, landHeightTable, p);

                            uint decorId = decorationIds[rng.Next(decorationIds.Count)];
                            float decorYaw = (float)(rng.NextDouble() * Math.PI * 2.0);
                            var decorOri = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, decorYaw);

                            AddDecoration(decorations, dx, dy, dz, decorId, decorOri, Vector3.One);
                            totalDecorations++;
                        }
                    }
                }

                if (decorationIds.Count > 0 && plots.Count >= 2) {
                    int pathDecorCount = town.Size switch {
                        3 => rng.Next(10, 20),
                        2 => rng.Next(6, 12),
                        1 => rng.Next(3, 7),
                        _ => rng.Next(2, 4)
                    };

                    float cx = town.WorldCenter.X;
                    float cy = town.WorldCenter.Y;
                    float radiusWorld = town.Radius * 192f;

                    for (int i = 0; i < pathDecorCount; i++) {
                        float t = (float)rng.NextDouble();
                        float dist = t * radiusWorld * 0.5f;
                        float angle = (float)(rng.NextDouble() * Math.PI * 2.0);
                        float dx = cx + MathF.Cos(angle) * dist;
                        float dy = cy + MathF.Sin(angle) * dist;
                        if (!CanPlace(dx, dy, elevation, seaLevelNorm, p, roads, 0)) continue;
                        if (plots.Exists(plot => MathF.Abs(plot.X - dx) < 18f && MathF.Abs(plot.Y - dy) < 18f)) continue;
                        float dz = SampleTerrainHeight(dx, dy, elevation, landHeightTable, p);

                        uint decorId = decorationIds[rng.Next(decorationIds.Count)];
                        float decorYaw = (float)(rng.NextDouble() * Math.PI * 2.0);
                        var decorOri = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, decorYaw);

                        AddDecoration(decorations, dx, dy, dz, decorId, decorOri, Vector3.One);
                        totalDecorations++;
                    }
                }
            }

            return new PlaceResult(buildings, decorations, totalBuildings, totalDecorations);
        }

        /// <summary>
        /// Snap to the center of an outdoor cell (1..6), matching manual building placement
        /// so BSP / collision line up with the landcell grid.
        /// </summary>
        private static bool SnapToOutdoorCellCenter(ref float worldX, ref float worldY) {
            int lbX = (int)Math.Floor(worldX / 192f);
            int lbY = (int)Math.Floor(worldY / 192f);
            if (lbX < 0 || lbX > 254 || lbY < 0 || lbY > 254) return false;

            float lbOriginX = lbX * 192f;
            float lbOriginY = lbY * 192f;
            float localX = worldX - lbOriginX;
            float localY = worldY - lbOriginY;

            int cellX = Math.Clamp((int)(localX / 24f), 1, 6);
            int cellY = Math.Clamp((int)(localY / 24f), 1, 6);

            worldX = lbOriginX + cellX * 24f + 12f;
            worldY = lbOriginY + cellY * 24f + 12f;
            return true;
        }

        /// <summary>
        /// AC-accurate triangle-interpolated height sample on the in-memory elevation
        /// array, matching <see cref="TerrainHeightSampler.SampleHeightTriangle"/>.
        /// Uses the same pseudo-random cell split and bilinear triangle interpolation
        /// that the client/renderer uses so placed objects sit flush on the terrain.
        /// </summary>
        private static float SampleTerrainHeight(float worldX, float worldY,
            float[,] elevation, float[] landHeightTable, WorldGeneratorParams p) {

            int w = elevation.GetLength(0);
            int h = elevation.GetLength(1);

            float cellXf = worldX / 24f;
            float cellYf = worldY / 24f;

            int cellX = (int)Math.Floor(cellXf);
            int cellY = (int)Math.Floor(cellYf);

            float fracX = cellXf - cellX;
            float fracY = cellYf - cellY;

            int ofsX = p.StartX * 8;
            int ofsY = p.StartY * 8;

            float HeightAt(int gx, int gy) {
                int lx = gx - ofsX, ly = gy - ofsY;
                if (lx < 0 || lx >= w || ly < 0 || ly >= h) return 0f;
                byte idx = HeightMapGenerator.ElevationToHeightIndex(elevation[lx, ly], landHeightTable);
                return landHeightTable[idx];
            }

            float hSW = HeightAt(cellX, cellY);
            float hSE = HeightAt(cellX + 1, cellY);
            float hNW = HeightAt(cellX, cellY + 1);
            float hNE = HeightAt(cellX + 1, cellY + 1);

            bool swToNE = IsSWtoNEcut((uint)cellX, (uint)cellY);

            if (swToNE) {
                if (fracX > fracY)
                    return hSW + fracX * (hSE - hSW) + fracY * (hNE - hSE);
                else
                    return hSW + fracX * (hNE - hNW) + fracY * (hNW - hSW);
            } else {
                if (fracX + fracY <= 1.0f)
                    return hSW + fracX * (hSE - hSW) + fracY * (hNW - hSW);
                else
                    return hNE + (1.0f - fracX) * (hNW - hNE) + (1.0f - fracY) * (hSE - hNE);
            }
        }

        private static bool CanPlace(float x, float y, float[,] elevation, float seaLevel,
            WorldGeneratorParams p, HashSet<(ushort, byte)>? roads, int pad) {
            int vx = (int)MathF.Floor(x / 24f) - p.StartX * 8;
            int vy = (int)MathF.Floor(y / 24f) - p.StartY * 8;
            // Leave outer vertices unchanged so adjacent existing landblocks still match.
            if (vx - pad <= 0 || vy - pad <= 0 || vx + pad + 1 >= p.Width * 8 || vy + pad + 1 >= p.Height * 8)
                return false;
            for (int i = vx - pad; i <= vx + pad + 1; i++) {
                for (int j = vy - pad; j <= vy + pad + 1; j++) {
                    if (elevation[i, j] <= seaLevel) return false;
                    if (roads == null || i < vx || i > vx + 1 || j < vy || j > vy + 1) continue;
                    ushort key = (ushort)(((i / 8 + p.StartX) << 8) | (j / 8 + p.StartY));
                    if (roads.Contains((key, (byte)((i % 8) * 9 + j % 8)))) return false;
                }
            }
            return true;
        }

        private static float FlattenTerrainAtPlot(float worldX, float worldY,
            float[,] elevation, float[] landHeightTable, WorldGeneratorParams p) {
            int x = (int)(worldX / 24f) - p.StartX * 8;
            int y = (int)(worldY / 24f) - p.StartY * 8;
            float level = (elevation[x, y] + elevation[x + 1, y] +
                           elevation[x, y + 1] + elevation[x + 1, y + 1]) * .25f;
            for (int i = x - 1; i <= x + 2; i++)
                for (int j = y - 1; j <= y + 2; j++)
                    elevation[i, j] = level;
            return SampleTerrainHeight(worldX, worldY, elevation, landHeightTable, p);
        }

        private static void AddBuilding(Dictionary<ushort, List<PlannedBuilding>> result,
            float x, float y, float z, uint modelId, Quaternion orientation, string townName) {
            int lbX = (int)Math.Floor(x / 192f);
            int lbY = (int)Math.Floor(y / 192f);
            if (lbX < 0 || lbX > 254 || lbY < 0 || lbY > 254) return;

            ushort lbKey = (ushort)((lbX << 8) | lbY);
            if (!result.TryGetValue(lbKey, out var list)) {
                list = new List<PlannedBuilding>();
                result[lbKey] = list;
            }

            list.Add(new PlannedBuilding {
                ModelId = modelId,
                WorldPosition = new Vector3(x, y, z),
                Orientation = orientation,
                TownName = townName
            });
        }

        private static void AddDecoration(Dictionary<ushort, List<StaticObject>> result,
            float x, float y, float z, uint modelId, Quaternion orientation, Vector3 scale) {
            int lbX = (int)Math.Floor(x / 192f);
            int lbY = (int)Math.Floor(y / 192f);
            if (lbX < 0 || lbX > 254 || lbY < 0 || lbY > 254) return;

            ushort lbKey = (ushort)((lbX << 8) | lbY);
            if (!result.TryGetValue(lbKey, out var list)) {
                list = new List<StaticObject>();
                result[lbKey] = list;
            }

            list.Add(new StaticObject {
                Id = modelId,
                IsSetup = (modelId & 0x02000000) != 0,
                Origin = new Vector3(x, y, z),
                Orientation = orientation,
                Scale = scale
            });
        }

        private static List<PlotInfo> GeneratePlots(TownSite town, Dictionary<BuildingRole, (int min, int max)> layout, Random rng,
            float[,] elevation, float seaLevelNorm, WorldGeneratorParams p,
            HashSet<(ushort, byte)>? roads, List<(float x, float y)> occupied) {
            float cx = town.WorldCenter.X;
            float cy = town.WorldCenter.Y;
            float radiusWorld = town.Radius * 192f;
            var plots = new List<PlotInfo>();

            foreach (var (role, range) in layout) {
                int count = rng.Next(range.min, range.max + 1);
                for (int i = 0; i < count; i++) {
                    var plot = PlaceSingleBuilding(cx, cy, radiusWorld, role, occupied, rng, elevation, seaLevelNorm, p, roads);
                    if (plot.HasValue) {
                        plots.Add(plot.Value);
                        occupied.Add((plot.Value.X, plot.Value.Y));
                    }
                }
            }

            return plots;
        }

        private static PlotInfo? PlaceSingleBuilding(
            float cx, float cy, float radiusWorld,
            BuildingRole role, List<(float x, float y)> occupied, Random rng,
            float[,] elevation, float seaLevelNorm, WorldGeneratorParams p, HashSet<(ushort, byte)>? roads) {

            float ringMin, ringMax;
            switch (role) {
                case BuildingRole.TownHall:
                    ringMin = 0f; ringMax = 0.1f; break;
                case BuildingRole.Tavern:
                case BuildingRole.Temple:
                    ringMin = 0.02f; ringMax = 0.2f; break;
                case BuildingRole.Shop:
                case BuildingRole.Workshop:
                    ringMin = 0.05f; ringMax = 0.3f; break;
                case BuildingRole.Barracks:
                case BuildingRole.Warehouse:
                    ringMin = 0.15f; ringMax = 0.4f; break;
                case BuildingRole.House:
                    ringMin = 0.1f; ringMax = 0.5f; break;
                case BuildingRole.Farm:
                    ringMin = 0.4f; ringMax = 0.7f; break;
                default:
                    ringMin = 0.05f; ringMax = 0.4f; break;
            }

            for (int attempt = 0; attempt < 60; attempt++) {
                float t = ringMin + (float)rng.NextDouble() * (ringMax - ringMin);
                float dist = t * radiusWorld;
                if (dist < 40f) dist = 40f;

                float angle = (float)(rng.NextDouble() * Math.PI * 2.0);
                float px = cx + MathF.Cos(angle) * dist;
                float py = cy + MathF.Sin(angle) * dist;

                if (!SnapToOutdoorCellCenter(ref px, ref py) ||
                    !CanPlace(px, py, elevation, seaLevelNorm, p, roads, 1)) continue;
                if (MathF.Abs(px - cx) < 36f && MathF.Abs(py - cy) < 36f) continue;

                // Check snapped coordinates, since distinct candidates can snap to the same cell.
                // The four-by-four vertex pads need four cells of separation on at least one axis.
                if (occupied.Exists(o => MathF.Abs(px - o.x) < 96f && MathF.Abs(py - o.y) < 96f)) continue;
                float yaw = CardinalYaws[rng.Next(4)] + (float)(rng.NextDouble() - 0.5) * 0.25f;
                return new PlotInfo(px, py, yaw, role);
            }

            return null;
        }
    }
}
