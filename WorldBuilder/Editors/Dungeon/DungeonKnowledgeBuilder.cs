using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Editors.Dungeon {

    public static class DungeonKnowledgeBuilder {
        private sealed class RoomUsageAggregate {
            public int Count;
            public HashSet<string> DungeonNames = new();
            public List<ushort> SampleSurfaces = new();
            public int RestrictedInstances;
            public int VisibleCellsSum;
            public int OutsidePortals;
            public int TotalPortals;
        }

        // DAT-derived geometry and links are specific to the active project and era.
        // Keep only the most recently used catalog resident.
        internal static string CacheDirectory(IDatReaderWriter dats) => Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "ACME WorldBuilder", "Dungeons", dats.CacheNamespace);

        private static readonly object CacheLock = new();
        private static DungeonKnowledgeBase? _memoryCache;
        private static string? _cachePath;

        // A project can replace its base DATs in place. Keep the project's
        // favorites in the same folder, but invalidate derived geometry.
        internal static string SourceStamp(IDatReaderWriter dats) {
            if (string.IsNullOrWhiteSpace(dats.DatDirectory)) return "virtual";
            return string.Join("|", DatProjectModeInfo.GetRequiredFiles(dats.Mode).Select(name => {
                var file = new FileInfo(Path.Combine(dats.DatDirectory, name));
                return file.Exists ? $"{file.Length:X}-{file.LastWriteTimeUtc.Ticks:X}" : "-";
            }));
        }

        public static DungeonKnowledgeBase? LoadCached(IDatReaderWriter? dats) {
            if (dats == null) return null;
            var path = Path.Combine(CacheDirectory(dats), "dungeon_knowledge.json");
            lock (CacheLock) {
                try {
                    var stamp = SourceStamp(dats);
                    if (_cachePath == path && _memoryCache?.SourceStamp == stamp) return _memoryCache;
                    if (!File.Exists(path)) return null;
                    using var stream = File.OpenRead(path);
                    var kb = JsonSerializer.Deserialize<DungeonKnowledgeBase>(stream,
                        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                    // Empty collections are valid for smaller custom worlds.
                    // Missing or incomplete collections must trigger a new scan.
                    if (kb == null || kb.Version != DungeonKnowledgeBase.CurrentVersion || kb.SourceStamp != stamp ||
                        kb.Edges?.Count != kb.TotalEdges || kb.Prefabs?.Count != kb.TotalPrefabs ||
                        kb.Catalog?.Count != kb.TotalCatalogRooms || kb.Templates?.Count != kb.TotalTemplates ||
                        kb.RoomStatics == null || kb.DeadEndIndex == null || kb.StyleThemes == null) return null;
                    _cachePath = path;
                    _memoryCache = kb;
                    return kb;
                }
                catch (Exception ex) {
                    Console.WriteLine($"[DungeonKnowledge] Rebuilding unreadable catalog: {ex.Message}");
                    return null;
                }
            }
        }

        private static void Save(IDatReaderWriter dats, DungeonKnowledgeBase kb) {
            var dir = CacheDirectory(dats);
            var path = Path.Combine(dir, "dungeon_knowledge.json");
            lock (CacheLock) {
                _cachePath = path;
                _memoryCache = kb;
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try {
                    Directory.CreateDirectory(dir);
                    using (var stream = File.Create(temporary))
                        JsonSerializer.Serialize(stream, kb,
                            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                    File.Move(temporary, path, overwrite: true);
                }
                catch (Exception ex) {
                    Console.WriteLine($"[DungeonKnowledge] Save error: {ex.Message}");
                    try { File.Delete(temporary); } catch (Exception cleanup) {
                        Console.WriteLine($"[DungeonKnowledge] Temporary file cleanup failed: {cleanup.Message}");
                    }
                }
            }
        }

        public static DungeonKnowledgeBase Build(IDatReaderWriter dats) {
            Console.WriteLine("[DungeonKnowledge] Building knowledge base from DAT...");
            var sourceStamp = SourceStamp(dats);

            var edgeCounts = new Dictionary<string, (AdjacencyEdge edge, int count)>();
            var allPrefabs = new List<DungeonPrefab>();
            var prefabSignatures = new Dictionary<string, int>();
            var roomUsage = new Dictionary<(ushort envId, ushort cs), RoomUsageAggregate>();

            // Collect static objects per room type across all dungeons
            var roomStaticsRaw = new Dictionary<(ushort envId, ushort cs), List<List<(uint id, Vector3 pos, Quaternion rot)>>>();

            // Collect full dungeon graph structures as templates
            var templates = new List<DungeonTemplate>();

            using var scan = new DungeonCellScan(dats);
            var lbiIds = GetDungeonLandblockIds(dats, scan);
            Console.WriteLine($"[DungeonKnowledge] Scanning {lbiIds.Length} dungeon landblocks...");

            var dungeonNameLookup = new Dictionary<ushort, string>();
            foreach (var entry in Lib.LocationDatabase.Dungeons) {
                if (!dungeonNameLookup.ContainsKey(entry.LandblockId) && !string.IsNullOrEmpty(entry.Name?.Trim()))
                    dungeonNameLookup[entry.LandblockId] = entry.Name.Trim();
            }

            int dungeonsScanned = 0;
            int totalLbiIds = lbiIds.Length;
            var scannedLandblocks = new HashSet<ushort>();
            for (int li = 0; li < totalLbiIds; li++) {
                try {
                var lbiId = lbiIds[li];
                if (!scan.TryGet<LandBlockInfo>(lbiId, out var lbi) || lbi.NumCells == 0) continue;
                bool hasBuildings = lbi.Buildings != null && lbi.Buildings.Count > 0;
                int buildingCount = lbi.Buildings?.Count ?? 0;
                uint lbId = lbiId >> 16;

                var cells = new Dictionary<ushort, EnvCell>();
                for (uint i = 0; i < lbi.NumCells; i++) {
                    ushort cellNum = (ushort)(0x0100 + i);
                    uint cellId = (lbId << 16) | cellNum;
                    if (scan.TryGet<EnvCell>(cellId, out var ec))
                        cells[cellNum] = ec;
                }

                if (cells.Count < 2) continue;
                dungeonsScanned++;

                var lbKey = (ushort)(lbId & 0xFFFF);
                scannedLandblocks.Add(lbKey);
                dungeonNameLookup.TryGetValue(lbKey, out var dungeonName);
                AccumulateRoomUsageAndStatics(cells, dungeonName, roomUsage, roomStaticsRaw);

                ExtractAdjacencyEdges(cells, edgeCounts, dats);

                // Include building-interior landblocks as well so provenance and
                // landblock-level analysis reflect all dungeon sources.
                if (cells.Count <= 220) {
                    ExtractPrefabs(cells, dats, lbKey, dungeonName ?? "", hasBuildings, buildingCount, allPrefabs, prefabSignatures);
                }

                if (ShouldExtractTemplate(cells, hasBuildings, dungeonName)) {
                    var tmpl = ExtractTemplate(cells, lbKey, dungeonName ?? "", hasBuildings, buildingCount, dats);
                    if (tmpl != null) templates.Add(tmpl);
                }

                if (dungeonsScanned % 500 == 0)
                    Console.WriteLine($"[DungeonKnowledge] Progress: {dungeonsScanned} dungeons, {edgeCounts.Count} edges, {allPrefabs.Count} prefabs");
                }
                catch (Exception ex) {
                    Console.WriteLine($"[DungeonKnowledge] Landblock 0x{lbiIds[li] >> 16:X4} failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            // Fallback: some dungeons are discoverable from location start-cell data even when
            // their landblock is absent from the normal LBI sweep. Include those components.
            int fallbackScanned = 0;
            var fallbackSeenComponents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in Lib.LocationDatabase.Dungeons) {
                var lbKey = entry.LandblockId;
                if (scannedLandblocks.Contains(lbKey)) continue;
                if (!TryCollectDungeonCellsFromStartCell(scan, entry.CellId, out var cells)) continue;
                if (cells.Count < 2) continue;

                var componentKey = $"{lbKey:X4}:{string.Join(',', cells.Keys.OrderBy(k => k))}";
                if (!fallbackSeenComponents.Add(componentKey)) continue;

                uint lbiId = ((uint)lbKey << 16) | 0xFFFE;
                bool hasBuildings = false;
                int buildingCount = 0;
                if (scan.TryGet<LandBlockInfo>(lbiId, out var lbi)) {
                    hasBuildings = lbi.Buildings != null && lbi.Buildings.Count > 0;
                    buildingCount = lbi.Buildings?.Count ?? 0;
                }

                var dungeonName = entry.Name?.Trim() ?? "";
                AccumulateRoomUsageAndStatics(cells, dungeonName, roomUsage, roomStaticsRaw);
                ExtractAdjacencyEdges(cells, edgeCounts, dats);
                if (cells.Count <= 220) {
                    ExtractPrefabs(cells, dats, lbKey, dungeonName, hasBuildings, buildingCount, allPrefabs, prefabSignatures);
                }
                if (ShouldExtractTemplate(cells, hasBuildings, dungeonName)) {
                    var tmpl = ExtractTemplate(cells, lbKey, dungeonName, hasBuildings, buildingCount, dats);
                    if (tmpl != null) templates.Add(tmpl);
                }

                dungeonsScanned++;
                fallbackScanned++;
            }

            // Additional fallback for building-linked interiors: some dungeon entry points
            // live on building portals rather than as directly readable start cells.
            foreach (var lbiId in lbiIds) {
                if (!scan.TryGet<LandBlockInfo>(lbiId, out var lbi)) continue;
                if (lbi.Buildings == null || lbi.Buildings.Count == 0) continue;

                ushort lbKey = (ushort)((lbiId >> 16) & 0xFFFF);
                // If this landblock already produced normal dungeon-cell content,
                // no need to do the building-portal fallback.
                if (scannedLandblocks.Contains(lbKey)) continue;

                var seedCellNums = new HashSet<ushort>();
                foreach (var building in lbi.Buildings) {
                    foreach (var portal in building.Portals) {
                        if (portal.OtherCellId >= 0x0100 && portal.OtherCellId != ushort.MaxValue)
                            seedCellNums.Add(portal.OtherCellId);
                        foreach (var stabCell in portal.StabList) {
                            if (stabCell >= 0x0100 && stabCell != ushort.MaxValue)
                                seedCellNums.Add(stabCell);
                        }
                    }
                }

                if (seedCellNums.Count == 0) continue;
                if (!TryCollectDungeonCellsFromStartCells(scan, (uint)lbKey, seedCellNums, out var cells)) continue;
                if (cells.Count < 2) continue;

                var componentKey = $"{lbKey:X4}:{string.Join(',', cells.Keys.OrderBy(k => k))}";
                if (!fallbackSeenComponents.Add(componentKey)) continue;

                dungeonNameLookup.TryGetValue(lbKey, out var dungeonName);
                var resolvedName = dungeonName ?? "";
                bool hasBuildings = true;
                int buildingCount = lbi.Buildings.Count;

                AccumulateRoomUsageAndStatics(cells, resolvedName, roomUsage, roomStaticsRaw);
                ExtractAdjacencyEdges(cells, edgeCounts, dats);
                if (cells.Count <= 220) {
                    ExtractPrefabs(cells, dats, lbKey, resolvedName, hasBuildings, buildingCount, allPrefabs, prefabSignatures);
                }
                if (ShouldExtractTemplate(cells, hasBuildings, resolvedName)) {
                    var tmpl = ExtractTemplate(cells, lbKey, resolvedName, hasBuildings, buildingCount, dats);
                    if (tmpl != null) templates.Add(tmpl);
                }

                dungeonsScanned++;
                fallbackScanned++;
            }
            if (fallbackScanned > 0)
                Console.WriteLine($"[DungeonKnowledge] Added {fallbackScanned} fallback dungeons from location/building start-cells");

            var edges = edgeCounts.Values
                .Select(v => { v.edge.Count = v.count; return v.edge; })
                .OrderByDescending(e => e.Count)
                .ToList();

            bool IsBuildingOnlyPrefab(DungeonPrefab prefab) {
                var allSources = prefab.GetAllSourceLandblocks().ToHashSet();
                var buildingSources = prefab.GetBuildingLinkedSourceLandblocks().ToHashSet();
                // If we don't have any source provenance, fall back to the boolean.
                if (allSources.Count == 0)
                    return prefab.SourceHasBuildings;
                // Building-only means every known source is building-linked.
                return allSources.IsSubsetOf(buildingSources);
            }

            var uniquePrefabs = allPrefabs
                .GroupBy(p => p.Signature)
                .Select(g => {
                    var best = g.OrderByDescending(x => x.Cells.Count).First();
                    best.UsageCount = prefabSignatures.TryGetValue(best.Signature, out var seen) ? seen : g.Count();
                    // Preserve full provenance for landblock-level analysis.
                    best.SourceLandblocks = g
                        .SelectMany(p => p.GetAllSourceLandblocks())
                        .Where(lb => lb != 0)
                        .Distinct()
                        .OrderBy(lb => lb)
                        .ToList();
                    best.SourceBuildingLinkedLandblocks = g
                        .SelectMany(p => p.GetBuildingLinkedSourceLandblocks())
                        .Where(lb => lb != 0)
                        .Distinct()
                        .OrderBy(lb => lb)
                        .ToList();
                    best.SourceHasBuildings = best.SourceBuildingLinkedLandblocks.Count > 0 || g.Any(p => p.SourceHasBuildings);
                    best.SourceBuildingCount = g.Max(p => p.SourceBuildingCount);
                    if (best.SourceLandblock == 0 && best.SourceLandblocks.Count > 0)
                        best.SourceLandblock = best.SourceLandblocks[0];
                    return best;
                })
                .Where(p => !IsBuildingOnlyPrefab(p))
                .ToList();
            uniquePrefabs = KeepPrefabVariety(uniquePrefabs);

            templates = SelectBlueprints(templates);

            var catalog = BuildCatalog(roomUsage, dats);
            var roomStatics = BuildRoomStatics(roomStaticsRaw);
            var gridConstants = ComputeGridConstants(edges);

            PrefabNamer.NameAll(uniquePrefabs, catalog);

            // Build dead-end index: for each portal face, pre-compute which
            // verified dead-end rooms can cap it (1 portal polygon).
            var deadEndIndex = BuildDeadEndIndex(edges, dats);

            var styleThemes = ExtractStyleThemes(catalog, dats);

            Console.WriteLine($"[DungeonKnowledge] Done: {dungeonsScanned} dungeons, {edges.Count} edges, " +
                $"{uniquePrefabs.Count} prefabs, {catalog.Count} catalog rooms, " +
                $"{roomStatics.Count} room statics, {templates.Count} templates, " +
                $"{deadEndIndex.Count} dead-end entries, {styleThemes.Count} themes, " +
                $"grid H={gridConstants.h:F1} V={gridConstants.v:F1}");

            var kb = new DungeonKnowledgeBase {
                Version = DungeonKnowledgeBase.CurrentVersion,
                SourceStamp = sourceStamp,
                AnalyzedAt = DateTime.UtcNow,
                DungeonsScanned = dungeonsScanned,
                TotalEdges = edges.Count,
                TotalPrefabs = uniquePrefabs.Count,
                TotalCatalogRooms = catalog.Count,
                TotalTemplates = templates.Count,
                GridStepH = gridConstants.h,
                GridStepV = gridConstants.v,
                Edges = edges,
                Prefabs = uniquePrefabs,
                Catalog = catalog,
                RoomStatics = roomStatics,
                Templates = templates,
                DeadEndIndex = deadEndIndex,
                StyleThemes = styleThemes
            };

            SanitizeForJson(kb);
            if (sourceStamp != SourceStamp(dats))
                throw new InvalidOperationException("The project DAT files changed during the scan. Rebuild the room catalog.");
            Save(dats, kb);
            return kb;
        }

        /// <summary>
        /// JSON cannot store NaN or infinity. A single bad portal rotation used to
        /// fail the whole catalog save, so the editor rebuilt forever and then looked dead.
        /// </summary>
        private static void SanitizeForJson(object? obj, HashSet<object>? seen = null) {
            if (obj == null) return;
            seen ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
            if (!seen.Add(obj)) return;

            var type = obj.GetType();
            if (type == typeof(string) || type.IsPrimitive || type.IsEnum) return;
            if (type.Namespace == null || !type.Namespace.StartsWith("WorldBuilder", StringComparison.Ordinal)) {
                if (obj is System.Collections.IEnumerable nested && obj is not string) {
                    foreach (var item in nested)
                        SanitizeForJson(item, seen);
                }
                return;
            }

            float Component(string name) {
                var p = type.GetProperty(name);
                return p?.PropertyType == typeof(float) && p.GetValue(obj) is float v && float.IsFinite(v) ? v : 0f;
            }

            foreach (var prop in type.GetProperties(BindingFlags.Instance | BindingFlags.Public)) {
                if (!prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0) continue;
                if (prop.PropertyType == typeof(float)) {
                    if (prop.GetValue(obj) is float v && !float.IsFinite(v))
                        prop.SetValue(obj, prop.Name == "RotW" ? 1f : 0f);
                }
                else if (prop.PropertyType != typeof(string) && !prop.PropertyType.IsPrimitive && !prop.PropertyType.IsEnum) {
                    SanitizeForJson(prop.GetValue(obj), seen);
                }
            }

            var rotW = type.GetProperty("RotW");
            if (rotW?.PropertyType == typeof(float) && rotW.CanWrite) {
                float x = Component("RotX"), y = Component("RotY"), z = Component("RotZ"), w = Component("RotW");
                if (x * x + y * y + z * z + w * w < 1e-8f)
                    rotW.SetValue(obj, 1f);
            }
        }

        private static uint[] GetDungeonLandblockIds(IDatReaderWriter dats, DungeonCellScan scan) {
            var lbiIds = dats.GetAllIdsOfType<LandBlockInfo>().ToArray();
            if (lbiIds.Length == 0) {
                var brute = new List<uint>();
                for (uint x = 0; x < 256; x++) {
                    for (uint y = 0; y < 256; y++) {
                        var infoId = ((x << 8) | y) << 16 | 0xFFFE;
                        if (scan.TryGet<LandBlockInfo>(infoId, out var lbi) && lbi.NumCells > 0)
                            brute.Add(infoId);
                    }
                }
                lbiIds = brute.ToArray();
            }
            return lbiIds;
        }

        private static void AccumulateRoomUsageAndStatics(
            Dictionary<ushort, EnvCell> cells,
            string? dungeonName,
            Dictionary<(ushort envId, ushort cs), RoomUsageAggregate> roomUsage,
            Dictionary<(ushort envId, ushort cs), List<List<(uint id, Vector3 pos, Quaternion rot)>>> roomStaticsRaw) {

            foreach (var (_, ec) in cells) {
                var rk = ((ushort)ec.EnvironmentId, (ushort)ec.CellStructure);
                if (!roomUsage.TryGetValue(rk, out var ru)) {
                    ru = new RoomUsageAggregate();
                    roomUsage[rk] = ru;
                }
                ru.Count++;
                if (!string.IsNullOrEmpty(dungeonName)) ru.DungeonNames.Add(dungeonName);
                var ecSurfaces = ec.Surfaces?.Select(s => (ushort)s).ToList() ?? new List<ushort>();
                if (ecSurfaces.Count > ru.SampleSurfaces.Count && ecSurfaces.Count > 0)
                    ru.SampleSurfaces = ecSurfaces;
                ru.VisibleCellsSum += ec.VisibleCells?.Count ?? 0;
                if (ec.RestrictionObj != 0) ru.RestrictedInstances++;
                if (ec.CellPortals != null) {
                    ru.TotalPortals += ec.CellPortals.Count;
                    ru.OutsidePortals += ec.CellPortals.Count(cp => cp.OtherCellId == ushort.MaxValue);
                }

                // Collect static objects for this room type instance.
                // Convert from landblock-absolute to cell-relative coordinates
                // so they can be placed correctly in generated cells at different positions.
                if (ec.StaticObjects != null && ec.StaticObjects.Count > 0) {
                    if (!roomStaticsRaw.TryGetValue(rk, out var instanceList)) {
                        instanceList = new List<List<(uint, Vector3, Quaternion)>>();
                        roomStaticsRaw[rk] = instanceList;
                    }
                    if (instanceList.Count < 20) {
                        var cellOrigin = ec.Position.Origin;
                        var cellRot = ec.Position.Orientation;
                        var invCellRot = Quaternion.Conjugate(cellRot);

                        var objs = new List<(uint id, Vector3 pos, Quaternion rot)>();
                        foreach (var stab in ec.StaticObjects) {
                            var relPos = Vector3.Transform(stab.Frame.Origin - cellOrigin, invCellRot);
                            var relRot = Quaternion.Normalize(invCellRot * stab.Frame.Orientation);
                            objs.Add((stab.Id, relPos, relRot));
                        }
                        instanceList.Add(objs);
                    }
                }
            }
        }

        private static bool TryCollectDungeonCellsFromStartCell(
            DungeonCellScan scan,
            uint startCellId,
            out Dictionary<ushort, EnvCell> cells) {

            cells = new Dictionary<ushort, EnvCell>();
            uint lbId = startCellId >> 16;
            ushort startCellNum = (ushort)(startCellId & 0xFFFF);
            if (startCellNum == 0 || startCellNum == ushort.MaxValue) return false;
            return TryCollectDungeonCellsFromStartCells(scan, lbId, new[] { startCellNum }, out cells);
        }

        private static bool TryCollectDungeonCellsFromStartCells(
            DungeonCellScan scan,
            uint lbId,
            IEnumerable<ushort> startCellNums,
            out Dictionary<ushort, EnvCell> cells) {

            cells = new Dictionary<ushort, EnvCell>();

            var queue = new Queue<ushort>();
            var queued = new HashSet<ushort>();
            foreach (var startCellNum in startCellNums) {
                if (startCellNum < 0x0100 || startCellNum == ushort.MaxValue) continue;
                if (queued.Add(startCellNum))
                    queue.Enqueue(startCellNum);
            }
            if (queue.Count == 0) return false;

            while (queue.Count > 0 && cells.Count < 2048) {
                var cellNum = queue.Dequeue();
                uint cellId = (lbId << 16) | cellNum;
                if (!scan.TryGet<EnvCell>(cellId, out var ec)) continue;
                if (!cells.TryAdd(cellNum, ec)) continue;

                if (ec.CellPortals == null) continue;
                foreach (var portal in ec.CellPortals) {
                    ushort other = portal.OtherCellId;
                    if (other == ushort.MaxValue || other < 0x0100) continue;
                    if (!queued.Contains(other)) {
                        queued.Add(other);
                        queue.Enqueue(other);
                    }
                }
            }

            return cells.Count > 0;
        }

        private static List<CatalogRoom> BuildCatalog(
            Dictionary<(ushort envId, ushort cs), RoomUsageAggregate> roomUsage,
            IDatReaderWriter dats) {

            var catalog = new List<CatalogRoom>();
            foreach (var (key, data) in roomUsage) {
                uint envFileId = (uint)(key.envId | 0x0D000000);
                if (!dats.TryGet<Acme.Dat.Environment>(envFileId, out var env)) continue;
                if (!env.Cells.TryGetValue(key.cs, out var cellStruct)) continue;

                var portalIds = PortalSnapper.GetPortalPolygonIds(cellStruct);
                int portalCount = portalIds.Count;

                float minX = float.MaxValue, maxX = float.MinValue;
                float minY = float.MaxValue, maxY = float.MinValue;
                float minZ = float.MaxValue, maxZ = float.MinValue;
                if (cellStruct.VertexArray?.Vertices != null) {
                    foreach (var v in cellStruct.VertexArray.Vertices.Values) {
                        if (v.Origin.X < minX) minX = v.Origin.X; if (v.Origin.X > maxX) maxX = v.Origin.X;
                        if (v.Origin.Y < minY) minY = v.Origin.Y; if (v.Origin.Y > maxY) maxY = v.Origin.Y;
                        if (v.Origin.Z < minZ) minZ = v.Origin.Z; if (v.Origin.Z > maxZ) maxZ = v.Origin.Z;
                    }
                }
                float width = maxX - minX, depth = maxY - minY, height = maxZ - minZ;
                if (!float.IsFinite(width)) width = 0;
                if (!float.IsFinite(depth)) depth = 0;
                if (!float.IsFinite(height)) height = 0;

                string category = portalCount switch {
                    0 => "Sealed Room", 1 => "Dead End", 2 => "Corridor",
                    3 => "T-Junction", 4 => "Crossroads", _ => $"{portalCount}-Way Hub"
                };
                float maxDim = MathF.Max(width, depth);
                string size = maxDim < 10 ? "Small" : maxDim < 25 ? "Medium" : "Large";
                string style = PrefabNamer.InferStyle(string.Join(" ", data.DungeonNames));
                float restrictionRate = data.Count > 0 ? (float)data.RestrictedInstances / data.Count : 0f;
                float outsidePortalRate = data.TotalPortals > 0 ? (float)data.OutsidePortals / data.TotalPortals : 0f;
                float meanVisibleCells = data.Count > 0 ? (float)data.VisibleCellsSum / data.Count : 0f;

                // Compute portal polygon dimensions
                var portalDims = new List<PortalDimension>();
                foreach (var pid in portalIds) {
                    var geom = PortalSnapper.GetPortalGeometry(cellStruct, pid);
                    if (geom == null) continue;
                    var verts = geom.Value.Vertices;
                    if (verts.Count < 3) continue;
                    float pMinX = float.MaxValue, pMaxX = float.MinValue;
                    float pMinY = float.MaxValue, pMaxY = float.MinValue;
                    float pMinZ = float.MaxValue, pMaxZ = float.MinValue;
                    foreach (var pv in verts) {
                        if (pv.X < pMinX) pMinX = pv.X; if (pv.X > pMaxX) pMaxX = pv.X;
                        if (pv.Y < pMinY) pMinY = pv.Y; if (pv.Y > pMaxY) pMaxY = pv.Y;
                        if (pv.Z < pMinZ) pMinZ = pv.Z; if (pv.Z > pMaxZ) pMaxZ = pv.Z;
                    }
                    float pw = MathF.Max(pMaxX - pMinX, pMaxY - pMinY);
                    float ph = pMaxZ - pMinZ;
                    portalDims.Add(new PortalDimension { PolyId = pid, Width = pw, Height = ph });
                }

                catalog.Add(new CatalogRoom {
                    EnvId = key.envId, CellStruct = key.cs,
                    Category = category, Size = size, Style = style,
                    DisplayName = $"{size} {style} {category}",
                    PortalCount = portalCount,
                    VerifiedPortalCount = portalCount,
                    PortalPolyIds = new List<ushort>(portalIds),
                    UsageCount = data.Count,
                    BoundsWidth = width, BoundsDepth = depth, BoundsHeight = height,
                    SourceDungeons = data.DungeonNames.Take(5).OrderBy(n => n).ToList(),
                    SampleSurfaces = data.SampleSurfaces.Take(10).ToList(),
                    RestrictionRate = restrictionRate,
                    OutsidePortalRate = outsidePortalRate,
                    MeanVisibleCells = meanVisibleCells,
                    PortalDimensions = portalDims
                });
            }
            return catalog.OrderByDescending(r => r.UsageCount).ToList();
        }

        private static void ExtractAdjacencyEdges(
            Dictionary<ushort, EnvCell> cells,
            Dictionary<string, (AdjacencyEdge edge, int count)> edgeCounts,
            IDatReaderWriter dats) {

            foreach (var (cellNum, cell) in cells) {
                if (cell.CellPortals == null) continue;
                foreach (var portal in cell.CellPortals) {
                    if (!cells.TryGetValue(portal.OtherCellId, out var otherCell)) continue;
                    var envA = (ushort)cell.EnvironmentId;
                    var csA = (ushort)cell.CellStructure;
                    var envB = (ushort)otherCell.EnvironmentId;
                    var csB = (ushort)otherCell.CellStructure;

                    // portal.OtherPortalId from the DAT is an array index into the
                    // other cell's CellPortals/CellStruct.Portals array, NOT a polygon ID.
                    // Resolve it to the actual polygon ID for correct edge keying.
                    ushort otherPolyId = ResolveOtherPortalId(portal, otherCell, dats);

                    string key = envA < envB || (envA == envB && csA <= csB)
                        ? $"{envA:X4}_{csA}_{portal.PolygonId:X4}->{envB:X4}_{csB}_{otherPolyId:X4}"
                        : $"{envB:X4}_{csB}_{otherPolyId:X4}->{envA:X4}_{csA}_{portal.PolygonId:X4}";

                    if (!edgeCounts.TryGetValue(key, out var existing)) {
                        var invCellRot = Quaternion.Conjugate(cell.Position.Orientation);
                        var relOffset = Vector3.Transform(otherCell.Position.Origin - cell.Position.Origin, invCellRot);
                        var relRot = invCellRot * otherCell.Position.Orientation;
                        if (!IsUsableOffset(relOffset) || !IsUsableRotation(relRot))
                            continue;
                        relRot = Quaternion.Normalize(relRot);

                        var edge = new AdjacencyEdge {
                            EnvIdA = envA, CellStructA = csA, PolyIdA = (ushort)portal.PolygonId,
                            EnvIdB = envB, CellStructB = csB, PolyIdB = otherPolyId,
                            RelOffsetX = relOffset.X, RelOffsetY = relOffset.Y, RelOffsetZ = relOffset.Z,
                            RelRotX = relRot.X, RelRotY = relRot.Y, RelRotZ = relRot.Z, RelRotW = relRot.W,
                            RestrictionA = cell.RestrictionObj != 0,
                            RestrictionB = otherCell.RestrictionObj != 0,
                            VisibleCellCountA = cell.VisibleCells?.Count ?? 0,
                            VisibleCellCountB = otherCell.VisibleCells?.Count ?? 0,
                        };

                        ComputeEdgePortalGeometry(dats, envA, csA, (ushort)portal.PolygonId,
                            out float wA, out float hA, out float aA, out int vcA);
                        edge.WidthA = wA; edge.HeightA = hA; edge.AreaA = aA; edge.VertexCountA = vcA;

                        ComputeEdgePortalGeometry(dats, envB, csB, otherPolyId,
                            out float wB, out float hB, out float aB, out int vcB);
                        edge.WidthB = wB; edge.HeightB = hB; edge.AreaB = aB; edge.VertexCountB = vcB;

                        // Portal flags from real data
                        bool exactMatch = ((ushort)portal.Flags & 0x0001) != 0;
                        int portalSideA = ((ushort)portal.Flags & 0x0002) != 0 ? 0 : 1;
                        edge.ExactMatch = exactMatch;
                        edge.PortalSideA = portalSideA;

                        // Find the back-portal on the other cell to get side B's portal_side
                        if (otherCell.CellPortals != null) {
                            var backPortal = otherCell.CellPortals.FirstOrDefault(
                                p => p.OtherCellId == cellNum && (ushort)p.PolygonId == otherPolyId);
                            if (backPortal != null)
                                edge.PortalSideB = ((ushort)backPortal.Flags & 0x0002) != 0 ? 0 : 1;
                        }

                        existing = (edge, 0);
                    }
                    edgeCounts[key] = (existing.edge, existing.count + 1);
                }
            }
        }

        /// <summary>
        /// Resolve CellPortal.OtherPortalId from an array index to the actual polygon ID.
        /// The AC client stores other_portal_id as an index into the other cell's portals
        /// array; this method looks up the polygon ID at that index.
        /// </summary>
        private static ushort ResolveOtherPortalId(
            CellPortal portal,
            EnvCell otherCell,
            IDatReaderWriter dats) {

            int idx = portal.OtherPortalId;

            // Strategy 1: look up the polygon ID from the other cell's CellPortals
            // (preserves the same order as CellStruct.Portals in the DAT)
            if (otherCell.CellPortals != null && idx >= 0 && idx < otherCell.CellPortals.Count) {
                return (ushort)otherCell.CellPortals[idx].PolygonId;
            }

            // Strategy 2: resolve via the other cell's CellStruct portal list
            uint otherEnvFileId = (uint)(otherCell.EnvironmentId | 0x0D000000);
            if (dats.TryGet<Acme.Dat.Environment>(otherEnvFileId, out var otherEnv) &&
                otherEnv.Cells.TryGetValue((ushort)otherCell.CellStructure, out var otherCS)) {
                var otherPortalPolys = PortalSnapper.GetPortalPolygonIds(otherCS);
                if (idx >= 0 && idx < otherPortalPolys.Count)
                    return otherPortalPolys[idx];
            }

            return (ushort)portal.OtherPortalId;
        }

        private static void ComputeEdgePortalGeometry(IDatReaderWriter dats,
            ushort envId, ushort cellStruct, ushort polyId,
            out float width, out float height, out float area, out int vertexCount) {
            width = 0; height = 0; area = 0; vertexCount = 0;
            uint envFileId = (uint)(envId | 0x0D000000);
            if (!dats.TryGet<Acme.Dat.Environment>(envFileId, out var env)) return;
            if (!env.Cells.TryGetValue(cellStruct, out var cs)) return;
            var geom = PortalSnapper.GetPortalGeometry(cs, polyId);
            if (geom == null) return;

            var verts = geom.Value.Vertices;
            vertexCount = verts.Count;
            if (verts.Count < 3) return;

            // Area via cross product
            var cross = Vector3.Zero;
            for (int i = 1; i < verts.Count - 1; i++)
                cross += Vector3.Cross(verts[i] - verts[0], verts[i + 1] - verts[0]);
            area = cross.Length() * 0.5f;

            // Bounding box for width/height
            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            foreach (var v in verts) {
                if (v.X < minX) minX = v.X; if (v.X > maxX) maxX = v.X;
                if (v.Y < minY) minY = v.Y; if (v.Y > maxY) maxY = v.Y;
                if (v.Z < minZ) minZ = v.Z; if (v.Z > maxZ) maxZ = v.Z;
            }
            width = MathF.Max(maxX - minX, maxY - minY);
            height = maxZ - minZ;
        }

        /// <summary>
        /// Cut architectural modules out of a finished dungeon: corridor runs,
        /// junction-plus-arms, dead-end stubs, and small whole layouts.
        /// Random mid-dungeon slices are not useful blueprints — their open
        /// faces point through the middle of a room that used to be there.
        /// </summary>
        private static void ExtractPrefabs(
            Dictionary<ushort, EnvCell> cells,
            IDatReaderWriter dats,
            ushort sourceLandblock,
            string dungeonName,
            bool sourceHasBuildings,
            int sourceBuildingCount,
            List<DungeonPrefab> allPrefabs,
            Dictionary<string, int> prefabSignatures) {

            if (cells.Count < 2 || cells.Count > 220) return;

            var adj = new Dictionary<ushort, List<(ushort neighbor, ushort myPoly, ushort theirPoly)>>();
            foreach (var (cellNum, cell) in cells) {
                adj[cellNum] = new List<(ushort, ushort, ushort)>();
                if (cell.CellPortals == null) continue;
                foreach (var portal in cell.CellPortals) {
                    if (!cells.TryGetValue(portal.OtherCellId, out var otherCell)) continue;
                    ushort theirPoly = ResolveOtherPortalId(portal, otherCell, dats);
                    adj[cellNum].Add((portal.OtherCellId, (ushort)portal.PolygonId, theirPoly));
                }
            }

            var undirected = new Dictionary<ushort, HashSet<ushort>>();
            foreach (var cn in cells.Keys)
                undirected[cn] = new HashSet<ushort>();
            foreach (var (cn, links) in adj) {
                foreach (var (neighbor, _, _) in links) {
                    if (!cells.ContainsKey(neighbor)) continue;
                    undirected[cn].Add(neighbor);
                    undirected[neighbor].Add(cn);
                }
            }

            int Degree(ushort cn) => undirected.TryGetValue(cn, out var set) ? set.Count : 0;

            int perDungeonCount = 0;
            const int perDungeonCap = 28;

            void Emit(ushort[] nums, int maxSigCount, int maxOpenFaces) {
                if (perDungeonCount >= perDungeonCap || nums.Length < 2) return;
                TryAddPrefab(cells, dats, adj, nums, sourceLandblock, dungeonName,
                    sourceHasBuildings, sourceBuildingCount, allPrefabs, prefabSignatures,
                    maxSigCount, maxOpenFaces, ref perDungeonCount);
            }

            var visitedCorridor = new HashSet<ushort>();
            foreach (var start in cells.Keys.OrderBy(k => k)) {
                if (perDungeonCount >= perDungeonCap) break;
                if (Degree(start) != 2 || !visitedCorridor.Add(start)) continue;
                var chain = CollectDegree2Chain(start, undirected, visitedCorridor);
                if (chain.Count < 2) continue;
                for (int i = 0; i < chain.Count && perDungeonCount < perDungeonCap; i += 3) {
                    int len = Math.Min(4, chain.Count - i);
                    if (len < 2) break;
                    Emit(chain.Skip(i).Take(len).ToArray(), 8, 4);
                    if (i + len >= chain.Count) break;
                }
            }

            foreach (var hub in cells.Keys.OrderBy(k => k)) {
                if (perDungeonCount >= perDungeonCap) break;
                if (!undirected.TryGetValue(hub, out var nbrs) || nbrs.Count < 3) continue;
                var cluster = new List<ushort> { hub };
                foreach (var n in nbrs.OrderBy(n => n)) {
                    if (cluster.Count >= 7) break;
                    cluster.Add(n);
                }
                Emit(cluster.ToArray(), 6, 6);
            }

            int stubs = 0;
            foreach (var leaf in cells.Keys.OrderBy(k => k)) {
                if (perDungeonCount >= perDungeonCap || stubs >= 6) break;
                if (!undirected.TryGetValue(leaf, out var nbrs) || nbrs.Count != 1) continue;
                var parent = nbrs.First();
                if (Degree(parent) < 2) continue;
                Emit(new[] { parent, leaf }, 6, 4);
                stubs++;
            }

            if (cells.Count >= 4 && cells.Count <= 18 && IsConnected(cells.Keys, undirected)) {
                Emit(cells.Keys.OrderBy(k => k).ToArray(), 2, 12);
            }
        }

        private static List<ushort> CollectDegree2Chain(
            ushort start,
            Dictionary<ushort, HashSet<ushort>> undirected,
            HashSet<ushort> visited) {

            int Degree(ushort cn) => undirected.TryGetValue(cn, out var set) ? set.Count : 0;

            ushort Walk(ushort from, ushort previous) {
                ushort cur = from;
                ushort prev = previous;
                var seen = new HashSet<ushort>();
                while (Degree(cur) == 2 && seen.Add(cur)) {
                    if (!undirected.TryGetValue(cur, out var nbrs)) break;
                    ushort? next = null;
                    foreach (var n in nbrs) {
                        if (n == prev || Degree(n) != 2) continue;
                        next = n;
                        break;
                    }
                    if (next == null) break;
                    prev = cur;
                    cur = next.Value;
                }
                return cur;
            }

            ushort end = Walk(start, 0);
            var chain = new List<ushort>();
            ushort prevCell = 0;
            ushort cursor = end;
            var guard = new HashSet<ushort>();
            while (Degree(cursor) == 2 && guard.Add(cursor)) {
                visited.Add(cursor);
                chain.Add(cursor);
                if (!undirected.TryGetValue(cursor, out var nbrs)) break;
                ushort? next = null;
                foreach (var n in nbrs) {
                    if (n == prevCell || Degree(n) != 2) continue;
                    next = n;
                    break;
                }
                if (next == null) break;
                prevCell = cursor;
                cursor = next.Value;
            }
            return chain;
        }

        private static bool IsConnected(IEnumerable<ushort> cellNums, Dictionary<ushort, HashSet<ushort>> undirected) {
            var all = cellNums as ICollection<ushort> ?? cellNums.ToList();
            if (all.Count == 0) return false;
            var seen = new HashSet<ushort>();
            var q = new Queue<ushort>();
            var start = all.First();
            q.Enqueue(start);
            seen.Add(start);
            while (q.Count > 0) {
                var cur = q.Dequeue();
                if (!undirected.TryGetValue(cur, out var nbrs)) continue;
                foreach (var n in nbrs) {
                    if (!all.Contains(n) || !seen.Add(n)) continue;
                    q.Enqueue(n);
                }
            }
            return seen.Count == all.Count;
        }

        private static List<DungeonPrefab> KeepPrefabVariety(List<DungeonPrefab> prefabs) {
            var large = prefabs
                .Where(p => p.Cells.Count >= 5)
                .OrderByDescending(p => p.UsageCount)
                .ThenByDescending(p => p.Cells.Count)
                .Take(600)
                .ToList();
            var kept = new HashSet<string>(large.Select(p => p.Signature));
            var rest = prefabs
                .Where(p => !kept.Contains(p.Signature))
                .OrderByDescending(p => p.UsageCount)
                .ThenBy(p => p.Cells.Count)
                .Take(2400);
            large.AddRange(rest);
            return large;
        }

        private static void TryAddPrefab(
            Dictionary<ushort, EnvCell> cells, IDatReaderWriter dats,
            Dictionary<ushort, List<(ushort neighbor, ushort myPoly, ushort theirPoly)>> adj,
            ushort[] cellNums, ushort sourceLandblock, string dungeonName,
            bool sourceHasBuildings, int sourceBuildingCount,
            List<DungeonPrefab> allPrefabs, Dictionary<string, int> prefabSignatures,
            int maxSigCount, int maxOpenFaces, ref int perDungeonCount) {

            var prefab = BuildPrefab(cells, dats, adj, cellNums, sourceLandblock);
            if (prefab == null) return;
            if (prefab.InternalPortals.Count < prefab.Cells.Count - 1) return;
            if (prefab.OpenFaces.Count == 0 || prefab.OpenFaces.Count > maxOpenFaces) return;

            prefab.SourceDungeonName = dungeonName;
            prefab.SourceHasBuildings = sourceHasBuildings;
            prefab.SourceBuildingCount = sourceBuildingCount;
            if (sourceHasBuildings && sourceLandblock != 0 && !prefab.SourceBuildingLinkedLandblocks.Contains(sourceLandblock))
                prefab.SourceBuildingLinkedLandblocks.Add(sourceLandblock);

            bool known = prefabSignatures.TryGetValue(prefab.Signature, out var sigCount);
            if (!known && prefabSignatures.Count >= 12000) return;
            prefabSignatures[prefab.Signature] = sigCount + 1;
            perDungeonCount++;
            if (sigCount < maxSigCount && allPrefabs.Count < 16000)
                allPrefabs.Add(prefab);
        }

        private static DungeonPrefab? BuildPrefab(
            Dictionary<ushort, EnvCell> allCells,
            IDatReaderWriter dats,
            Dictionary<ushort, List<(ushort neighbor, ushort myPoly, ushort theirPoly)>> adj,
            ushort[] cellNums,
            ushort sourceLandblock) {

            var cellSet = new HashSet<ushort>(cellNums);
            var firstCell = allCells[cellNums[0]];
            var originPos = firstCell.Position.Origin;
            var originRot = firstCell.Position.Orientation;
            var invRot = Quaternion.Conjugate(originRot);

            var prefab = new DungeonPrefab { SourceLandblock = sourceLandblock };
            var cellIndexMap = new Dictionary<ushort, int>();

            for (int i = 0; i < cellNums.Length; i++) {
                var cn = cellNums[i];
                var ec = allCells[cn];
                cellIndexMap[cn] = i;

                var relPos = Vector3.Transform(ec.Position.Origin - originPos, invRot);
                var relRot = Quaternion.Normalize(invRot * ec.Position.Orientation);
                int portalCount = ec.CellPortals?.Count ?? 0;

                prefab.Cells.Add(new PrefabCell {
                    LocalIndex = i,
                    EnvId = (ushort)ec.EnvironmentId,
                    CellStruct = (ushort)ec.CellStructure,
                    PortalCount = portalCount,
                    OffsetX = relPos.X, OffsetY = relPos.Y, OffsetZ = relPos.Z,
                    RotX = relRot.X, RotY = relRot.Y, RotZ = relRot.Z, RotW = relRot.W,
                    Surfaces = ec.Surfaces?.Select(s => (ushort)s).ToList() ?? new List<ushort>()
                });
            }

            foreach (var cn in cellNums) {
                if (!adj.TryGetValue(cn, out var neighbors)) continue;
                int myIdx = cellIndexMap[cn];
                var ec = allCells[cn];

                foreach (var (neighbor, myPoly, theirPoly) in neighbors) {
                    if (cellSet.Contains(neighbor)) {
                        int otherIdx = cellIndexMap[neighbor];
                        if (myIdx < otherIdx) {
                            prefab.InternalPortals.Add(new PrefabPortal {
                                CellIndexA = myIdx, PolyIdA = myPoly,
                                CellIndexB = otherIdx, PolyIdB = theirPoly
                            });
                        }
                    }
                    else {
                        float nx = 0, ny = 0, nz = 0;
                        uint envFileId = (uint)(ec.EnvironmentId | 0x0D000000);
                        if (dats.TryGet<Acme.Dat.Environment>(envFileId, out var env) &&
                            env.Cells.TryGetValue((ushort)ec.CellStructure, out var cs)) {
                            var geom = PortalSnapper.GetPortalGeometry(cs, myPoly);
                            if (geom != null) {
                                nx = geom.Value.Normal.X;
                                ny = geom.Value.Normal.Y;
                                nz = geom.Value.Normal.Z;
                            }
                        }

                        prefab.OpenFaces.Add(new PrefabOpenFace {
                            CellIndex = myIdx, PolyId = myPoly,
                            EnvId = (ushort)ec.EnvironmentId,
                            CellStruct = (ushort)ec.CellStructure,
                            NormalX = nx, NormalY = ny, NormalZ = nz
                        });
                    }
                }
            }

            var links = prefab.InternalPortals.Select(ip => {
                var a = prefab.Cells[ip.CellIndexA];
                var b = prefab.Cells[ip.CellIndexB];
                string left = $"{a.EnvId:X4}_{a.CellStruct}:{ip.PolyIdA}";
                string right = $"{b.EnvId:X4}_{b.CellStruct}:{ip.PolyIdB}";
                return string.CompareOrdinal(left, right) <= 0 ? left + ">" + right : right + ">" + left;
            }).OrderBy(s => s, StringComparer.Ordinal);
            var opens = prefab.OpenFaces
                .Select(of => $"{of.EnvId:X4}_{of.CellStruct}:{of.PolyId}")
                .OrderBy(s => s, StringComparer.Ordinal);
            prefab.Signature = string.Join("|", links) + "#O" + string.Join(",", opens);

            if (prefab.Cells.Count < 2) return null;
            foreach (var cell in prefab.Cells) {
                if (!IsUsableOffset(cell.OffsetX, cell.OffsetY, cell.OffsetZ)) return null;
                if (!IsUsableRotation(cell.RotX, cell.RotY, cell.RotZ, cell.RotW)) return null;
            }
            return prefab;
        }

        private static bool IsUsableOffset(Vector3 v) => IsUsableOffset(v.X, v.Y, v.Z);

        private static bool IsUsableOffset(float x, float y, float z) =>
            float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z);

        private static bool IsUsableRotation(Quaternion q) => IsUsableRotation(q.X, q.Y, q.Z, q.W);

        private static bool IsUsableRotation(float x, float y, float z, float w) {
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(w))
                return false;
            return x * x + y * y + z * z + w * w > 1e-6f;
        }

        /// <summary>
        /// Consolidate per-room-type static object observations into a representative set.
        /// For each room type, pick the object placements that appear across the most instances.
        /// </summary>
        private static List<RoomStaticSet> BuildRoomStatics(
            Dictionary<(ushort envId, ushort cs), List<List<(uint id, Vector3 pos, Quaternion rot)>>> raw) {

            var result = new List<RoomStaticSet>();
            foreach (var (key, instances) in raw) {
                if (instances.Count == 0) continue;

                // Pick the instance with the most objects as representative
                var best = instances.OrderByDescending(i => i.Count).First();
                if (best.Count == 0) continue;

                var set = new RoomStaticSet { EnvId = key.envId, CellStruct = key.cs };
                foreach (var (id, pos, rot) in best) {
                    // Count how many other instances also have this object ID
                    int freq = instances.Count(inst => inst.Any(o => o.id == id));
                    set.Placements.Add(new StaticPlacement {
                        ObjectId = id,
                        X = pos.X, Y = pos.Y, Z = pos.Z,
                        RotX = rot.X, RotY = rot.Y, RotZ = rot.Z, RotW = rot.W,
                        Frequency = freq
                    });
                }
                // Only keep objects that appear in at least 30% of instances
                int threshold = Math.Max(1, instances.Count * 3 / 10);
                set.Placements.RemoveAll(p => p.Frequency < threshold);
                if (set.Placements.Count > 0)
                    result.Add(set);
            }
            Console.WriteLine($"[DungeonKnowledge] Built static sets for {result.Count} room types ({result.Sum(s => s.Placements.Count)} total objects)");
            return result;
        }

        private static bool ShouldExtractTemplate(Dictionary<ushort, EnvCell> cells, bool hasBuildings, string? dungeonName) {
            if (cells.Count < 4 || cells.Count > 220) return false;
            // Unnamed building interiors are houses, not dungeon blueprints.
            if (hasBuildings && string.IsNullOrWhiteSpace(dungeonName) && cells.Count < 10) return false;
            return true;
        }

        private static bool IsOutsideCellLink(ushort other, Dictionary<ushort, EnvCell> cells) =>
            other == 0 || other == ushort.MaxValue || other < 0x0100 || !cells.ContainsKey(other);

        /// <summary>
        /// Extract one connected dungeon blueprint. Positions are relative to the
        /// entrance (the cell that opens outside), not the lowest cell number.
        /// </summary>
        private static DungeonTemplate? ExtractTemplate(
            Dictionary<ushort, EnvCell> cells, ushort sourceLandblock, string dungeonName,
            bool sourceHasBuildings, int sourceBuildingCount,
            IDatReaderWriter dats) {

            var undirected = new Dictionary<ushort, HashSet<ushort>>();
            foreach (var cn in cells.Keys)
                undirected[cn] = new HashSet<ushort>();
            foreach (var (cn, ec) in cells) {
                if (ec.CellPortals == null) continue;
                foreach (var portal in ec.CellPortals) {
                    if (IsOutsideCellLink(portal.OtherCellId, cells)) continue;
                    undirected[cn].Add(portal.OtherCellId);
                    if (undirected.TryGetValue(portal.OtherCellId, out var back))
                        back.Add(cn);
                }
            }

            var remaining = new HashSet<ushort>(cells.Keys);
            List<ushort>? bestComponent = null;
            while (remaining.Count > 0) {
                var start = remaining.First();
                var comp = new List<ushort>();
                var q = new Queue<ushort>();
                q.Enqueue(start);
                remaining.Remove(start);
                while (q.Count > 0) {
                    var cur = q.Dequeue();
                    comp.Add(cur);
                    if (!undirected.TryGetValue(cur, out var nbrs)) continue;
                    foreach (var n in nbrs) {
                        if (!remaining.Remove(n)) continue;
                        q.Enqueue(n);
                    }
                }
                if (bestComponent == null || comp.Count > bestComponent.Count)
                    bestComponent = comp;
            }

            if (bestComponent == null || bestComponent.Count < 4) return null;
            if (bestComponent.Count < cells.Count * 0.6f && bestComponent.Count < 8) return null;

            var component = new HashSet<ushort>(bestComponent);
            int OutsideCount(ushort cn) {
                var ec = cells[cn];
                if (ec.CellPortals == null) return 0;
                int n = 0;
                foreach (var portal in ec.CellPortals)
                    if (IsOutsideCellLink(portal.OtherCellId, cells)) n++;
                return n;
            }

            ushort entryCell = bestComponent
                .OrderByDescending(OutsideCount)
                .ThenByDescending(cn => undirected[cn].Count)
                .ThenBy(cn => cn)
                .First();

            var cellNums = new List<ushort> { entryCell };
            cellNums.AddRange(bestComponent.Where(cn => cn != entryCell).OrderBy(cn => cn));

            var indexMap = new Dictionary<ushort, int>();
            for (int i = 0; i < cellNums.Count; i++)
                indexMap[cellNums[i]] = i;

            var adj = new Dictionary<int, List<int>>();
            for (int i = 0; i < cellNums.Count; i++) adj[i] = new List<int>();

            var connections = new List<TemplateConnection>();
            var drawnEdges = new HashSet<(int, ushort, int, ushort)>();

            foreach (var cn in cellNums) {
                var ec = cells[cn];
                if (ec.CellPortals == null) continue;
                int myIdx = indexMap[cn];
                foreach (var portal in ec.CellPortals) {
                    if (!component.Contains(portal.OtherCellId)) continue;
                    if (!indexMap.TryGetValue(portal.OtherCellId, out int otherIdx)) continue;
                    if (!adj[myIdx].Contains(otherIdx)) adj[myIdx].Add(otherIdx);
                    if (!adj[otherIdx].Contains(myIdx)) adj[otherIdx].Add(myIdx);

                    ushort resolvedOtherPoly = (ushort)portal.OtherPortalId;
                    if (cells.TryGetValue(portal.OtherCellId, out var otherCellForResolve))
                        resolvedOtherPoly = ResolveOtherPortalId(portal, otherCellForResolve, dats);
                    // Preserve parallel openings between the same rooms while deduplicating return links.
                    var edgeKey = myIdx < otherIdx
                        ? (myIdx, portal.PolygonId, otherIdx, resolvedOtherPoly)
                        : (otherIdx, resolvedOtherPoly, myIdx, portal.PolygonId);
                    if (!drawnEdges.Add(edgeKey)) continue;
                    connections.Add(new TemplateConnection {
                        NodeA = myIdx,
                        PolyIdA = (ushort)portal.PolygonId,
                        NodeB = otherIdx,
                        PolyIdB = resolvedOtherPoly
                    });
                }
            }

            if (connections.Count < cellNums.Count - 1) return null;

            var visited = new HashSet<int>();
            var queue = new Queue<(int node, int depth)>();
            queue.Enqueue((0, 0));
            visited.Add(0);
            int maxDepth = 0;
            while (queue.Count > 0) {
                var (node, depth) = queue.Dequeue();
                if (depth > maxDepth) maxDepth = depth;
                foreach (var n in adj[node]) {
                    if (visited.Add(n)) queue.Enqueue((n, depth + 1));
                }
            }
            if (visited.Count != cellNums.Count) return null;

            int branchCount = adj.Values.Count(neighbors => neighbors.Count >= 3);
            bool hasCycles = adj.Values.Sum(n => n.Count) / 2 > cellNums.Count - 1;
            string graphType = hasCycles ? "Complex" : branchCount == 0 ? "Linear" : "Tree";

            var entry = cells[entryCell];
            var originPos = entry.Position.Origin;
            var originRot = entry.Position.Orientation;
            var invRot = Quaternion.Conjugate(originRot);

            var nodes = new List<TemplateNode>();
            for (int i = 0; i < cellNums.Count; i++) {
                var ec = cells[cellNums[i]];
                int degree = adj[i].Count;
                string role = degree <= 1 ? "DeadEnd" : degree == 2 ? "Corridor" : "Junction";
                if (i == 0) role = "Entry";

                var relPos = Vector3.Transform(ec.Position.Origin - originPos, invRot);
                var relRot = Quaternion.Normalize(invRot * ec.Position.Orientation);

                nodes.Add(new TemplateNode {
                    Index = i,
                    EnvId = (ushort)ec.EnvironmentId,
                    CellStruct = (ushort)ec.CellStructure,
                    PortalCount = ec.CellPortals?.Count ?? 0,
                    Role = role,
                    ConnectedTo = adj[i].ToList(),
                    OffsetX = relPos.X, OffsetY = relPos.Y, OffsetZ = relPos.Z,
                    RotX = relRot.X, RotY = relRot.Y, RotZ = relRot.Z, RotW = relRot.W,
                    Surfaces = ec.Surfaces?.Select(s => (ushort)s).ToList() ?? new List<ushort>()
                });
            }

            foreach (var node in nodes) {
                if (!IsUsableOffset(node.OffsetX, node.OffsetY, node.OffsetZ)) return null;
                if (!IsUsableRotation(node.RotX, node.RotY, node.RotZ, node.RotW)) return null;
            }

            return new DungeonTemplate {
                SourceLandblock = sourceLandblock,
                SourceHasBuildings = sourceHasBuildings,
                SourceBuildingCount = sourceBuildingCount,
                DungeonName = dungeonName ?? "",
                Style = PrefabNamer.InferStyle(dungeonName ?? ""),
                CellCount = cellNums.Count,
                GraphType = graphType,
                MaxDepth = maxDepth,
                BranchCount = branchCount,
                EntryIndex = 0,
                Nodes = nodes,
                Connections = connections
            };
        }

        /// <summary>
        /// Keep a spread of sizes, styles, and shapes instead of the first
        /// couple thousand landblocks the scanner happened to hit.
        /// </summary>
        private static List<DungeonTemplate> SelectBlueprints(List<DungeonTemplate> raw) {
            static int Bucket(int count) => count switch {
                <= 12 => 0,
                <= 24 => 1,
                <= 48 => 2,
                <= 96 => 3,
                _ => 4
            };

            var selected = new List<DungeonTemplate>();
            foreach (var group in raw.GroupBy(t => (t.Style, Bucket(t.CellCount), t.GraphType))) {
                selected.AddRange(group
                    .OrderByDescending(t => string.IsNullOrWhiteSpace(t.DungeonName) ? 0 : 1)
                    .ThenByDescending(t => t.MaxDepth)
                    .ThenByDescending(t => t.CellCount)
                    .Take(6));
            }

            return selected
                .GroupBy(t => t.SourceLandblock)
                .Select(g => g.OrderByDescending(t => t.CellCount).First())
                .OrderByDescending(t => string.IsNullOrWhiteSpace(t.DungeonName) ? 0 : 1)
                .ThenByDescending(t => t.CellCount)
                .Take(500)
                .ToList();
        }

        /// <summary>
        /// Build a lookup of dead-end rooms available for each portal face.
        /// Groups edges by portal face, then filters for target rooms that are
        /// verified dead-ends (exactly 1 portal polygon in their CellStruct).
        /// </summary>
        private static List<DeadEndEntry> BuildDeadEndIndex(List<AdjacencyEdge> edges, IDatReaderWriter dats) {
            // Cache verified dead-end status per room type
            var deadEndCache = new Dictionary<(ushort envId, ushort cs), bool>();
            bool IsDeadEnd(ushort envId, ushort cs) {
                var key = (envId, cs);
                if (deadEndCache.TryGetValue(key, out var cached)) return cached;
                uint envFileId = (uint)(envId | 0x0D000000);
                bool result = false;
                if (dats.TryGet<Acme.Dat.Environment>(envFileId, out var env) &&
                    env.Cells.TryGetValue(cs, out var cellStruct)) {
                    result = PortalSnapper.GetPortalPolygonIds(cellStruct).Count == 1;
                }
                deadEndCache[key] = result;
                return result;
            }

            // Build index from A-side perspective: for portal face (envA, csA, polyA),
            // collect dead-end rooms on the B side
            var index = new Dictionary<(ushort, ushort, ushort), List<DeadEndOption>>();
            foreach (var edge in edges) {
                // Check if B is a dead-end
                if (IsDeadEnd(edge.EnvIdB, edge.CellStructB)) {
                    var faceKey = (edge.EnvIdA, edge.CellStructA, edge.PolyIdA);
                    if (!index.TryGetValue(faceKey, out var list)) {
                        list = new List<DeadEndOption>();
                        index[faceKey] = list;
                    }
                    list.Add(new DeadEndOption {
                        EnvId = edge.EnvIdB, CellStruct = edge.CellStructB, PolyId = edge.PolyIdB,
                        Count = edge.Count,
                        RelOffsetX = edge.RelOffsetX, RelOffsetY = edge.RelOffsetY, RelOffsetZ = edge.RelOffsetZ,
                        RelRotX = edge.RelRotX, RelRotY = edge.RelRotY, RelRotZ = edge.RelRotZ, RelRotW = edge.RelRotW
                    });
                }

                // Check if A is a dead-end (reverse direction)
                if (IsDeadEnd(edge.EnvIdA, edge.CellStructA)) {
                    var faceKey = (edge.EnvIdB, edge.CellStructB, edge.PolyIdB);
                    if (!index.TryGetValue(faceKey, out var list)) {
                        list = new List<DeadEndOption>();
                        index[faceKey] = list;
                    }
                    var invRot = Quaternion.Inverse(new Quaternion(edge.RelRotX, edge.RelRotY, edge.RelRotZ, edge.RelRotW));
                    var invOffset = Vector3.Transform(-new Vector3(edge.RelOffsetX, edge.RelOffsetY, edge.RelOffsetZ), invRot);
                    list.Add(new DeadEndOption {
                        EnvId = edge.EnvIdA, CellStruct = edge.CellStructA, PolyId = edge.PolyIdA,
                        Count = edge.Count,
                        RelOffsetX = invOffset.X, RelOffsetY = invOffset.Y, RelOffsetZ = invOffset.Z,
                        RelRotX = invRot.X, RelRotY = invRot.Y, RelRotZ = invRot.Z, RelRotW = invRot.W
                    });
                }
            }

            var result = new List<DeadEndEntry>();
            foreach (var (faceKey, options) in index) {
                result.Add(new DeadEndEntry {
                    EnvId = faceKey.Item1, CellStruct = faceKey.Item2, PolyId = faceKey.Item3,
                    Options = options.OrderByDescending(o => o.Count).Take(5).ToList()
                });
            }

            Console.WriteLine($"[DungeonKnowledge] Dead-end index: {result.Count} portal faces with dead-end options, " +
                $"{deadEndCache.Count(kv => kv.Value)} verified dead-end room types");
            return result;
        }

        /// <summary>
        /// Compute the most common horizontal and vertical grid step from edge offsets.
        /// </summary>
        private static readonly HashSet<PixelFormat> GpuFriendlyFormats = new() {
            PixelFormat.PFID_A8R8G8B8,
            PixelFormat.PFID_R8G8B8,
            PixelFormat.PFID_INDEX16,
            PixelFormat.PFID_DXT1,
            PixelFormat.PFID_DXT3,
            PixelFormat.PFID_DXT5,
        };

        private static bool IsSurfaceRenderable(IDatReaderWriter dats, ushort surfaceId) {
            uint fullId = (uint)(surfaceId | 0x08000000);
            if (!dats.TryGet<Surface>(fullId, out var surface)) return false;
            if (surface.Type.HasFlag(SurfaceType.Base1Solid)) return true;
            if (!dats.TryGet<SurfaceTexture>(surface.OrigTextureId, out var surfTex)) return false;
            if (surfTex.Textures == null || surfTex.Textures.Count == 0) return false;
            var rsId = surfTex.Textures.Last();
            if (!dats.TryGet<RenderSurface>(rsId, out var rs)) return false;
            return GpuFriendlyFormats.Contains(rs.FormatEnum);
        }

        private static List<StyleTheme> ExtractStyleThemes(List<CatalogRoom> catalog, IDatReaderWriter dats) {
            var themes = new List<StyleTheme>();
            var byStyle = catalog
                .Where(cr => !string.IsNullOrEmpty(cr.Style) && cr.SampleSurfaces.Count >= 2)
                .GroupBy(cr => cr.Style, StringComparer.OrdinalIgnoreCase);

            foreach (var group in byStyle) {
                var wallFreq = new Dictionary<ushort, int>();
                var floorFreq = new Dictionary<ushort, int>();
                int sampleCount = 0;

                foreach (var room in group) {
                    ushort wall = room.SampleSurfaces[0];
                    ushort floor = room.SampleSurfaces[1];
                    wallFreq.TryGetValue(wall, out int wc);
                    wallFreq[wall] = wc + 1;
                    floorFreq.TryGetValue(floor, out int fc);
                    floorFreq[floor] = fc + 1;
                    sampleCount++;
                }

                if (sampleCount < 3) continue;

                // Pick the most common surface that resolves to a GPU-friendly format.
                // INDEX16 and other palette-based formats often fail to upload to GPU.
                var topWall = wallFreq.OrderByDescending(kv => kv.Value)
                    .FirstOrDefault(kv => IsSurfaceRenderable(dats, kv.Key));
                var topFloor = floorFreq.OrderByDescending(kv => kv.Value)
                    .FirstOrDefault(kv => IsSurfaceRenderable(dats, kv.Key));
                if (topWall.Value == 0 || topFloor.Value == 0) continue;

                themes.Add(new StyleTheme {
                    Name = group.Key,
                    WallSurface = topWall.Key,
                    FloorSurface = topFloor.Key,
                    SampleCount = sampleCount
                });
            }

            return themes.OrderByDescending(t => t.SampleCount).ToList();
        }

        private static (float h, float v) ComputeGridConstants(List<AdjacencyEdge> edges) {
            var hSteps = new Dictionary<float, int>();
            var vSteps = new Dictionary<float, int>();

            foreach (var e in edges) {
                float absX = MathF.Abs(e.RelOffsetX);
                float absY = MathF.Abs(e.RelOffsetY);
                float absZ = MathF.Abs(e.RelOffsetZ);

                float hStep = MathF.Max(absX, absY);
                if (hStep > 1f) {
                    float rounded = MathF.Round(hStep);
                    hSteps.TryGetValue(rounded, out int hc);
                    hSteps[rounded] = hc + e.Count;
                }
                if (absZ > 1f) {
                    float rounded = MathF.Round(absZ);
                    vSteps.TryGetValue(rounded, out int vc);
                    vSteps[rounded] = vc + e.Count;
                }
            }

            float gridH = hSteps.Count > 0 ? hSteps.OrderByDescending(kv => kv.Value).First().Key : 10f;
            float gridV = vSteps.Count > 0 ? vSteps.OrderByDescending(kv => kv.Value).First().Key : 6f;

            return (gridH, gridV);
        }
    }
}
