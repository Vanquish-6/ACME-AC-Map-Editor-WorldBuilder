using Acme.Dat;
using MemoryPack;
using Microsoft.Extensions.Logging;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Shared.Documents {

    [MemoryPackable]
    public partial class PortalDatData {
        public Dictionary<uint, PortalDatEntry> Entries = new();
    }

    [MemoryPackable]
    public partial class PortalDatEntry {
        public string TypeName = "";
        public byte[] Data = Array.Empty<byte>();
    }

    public partial class PortalDatDocument : BaseDocument {
        public override string Type => nameof(PortalDatDocument);
        public const string DocumentId = "portal_tables";
        public const string LegacyPortalFileType = "LegacyPortalFile";

        private PortalDatData _data = new();
        private readonly Dictionary<uint, object> _objectCache = new();
        private readonly HashSet<uint> _unpackFailures = new();

        public PortalDatDocument(ILogger logger) : base(logger) { }

        public bool HasEntry(uint fileId) =>
            _objectCache.ContainsKey(fileId) || _data.Entries.ContainsKey(fileId);

        public int EntryCount => _data.Entries.Count;
        public IEnumerable<uint> GetEntryIds() => _data.Entries.Keys;

        public void SetEntry<T>(uint fileId, T obj) where T : class, IDatRecord, new() {
            try {
                _data.Entries[fileId] = new PortalDatEntry {
                    TypeName = typeof(T).Name,
                    Data = Encode(obj),
                };
            }
            catch (Exception ex) {
                _logger.LogError(ex, "[PortalDatDoc] Failed to pack entry 0x{FileId:X8}", fileId);
                throw new InvalidDataException($"Could not pack {typeof(T).Name} 0x{fileId:X8}.", ex);
            }

            _objectCache[fileId] = obj;
            _unpackFailures.Remove(fileId);
            MarkDirty();
            OnUpdate(new BaseDocumentEvent());
        }

        public bool TryGetEntry<T>(uint fileId, out T? obj) where T : class, IDatRecord, new() {
            if (_objectCache.TryGetValue(fileId, out var cached) && cached is T typed) {
                obj = typed;
                return true;
            }

            if (_unpackFailures.Contains(fileId)) {
                obj = default;
                return false;
            }

            if (_data.Entries.TryGetValue(fileId, out var entry) && entry.TypeName == typeof(T).Name && entry.Data.Length > 0) {
                try {
                    obj = Decode<T>(entry.Data);
                    _objectCache[fileId] = obj;
                    return true;
                }
                catch (Exception ex) {
                    _logger.LogError(ex, "[PortalDatDoc] Failed to unpack entry 0x{FileId:X8}", fileId);
                    _unpackFailures.Add(fileId);
                }
            }

            obj = default;
            return false;
        }

        /// <summary>
        /// Stores an exact legacy portal file image. These bytes are written back into
        /// <c>portal.dat</c>; these are not retail <see cref="RenderSurface"/> records.
        /// </summary>
        public void SetLegacyPortalFile(uint fileId, byte[] fileBytes) {
            ArgumentNullException.ThrowIfNull(fileBytes);
            _objectCache.Remove(fileId);
            _unpackFailures.Remove(fileId);
            _data.Entries[fileId] = new PortalDatEntry {
                TypeName = LegacyPortalFileType,
                Data = fileBytes,
            };
            MarkDirty();
            OnUpdate(new BaseDocumentEvent());
        }

        public IReadOnlyDictionary<uint, byte[]> GetLegacyPortalFiles() {
            var files = new Dictionary<uint, byte[]>();
            foreach (var (fileId, entry) in _data.Entries) {
                if (entry.TypeName == LegacyPortalFileType && entry.Data.Length > 0) {
                    files[fileId] = entry.Data;
                }
            }

            return files;
        }

        public void RemoveEntry(uint fileId) {
            _data.Entries.Remove(fileId);
            _objectCache.Remove(fileId);
            _unpackFailures.Remove(fileId);
            MarkDirty();
            OnUpdate(new BaseDocumentEvent());
        }

        protected override Task<bool> InitInternal(IDatReaderWriter datreader, DocumentManager documentManager) {
            ClearDirty();
            return Task.FromResult(true);
        }

        protected override byte[] SaveToProjectionInternal() {
            SyncCacheToData();
            return MemoryPackSerializer.Serialize(_data);
        }

        protected override bool LoadFromProjectionInternal(byte[] projection) {
            try {
                _data = MemoryPackSerializer.Deserialize<PortalDatData>(projection) ?? new();
                _objectCache.Clear();
                _unpackFailures.Clear();
                return true;
            }
            catch (MemoryPackSerializationException) {
                _logger.LogError("[PortalDatDoc] Cannot load saved portal records.");
                return false;
            }
        }

        protected override Task<bool> SaveToDatsInternal(IDatReaderWriter datwriter, int iteration = 0) {
            SyncCacheToData();
            var legacyModelIds = datwriter.Mode == DatProjectMode.LegacyPreTod
                ? SaveLegacyModels(datwriter)
                : new HashSet<uint>();
            bool success = true;
            foreach (var (fileId, entry) in _data.Entries) {
                if (legacyModelIds.Contains(fileId)) continue;
                bool saved = false;
                if (_objectCache.TryGetValue(fileId, out var cachedObj)) {
                    saved = TrySaveTyped(datwriter, cachedObj, iteration);
                }

                if (!saved && entry.TypeName == LegacyPortalFileType) {
                    if (datwriter.Mode != DatProjectMode.LegacyPreTod || entry.Data.Length == 0)
                        throw new InvalidDataException($"Legacy portal image 0x{fileId:X8} cannot be exported to this archive.");
                    continue;
                }

                if (!saved && entry.Data.Length > 0) {
                    saved = TrySaveFromBytes(datwriter, entry, fileId, iteration);
                }

                if (saved) {
                    _logger.LogInformation("[PortalDatDoc] Exported 0x{FileId:X8} ({Type})", fileId, entry.TypeName);
                }
                else {
                    _logger.LogError("[PortalDatDoc] Failed to export 0x{FileId:X8} ({Type})", fileId, entry.TypeName);
                    success = false;
                }
            }

            return Task.FromResult(success);
        }

        // Project records stay in the editor's typed representation. Conversion to
        // native DM bytes happens only at export, so previews and saved sessions
        // retain their full texture data and the source archives remain untouched.
        private HashSet<uint> SaveLegacyModels(IDatReaderWriter writer) {
            var surfaces = GetRecords<Surface>();
            var textures = GetRecords<SurfaceTexture>();
            var renders = GetRecords<RenderSurface>();
            var handled = surfaces.Keys.Concat(textures.Keys).Concat(renders.Keys).ToHashSet();
            var encoded = LegacyModelTextureWriter.Encode(surfaces, textures, renders);
            foreach (var surface in surfaces.Values) {
                if ((surface.Stype & (uint)(SurfaceType.Base1Image | SurfaceType.Base1ClipMap)) != 0
                    && !encoded.ContainsKey(surface.OrigTextureId)
                    && !writer.ContainsFile(DatArchive.Portal, surface.OrigTextureId))
                    throw new InvalidOperationException($"Surface references missing texture 0x{surface.OrigTextureId:X8}.");
                if (surface.OrigPaletteId != 0 && !writer.ContainsFile(DatArchive.Portal, surface.OrigPaletteId))
                    throw new InvalidOperationException($"Surface references missing palette 0x{surface.OrigPaletteId:X8}.");
            }
            foreach (var render in renders.Values) {
                if (render.DefaultPaletteId != 0 && !writer.ContainsFile(DatArchive.Portal, render.DefaultPaletteId))
                    throw new InvalidOperationException($"Texture references missing palette 0x{render.DefaultPaletteId:X8}.");
            }
            foreach (var (id, bytes) in encoded) {
                if (!writer.TryWriteFileBytes(DatArchive.Portal, id, bytes))
                    throw new InvalidOperationException($"Model texture 0x{id:X8} could not be exported.");
            }

            var meshes = GetRecords<GfxObj>();
            foreach (var (id, mesh) in meshes) {
                foreach (uint surface in mesh.Surfaces) {
                    if (!writer.ContainsFile(DatArchive.Portal, surface))
                        throw new InvalidOperationException($"Model 0x{id:X8} references missing surface 0x{surface:X8}.");
                }
                if (!writer.TrySave(mesh))
                    throw new InvalidOperationException($"Model 0x{id:X8} could not be exported.");
                handled.Add(id);
            }
            foreach (var (id, setup) in GetRecords<Setup>()) {
                foreach (uint part in setup.Parts) {
                    if (!writer.ContainsFile(DatArchive.Portal, part))
                        throw new InvalidOperationException($"Setup 0x{id:X8} references missing model part 0x{part:X8}.");
                }
                if (!writer.TrySave(setup))
                    throw new InvalidOperationException($"Setup 0x{id:X8} could not be exported.");
                handled.Add(id);
            }
            return handled;
        }

        private Dictionary<uint, T> GetRecords<T>() where T : class, IDatRecord, new() {
            var records = new Dictionary<uint, T>();
            foreach (var (id, entry) in _data.Entries) {
                if (entry.TypeName != typeof(T).Name) continue;
                if (!TryGetEntry<T>(id, out var record) || record == null)
                    throw new InvalidDataException($"Project record 0x{id:X8} ({entry.TypeName}) could not be read.");
                records.Add(id, record);
            }
            return records;
        }

        private void SyncCacheToData() {
            foreach (var (fileId, obj) in _objectCache) {
                if (!_data.Entries.TryGetValue(fileId, out var entry)) continue;
                try {
                    if (obj is IDatRecord record) {
                        // Keep the concrete serializer contract. Serializing
                        // through IDatRecord loses the generated record type.
                        entry.Data = record switch {
                            SpellTable t => Encode(t), SpellComponentTable t => Encode(t),
                            VitalTable t => Encode(t), SkillTable t => Encode(t),
                            ExperienceTable t => Encode(t), CharGen t => Encode(t),
                            GfxObj t => Encode(t), Setup t => Encode(t),
                            Animation t => Encode(t), MotionTable t => Encode(t),
                            Surface t => Encode(t), SurfaceTexture t => Encode(t), RenderSurface t => Encode(t),
                            _ => throw new NotSupportedException(record.GetType().Name)
                        };
                    }
                }
                catch (Exception ex) {
                    throw new InvalidDataException($"Cannot re-pack {entry.TypeName} 0x{fileId:X8}.", ex);
                }
            }
        }

        private static bool TrySaveTyped(IDatReaderWriter writer, object obj, int iteration) => obj switch {
            SpellTable t => writer.TrySave(t, iteration),
            SpellComponentTable t => writer.TrySave(t, iteration),
            VitalTable t => writer.TrySave(t, iteration),
            SkillTable t => writer.TrySave(t, iteration),
            ExperienceTable t => writer.TrySave(t, iteration),
            CharGen t => writer.TrySave(t, iteration),
            GfxObj t => writer.TrySave(t, iteration),
            Setup t => writer.TrySave(t, iteration),
            Animation t => writer.TrySave(t, iteration),
            MotionTable t => writer.TrySave(t, iteration),
            Surface t => writer.TrySave(t, iteration),
            SurfaceTexture t => writer.TrySave(t, iteration),
            RenderSurface t => writer.TrySave(t, iteration),
            _ => false
        };

        private bool TrySaveFromBytes(IDatReaderWriter writer, PortalDatEntry entry, uint fileId, int iteration) {
            try {
                return entry.TypeName switch {
                    nameof(SpellTable) => UnpackAndSave<SpellTable>(writer, entry.Data, iteration),
                    nameof(SpellComponentTable) => UnpackAndSave<SpellComponentTable>(writer, entry.Data, iteration),
                    nameof(VitalTable) => UnpackAndSave<VitalTable>(writer, entry.Data, iteration),
                    nameof(SkillTable) => UnpackAndSave<SkillTable>(writer, entry.Data, iteration),
                    nameof(ExperienceTable) => UnpackAndSave<ExperienceTable>(writer, entry.Data, iteration),
                    nameof(CharGen) => UnpackAndSave<CharGen>(writer, entry.Data, iteration),
                    nameof(GfxObj) => UnpackAndSave<GfxObj>(writer, entry.Data, iteration),
                    nameof(Setup) => UnpackAndSave<Setup>(writer, entry.Data, iteration),
                    nameof(Animation) => UnpackAndSave<Animation>(writer, entry.Data, iteration),
                    nameof(MotionTable) => UnpackAndSave<MotionTable>(writer, entry.Data, iteration),
                    nameof(Surface) => UnpackAndSave<Surface>(writer, entry.Data, iteration),
                    nameof(SurfaceTexture) => UnpackAndSave<SurfaceTexture>(writer, entry.Data, iteration),
                    nameof(RenderSurface) => UnpackAndSave<RenderSurface>(writer, entry.Data, iteration),
                    _ => false
                };
            }
            catch (Exception ex) {
                _logger.LogError(ex, "[PortalDatDoc] Failed to unpack-and-save {Type}", entry.TypeName);
                _unpackFailures.Add(fileId);
                return false;
            }
        }

        private static bool UnpackAndSave<T>(IDatReaderWriter writer, byte[] data, int iteration)
            where T : class, IDatRecord, new() =>
            writer.TrySave(Decode<T>(data), iteration);

        static byte[] Encode<T>(T record) where T : class, IDatRecord {
            if (!DatRecordTable.TryGet(typeof(T), out var info) && record is IDatRecord) {
                DatRecordTable.TryGet(record.GetType(), out info);
            }
            if (!DatRecordTable.TryGet(record.GetType(), out var kindInfo)) {
                throw new NotSupportedException(record.GetType().Name);
            }

            return AethDatNative.EncodeStatic((uint)kindInfo.Kind, record);
        }

        static T Decode<T>(byte[] data) where T : class, IDatRecord, new() {
            if (!DatRecordTable.TryGet(typeof(T), out var info)) {
                throw new NotSupportedException(typeof(T).Name);
            }

            return AethDatNative.DecodeStatic<T>((uint)info.Kind, data);
        }
    }
}
