using Avalonia.Media.Imaging;
using Acme.Dat;
using DatPixelFormat = Acme.Dat.PixelFormat;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Models;
using WorldBuilder.Shared.Services;

namespace WorldBuilder.Services {

    /// <summary>
    /// Handles importing image files as custom textures, storing them in the project,
    /// and writing them to DATs during export.
    /// Custom textures are NOT written to the base DATs (to avoid corruption).
    /// They are only written to the export copy during ExportDats.
    /// </summary>
    public class TextureImportService {
        private readonly CustomTextureStore _store;
        private readonly Project _project;

        public CustomTextureStore Store => _store;

        public TextureImportService(CustomTextureStore store, Project project) {
            _store = store;
            _project = project;
            EnsureGidsAllocated();
        }

        private void EnsureGidsAllocated() {
            bool changed = false;
            foreach (var entry in _store.GetDungeonSurfaces()) {
                if (entry.RenderSurfaceGid == 0 || entry.SurfaceTextureGid == 0 || entry.SurfaceGid == 0
                    || LegacyDatReader.IsSyntheticRenderSurfaceId(entry.RenderSurfaceGid)) {
                    AllocateGidsForEntry(entry);
                    changed = true;
                }
            }
            if (changed) _store.Save();
        }

        private void AllocateGidsForEntry(CustomTextureEntry entry) {
            // Reservations in other editors count even before the project's next export.
            var dats = _project.DatReaderWriter;
            var pending = _project.DocumentManager?.ActiveDocs.Values.OfType<PortalDatDocument>()
                .SelectMany(doc => doc.GetEntryIds()).ToArray() ?? [];
            if (entry.RenderSurfaceGid == 0 || LegacyDatReader.IsSyntheticRenderSurfaceId(entry.RenderSurfaceGid))
                entry.RenderSurfaceGid = CustomTextureStore.AllocateGid(0x06000000, dats.GetAllIdsOfType<RenderSurface>()
                    .Concat(pending).Concat(_store.GetDungeonSurfaces().Select(e => e.RenderSurfaceGid)));
            if (entry.SurfaceTextureGid == 0)
                entry.SurfaceTextureGid = CustomTextureStore.AllocateGid(0x05000000, dats.GetAllIdsOfType<SurfaceTexture>()
                    .Concat(pending).Concat(_store.GetDungeonSurfaces().Select(e => e.SurfaceTextureGid)));
            if (entry.SurfaceGid == 0)
                entry.SurfaceGid = CustomTextureStore.AllocateSurfaceGid(dats.GetAllIdsOfType<Surface>()
                    .Concat(pending).Concat(_store.GetDungeonSurfaces().Select(e => e.SurfaceGid)));
        }

        /// <summary>Inspect dimensions before allocating a full RGBA surface and decode a single still.</summary>
        internal static Image<Rgba32> ReadImage(string path) {
            using var input = File.OpenRead(path);
            var options = new DecoderOptions { MaxFrames = 1 };
            var info = Image.Identify(options, input);
            if (info.Width is < 1 or > 16384 || info.Height is < 1 or > 16384 || (long)info.Width * info.Height > 8192 * 8192)
                throw new InvalidDataException($"Source image {info.Width}×{info.Height} is too large. Use at most 64 megapixels with each side up to 16384 pixels.");
            input.Position = 0;
            var image = Image.Load<Rgba32>(options, input);
            try {
                image.Mutate(x => x.AutoOrient());
                return image;
            }
            catch {
                image.Dispose();
                throw;
            }
        }

        public CustomTextureEntry ImportDungeonSurface(string imagePath, string name) {
            using var image = ReadImage(imagePath);
            TexturePixelConverter.ValidateTarget(image.Width, image.Height);
            var entry = new CustomTextureEntry {
                Name = name, Usage = CustomTextureUsage.DungeonSurface, Width = image.Width, Height = image.Height
            };
            AllocateGidsForEntry(entry);
            return _store.StoreImage(entry, output => image.SaveAsPng(output));
        }

        public CustomTextureEntry ImportTerrainReplacement(string imagePath, string name, TerrainTextureType terrainType) {
            var dats = _project.DatReaderWriter;
            var target = ResolveTerrain(dats, terrainType);
            var linked = TerrainAliases(dats, terrainType);
            var previous = linked.Select(t => _store.GetTerrainReplacement((int)t)).FirstOrDefault(e => e != null);
            using var image = ReadImage(imagePath);
            var entry = new CustomTextureEntry {
                Name = name, Usage = CustomTextureUsage.TerrainReplace,
                ReplacesTerrainType = (int)terrainType, LinkedTerrainTypes = linked.Select(t => (int)t).ToList(),
                ReplacesRenderSurfaceId = target.Id, Width = target.Width, Height = target.Height
            };
            return _store.StoreImage(entry, output => image.SaveAsPng(output), previous);
        }

        public IReadOnlyList<TerrainTextureType> TerrainAliases(TerrainTextureType type) =>
            TerrainAliases(_project.DatReaderWriter, type);

        private static IReadOnlyList<TerrainTextureType> TerrainAliases(IDatReaderWriter reader, TerrainTextureType type) {
            var records = TerrainRecords(reader);
            uint id = TerrainImageId(reader, records.FirstOrDefault(r => r.TerrainType == type)
                ?? throw new InvalidDataException($"Terrain {type} has no texture descriptor."));
            return records.Where(r => r.TerrainType == type || TryGetTerrainImageId(reader, r) == id)
                .Select(r => r.TerrainType).Distinct().ToArray();
        }

        private static List<TMTerrainDesc> TerrainRecords(IDatReaderWriter reader) =>
            reader.TryGet<Region>(0x13000000, out var region) && region.LandSurf?.TexMerge?.TerrainDesc != null
                ? region.LandSurf.TexMerge.TerrainDesc
                : throw new InvalidDataException("Cannot read the terrain texture descriptors in the Region record.");

        private static uint? TryGetTerrainImageId(IDatReaderWriter reader, TMTerrainDesc desc) {
            uint id = desc.TerrainTex.TextureId;
            if (id >> 24 != 0x05) return null;
            if (reader.Mode == DatProjectMode.LegacyPreTod) return id;
            return reader.TryGet<SurfaceTexture>(id, out var st) && st.Textures.Count == 1 ? st.Textures[0] : null;
        }

        private static uint TerrainImageId(IDatReaderWriter reader, TMTerrainDesc desc) =>
            TryGetTerrainImageId(reader, desc) ?? throw new InvalidDataException(
                $"Terrain {desc.TerrainType} needs one image in texture 0x{desc.TerrainTex.TextureId:X8}.");

        private static ImageTarget ResolveTerrain(IDatReaderWriter reader, TerrainTextureType type) {
            var desc = TerrainRecords(reader).FirstOrDefault(r => r.TerrainType == type)
                ?? throw new InvalidDataException($"Terrain {type} has no texture descriptor.");
            return ResolveImage(reader, TerrainImageId(reader, desc));
        }

        private sealed record ImageTarget(uint Id, int Width, int Height, RenderSurface? Retail, byte[]? Legacy);

        private static ImageTarget ResolveImage(IDatReaderWriter reader, uint id) {
            if (reader.Mode == DatProjectMode.LegacyPreTod) {
                if (LegacyModelTextureDecoder.TryGetSourceTextureId(id, out uint nativeId)) id = nativeId;
                if (id >> 24 is not (0x05 or 0x06) || !reader.TryGetFileBytes(DatArchive.Portal, id, out var original) || original == null)
                    throw new InvalidDataException($"Cannot read DM image 0x{id:X8}. Use a 0x05 texture or 0x06 image ID.");
                var (width, height) = TexturePixelConverter.ValidateLegacy(id, original);
                return new ImageTarget(id, width, height, null, original);
            }
            if (!IsRenderSurfaceDatId(id))
                throw new InvalidDataException("Enter the image ID beginning with 0x06.");
            if (!reader.TryGet<RenderSurface>(id, out var existing) || existing.Id != id)
                throw new InvalidDataException($"RenderSurface 0x{id:X8} was not found.");
            TexturePixelConverter.ValidateRetail(existing);
            return new ImageTarget(id, existing.Width, existing.Height, existing, null);
        }

        public bool TryImportRenderSurfaceReplacement(string imagePath, uint renderSurfaceId, string name, out string error) {
            try {
                var target = ResolveImage(_project.DatReaderWriter, renderSurfaceId);
                using var image = ReadImage(imagePath);
                var entry = new CustomTextureEntry {
                    Name = name, Usage = CustomTextureUsage.RenderSurfaceReplace,
                    ReplacesRenderSurfaceId = target.Id, Width = target.Width, Height = target.Height
                };
                _store.StoreImage(entry, output => image.SaveAsPng(output), _store.GetRenderSurfaceReplacement(target.Id));
                error = "";
                return true;
            }
            catch (Exception ex) {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Loads an image and converts to BGRA byte data for RenderSurface PFID_A8R8G8B8 format.
        /// </summary>
        public static byte[] LoadImageAsBgra(string imagePath, int targetWidth = 512, int targetHeight = 512) {
            TexturePixelConverter.ValidateTarget(targetWidth, targetHeight);
            using var img = ReadImage(imagePath);

            if (img.Width != targetWidth || img.Height != targetHeight) {
                img.Mutate(x => x.Resize(targetWidth, targetHeight));
            }

            return PixelsToBgra(img, targetWidth, targetHeight);
        }

        static byte[] PixelsToBgra(Image<Rgba32> img, int w, int h) {
            var bgra = new byte[w * h * 4];
            for (int y = 0; y < h; y++) {
                for (int x = 0; x < w; x++) {
                    var pixel = img[x, y];
                    int idx = (y * w + x) * 4;
                    bgra[idx + 0] = pixel.B;
                    bgra[idx + 1] = pixel.G;
                    bgra[idx + 2] = pixel.R;
                    bgra[idx + 3] = pixel.A;
                }
            }
            return bgra;
        }

        /// <summary>True for full DAT ids in the RenderSurface portal range (0x06……), not 0x08… Surface ids.</summary>
        public static bool IsRenderSurfaceDatId(uint id) => (id & 0xFF000000) == 0x06000000;

        /// <summary>
        /// Replaces pixel data for an existing portal RenderSurface and stores the result in
        /// <paramref name="portalDoc"/> for deferred export. The base DAT files are never modified directly.
        /// Supports native DM images, uncompressed retail images and retail JPEG stills.
        /// </summary>
        public bool TryOverwriteUiRenderSurface(
            string imagePath,
            uint renderSurfaceId,
            PortalDatDocument portalDoc,
            out string detail) {
            detail = "";
            if (!File.Exists(imagePath)) {
                detail = "Replace UI texture: file not found.";
                Console.WriteLine("[TextureImport] " + detail);
                return false;
            }

            var readDats = _project.DocumentManager?.Dats ?? _project.DatReaderWriter;
            if (readDats == null) {
                detail = "Open a project before replacing an image.";
                Console.WriteLine("[TextureImport] " + detail);
                return false;
            }

            try {
                if (readDats.Mode == DatProjectMode.LegacyPreTod) {
                    var target = ResolveImage(readDats, renderSurfaceId);
                    var bgra = LoadImageAsBgra(imagePath, target.Width, target.Height);
                    portalDoc.SetLegacyPortalFile(target.Id, TexturePixelConverter.ToLegacy(target.Id, target.Legacy!, bgra));
                    detail = $"Stored native DM image 0x{target.Id:X8} ({target.Width}×{target.Height}).";
                    return true;
                }
                if (!IsRenderSurfaceDatId(renderSurfaceId))
                    throw new InvalidDataException("Choose an image ID starting with 0x06.");
                if (!readDats.TryGet<RenderSurface>(renderSurfaceId, out var existing) || existing == null) {
                    detail = $"No RenderSurface at 0x{renderSurfaceId:X8}.";
                    Console.WriteLine("[TextureImport] Replace UI texture: " + detail);
                    return false;
                }

                byte[] pixels;
                int w = existing.Width;
                int h = existing.Height;
                if (existing.FormatEnum == DatPixelFormat.PFID_CUSTOM_RAW_JPEG) {
                    if (!TryLargestJpegFrameSize(existing.SourceData, out w, out h)) {
                        detail = $"0x{renderSurfaceId:X8} is a JPEG with no readable frame size.";
                        Console.WriteLine("[TextureImport] Replace UI texture: " + detail);
                        return false;
                    }

                    pixels = LoadImageAsJpeg(imagePath, w, h);
                }
                else {
                    TexturePixelConverter.ValidateRetail(existing);
                    pixels = TexturePixelConverter.ToRetail(existing, LoadImageAsBgra(imagePath, w, h));
                }

                var rs = RenderSurfaceWithReplacedPixels(existing, pixels);
                portalDoc.SetEntry<RenderSurface>(renderSurfaceId, rs);

                detail = $"Stored 0x{renderSurfaceId:X8} ({w}x{h}, {existing.FormatEnum}).";
                Console.WriteLine("[TextureImport] Replace UI texture: " + detail + " Will be written to DAT on export.");
                return true;
            }
            catch (Exception ex) {
                detail = $"0x{renderSurfaceId:X8}: {ex.Message}";
                Console.WriteLine($"[TextureImport] Replace UI texture: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>Largest SOF frame in a JPEG buffer. Retail connection stills embed a 160×120 thumbnail before the 640×480 frame.</summary>
        public static bool TryLargestJpegFrameSize(ReadOnlySpan<byte> data, out int width, out int height) {
            width = 0;
            height = 0;
            long best = 0;
            for (int i = 0; i + 9 < data.Length; i++) {
                if (data[i] != 0xFF) continue;
                byte marker = data[i + 1];
                if (marker is not (0xC0 or 0xC1 or 0xC2)) continue;
                int frameHeight = (data[i + 5] << 8) | data[i + 6];
                int frameWidth = (data[i + 7] << 8) | data[i + 8];
                long area = (long)frameWidth * frameHeight;
                if (frameWidth <= 0 || frameHeight <= 0 || area <= best) continue;
                best = area;
                width = frameWidth;
                height = frameHeight;
            }

            return best > 0;
        }

        public static byte[] LoadImageAsBgr(string imagePath, int targetWidth, int targetHeight) {
            TexturePixelConverter.ValidateTarget(targetWidth, targetHeight);
            using var img = ReadImage(imagePath);
            if (img.Width != targetWidth || img.Height != targetHeight) {
                img.Mutate(x => x.Resize(targetWidth, targetHeight));
            }

            var bgr = new byte[targetWidth * targetHeight * 3];
            for (int y = 0; y < targetHeight; y++) {
                for (int x = 0; x < targetWidth; x++) {
                    var pixel = img[x, y];
                    int idx = (y * targetWidth + x) * 3;
                    bgr[idx + 0] = pixel.B;
                    bgr[idx + 1] = pixel.G;
                    bgr[idx + 2] = pixel.R;
                }
            }

            return bgr;
        }

        public static byte[] LoadImageAsRgb(string imagePath, int targetWidth, int targetHeight) {
            TexturePixelConverter.ValidateTarget(targetWidth, targetHeight);
            using var img = ReadImage(imagePath);
            if (img.Width != targetWidth || img.Height != targetHeight) {
                img.Mutate(x => x.Resize(targetWidth, targetHeight));
            }

            var rgb = new byte[targetWidth * targetHeight * 3];
            for (int y = 0; y < targetHeight; y++) {
                for (int x = 0; x < targetWidth; x++) {
                    var pixel = img[x, y];
                    int idx = (y * targetWidth + x) * 3;
                    rgb[idx + 0] = pixel.R;
                    rgb[idx + 1] = pixel.G;
                    rgb[idx + 2] = pixel.B;
                }
            }

            return rgb;
        }

        public static byte[] LoadImageAsJpeg(string imagePath, int targetWidth, int targetHeight) {
            TexturePixelConverter.ValidateTarget(targetWidth, targetHeight);
            using var img = ReadImage(imagePath);
            if (img.Width != targetWidth || img.Height != targetHeight) {
                img.Mutate(x => x.Resize(targetWidth, targetHeight));
            }

            using var stream = new MemoryStream();
            img.Save(stream, new JpegEncoder { Quality = 90 });
            return stream.ToArray();
        }

        /// <summary>CPU preview for layout panel after a disk replace (same proportional sizing as DAT decode).</summary>
        public static WriteableBitmap? TryCreateWriteableBitmapPreview(string imagePath, int maxEdge) {
            if (!File.Exists(imagePath) || maxEdge < 1) return null;
            try {
                using var img = ReadImage(imagePath);
                int w = img.Width, h = img.Height;
                int dw = maxEdge, dh = maxEdge;
                if (w > h)
                    dh = Math.Max(1, h * maxEdge / w);
                else if (h > w)
                    dw = Math.Max(1, w * maxEdge / h);
                if (w != dw || h != dh)
                    img.Mutate(x => x.Resize(dw, dh));

                var rgba = new byte[dw * dh * 4];
                for (int y = 0; y < dh; y++) {
                    for (int x = 0; x < dw; x++) {
                        var pixel = img[x, y];
                        int idx = (y * dw + x) * 4;
                        rgba[idx + 0] = pixel.R;
                        rgba[idx + 1] = pixel.G;
                        rgba[idx + 2] = pixel.B;
                        rgba[idx + 3] = pixel.A;
                    }
                }

                var bitmap = new WriteableBitmap(
                    new Avalonia.PixelSize(dw, dh),
                    new Avalonia.Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Rgba8888,
                    Avalonia.Platform.AlphaFormat.Unpremul);
                using (var fb = bitmap.Lock())
                    Marshal.Copy(rgba, 0, fb.Address, rgba.Length);
                return bitmap;
            }
            catch (Exception ex) {
                Console.WriteLine($"[TextureImport] Preview from file failed: {ex.Message}");
                return null;
            }
        }

        public static RenderSurface CreateRenderSurface(uint gid, byte[] bgraData, int width, int height) {
            return new RenderSurface {
                Id = gid,
                Width = width,
                Height = height,
                Format = (uint)DatPixelFormat.PFID_A8R8G8B8,
                SourceData = bgraData
            };
        }

        /// <summary>Preserves portal fields from an unpacked <see cref="RenderSurface"/>; only replaces <see cref="RenderSurface.SourceData"/>.</summary>
        public static RenderSurface RenderSurfaceWithReplacedPixels(RenderSurface existing, byte[] pixelData) {
            return new RenderSurface {
                Id = existing.Id,
                DataCategory = existing.DataCategory,
                Width = existing.Width,
                Height = existing.Height,
                Format = existing.Format,
                DefaultPaletteId = existing.DefaultPaletteId,
                SourceData = pixelData
            };
        }

        public static SurfaceTexture CreateSurfaceTexture(uint gid, uint renderSurfaceGid) {
            var st = new SurfaceTexture {
                Id = gid,
                Type = TextureType.Texture2D
            };
            st.Textures.Add(renderSurfaceGid);
            return st;
        }

        public static Surface CreateSurface(uint gid, uint surfaceTextureGid) {
            return new Surface {
                Id = gid,
                Type = SurfaceType.Base1Image,
                OrigTextureId = surfaceTextureGid,
                OrigPaletteId = 0,
                Translucency = 0f,
                Luminosity = 0f,
                Diffuse = 1f
            };
        }

        /// <summary>Write custom images to the export copy, checking all targets before any writes.</summary>
        public void WriteToDats(IDatReaderWriter writer, int? iteration = 0) {
            var targets = new HashSet<uint>();
            var plan = new List<(CustomTextureEntry Entry, ImageTarget? Target)>();
            foreach (var entry in _store.Entries) {
                if (entry.Usage == CustomTextureUsage.UiRenderSurface) continue;
                if (!File.Exists(_store.GetImagePath(entry)))
                    throw new FileNotFoundException($"Custom texture '{entry.Name}' is missing. Restore {entry.ImageFileName} or remove it from the project.");
                ImageTarget? target = null;
                switch (entry.Usage) {
                    case CustomTextureUsage.DungeonSurface:
                        TexturePixelConverter.ValidateTarget(entry.Width, entry.Height);
                        if (entry.SurfaceGid >> 16 != 0x0800 || entry.SurfaceTextureGid >> 24 != 0x05
                            || !IsRenderSurfaceDatId(entry.RenderSurfaceGid))
                            throw new InvalidDataException($"Invalid record IDs for surface '{entry.Name}'.");
                        ReserveNew(entry.SurfaceGid);
                        ReserveNew(entry.SurfaceTextureGid);
                        if (writer.Mode != DatProjectMode.LegacyPreTod) ReserveNew(entry.RenderSurfaceGid);
                        break;
                    case CustomTextureUsage.TerrainReplace when entry.ReplacesTerrainType is int terrain:
                        target = ResolveTerrain(writer, (TerrainTextureType)terrain);
                        if (entry.ReplacesRenderSurfaceId != 0 && target.Id != entry.ReplacesRenderSurfaceId)
                            throw new InvalidDataException($"The image ID for terrain '{entry.Name}' has changed. Import the replacement again.");
                        break;
                    case CustomTextureUsage.RenderSurfaceReplace:
                        target = ResolveImage(writer, entry.ReplacesRenderSurfaceId);
                        break;
                    default:
                        throw new InvalidDataException($"Missing or invalid texture target for '{entry.Name}'.");
                }
                if (target != null && !targets.Add(target.Id))
                    throw new InvalidDataException($"Multiple replacements target 0x{target.Id:X8}. Keep one replacement for the shared image.");
                plan.Add((entry, target));
            }
            foreach (var (entry, target) in plan) {
                try {
                    var pixels = LoadImageAsBgra(_store.GetImagePath(entry), target?.Width ?? entry.Width, target?.Height ?? entry.Height);
                    if (target == null) {
                        var rs = CreateRenderSurface(entry.RenderSurfaceGid, pixels, entry.Width, entry.Height);
                        var st = CreateSurfaceTexture(entry.SurfaceTextureGid, rs.Id);
                        var surface = CreateSurface(entry.SurfaceGid, st.Id);
                        if (TexturePixelConverter.HasTransparency(pixels))
                            surface.Type |= SurfaceType.Alpha;
                        if (writer.Mode == DatProjectMode.LegacyPreTod) {
                            var records = LegacyModelTextureWriter.Encode(
                                new Dictionary<uint, Surface> { [surface.Id] = surface },
                                new Dictionary<uint, SurfaceTexture> { [st.Id] = st },
                                new Dictionary<uint, RenderSurface> { [rs.Id] = rs });
                            foreach (var (id, bytes) in records) WritePortal(id, bytes);
                        }
                        else {
                            WritePortal(rs.Id, DatNativeRecords.Pack(rs));
                            WritePortal(st.Id, DatNativeRecords.Pack(st));
                            WritePortal(surface.Id, DatNativeRecords.Pack(surface));
                        }
                    }
                    else if (target.Legacy != null) {
                        WritePortal(target.Id, TexturePixelConverter.ToLegacy(target.Id, target.Legacy, pixels));
                    }
                    else {
                        var retail = target.Retail!;
                        byte[] bytes = TexturePixelConverter.ToRetail(retail, pixels);
                        if (!writer.TrySave(RenderSurfaceWithReplacedPixels(retail, bytes), iteration))
                            throw new IOException($"Could not replace image 0x{target.Id:X8}.");
                    }
                }
                catch (Exception ex) {
                    throw new InvalidDataException($"Cannot export texture '{entry.Name}'. {ex.Message}", ex);
                }
            }

            void ReserveNew(uint id) {
                if (!targets.Add(id) || writer.ContainsFile(DatArchive.Portal, id)
                    || (writer.Mode != DatProjectMode.LegacyPreTod && writer.ContainsFile(DatArchive.Highres, id)))
                    throw new InvalidDataException($"Custom texture record 0x{id:X8} is already in use. Import the new surface with a free ID.");
            }

            void WritePortal(uint id, byte[] bytes) {
                if (!writer.TryWriteFileBytes(DatArchive.Portal, id, bytes, iteration ?? 0))
                    throw new IOException($"Could not write texture record 0x{id:X8}.");
            }
        }

        /// <summary>
        /// Updates the Region's TerrainDesc for terrain replacements during export.
        /// No longer needed since we overwrite existing entries in-place, but kept
        /// for backward compatibility with dungeon surfaces or future use.
        /// </summary>
        public void UpdateRegionForTerrainReplacements(IDatReaderWriter writer, int? iteration = 0) {
            // Terrain replacements now overwrite existing RenderSurface entries in-place,
            // so no Region modification is needed. The existing TerrainDesc already points
            // to the correct SurfaceTexture/RenderSurface chain.
        }

        /// <summary>
        /// Generates an Avalonia thumbnail bitmap from a custom texture entry.
        /// </summary>
        public WriteableBitmap? GenerateThumbnail(CustomTextureEntry entry, int size = 64) {
            var imagePath = _store.GetImagePath(entry);
            if (!File.Exists(imagePath)) return null;

            try {
                using var img = ReadImage(imagePath);
                if (img.Width != size || img.Height != size) {
                    img.Mutate(x => x.Resize(size, size));
                }

                var rgba = new byte[size * size * 4];
                for (int y = 0; y < size; y++) {
                    for (int x = 0; x < size; x++) {
                        var pixel = img[x, y];
                        int idx = (y * size + x) * 4;
                        rgba[idx + 0] = pixel.R;
                        rgba[idx + 1] = pixel.G;
                        rgba[idx + 2] = pixel.B;
                        rgba[idx + 3] = pixel.A;
                    }
                }

                var bitmap = new WriteableBitmap(
                    new Avalonia.PixelSize(size, size),
                    new Avalonia.Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Rgba8888,
                    Avalonia.Platform.AlphaFormat.Unpremul);

                using (var fb = bitmap.Lock()) {
                    Marshal.Copy(rgba, 0, fb.Address, rgba.Length);
                }

                return bitmap;
            }
            catch {
                return null;
            }
        }

        /// <summary>
        /// Loads full-size RGBA data for a custom texture (for terrain atlas injection).
        /// </summary>
        public byte[]? LoadTextureRgba(CustomTextureEntry entry, int width = 512, int height = 512) {
            var imagePath = _store.GetImagePath(entry);
            if (!File.Exists(imagePath)) return null;

            try {
                using var img = ReadImage(imagePath);
                if (img.Width != width || img.Height != height) {
                    img.Mutate(x => x.Resize(width, height));
                }

                var rgba = new byte[width * height * 4];
                for (int y = 0; y < height; y++) {
                    for (int x = 0; x < width; x++) {
                        var pixel = img[x, y];
                        int idx = (y * width + x) * 4;
                        rgba[idx + 0] = pixel.R;
                        rgba[idx + 1] = pixel.G;
                        rgba[idx + 2] = pixel.B;
                        rgba[idx + 3] = pixel.A;
                    }
                }
                return rgba;
            }
            catch {
                return null;
            }
        }
    }
}
