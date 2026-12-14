using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorldBuilder.Shared.Services {

    public enum CustomTextureUsage {
        DungeonSurface,
        TerrainReplace,
        /// <summary>Replaces an existing RenderSurface by ID (e.g., monster/creature textures).</summary>
        RenderSurfaceReplace,
        /// <summary>Deprecated. Was used for unsafe new portal writes; remove entries from custom_textures.json.</summary>
        UiRenderSurface
    }

    public class CustomTextureEntry {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = string.Empty;
        public string ImageFileName { get; set; } = string.Empty;
        public CustomTextureUsage Usage { get; set; }

        /// <summary>
        /// For TerrainReplace: which TerrainTextureType (as int) this replaces.
        /// </summary>
        public int? ReplacesTerrainType { get; set; }
        public List<int> LinkedTerrainTypes { get; set; } = [];

        /// <summary>
        /// For RenderSurfaceReplace: the existing EOR image or DM inline texture ID.
        /// </summary>
        public uint ReplacesRenderSurfaceId { get; set; }

        public uint RenderSurfaceGid { get; set; }
        public uint SurfaceTextureGid { get; set; }

        /// <summary>
        /// Only set for DungeonSurface usage.
        /// </summary>
        public uint SurfaceGid { get; set; }

        public int Width { get; set; } = 512;
        public int Height { get; set; } = 512;
    }

    /// <summary>
    /// Manages custom imported textures for a project. Stores image files in
    /// {ProjectDirectory}/custom_textures/ and metadata in custom_textures.json.
    /// </summary>
    public class CustomTextureStore {
        private static readonly JsonSerializerOptions _jsonOpts = new() {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly string _textureDir;
        private readonly string _metadataPath;
        private List<CustomTextureEntry> _entries = new();

        public IReadOnlyList<CustomTextureEntry> Entries => _entries.AsReadOnly();

        public CustomTextureStore(string projectDirectory) {
            _textureDir = Path.Combine(projectDirectory, "custom_textures");
            _metadataPath = Path.Combine(_textureDir, "custom_textures.json");
            Directory.CreateDirectory(_textureDir);
            Load();
        }

        private void Load() {
            if (File.Exists(_metadataPath)) {
                try {
                    var json = File.ReadAllText(_metadataPath);
                    _entries = JsonSerializer.Deserialize<List<CustomTextureEntry>>(json, _jsonOpts)
                        ?? throw new JsonException("Expected a list of textures.");
                }
                catch (JsonException ex) {
                    throw new InvalidDataException($"Cannot read texture index '{_metadataPath}'. {ex.Message}", ex);
                }
            }
        }

        public void Save() {
            var json = JsonSerializer.Serialize(_entries, _jsonOpts);
            string temp = _metadataPath + "." + Guid.NewGuid() + ".tmp";
            try {
                File.WriteAllText(temp, json);
                File.Move(temp, _metadataPath, overwrite: true);
            }
            finally {
                TryDelete(temp);
            }
        }

        public string GetImagePath(CustomTextureEntry entry) {
            if (string.IsNullOrWhiteSpace(entry.ImageFileName)
                || Path.GetFileName(entry.ImageFileName) != entry.ImageFileName
                || entry.ImageFileName is "." or ".."
                || entry.ImageFileName.Equals(Path.GetFileName(_metadataPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Invalid image filename for texture '{entry.Name}'.");
            return Path.Combine(_textureDir, entry.ImageFileName);
        }

        /// <summary>
        /// Imports an image file, copies it to the project, and registers it as a custom texture.
        /// Returns the new entry.
        /// </summary>
        public CustomTextureEntry Import(string sourceImagePath, string name, CustomTextureUsage usage, int? replacesTerrainType = null) {
            var entry = new CustomTextureEntry {
                Name = name,
                Usage = usage,
                ReplacesTerrainType = replacesTerrainType,
                ImageFileName = $"{Guid.NewGuid()}{Path.GetExtension(sourceImagePath)}"
            };
            return StoreImage(entry, output => {
                using var source = File.OpenRead(sourceImagePath);
                source.CopyTo(output);
            });
        }

        /// <summary>Save the new image and index before retiring any earlier replacement.</summary>
        public CustomTextureEntry StoreImage(CustomTextureEntry entry, Action<Stream> encode, CustomTextureEntry? previous = null) {
            int index = previous == null ? -1 : _entries.IndexOf(previous);
            if (previous != null && index < 0)
                throw new InvalidOperationException("The texture being replaced no longer exists.");
            if (string.IsNullOrEmpty(entry.ImageFileName)) entry.ImageFileName = $"{Guid.NewGuid()}.png";
            string destPath = GetImagePath(entry);
            string? oldPath = previous == null ? null : GetImagePath(previous);
            bool created = false;
            try {
                using (var output = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write)) {
                    created = true;
                    encode(output);
                    if (output.Length == 0) throw new InvalidDataException("The texture has no pixel data.");
                }
                if (previous == null) _entries.Add(entry);
                else _entries[index] = entry;
                try { Save(); }
                catch {
                    if (previous == null) _entries.Remove(entry);
                    else _entries[index] = previous;
                    throw;
                }
            }
            catch {
                if (created) TryDelete(destPath);
                throw;
            }
            if (oldPath != null) DeleteUnusedImage(oldPath);
            return entry;
        }

        private void DeleteUnusedImage(string path) {
            if (!_entries.Any(e => string.Equals(e.ImageFileName, Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)))
                TryDelete(path);
        }

        private static void TryDelete(string path) {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>
        /// Assigns DAT GIDs to an entry. Called after GID allocation.
        /// </summary>
        public void AssignGids(CustomTextureEntry entry, uint renderSurfaceGid, uint surfaceTextureGid, uint surfaceGid = 0) {
            entry.RenderSurfaceGid = renderSurfaceGid;
            entry.SurfaceTextureGid = surfaceTextureGid;
            entry.SurfaceGid = surfaceGid;
            Save();
        }

        public void Remove(Guid entryId) {
            var entry = _entries.FirstOrDefault(e => e.Id == entryId);
            if (entry == null) return;

            var imagePath = GetImagePath(entry);
            int index = _entries.IndexOf(entry);
            _entries.RemoveAt(index);
            try { Save(); }
            catch {
                _entries.Insert(index, entry);
                throw;
            }
            DeleteUnusedImage(imagePath);
        }

        public IEnumerable<CustomTextureEntry> GetDungeonSurfaces() =>
            _entries.Where(e => e.Usage == CustomTextureUsage.DungeonSurface);

        public IEnumerable<CustomTextureEntry> GetTerrainReplacements() =>
            _entries.Where(e => e.Usage == CustomTextureUsage.TerrainReplace);

        public CustomTextureEntry? GetTerrainReplacement(int terrainType) =>
            _entries.FirstOrDefault(e => e.Usage == CustomTextureUsage.TerrainReplace &&
                (e.ReplacesTerrainType == terrainType || e.LinkedTerrainTypes.Contains(terrainType)));

        public IEnumerable<CustomTextureEntry> GetRenderSurfaceReplacements() =>
            _entries.Where(e => e.Usage == CustomTextureUsage.RenderSurfaceReplace);

        public CustomTextureEntry? GetRenderSurfaceReplacement(uint renderSurfaceId) =>
            _entries.FirstOrDefault(e => e.Usage == CustomTextureUsage.RenderSurfaceReplace && e.ReplacesRenderSurfaceId == renderSurfaceId);

        /// <summary>
        /// Allocates the next available GID in a range by scanning existing IDs.
        /// Uses a high sub-range (0xFFxxxx) to avoid conflicting with original DAT entries.
        /// </summary>
        public static uint AllocateGid(uint rangeBase, IEnumerable<uint> existingIds) =>
            Lib.ObjSingleMeshImporter.AllocateNextId(rangeBase, existingIds);

        /// <summary>
        /// For Surface IDs (0x0800xxxx range), uses a different allocation strategy
        /// since the range is only 0x08000000-0x0800FFFF.
        /// </summary>
        public static uint AllocateSurfaceGid(IEnumerable<uint> existingIds) {
            const uint customBase = 0x0800F000, last = 0x0800FFFF;
            var occupied = existingIds.Where(id => id > customBase && id <= last).ToHashSet();
            uint maxExisting = occupied.Count == 0 ? customBase : occupied.Max();
            if (maxExisting < last) return maxExisting + 1;
            for (uint candidate = customBase + 1; candidate <= last; candidate++)
                if (!occupied.Contains(candidate)) return candidate;
            throw new InvalidOperationException("No custom dungeon surface IDs remain in 0x0800F001–0x0800FFFF.");
        }
    }
}
