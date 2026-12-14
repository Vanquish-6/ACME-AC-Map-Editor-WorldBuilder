using Acme.Dat;
using System.Diagnostics.CodeAnalysis;

namespace WorldBuilder.Shared.Lib {
    public class DefaultDatReaderWriter : IDatReaderWriter {
        private readonly object _lock = new();
        private readonly AethDatNative _native;
        private readonly bool _canWrite;
        private readonly FileCachingStrategy _fileCaching;
        private readonly Dictionary<DatArchive, uint[]> _idCache = new();
        private readonly Dictionary<DatArchive, IReadOnlyDictionary<uint, LegacyDatFileEntry>> _readOnlyCatalogs = new();
        private readonly Dictionary<DatArchive, Dictionary<uint, DatRecordTemplate>> _pendingTemplates = new();
        private readonly Dictionary<(Type Type, uint Id), object> _recordCache = new();
        private readonly LinkedList<(Type Type, uint Id)> _envLruOrder = new();
        private readonly Dictionary<(Type Type, uint Id), LinkedListNode<(Type Type, uint Id)>> _envLruNodes = new();
        private readonly DatArchive _primaryArchive;
        private readonly string? _isolatedSource;
        private readonly bool _filePath;
        private readonly DateTime _sourceStamp;
        private bool _modified;
        private bool _disposed;

        /// <summary>
        /// Environments are large (every CellStruct). Catalog scans must not pin thousands of them.
        /// </summary>
        internal const int MaxCachedEnvironments = 96;

        public DatProjectMode Mode { get; }
        public bool CanWrite => _canWrite;
        public string CacheNamespace { get; }
        public string DatDirectory { get; }
        public DatArchive PrimaryArchive => _primaryArchive;
        public DatCatalogTree Tree => new DatArchiveSession(this, _primaryArchive).Tree;
        public DatIterationInfo Iteration => new DatArchiveSession(this, _primaryArchive).Iteration;

        public DefaultDatReaderWriter(string datPath, DatAccessType accessType)
            : this(datPath, accessType, FileCachingStrategy.OnDemand, IndexCachingStrategy.OnDemand) {
        }

        public DefaultDatReaderWriter(string datPath, DatAccessType accessType,
            FileCachingStrategy fileCaching, IndexCachingStrategy indexCaching)
            : this(datPath, accessType, fileCaching, indexCaching, DatDirectoryLayout.ArchiveFromPath(datPath)) {
        }

        public DefaultDatReaderWriter(string datPath, DatAccessType accessType, DatArchive primaryArchive)
            : this(datPath, accessType, FileCachingStrategy.OnDemand, IndexCachingStrategy.OnDemand, primaryArchive) {
        }

        protected DefaultDatReaderWriter(
            string datPath,
            DatAccessType accessType,
            FileCachingStrategy fileCaching,
            IndexCachingStrategy indexCaching,
            DatArchive primaryArchive) {
            _fileCaching = fileCaching;
            _ = indexCaching;
            _primaryArchive = primaryArchive;
            _canWrite = accessType == DatAccessType.ReadWrite;
            string path = Path.GetFullPath(datPath);
            _filePath = File.Exists(path);
            DatDirectory = DatDirectoryLayout.Isolate(path, DatDirectoryLayout.RetailFileName(primaryArchive), out bool temporary);
            if (temporary) {
                _isolatedSource = path;
                _sourceStamp = File.GetLastWriteTimeUtc(path);
            }
            try {
                Mode = DetectMode(DatDirectory);
                if (_canWrite && Mode == DatProjectMode.Retail)
                    SyncRetailClientDatHeaderSizes(DatDirectory);
                CacheNamespace = DatCacheNamespace.FromDatDirectory(DatDirectory, Mode);
                _native = new AethDatNative(DatDirectory, _canWrite);
            }
            catch {
                if (_isolatedSource != null) CleanUpTemporaryArchive();
                throw;
            }
        }

        public static DefaultDatReaderWriter CreateEmpty(string datPath) {
            var native = AethDatNative.Create(datPath);
            native.Dispose();
            return new DefaultDatReaderWriter(datPath, DatAccessType.ReadWrite);
        }

        // Set only during staged project exports. Observe raw, typed and
        // texture writes at the common boundary so the final bytes can be
        // checked after native flush, journal updates and any conversion.
        internal Action<DatArchive, uint, byte[]>? RecordWritten { get; set; }

        public bool ContainsFile(DatArchive archive, uint id) {
            lock (_lock) {
                try {
                    return _native.ContainsFile(archive, id);
                }
                catch (IOException ex) when (IsOptionalArchiveClosed(ex)) {
                    return false;
                }
            }
        }

        public uint[] ListFileIds(DatArchive archive) {
            lock (_lock) {
                if (!_idCache.TryGetValue(archive, out var ids)) {
                    try {
                        ids = _native.ListFileIds(archive);
                    }
                    catch (IOException ex) when (IsOptionalArchiveClosed(ex)) {
                        ids = Array.Empty<uint>();
                    }
                    _idCache[archive] = ids;
                }
                return ids;
            }
        }

        public bool TryGetFileBytes(DatArchive archive, uint id, out byte[]? bytes) {
            lock (_lock) return TryGetFileBytesUnlocked(archive, id, out bytes);
        }

        bool TryGetFileBytesUnlocked(DatArchive archive, uint id, out byte[]? bytes) {
            try {
                return _native.TryGetFileBytes(archive, id, out bytes);
            }
            catch (IOException ex) when (IsOptionalArchiveClosed(ex)) {
                bytes = null;
                return false;
            }
        }

        /// <summary>
        /// Conversion utilities can also open just one archive, such as client_local.
        /// The native library reports those missing archives as "kind N is not open".
        /// </summary>
        static bool IsOptionalArchiveClosed(IOException ex) =>
            ex.Message.Contains("kind 0 is not open", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("kind 1 is not open", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("kind 2 is not open", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("kind 3 is not open", StringComparison.OrdinalIgnoreCase);

        public bool TryGetFileBytes(DatArchive archive, uint id, out byte[]? bytes, bool autoDecompress) {
            _ = autoDecompress;
            return TryGetFileBytes(archive, id, out bytes);
        }

        public bool TryGetFileBytes(uint id, out byte[]? bytes, bool autoDecompress = false) =>
            _filePath ? TryGetFileBytes(_primaryArchive, id, out bytes) : DatByteAccess.Read(this, id, out bytes);

        public bool TryWriteFileBytes(DatArchive archive, uint id, byte[] bytes, int iteration = 0) {
            lock (_lock) {
                if (!_canWrite) return false;
                _native.WriteFileBytes(archive, id, bytes, iteration);
                RecordWritten?.Invoke(archive, id, bytes);
                _modified = true;
                _idCache.Remove(archive);
                InvalidateRecordCache(id);
                return true;
            }
        }

        internal bool TryWriteWithTemplate(DatArchive archive, uint id, byte[] bytes, DatBTreeFile template) {
            lock (_lock) {
                if (!TryWriteFileBytes(archive, id, bytes, template.Iteration)) return false;
                StageTemplate(archive, id, template);
                return true;
            }
        }

        private void StageTemplate(DatArchive archive, uint id, DatBTreeFile template) {
            if (!_pendingTemplates.TryGetValue(archive, out var rows)) _pendingTemplates[archive] = rows = new();
            rows[id] = new DatRecordTemplate(template.Version, template.Flags, template.Date);
        }

        private LegacyDatDatabase OpenCatalog(DatArchive archive, uint? id, bool patch = false) =>
            LegacyDatDatabase.OpenRetailCatalog(Path.Combine(DatDirectory, DatDirectoryLayout.RetailFileName(archive)),
                archive == DatArchive.Cell, id, patch);

        internal IReadOnlyDictionary<uint, LegacyDatFileEntry> ReadCatalog(DatArchive archive, uint? id = null) {
            lock (_lock) {
                if (_readOnlyCatalogs.TryGetValue(archive, out var rows)) return rows;
                using var db = OpenCatalog(archive, id);
                rows = db.Snapshot(_pendingTemplates.GetValueOrDefault(archive));
                if (!_canWrite && id == null) _readOnlyCatalogs[archive] = rows;
                return rows;
            }
        }

        private void ApplyTemplates() {
            foreach (var (archive, templates) in _pendingTemplates) {
                using var db = OpenCatalog(archive, templates.Count == 1 ? templates.Keys.First() : null, patch: true);
                db.ApplyRetailTemplates(templates);
            }
            _pendingTemplates.Clear();
        }

        public bool TryWriteFileBytes(DatArchive archive, uint id, byte[] bytes, int length, int iteration) =>
            DatByteAccess.Write(this, archive, id, bytes, length, iteration);

        public bool TryWriteFileBytes(uint id, byte[] bytes, int length, int iteration) =>
            DatByteAccess.Write(this, _filePath ? _primaryArchive : null, id, bytes, length, iteration);

        public int GetIteration(DatArchive archive) {
            lock (_lock) return _native.GetIteration(archive);
        }

        public void SetIteration(DatArchive archive, int iteration) {
            lock (_lock) {
                if (!_canWrite) return;
                _native.SetIteration(archive, iteration);
                _modified = true;
                _idCache.Remove(archive);
            }
        }

        public LandBlock[] ReadLandblocks() {
            lock (_lock) return _native.ReadLandblocks();
        }

        public void ResetTree(DatArchive archive) {
            lock (_lock) {
                if (!_canWrite) return;
                _native.ResetTree(archive);
                _pendingTemplates.Remove(archive);
                _modified = true;
                _idCache.Remove(archive);
                InvalidateRecordCache();
            }
        }

        public void Flush() {
            lock (_lock) {
                _native.Flush();
                ApplyTemplates();
            }
        }

        public bool TryGetLandblock(uint id, out LandBlock file) {
            lock (_lock) {
                file = null!;
                if (!_native.TryGetFileBytes(DatArchive.Cell, id, out byte[]? bytes) || bytes == null) return false;
                file = AethDatNative.DecodeLandblock(bytes);
                return true;
            }
        }

        public bool TrySaveLandblock(LandBlock file, int iteration = 0) {
            lock (_lock) {
                if (!_canWrite) return false;
                byte[] bytes = AethDatNative.EncodeLandblock(file);
                _native.WriteFileBytes(DatArchive.Cell, file.Id, bytes, iteration);
                RecordWritten?.Invoke(DatArchive.Cell, file.Id, bytes);
                _modified = true;
                _idCache.Remove(DatArchive.Cell);
                return true;
            }
        }

        public bool TryGet<T>(uint id, [MaybeNullWhen(false)] out T file) where T : class, IDatRecord, new() {
            file = default;
            if (!DatRecordTable.TryGet(typeof(T), out var info)) {
                throw new NotImplementedException($"DefaultDatReaderWriter does not currently support {typeof(T)}");
            }

            var cacheKey = (typeof(T), id);
            byte[]? bytes = null;

            lock (_lock) {
                if (_fileCaching == FileCachingStrategy.OnDemand
                    && IsCachedRecordType(typeof(T))
                    && _recordCache.TryGetValue(cacheKey, out var cached)) {
                    TouchEnvironmentLru(cacheKey);
                    file = (T)cached;
                    return true;
                }

                var archives = ArchivesFor(info);
                var idsToTry = typeof(T) == typeof(Region) && id == 0x13000000u
                    ? new[] { id, 0x130F0000u }
                    : new[] { id };
                foreach (uint tryId in idsToTry) {
                    foreach (var archive in archives) {
                        if (TryGetFileBytesUnlocked(archive, tryId, out byte[]? found) && found != null) {
                            bytes = found;
                            break;
                        }
                    }
                    if (bytes != null) break;
                }
                if (bytes == null) return false;
            }

            T decoded;
            try {
                decoded = info.Kind switch {
                    DatKind.StringTable => (T)(object)RetailStringTableCodec.Decode(bytes, id),
                    DatKind.LayoutDesc => (T)(object)LayoutDescBinary.Decode(bytes),
                    _ => AethDatNative.DecodeStatic<T>((uint)info.Kind, bytes),
                };
                AssignId(decoded, id);
            }
            catch {
                return false;
            }

            lock (_lock) {
                if (_fileCaching == FileCachingStrategy.OnDemand && IsCachedRecordType(typeof(T))) {
                    if (_recordCache.TryGetValue(cacheKey, out var raced)) {
                        TouchEnvironmentLru(cacheKey);
                        file = (T)raced;
                        return true;
                    }
                    InsertRecordCache(cacheKey, decoded);
                }
                file = decoded;
                return true;
            }
        }

        public bool TrySave<T>(T file, int? iteration = 0) where T : class, IDatRecord, new() =>
            TrySaveCore(file, iteration, null);

        internal bool TrySaveWithTemplate<T>(T file, DatBTreeFile template) where T : class, IDatRecord, new() =>
            TrySaveCore(file, template.Iteration, template);

        private bool TrySaveCore<T>(T file, int? iteration, DatBTreeFile? template) where T : class, IDatRecord, new() {
            lock (_lock) {
                if (!_canWrite) return false;
                if (!DatRecordTable.TryGet(typeof(T), out var info)) {
                    throw new NotImplementedException($"DefaultDatReaderWriter does not currently support {typeof(T)}");
                }
                uint id = GetRecordId(file);
                byte[] bytes = file switch {
                    StringTable table => RetailStringTableCodec.Encode(table),
                    LayoutDesc layout => LayoutDescBinary.Encode(layout),
                    _ => _native.Encode((uint)info.Kind, file),
                };
                if (file is MotionTable motion && TryGetFileBytesUnlocked(info.Archive, id, out var source) && source != null)
                    bytes = MotionTableExport.PreserveOrder(source, motion, bytes);
                // Match the lookup order in TryGet. Do not shadow an existing
                // high-resolution image with a new copy in client_portal.dat.
                DatArchive archive = info.Archive;
                if (ArchivesFor(info).Length > 1 && !ContainsFile(archive, id) && ContainsFile(DatArchive.Highres, id))
                    archive = DatArchive.Highres;
                _native.WriteFileBytes(archive, id, bytes, iteration ?? 0);
                if (template != null) StageTemplate(archive, id, template);
                RecordWritten?.Invoke(archive, id, bytes);
                _modified = true;
                _idCache.Remove(archive);
                if (IsCachedRecordType(typeof(T))) {
                    InsertRecordCache((typeof(T), id), file);
                }
                else {
                    InvalidateRecordCache(id);
                }
                return true;
            }
        }

        public IEnumerable<uint> GetAllIdsOfType<T>() where T : class, IDatRecord, new() {
            if (!DatRecordTable.TryGet(typeof(T), out var info)) {
                return Array.Empty<uint>();
            }
            var ids = new List<uint>();
            foreach (var archive in ArchivesFor(info)) {
                ids.AddRange(DatRecordTable.FilterIds(typeof(T), ListFileIds(archive)));
            }
            return ids;
        }

        public IDatReaderWriter Dats => this;

        public void Dispose() {
            lock (_lock) {
                if (_disposed) return;
                _disposed = true;
                ClearRecordCache();
                _idCache.Clear();
                _readOnlyCatalogs.Clear();
                _native.Dispose();
                ApplyTemplates();
                if (_isolatedSource == null) return;
                // The native API requires canonical names. A renamed file
                // was isolated for this handle, so commit to its actual path.
                if (_modified && _canWrite) {
                    var staged = Path.Combine(DatDirectory, DatDirectoryLayout.RetailFileName(_primaryArchive));
                    if (File.GetLastWriteTimeUtc(_isolatedSource) != _sourceStamp)
                        throw new IOException($"Source DAT changed while open. Edits retained in {staged}.");
                    File.Move(staged, _isolatedSource, overwrite: true);
                }
                CleanUpTemporaryArchive();
            }
        }

        private void CleanUpTemporaryArchive() {
            try {
                // Native open can create the three missing companion archives
                // even when given only one renamed DAT in this private folder.
                foreach (string name in DatProjectModeInfo.RetailDatFiles)
                    File.Delete(Path.Combine(DatDirectory, name));
                Directory.Delete(DatDirectory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Console.WriteLine($"[DAT] Temporary folder retained in {DatDirectory}: {e.Message}");
            }
        }

        private static bool IsCachedRecordType(Type type) =>
            type == typeof(Acme.Dat.Environment)
            || type == typeof(Surface)
            || type == typeof(SurfaceTexture)
            || type == typeof(RenderSurface)
            || type == typeof(Palette)
            || type == typeof(GfxObj)
            || type == typeof(Setup)
            || type == typeof(Scene);

        private void InsertRecordCache((Type Type, uint Id) key, object value) {
            _recordCache[key] = value;
            if (key.Type != typeof(Acme.Dat.Environment)) return;

            if (_envLruNodes.TryGetValue(key, out var existing)) {
                _envLruOrder.Remove(existing);
                _envLruOrder.AddFirst(existing);
                return;
            }

            while (_envLruOrder.Count >= MaxCachedEnvironments) {
                var last = _envLruOrder.Last!;
                _envLruOrder.RemoveLast();
                _envLruNodes.Remove(last.Value);
                _recordCache.Remove(last.Value);
            }

            _envLruNodes[key] = _envLruOrder.AddFirst(key);
        }

        private void TouchEnvironmentLru((Type Type, uint Id) key) {
            if (key.Type != typeof(Acme.Dat.Environment)) return;
            if (!_envLruNodes.TryGetValue(key, out var node)) return;
            _envLruOrder.Remove(node);
            _envLruOrder.AddFirst(node);
        }

        private void RemoveEnvironmentLru((Type Type, uint Id) key) {
            if (!_envLruNodes.Remove(key, out var node)) return;
            _envLruOrder.Remove(node);
        }

        private void ClearRecordCache() {
            _recordCache.Clear();
            _envLruOrder.Clear();
            _envLruNodes.Clear();
        }

        private void InvalidateRecordCache(uint? id = null) {
            if (id == null) {
                ClearRecordCache();
                return;
            }

            List<(Type Type, uint Id)>? remove = null;
            foreach (var key in _recordCache.Keys) {
                if (key.Id == id.Value) {
                    remove ??= new List<(Type Type, uint Id)>();
                    remove.Add(key);
                }
            }
            if (remove == null) return;
            foreach (var key in remove) {
                _recordCache.Remove(key);
                RemoveEnvironmentLru(key);
            }
        }

        private static DatArchive[] ArchivesFor(DatRecordInfo info) {
            if (info.Kind is DatKind.RenderTexture or DatKind.RenderSurface or DatKind.Palette
                or DatKind.SurfaceTexture) {
                return [info.Archive, DatArchive.Highres];
            }
            return [info.Archive];
        }

        private static void AssignId(IDatRecord file, uint id) {
            switch (file) {
                case Surface s: s.Id = id; break;
                case ExperienceTable xp: xp.Id = id; break;
                case SkillTable skills: skills.Id = id; break;
                case VitalTable vitals: vitals.Id = id; break;
                case CharGen chargen: chargen.Id = id; break;
                case Region region: region.Id = id; break;
                case Animation animation: animation.Id = id; break;
                case MotionTable motionTable: motionTable.Id = id; break;
                case SpellTable: break;
                case SpellComponentTable: break;
            }
        }

        private static uint GetRecordId(IDatRecord file) => file switch {
            LandBlock lb => lb.Id,
            LandBlockInfo lbi => lbi.Id,
            EnvCell cell => cell.Id,
            Setup setup => setup.Id,
            Animation animation => animation.Id,
            MotionTable motionTable => motionTable.Id,
            Scene scene => scene.Id,
            Palette pal => pal.Id,
            SurfaceTexture st => st.Id,
            RenderTexture rt => rt.Id,
            RenderSurface rs => rs.Id,
            ParticleEmitter pe => pe.Id,
            LayoutDesc layout => layout.Id,
            StringTable strings => strings.Id,
            ClothingTable clothing => clothing.Id,
            PalSet palSet => palSet.Id,
            GfxObj gfx => gfx.Id,
            Acme.Dat.Environment env => env.Id,
            Region region => region.Id,
            Surface s => s.Id,
            ExperienceTable => 0x0E000018,
            SkillTable => 0x0E000004,
            VitalTable => 0x0E000003,
            CharGen => 0x0E000002,
            SpellTable => 0x0E00000E,
            SpellComponentTable => 0x0E00000F,
            _ => throw new NotImplementedException($"No Id on {file.GetType().Name}"),
        };

        private static DatProjectMode DetectMode(string datPath) {
            if (File.Exists(Path.Combine(datPath, "client_portal.dat"))) return DatProjectMode.Retail;
            if (File.Exists(Path.Combine(datPath, "portal.dat"))) return DatProjectMode.LegacyPreTod;
            return DatProjectMode.Retail;
        }

        private static void SyncRetailClientDatHeaderSizes(string datPath) {
            foreach (string datFile in new[] {
                "client_cell_1.dat",
                "client_portal.dat",
                "client_local_English.dat",
                "client_highres.dat",
            }) {
                string path = Path.Combine(datPath, datFile);
                if (!File.Exists(path)) {
                    continue;
                }

                LegacyDatClientExportFixer.SyncHeaderFileSize(path);
            }
        }
    }
}
