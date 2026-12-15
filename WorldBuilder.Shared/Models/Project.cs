using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Acme.Dat;
using Microsoft.Data.Sqlite;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.AceDb;
using WorldBuilder.Shared.Services;

namespace WorldBuilder.Shared.Models {
    public partial class Project : ObservableObject, IDisposable {
        private static JsonSerializerOptions _opts = new JsonSerializerOptions { WriteIndented = true };
        private string _filePath = string.Empty;

        [ObservableProperty] private string _name = string.Empty;

        [ObservableProperty] private Guid _guid;

        [ObservableProperty] private bool _isHosting = false;

        [ObservableProperty] private string _remoteUrl = string.Empty;

        public string ProjectDirectory => Path.GetDirectoryName(FilePath) ?? string.Empty;
        public string DatDirectory => Path.Combine(ProjectDirectory, "dats");
        public string BaseDatDirectory => Path.Combine(DatDirectory, "base");
        public string DatabasePath => Path.Combine(ProjectDirectory, "project.db");

        [JsonIgnore] public string FilePath { get => _filePath; set => SetProperty(ref _filePath, value); }

        [JsonIgnore] public DocumentManager DocumentManager { get; set; }

        [JsonIgnore] public IDatReaderWriter DatReaderWriter { get; set; }

        [JsonIgnore] public CustomTextureStore CustomTextures { get; private set; }

        public DatProjectMode DatMode { get; set; } = DatProjectMode.Retail;

        [JsonIgnore] public bool IsReadOnlyDatProject => DatProjectModeInfo.IsReadOnly(DatMode);

        [JsonIgnore] public bool CanExportDats => DatMode is DatProjectMode.Retail or DatProjectMode.LegacyPreTod;

        [JsonIgnore] public bool CanEditModels => DatMode is DatProjectMode.Retail or DatProjectMode.LegacyPreTod;

        public static Project? FromDisk(string projectFilePath) {
            if (!File.Exists(projectFilePath)) {
                return null;
            }

            var project = JsonSerializer.Deserialize<Project>(File.ReadAllText(projectFilePath), _opts);
            if (project != null) {
                project.FilePath = projectFilePath;
                project.SyncDatModeWithDisk();
                project.InitializeDatReaderWriter();
            }

            return project;
        }

        public static Project? Create(string projectName, string projectFilePath, string baseDatDirectory) {
            if (!DatProjectModeInfo.TryDetectFromDirectory(baseDatDirectory, out var datMode, out _, out var errors)) {
                throw new InvalidOperationException(string.Join(System.Environment.NewLine, errors));
            }

            var projectDir = Path.GetDirectoryName(projectFilePath);
            if (!Directory.Exists(projectDir)) {
                Directory.CreateDirectory(projectDir);
            }

            var datDir = Path.Combine(projectDir, "dats");
            var baseDatDir = Path.Combine(datDir, "base");

            if (!Directory.Exists(baseDatDir)) {
                Directory.CreateDirectory(baseDatDir);
            }

            if (Directory.Exists(baseDatDirectory)) {
                var files = DatProjectModeInfo.GetRequiredFiles(datMode).ToList();
                if (datMode == DatProjectMode.LegacyPreTod) files.Add("language.dat");
                // An external installation can contain stale conversion reports.
                // Only the conversion workflow establishes a project conversion policy.
                foreach (var datFile in files) {
                    var sourcePath = Path.Combine(baseDatDirectory, datFile);
                    var destPath = Path.Combine(baseDatDir, datFile);

                    if (File.Exists(sourcePath)) {
                        File.Copy(sourcePath, destPath, true);
                    }
                }
            }

            var project = new Project() {
                Name = projectName,
                FilePath = projectFilePath,
                Guid = Guid.NewGuid(),
                DatMode = datMode,
            };

            project.InitializeDatReaderWriter();
            project.Save();
            return project;
        }

        public Project() {
        }

        private void InitializeDatReaderWriter() {
            if (Directory.Exists(BaseDatDirectory)) {
                SyncDatModeWithDisk();
                DatReaderWriter = CreateDatReaderWriter(DatAccessType.Read);
            }
            else {
                throw new DirectoryNotFoundException($"Base dat directory not found: {BaseDatDirectory}");
            }
            CustomTextures = new CustomTextureStore(ProjectDirectory);
        }

        private void SyncDatModeWithDisk() {
            if (DatProjectModeInfo.TryDetectFromDirectory(BaseDatDirectory, out var detectedMode, out _, out _)
                && !HasFilesForMode(DatMode)) {
                DatMode = detectedMode;
            }
        }

        private bool HasFilesForMode(DatProjectMode mode) {
            return DatProjectModeInfo.GetRequiredFiles(mode)
                .All(file => File.Exists(Path.Combine(BaseDatDirectory, file)));
        }

        private IDatReaderWriter CreateDatReaderWriter(DatAccessType accessType) {
            return DatMode switch {
                DatProjectMode.Retail => new DefaultDatReaderWriter(
                    BaseDatDirectory, accessType, FileCachingStrategy.OnDemand, IndexCachingStrategy.OnDemand),
                DatProjectMode.LegacyPreTod => new LegacyDatReader(BaseDatDirectory),
                _ => throw new NotSupportedException($"Unsupported DAT mode: {DatMode}"),
            };
        }

        /// <summary>
        /// Recreates read-only DAT handles after another process (or a short-lived ReadWrite connection)
        /// wrote new portal files — e.g. OBJ import into <c>client_portal.dat</c>.
        /// </summary>
        public void ReloadDatReadersAfterExternalWrite() {
            if (IsReadOnlyDatProject) {
                return;
            }

            var oldProj = DatReaderWriter;
            var oldDoc = DocumentManager?.Dats;
            var fresh = CreateDatReaderWriter(DatAccessType.Read);
            DatReaderWriter = fresh;
            if (DocumentManager != null)
                DocumentManager.Dats = fresh;
            if (!ReferenceEquals(oldProj, oldDoc)) {
                oldProj?.Dispose();
                oldDoc?.Dispose();
            }
            else {
                oldProj?.Dispose();
            }
        }

        public void Save() {
            var tmp = Path.GetTempFileName();
            try {
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, _opts));
                File.Move(tmp, FilePath, overwrite: true);
            }
            finally {
                if (File.Exists(tmp)) {
                    File.Delete(tmp);
                }
            }
        }

        /// <summary>
        /// World database connection settings for instance repositioning on export.
        /// Persisted per-project in the project JSON.
        /// </summary>
        public AceDbSettings? AceDb { get; set; }

        /// <summary>
        /// Outdoor landblock instance placements (generators/items/portals) added from the Terrain editor.
        /// Exported to landblock_instances.sql when the world database is configured.
        /// </summary>
        public List<OutdoorInstancePlacement> OutdoorInstancePlacements { get; set; } = new();

        /// <summary>
        /// Called during export to write custom textures and update Region.
        /// Set by the UI layer (TextureImportService) since image decoding requires platform deps.
        /// </summary>
        [JsonIgnore]
        public Action<IDatReaderWriter, int?>? OnExportCustomTextures { get; set; }

        /// <summary>
        /// Called after DAT export with terrain change context so the UI layer can
        /// run the instance reposition workflow asynchronously.
        /// </summary>
        [JsonIgnore]
        public Func<RepositionContext, Task>? OnExportReposition { get; set; }

        /// <summary>
        /// Called after dungeon DAT export with any dungeon documents that have
        /// InstancePlacements (generators/items/portals for landblock_instance).
        /// The UI layer can generate SQL and write dungeon_instances.sql (and optionally apply).
        /// </summary>
        [JsonIgnore]
        public Action<string, IReadOnlyList<DungeonDocument>>? OnExportDungeonInstances { get; set; }

        public bool ExportDats(string exportDirectory, int portalIteration, Action<string>? onProgress = null,
            Action<string>? onWarning = null) {
            if (!CanExportDats || DocumentManager == null)
                throw new InvalidOperationException("Open a supported DAT project before exporting.");
            if (!HasFilesForMode(DatMode))
                throw new InvalidDataException("A required project base DAT is missing.");
            if (HasTextureEdits && OnExportCustomTextures == null)
                throw new InvalidOperationException("Custom textures cannot be exported without the texture service.");

            using var batch = new DatExportBatch(exportDirectory, BaseDatDirectory);
            var documents = CollectExportDocuments();
            var afterPublish = new List<Action>();
            var success = DatMode == DatProjectMode.LegacyPreTod
                ? ExportLegacyDats(batch.Stage, documents, afterPublish, exportDirectory, onProgress)
                : ExportRetailDats(batch.Stage, documents, afterPublish, exportDirectory, portalIteration, onProgress, onWarning);
            if (!success) throw new InvalidOperationException("DAT export was not completed.");
            onProgress?.Invoke("Publishing verified DAT files...");
            batch.Publish();
            // Database updates must never run for a rejected set of DATs.
            foreach (var action in afterPublish) {
                try { action(); }
                catch (Exception e) {
                    throw new InvalidOperationException($"DAT files were exported, but instance export failed: {e.Message}", e);
                }
            }
            return true;
        }

        bool HasTextureEdits => CustomTextures.Entries.Any(e => e.Usage != CustomTextureUsage.UiRenderSurface);

        bool ExportRetailDats(string exportDirectory, Dictionary<string, BaseDocument> documents,
            List<Action> afterPublish, string destination, int portalIteration, Action<string>? onProgress,
            Action<string>? onWarning) {
            // Copy base dats from project's base directory
            var datFiles = new[] {
                "client_cell_1.dat", "client_portal.dat", "client_highres.dat", "client_local_English.dat"
            };

            onProgress?.Invoke("Copying base DAT files...");
            foreach (var datFile in datFiles) {
                var sourcePath = Path.Combine(BaseDatDirectory, datFile);
                var destPath = Path.Combine(exportDirectory, datFile);

                File.Copy(sourcePath, destPath, true);
            }

            var terrainDoc = DocumentManager.GetOrCreateDocumentAsync<TerrainDocument>("terrain").GetAwaiter().GetResult()
                ?? throw new InvalidDataException("Cannot load the terrain document.");

            // Collect all layers that are marked for export
            var exportLayers = new List<TerrainLayer>();
            if (terrainDoc.TerrainData.RootItems != null) {
                CollectExportLayers(terrainDoc.TerrainData.RootItems, exportLayers);
            }

            // No reverse -- iterate top-to-bottom for first-non-null per field
            // (CollectExportLayers already returns in tree order = top-to-bottom)

            // Identify all landblocks that need to be saved (modified in base OR any export layer)
            var modifiedLandblocks = new HashSet<ushort>(terrainDoc.TerrainData.Landblocks.Keys);
            var layerDocs = new Dictionary<string, LayerDocument>();

            foreach (var layer in exportLayers) {
                var layerDoc = DocumentManager.GetOrCreateDocumentAsync<LayerDocument>(layer.DocumentId).GetAwaiter().GetResult()
                    ?? throw new InvalidDataException($"Cannot load terrain layer {layer.Name}.");
                if (layerDoc != null) {
                    layerDocs[layer.DocumentId] = layerDoc;
                    foreach (var lbKey in layerDoc.TerrainData.Landblocks.Keys) {
                        modifiedLandblocks.Add(lbKey);
                    }
                }
            }

            bool hasDocumentExports = false;
            foreach (var (_, doc) in documents) {
                if (doc is LandblockDocument lbDoc && (lbDoc.IsDirty || lbDoc.LoadedFromProjection)) {
                    hasDocumentExports = true;
                    break;
                }
                if (doc is DungeonDocument) {
                    hasDocumentExports = true;
                    break;
                }
                if (doc is PortalDatDocument portalDoc && portalDoc.EntryCount > 0) {
                    hasDocumentExports = true;
                    break;
                }
                if (doc is LayoutDatDocument layoutDoc && layoutDoc.EntryCount > 0) {
                    hasDocumentExports = true;
                    break;
                }
            }

            bool hasCustomTextureExports = HasTextureEdits;
            if (modifiedLandblocks.Count == 0 && !hasDocumentExports && !hasCustomTextureExports
                && (portalIteration <= 0 || portalIteration == DatReaderWriter.GetIteration(DatArchive.Portal))) {
                onProgress?.Invoke("No DAT changes detected; export will keep copied DATs unchanged.");
                Console.WriteLine("[Export] No DAT changes detected; copied DATs left untouched.");
                return true;
            }

            // Patch DAT headers to prevent Chorizite's block allocator from
            // reusing in-use blocks (retail DATs use a linked-list free chain
            // but Chorizite assumes contiguous allocation).
            onProgress?.Invoke("Patching DAT free block headers...");
            foreach (var datFile in datFiles) {
                var destPath = Path.Combine(exportDirectory, datFile);
                DatExportFixer.PatchFreeBlocksBeforeExport(destPath);
            }

            using var writer = new DefaultDatReaderWriter(exportDirectory, DatAccessType.ReadWrite);
            int cellIteration = writer.GetIteration(DatArchive.Cell);
            var checksumTargets = new DatExportChecksumTargets();

            writer.RecordWritten = checksumTargets.RecordWrite;
            int baseIteration = DatReaderWriter.GetIteration(DatArchive.Portal);
            if (portalIteration <= 0) portalIteration = baseIteration;

            const int LANDBLOCK_SIZE = 81;

            onProgress?.Invoke($"Preparing {modifiedLandblocks.Count} terrain landblocks...");

            // Capture old terrain from base DATs for reposition delta calculation
            var oldTerrain = new Dictionary<ushort, TerrainEntry[]>();
            var newTerrain = new Dictionary<ushort, TerrainEntry[]>();

            foreach (var lbKey in modifiedLandblocks) {
                var baseLbId = (uint)(lbKey << 16) | 0xFFFF;
                if (DatReaderWriter.TryGet<LandBlock>(baseLbId, out var baseLb)) {
                    var entries = new TerrainEntry[LANDBLOCK_SIZE];
                    for (int i = 0; i < LANDBLOCK_SIZE; i++) {
                        entries[i] = new TerrainEntry(
                            ((TerrainInfo)baseLb.Terrain[i]).Road,
                            ((TerrainInfo)baseLb.Terrain[i]).Scenery,
                            (byte)((TerrainInfo)baseLb.Terrain[i]).Type,
                            baseLb.Height[i]);
                    }
                    oldTerrain[lbKey] = entries;
                }
            }

            // Process and save each modified landblock
            int terrainWritten = 0;
            foreach (var lbKey in modifiedLandblocks) {
                if (++terrainWritten % 1000 == 0) {
                    onProgress?.Invoke($"Writing terrain {terrainWritten} / {modifiedLandblocks.Count}...");
                }
                var lbId = (uint)(lbKey << 16) | 0xFFFF;

                var currentEntries = terrainDoc.GetLandblockInternal(lbKey);
                if (currentEntries == null)
                    throw new InvalidDataException($"Missing terrain for modified block 0x{lbKey:X4}.");

                // Apply changes from each export layer using per-field masks (top-to-bottom)
                var resolved = new byte[LANDBLOCK_SIZE];
                foreach (var layer in exportLayers) {
                    if (!layerDocs.TryGetValue(layer.DocumentId, out var layerDoc)) continue;
                    if (!layerDoc.TerrainData.Landblocks.TryGetValue(lbKey, out var sparseCells)) continue;
                    layerDoc.TerrainData.FieldMasks.TryGetValue(lbKey, out var sparseMasks);

                    foreach (var (cellIdx, cellValue) in sparseCells) {
                        byte layerMask = (sparseMasks != null && sparseMasks.TryGetValue(cellIdx, out var m))
                            ? m
                            : TerrainFieldMask.All;

                        byte unclaimed = (byte)(layerMask & ~resolved[cellIdx]);
                        if (unclaimed == 0) continue;

                        var entry = new TerrainEntry(cellValue);
                        var current = currentEntries[cellIdx];

                        currentEntries[cellIdx] = new TerrainEntry(
                            road:    (unclaimed & TerrainFieldMask.Road) != 0    ? entry.Road    : current.Road,
                            scenery: (unclaimed & TerrainFieldMask.Scenery) != 0 ? entry.Scenery : current.Scenery,
                            type:    (unclaimed & TerrainFieldMask.Type) != 0    ? entry.Type    : current.Type,
                            height:  (unclaimed & TerrainFieldMask.Height) != 0  ? entry.Height  : current.Height
                        );

                        resolved[cellIdx] |= unclaimed;
                    }
                }

                // Snapshot the composited terrain for reposition
                var snapshot = new TerrainEntry[LANDBLOCK_SIZE];
                Array.Copy(currentEntries, snapshot, LANDBLOCK_SIZE);
                newTerrain[lbKey] = snapshot;

                if (!writer.TryGet<LandBlock>(lbId, out var lb))
                    throw new InvalidDataException($"Cannot read modified block 0x{lbId:X8}.");

                for (var i = 0; i < LANDBLOCK_SIZE; i++) {
                    var entry = currentEntries[i];
                    // Preserve the four terrain bits that are not editable in ACME.
                    var packed = new TerrainInfo(lb.Terrain[i]) {
                        Road = entry.Road,
                        Scenery = entry.Scenery,
                        Type = (TerrainTextureType)entry.Type
                    };
                    lb.Terrain[i] = packed;
                    lb.Height[i] = entry.Height;
                }

                if (!writer.TrySave(lb, cellIteration))
                    throw new IOException($"Could not write terrain 0x{lbId:X8}.");
            }

            // Reposition DAT static objects (LandBlockInfo.Objects) to match new terrain heights
            float[]? repoHeightTable = null;
            if (DatReaderWriter.TryGet<Region>(0x13000000, out var repoRegion)) {
                repoHeightTable = repoRegion.LandDefs.LandHeightTable;
            }

            if (repoHeightTable != null && oldTerrain.Count > 0 && newTerrain.Count > 0) {
                onProgress?.Invoke("Repositioning DAT statics...");
                int repoCount = 0;
                foreach (var lbKey in modifiedLandblocks) {
                    if (!oldTerrain.TryGetValue(lbKey, out var oldEntries)) continue;
                    if (!newTerrain.TryGetValue(lbKey, out var newEntries2)) continue;

                    var infoId = (uint)(lbKey << 16) | 0xFFFE;
                    if (!writer.TryGet<LandBlockInfo>(infoId, out var lbi)) continue;
                    if (lbi.Objects == null || lbi.Objects.Count == 0) continue;

                    uint landblockX = (uint)(lbKey >> 8) & 0xFF;
                    uint landblockY = (uint)(lbKey & 0xFF);
                    bool anyMoved = false;

                    foreach (var stab in lbi.Objects) {
                        float localX = stab.Frame.Origin.X;
                        float localY = stab.Frame.Origin.Y;
                        if (localX < 0 || localX > 192f || localY < 0 || localY > 192f) continue;

                        float oldZ = TerrainHeightSampler.SampleHeightTriangle(
                            oldEntries, repoHeightTable, localX, localY, landblockX, landblockY);
                        float newZ = TerrainHeightSampler.SampleHeightTriangle(
                            newEntries2, repoHeightTable, localX, localY, landblockX, landblockY);

                        float delta = newZ - oldZ;
                        if (MathF.Abs(delta) < 0.01f) continue;

                        stab.Frame.Origin = new System.Numerics.Vector3(
                            stab.Frame.Origin.X,
                            stab.Frame.Origin.Y,
                            stab.Frame.Origin.Z + delta);
                        anyMoved = true;
                    }

                    if (anyMoved) {
                        if (!writer.TrySave(lbi, cellIteration))
                            throw new IOException($"Could not reposition statics in 0x{infoId:X8}.");
                        repoCount++;
                    }
                }
                onProgress?.Invoke($"Repositioned statics in {repoCount} landblocks");
            }

            onProgress?.Invoke("Writing static objects and dungeons...");

            var dungeonManifestLines = new List<string>();

            // Export static object changes from LandblockDocuments, dungeon data, and portal table edits
            // Only save dirty documents -- streamed-in but unmodified docs must not overwrite
            // the base DAT content (which may have been repositioned above).
            foreach (var (docId, doc) in documents) {
                if (doc is LandblockDocument lbDoc) {
                    if (!lbDoc.IsDirty && !lbDoc.LoadedFromProjection) continue;
                    if (!lbDoc.SaveToDats(writer, cellIteration).GetAwaiter().GetResult())
                        throw new IOException($"Could not export {docId}.");
                }
                else if (doc is DungeonDocument dungeonDoc) {
                    var validation = dungeonDoc.ValidateComprehensive();
                    int valErrors = validation.Count(v => v.Severity == DungeonDocument.ValidationSeverity.Error);
                    int valWarnings = validation.Count(v => v.Severity == DungeonDocument.ValidationSeverity.Warning);
                    var fingerprint = BuildDungeonFingerprint(dungeonDoc);

                    onProgress?.Invoke(
                        $"Exporting {docId}: cells={dungeonDoc.Cells.Count}, validation={valErrors} error(s)/{valWarnings} warning(s)");
                    Console.WriteLine(
                        $"[Export] Dungeon {docId}: path={exportDirectory}, validation={valErrors} error(s), {valWarnings} warning(s), {fingerprint}");

                    if (valErrors > 0)
                        throw new InvalidDataException($"{docId} failed validation. " + string.Join(" ",
                            validation.Where(v => v.Severity == DungeonDocument.ValidationSeverity.Error).Take(3)));
                    if (!dungeonDoc.SaveToDats(writer, cellIteration).GetAwaiter().GetResult())
                        throw new IOException($"Could not export {docId}.");
                    dungeonManifestLines.Add($"{docId}: {fingerprint}; validationErrors={valErrors}; validationWarnings={valWarnings}");
                    dungeonManifestLines.Add($"{docId}.teleloc_center_cell={BuildCenteredTeleportLine(dungeonDoc, writer)}");
                }
                else if (doc is PortalDatDocument portalDoc) {
                    if (!portalDoc.SaveToDats(writer, portalIteration).GetAwaiter().GetResult())
                        throw new InvalidDataException($"Cannot export portal changes in {docId}.");
                }
                else if (doc is LayoutDatDocument layoutDoc) {
                    if (!layoutDoc.SaveToDats(writer, writer.GetIteration(DatArchive.Local)).GetAwaiter().GetResult())
                        throw new InvalidDataException($"Cannot export layout changes in {docId}.");
                }
            }

            // Dungeon instance placements (generators/items/portals) for the world database
            var dungeonsWithPlacements = new List<DungeonDocument>();
            foreach (var (_, doc) in documents) {
                if (doc is DungeonDocument dng && dng.InstancePlacements.Count > 0)
                    dungeonsWithPlacements.Add(dng);
            }
            if (dungeonsWithPlacements.Count > 0)
                afterPublish.Add(() => OnExportDungeonInstances?.Invoke(destination, dungeonsWithPlacements));

            var exportManifestPath = Path.Combine(exportDirectory, "worldbuilder_export_manifest.txt");
            if (dungeonManifestLines.Count > 0) {
                var manifest = new StringBuilder();
                manifest.AppendLine($"export_utc={DateTime.UtcNow:O}");
                manifest.AppendLine($"export_dir={destination}");
                manifest.AppendLine($"portal_iteration={portalIteration}");
                foreach (var line in dungeonManifestLines)
                    manifest.AppendLine(line);
                File.WriteAllText(exportManifestPath, manifest.ToString());
                onProgress?.Invoke($"Wrote export manifest: {exportManifestPath}");
                Console.WriteLine($"[Export] Wrote manifest: {exportManifestPath}");
            }

            onProgress?.Invoke("Writing custom textures...");

            // Write custom imported textures and update Region for terrain replacements
            try {
                OnExportCustomTextures?.Invoke(writer, portalIteration);
            }
            catch (Exception ex) {
                throw new InvalidOperationException($"Custom texture export failed: {ex.Message}", ex);
            }

            if (portalIteration != baseIteration) writer.SetIteration(DatArchive.Portal, portalIteration);
            writer.Flush();

            onProgress?.Invoke("Running instance reposition...");

            // Instance reposition: build context and invoke hook if wired
            if (OnExportReposition != null && oldTerrain.Count > 0 && newTerrain.Count > 0) {
                float[]? heightTable = null;
                if (DatReaderWriter.TryGet<Region>(0x13000000, out var region)) {
                    heightTable = region.LandDefs.LandHeightTable;
                }

                if (heightTable != null) {
                    var ctx = new RepositionContext {
                        ModifiedLandblocks = modifiedLandblocks.ToArray(),
                        OldTerrain = oldTerrain,
                        NewTerrain = newTerrain,
                        LandHeightTable = heightTable,
                        ExportDirectory = destination
                    };
                    afterPublish.Add(() => OnExportReposition(ctx).GetAwaiter().GetResult());
                }
            }

            writer.Dispose();

            // Fix B-tree leaf node branch sentinels: Chorizite writes 0xCDCDCDCD
            // for unused slots but loaders expect 0x00000000 to identify leaf nodes.
            onProgress?.Invoke("Fixing DAT B-tree leaf nodes...");
            foreach (var datFile in datFiles) {
                var destPath = Path.Combine(exportDirectory, datFile);
                DatExportFixer.FixLeafBranchSentinels(destPath);
            }

            string conversionManifestPath = Path.Combine(BaseDatDirectory, "worldbuilder_legacy_conversion_manifest.txt");
            string exportConversionManifestPath = Path.Combine(exportDirectory, "worldbuilder_legacy_conversion_manifest.txt");
            if (File.Exists(conversionManifestPath)
                && !string.Equals(
                    Path.GetFullPath(conversionManifestPath),
                    Path.GetFullPath(exportConversionManifestPath),
                    StringComparison.OrdinalIgnoreCase)) {
                File.Copy(conversionManifestPath, exportConversionManifestPath, overwrite: true);
            }

            LegacyDatExportPolicy clientPolicy = LegacyDatExportManifest.TryLoadPolicyFromJson(exportDirectory, out var manifestPolicy)
                ? manifestPolicy
                : LegacyDatExportManifest.TryLoadPolicy(exportDirectory, out var presetPolicy)
                    ? presetPolicy
                    : LegacyDatExportManifest.TryLoadPolicyFromJson(BaseDatDirectory, out var baseManifestPolicy)
                        ? baseManifestPolicy
                        : LegacyDatExportManifest.TryLoadPolicy(BaseDatDirectory, out var basePresetPolicy)
                            ? basePresetPolicy
                            : LegacyDatExportPolicy.FromPreset(LegacyDatExportPreset.HalfDm);

            string? retailSeedDirectory = LegacyDatExportManifest.TryLoadRetailSeedDirectory(exportDirectory)
                ?? LegacyDatExportManifest.TryLoadRetailSeedDirectory(BaseDatDirectory);
            if (retailSeedDirectory == null && Directory.Exists(BaseDatDirectory)
                && File.Exists(Path.Combine(BaseDatDirectory, "client_portal.dat"))) {
                retailSeedDirectory = BaseDatDirectory;
            }

            string? legacyDatDirectory = LegacyDatExportManifest.TryLoadLegacyDatDirectory(exportDirectory)
                ?? LegacyDatExportManifest.TryLoadLegacyDatDirectory(BaseDatDirectory);

            bool runFullDmFinalize = !string.IsNullOrWhiteSpace(legacyDatDirectory)
                && !string.IsNullOrWhiteSpace(retailSeedDirectory)
                && LegacyDatMergeRuleResolver.UsesRetailPortalOverlayDeploy(clientPolicy)
                && LegacyDatMergeRuleResolver.ShouldEnsureRegionTerrainPortalAssets(clientPolicy);

            bool converted = File.Exists(conversionManifestPath);
            if (!converted) {
                // Native EOR exports are not DM overlays. Do not reapply legacy
                // UI, shell or catalog policies to an ordinary retail project.
                foreach (var datFile in datFiles) {
                    var path = Path.Combine(exportDirectory, datFile);
                    LegacyDatClientExportFixer.SyncHeaderFileSize(path);
                    LegacyDatClientExportFixer.WriteNativeNoOpTransaction(path);
                }
            }
            else if (runFullDmFinalize) {
                onProgress?.Invoke("Finalizing Full DM client DATs (portal overlay, terrain textures, CharGen)...");
                LegacyDatClientDatRepair.Repair(
                    exportDirectory,
                    retailSeedDirectory!,
                    clientPolicy,
                    legacyDatDirectory,
                    onProgress);
            }
            else {
                LegacyDatClientDatRepair.ReapplyLocalUiOverrides(
                    exportDirectory,
                    clientPolicy,
                    legacyDatDirectory,
                    onProgress);
                onProgress?.Invoke("Finalizing client DATs for retail client init (journals, headers, portal catalog)...");
                LegacyDatClientExportFixer.CompleteClientExport(
                    exportDirectory,
                    clientPolicy,
                    onProgress,
                    retailSeedDirectory ?? exportDirectory);
            }

            onProgress?.Invoke("Validating retail client load requirements...");
            var clientValidation = RetailClientDatExportValidator.Validate(
                exportDirectory,
                new RetailClientDatExportValidator.Options {
                    ProjectSource = converted ? null : DatReaderWriter,
                    ExportPolicy = converted ? clientPolicy : null,
                    RetailSeedDirectory = retailSeedDirectory,
                    RequireOverlayPortalRoot =
                        converted && LegacyDatMergeRuleResolver.ShouldRequireOverlayPortalRoot(clientPolicy),
                });

            foreach (string error in clientValidation.Errors) {
                Console.WriteLine($"[Export] CLIENT DAT ERROR: {error}");
            }

            foreach (string warning in clientValidation.Warnings) {
                Console.WriteLine($"[Export] CLIENT DAT WARN: {warning}");
            }

            if (!clientValidation.IsValid) {
                throw new InvalidOperationException(
                    "Export failed retail client DAT validation. Do not point the game client at this folder until repaired."
                    + System.Environment.NewLine
                    + string.Join(System.Environment.NewLine, clientValidation.Errors));
            }

            onProgress?.Invoke("Validating export checksums...");
            var checksumReport = DatExportChecksumValidator.ValidateExportDirectory(exportDirectory, checksumTargets);
            if (checksumReport.WarningCount > 0)
                throw new InvalidDataException("Export verification failed. " + string.Join(" ",
                    checksumReport.Lines.Where(l => l.StartsWith("WARN:", StringComparison.Ordinal)).Take(5)));

            int missingStarts = clientValidation.InheritedMissingSpawnCells.Count;
            if (File.Exists(exportManifestPath) || checksumReport.Lines.Count > 0 || missingStarts > 0) {
                var manifest = new StringBuilder();
                if (File.Exists(exportManifestPath))
                    manifest.Append(File.ReadAllText(exportManifestPath));
                if (!manifest.ToString().EndsWith('\n'))
                    manifest.AppendLine();
                if (missingStarts > 0) {
                    manifest.AppendLine("[client_warnings]");
                    foreach (string warning in clientValidation.Warnings)
                        manifest.AppendLine(warning);
                }
                manifest.AppendLine("[checksum_validation]");
                foreach (var line in checksumReport.Lines)
                    manifest.AppendLine(line);
                File.WriteAllText(exportManifestPath, manifest.ToString());
                onProgress?.Invoke($"Updated export manifest with checksum results");
            }

            if (missingStarts > 0) {
                onWarning?.Invoke($"The original DATs were already missing {missingStarts} dungeon starting location(s). "
                    + "Characters using these starts may fail to enter the world. Check worldbuilder_export_manifest.txt for cell IDs before deploying.");
            }
            return true;
        }

        bool ExportLegacyDats(string exportDirectory, Dictionary<string, BaseDocument> documents,
            List<Action> afterPublish, string destination, Action<string>? onProgress) {
            onProgress?.Invoke("Copying legacy cell.dat and portal.dat...");
            foreach (string datFile in new[] { "cell.dat", "portal.dat", "language.dat" }) {
                string sourcePath = Path.Combine(BaseDatDirectory, datFile);
                if (!File.Exists(sourcePath)) {
                    if (datFile == "language.dat") {
                        continue;
                    }

                    throw new FileNotFoundException($"Legacy export requires {datFile} in the project base DAT folder.", sourcePath);
                }

                File.Copy(sourcePath, Path.Combine(exportDirectory, datFile), overwrite: true);
            }

            var terrainDoc = DocumentManager.GetOrCreateDocumentAsync<TerrainDocument>("terrain").GetAwaiter().GetResult()
                ?? throw new InvalidDataException("Cannot load the terrain document.");
            var exportLayers = new List<TerrainLayer>();
            if (terrainDoc.TerrainData.RootItems != null) {
                CollectExportLayers(terrainDoc.TerrainData.RootItems, exportLayers);
            }

            var modifiedLandblocks = new HashSet<ushort>(terrainDoc.TerrainData.Landblocks.Keys);
            var layerDocs = new Dictionary<string, LayerDocument>();
            foreach (var layer in exportLayers) {
                var layerDoc = DocumentManager.GetOrCreateDocumentAsync<LayerDocument>(layer.DocumentId).GetAwaiter().GetResult()
                    ?? throw new InvalidDataException($"Cannot load terrain layer {layer.Name}.");
                if (layerDoc == null) {
                    continue;
                }

                layerDocs[layer.DocumentId] = layerDoc;
                foreach (var lbKey in layerDoc.TerrainData.Landblocks.Keys) {
                    modifiedLandblocks.Add(lbKey);
                }
            }

            bool hasDocumentExports = false;
            foreach (var (_, doc) in documents) {
                if (doc is LandblockDocument lbDoc && (lbDoc.IsDirty || lbDoc.LoadedFromProjection)) {
                    hasDocumentExports = true;
                    break;
                }

                if (doc is DungeonDocument or PortalDatDocument { EntryCount: > 0 } or LayoutDatDocument { EntryCount: > 0 }) {
                    hasDocumentExports = true;
                    break;
                }
            }

            bool hasCustomTextureExports = HasTextureEdits;
            if (modifiedLandblocks.Count == 0 && !hasDocumentExports && !hasCustomTextureExports) {
                onProgress?.Invoke("No DAT changes detected; copied legacy DATs left unchanged.");
                return true;
            }

            const int landblockSize = 81;
            onProgress?.Invoke($"Preparing {modifiedLandblocks.Count} terrain landblocks...");
            var oldTerrain = new Dictionary<ushort, TerrainEntry[]>();
            var newTerrain = new Dictionary<ushort, TerrainEntry[]>();
            foreach (var lbKey in modifiedLandblocks) {
                uint baseLbId = (uint)(lbKey << 16) | 0xFFFF;
                if (!DatReaderWriter.TryGet<LandBlock>(baseLbId, out var baseLb)) {
                    continue;
                }

                var entries = new TerrainEntry[landblockSize];
                for (int i = 0; i < landblockSize; i++) {
                    entries[i] = new TerrainEntry(
                        ((TerrainInfo)baseLb.Terrain[i]).Road,
                        ((TerrainInfo)baseLb.Terrain[i]).Scenery,
                        (byte)((TerrainInfo)baseLb.Terrain[i]).Type,
                        baseLb.Height[i]);
                }

                oldTerrain[lbKey] = entries;
            }

            using var writer = new LegacyDatSameSizeWriter(exportDirectory);
            int terrainWritten = 0;
            foreach (var lbKey in modifiedLandblocks) {
                if (++terrainWritten % 1000 == 0) {
                    onProgress?.Invoke($"Writing terrain {terrainWritten} / {modifiedLandblocks.Count}...");
                }

                uint lbId = (uint)(lbKey << 16) | 0xFFFF;
                var currentEntries = terrainDoc.GetLandblockInternal(lbKey);
                if (currentEntries == null || !writer.TryGet<LandBlock>(lbId, out var lb))
                    throw new InvalidDataException($"Cannot read modified block 0x{lbId:X8}.");

                var resolved = new byte[landblockSize];
                foreach (var layer in exportLayers) {
                    if (!layerDocs.TryGetValue(layer.DocumentId, out var layerDoc)) {
                        continue;
                    }

                    if (!layerDoc.TerrainData.Landblocks.TryGetValue(lbKey, out var sparseCells)) {
                        continue;
                    }

                    layerDoc.TerrainData.FieldMasks.TryGetValue(lbKey, out var sparseMasks);
                    foreach (var (cellIdx, cellValue) in sparseCells) {
                        byte layerMask = sparseMasks != null && sparseMasks.TryGetValue(cellIdx, out var mask)
                            ? mask
                            : TerrainFieldMask.All;
                        byte unclaimed = (byte)(layerMask & ~resolved[cellIdx]);
                        if (unclaimed == 0) {
                            continue;
                        }

                        var entry = new TerrainEntry(cellValue);
                        var current = currentEntries[cellIdx];
                        currentEntries[cellIdx] = new TerrainEntry(
                            road: (unclaimed & TerrainFieldMask.Road) != 0 ? entry.Road : current.Road,
                            scenery: (unclaimed & TerrainFieldMask.Scenery) != 0 ? entry.Scenery : current.Scenery,
                            type: (unclaimed & TerrainFieldMask.Type) != 0 ? entry.Type : current.Type,
                            height: (unclaimed & TerrainFieldMask.Height) != 0 ? entry.Height : current.Height);
                        resolved[cellIdx] |= unclaimed;
                    }
                }

                var snapshot = new TerrainEntry[landblockSize];
                Array.Copy(currentEntries, snapshot, landblockSize);
                newTerrain[lbKey] = snapshot;
                for (int i = 0; i < landblockSize; i++) {
                    var entry = currentEntries[i];
                    // Preserve the four terrain bits that are not editable in ACME.
                    var packed = new TerrainInfo(lb.Terrain[i]) {
                        Road = entry.Road,
                        Scenery = entry.Scenery,
                        Type = (TerrainTextureType)entry.Type,
                    };
                    lb.Terrain[i] = packed;
                    lb.Height[i] = entry.Height;
                }

                if (!writer.TrySaveLandblock(lb)) {
                    throw new InvalidOperationException(LastLegacyFailure(writer, $"LandBlock 0x{lbId:X8} was not written."));
                }
            }

            float[]? repoHeightTable = null;
            if (DatReaderWriter.TryGet<Region>(0x13000000, out var repoRegion)) {
                repoHeightTable = repoRegion.LandDefs.LandHeightTable;
            }

            if (repoHeightTable != null && oldTerrain.Count > 0 && newTerrain.Count > 0) {
                onProgress?.Invoke("Repositioning DAT statics...");
                int repoCount = 0;
                foreach (var lbKey in modifiedLandblocks) {
                    if (!oldTerrain.TryGetValue(lbKey, out var oldEntries)
                        || !newTerrain.TryGetValue(lbKey, out var newEntries)) {
                        continue;
                    }

                    uint infoId = (uint)(lbKey << 16) | 0xFFFE;
                    if (!writer.TryGet<LandBlockInfo>(infoId, out var lbi) || lbi.Objects == null || lbi.Objects.Count == 0) {
                        continue;
                    }

                    uint landblockX = (uint)(lbKey >> 8) & 0xFF;
                    uint landblockY = (uint)(lbKey & 0xFF);
                    bool anyMoved = false;
                    foreach (var stab in lbi.Objects) {
                        float localX = stab.Frame.Origin.X;
                        float localY = stab.Frame.Origin.Y;
                        if (localX < 0 || localX > 192f || localY < 0 || localY > 192f) {
                            continue;
                        }

                        float oldZ = TerrainHeightSampler.SampleHeightTriangle(
                            oldEntries, repoHeightTable, localX, localY, landblockX, landblockY);
                        float newZ = TerrainHeightSampler.SampleHeightTriangle(
                            newEntries, repoHeightTable, localX, localY, landblockX, landblockY);
                        float delta = newZ - oldZ;
                        if (MathF.Abs(delta) < 0.01f) {
                            continue;
                        }

                        stab.Frame.Origin = new Vector3(stab.Frame.Origin.X, stab.Frame.Origin.Y, stab.Frame.Origin.Z + delta);
                        anyMoved = true;
                    }

                    if (!anyMoved) {
                        continue;
                    }

                    if (!writer.TrySave(lbi))
                        throw new IOException(LastLegacyFailure(writer, $"Could not reposition statics in 0x{infoId:X8}."));
                    repoCount++;
                }
                onProgress?.Invoke($"Repositioned statics in {repoCount} landblocks");
            }

            onProgress?.Invoke("Writing static objects, dungeons, and portal edits...");
            foreach (var (docId, doc) in documents) {
                if (doc is LandblockDocument lbDoc) {
                    if (!lbDoc.IsDirty && !lbDoc.LoadedFromProjection) {
                        continue;
                    }

                    if (!lbDoc.SaveToDats(writer).GetAwaiter().GetResult()) {
                        throw new InvalidOperationException(LastLegacyFailure(writer, $"Landblock {docId} was not written."));
                    }
                }
                else if (doc is DungeonDocument dungeonDoc) {
                    onProgress?.Invoke($"Exporting {docId} into cell.dat...");
                    if (!dungeonDoc.SaveToDats(writer).GetAwaiter().GetResult()) {
                        throw new InvalidOperationException(LastLegacyFailure(writer, $"Dungeon {docId} was not written into cell.dat."));
                    }
                }
                else if (doc is PortalDatDocument portalDoc) {
                    if (!portalDoc.SaveToDats(writer).GetAwaiter().GetResult()) {
                        throw new InvalidOperationException(LastLegacyFailure(writer, "Portal edits were not written into portal.dat."));
                    }

                    foreach (var (fileId, bytes) in portalDoc.GetLegacyPortalFiles()) {
                        if (!writer.TryWriteFileBytes(DatArchive.Portal, fileId, bytes)) {
                            throw new InvalidOperationException(LastLegacyFailure(writer, $"Portal image 0x{fileId:X8} was not written."));
                        }
                    }
                }
                else if (doc is LayoutDatDocument layoutDoc) {
                    if (layoutDoc.EntryCount > 0 && !layoutDoc.SaveToDats(writer).GetAwaiter().GetResult())
                        throw new InvalidDataException($"Cannot export layout changes in {docId}.");
                }
            }

            onProgress?.Invoke("Writing custom textures...");
            try {
                OnExportCustomTextures?.Invoke(writer, null);
            }
            catch (Exception ex) {
                throw new InvalidOperationException($"Legacy texture export failed. Changes were not committed. {ex.Message}", ex);
            }

            if (writer.Failures.Count > 0) {
                throw new InvalidOperationException(
                    "Legacy export could not write every change into cell.dat and portal.dat."
                    + System.Environment.NewLine
                    + string.Join(System.Environment.NewLine, writer.Failures));
            }

            onProgress?.Invoke("Committing cell and portal records...");
            writer.Flush();

            var dungeonsWithPlacements = new List<DungeonDocument>();
            foreach (var (_, doc) in documents) {
                if (doc is DungeonDocument dungeon && dungeon.InstancePlacements.Count > 0) {
                    dungeonsWithPlacements.Add(dungeon);
                }
            }

            if (dungeonsWithPlacements.Count > 0) {
                afterPublish.Add(() => OnExportDungeonInstances?.Invoke(destination, dungeonsWithPlacements));
            }

            if (OnExportReposition != null && oldTerrain.Count > 0 && newTerrain.Count > 0 && repoHeightTable != null) {
                onProgress?.Invoke("Running instance reposition...");
                var ctx = new RepositionContext {
                    ModifiedLandblocks = modifiedLandblocks.ToArray(),
                    OldTerrain = oldTerrain,
                    NewTerrain = newTerrain,
                    LandHeightTable = repoHeightTable,
                    ExportDirectory = destination,
                };
                afterPublish.Add(() => OnExportReposition(ctx).GetAwaiter().GetResult());
            }

            onProgress?.Invoke("Legacy cell and portal records saved.");
            return true;
        }

        static string LastLegacyFailure(LegacyDatSameSizeWriter writer, string fallback) =>
            writer.Failures.Count == 0 ? fallback : writer.Failures[^1];

        // Closed editors still have project changes. Build a separate export
        // set without reopening thousands of streamed documents in the UI.
        Dictionary<string, BaseDocument> CollectExportDocuments() {
            var storage = DocumentManager.DocumentStorageService;
            var documents = DocumentManager.ActiveDocs.ToDictionary(kv => kv.Key, kv => kv.Value);
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            foreach (var prefix in new[] { "landblock_", "dungeon_", PortalDatDocument.DocumentId, LayoutDatDocument.DocumentId }) {
                foreach (var id in storage.GetDocumentIdsByPrefixAsync(prefix).GetAwaiter().GetResult()) {
                    if (documents.ContainsKey(id) || !id.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    BaseDocument? doc = id switch {
                        PortalDatDocument.DocumentId => new PortalDatDocument(log),
                        LayoutDatDocument.DocumentId => new LayoutDatDocument(log),
                        _ when TryParseLandblockDocId(id, out _) => new LandblockDocument(log),
                        _ when id.StartsWith("dungeon_", StringComparison.Ordinal) &&
                            ushort.TryParse(id.AsSpan(8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) => new DungeonDocument(log),
                        _ => null
                    };
                    if (doc == null) continue;
                    var saved = storage.GetDocumentAsync(id).GetAwaiter().GetResult();
                    doc.Id = id;
                    if (saved == null || saved.Type != doc.Type || !doc.LoadFromProjection(saved.Data))
                        throw new InvalidDataException($"Cannot load saved document {id} for export.");
                    documents.Add(id, doc);
                }
            }

            foreach (var (id, doc) in documents.ToArray()) {
                if (doc is not (LandblockDocument or DungeonDocument)) continue;
                if (doc is DungeonDocument dungeon && dungeon.Cells.Count > 0 &&
                    !id.Equals($"dungeon_{dungeon.LandblockKey:X4}", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Dungeon destination does not match the document {id}.");
                // Simply visiting an area creates a projection. Do not re-encode
                // base data or undo terrain repositioning for those visits.
                if (doc is DungeonDocument { Cells.Count: 0, InstancePlacements.Count: 0 }
                    || doc is LandblockDocument { IsDirty: false, LoadedFromProjection: false }) {
                    documents.Remove(id);
                    continue;
                }
                using BaseDocument original = doc is LandblockDocument ? new LandblockDocument(log) : new DungeonDocument(log);
                original.Id = id;
                if (!DocumentManager.SkipDatStatics && original.InitAsync(DatReaderWriter, DocumentManager).GetAwaiter().GetResult()
                    && original.SaveToProjection().AsSpan().SequenceEqual(doc.SaveToProjection()))
                    documents.Remove(id);
            }
            return documents;
        }

        private static string BuildDungeonFingerprint(DungeonDocument doc) {
            int cellCount = doc.Cells.Count;
            if (cellCount == 0) return "empty";

            var first = doc.Cells.OrderBy(c => c.CellNumber).First();
            float minZ = doc.Cells.Min(c => c.Origin.Z);
            float maxZ = doc.Cells.Max(c => c.Origin.Z);
            int linkedPortals = doc.Cells.Sum(c => c.CellPortals.Count(p => p.OtherCellId != 0 && p.OtherCellId != 0xFFFF));
            int staticCount = doc.Cells.Sum(c => c.StaticObjects.Count);

            return
                $"lb=0x{doc.LandblockKey:X4}, cells={cellCount}, firstCell=0x{first.CellNumber:X4}," +
                $" firstEnv=0x{first.EnvironmentId:X4}, firstPos=({first.Origin.X:F3},{first.Origin.Y:F3},{first.Origin.Z:F3})," +
                $" zRange=[{minZ:F3},{maxZ:F3}], linkedPortals={linkedPortals}, statics={staticCount}";
        }

        private static string BuildCenteredTeleportLine(DungeonDocument doc, IDatReaderWriter dats) {
            if (doc.Cells.Count == 0) return "N/A";

            // Pick the cell closest to the dungeon's center of mass, then use that
            // cell's floor centroid as a safe in-dungeon teleport target.
            var center = new Vector3(
                doc.Cells.Average(c => c.Origin.X),
                doc.Cells.Average(c => c.Origin.Y),
                doc.Cells.Average(c => c.Origin.Z));

            var anchor = doc.Cells
                .OrderBy(c => Vector3.DistanceSquared(c.Origin, center))
                .ThenBy(c => c.CellNumber)
                .First();

            var pos = ComputeCellFloorCentroid(anchor, dats);
            uint cellId = ((uint)doc.LandblockKey << 16) | anchor.CellNumber;

            return string.Format(
                CultureInfo.InvariantCulture,
                "0x{0:X8} [{1:F6} {2:F6} {3:F6}] 1.000000 0.000000 0.000000 0.000000",
                cellId,
                pos.X,
                pos.Y,
                pos.Z);
        }

        private static Vector3 ComputeCellFloorCentroid(DungeonCellData cell, IDatReaderWriter dats) {
            uint envFileId = (uint)(cell.EnvironmentId | 0x0D000000);
            if (!dats.TryGet<Acme.Dat.Environment>(envFileId, out var env))
                return cell.Origin;
            if (!env.Cells.TryGetValue(cell.CellStructure, out var cs))
                return cell.Origin;
            if (cs.VertexArray?.Vertices == null || cs.VertexArray.Vertices.Count == 0)
                return cell.Origin;

            var rot = cell.Orientation;
            if (rot.LengthSquared() < 0.01f) rot = Quaternion.Identity;
            rot = Quaternion.Normalize(rot);

            float minZ = float.MaxValue;
            var centroid = Vector3.Zero;
            int count = 0;

            foreach (var vtx in cs.VertexArray.Vertices.Values) {
                var worldPos = cell.Origin + Vector3.Transform(vtx.Origin, rot);
                centroid += worldPos;
                if (worldPos.Z < minZ) minZ = worldPos.Z;
                count++;
            }

            if (count == 0) return cell.Origin;
            centroid /= count;
            centroid.Z = minZ + 0.005f;
            return centroid;
        }

        private static bool TryParseLandblockDocId(string docId, out ushort lbKey) {
            lbKey = 0;
            if (!docId.StartsWith("landblock_", StringComparison.OrdinalIgnoreCase))
                return false;
            return ushort.TryParse(
                docId.AsSpan("landblock_".Length),
                System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture,
                out lbKey);
        }

        private void CollectExportLayers(IEnumerable<TerrainLayerBase> items, List<TerrainLayer> result) {
            foreach (var item in items) {
                if (!item.IsExport) continue;

                if (item is TerrainLayerGroup group) {
                    CollectExportLayers(group.Children, result);
                }
                else if (item is TerrainLayer layer) {
                    result.Add(layer);
                }
            }
        }

        public void Dispose() {
            DatReaderWriter?.Dispose();
        }
    }
}
