using Acme.Dat;
using Avalonia.Platform.Storage;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using WorldBuilder.Editors.Dungeon;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.Lib;

/// <summary>A prepared OBJ and its portable material/image companions. Preparation performs no file writes.</summary>
public sealed record MonsterObjPackage(string ObjText, IReadOnlyDictionary<string, byte[]> Companions, int TextureCount) {
    /// <summary>Use new companion names when a chosen folder already contains the default names.</summary>
    public MonsterObjPackage WithCompanionSuffix(string suffix) {
        if (string.IsNullOrEmpty(suffix) || suffix.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new ArgumentException("Choose a simple companion suffix.", nameof(suffix));
        var names = Companions.Keys.ToDictionary(name => name,
            name => Path.GetFileNameWithoutExtension(name) + suffix + Path.GetExtension(name), StringComparer.Ordinal);
        string obj = ObjText;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (name, bytes) in Companions) {
            if (name.EndsWith(".mtl", StringComparison.Ordinal)) {
                obj = obj.Replace("mtllib " + name, "mtllib " + names[name], StringComparison.Ordinal);
                string mtl = Encoding.UTF8.GetString(bytes);
                foreach (var (oldName, newName) in names) {
                    mtl = mtl.Replace("map_Kd " + oldName, "map_Kd " + newName, StringComparison.Ordinal)
                        .Replace("map_d -imfchan a " + oldName, "map_d -imfchan a " + newName, StringComparison.Ordinal);
                }
                files[names[name]] = Encoding.UTF8.GetBytes(mtl);
            }
            else files[names[name]] = bytes;
        }
        return new MonsterObjPackage(obj, files, TextureCount);
    }
}

/// <summary>Exports Monster Builder's current geometry and surfaces without relying on a GPU or generation cache.</summary>
public static class MonsterObjPackageExport {
    public const string BottomOriginMarker = "# ACME texture V: bottom-origin";

    public static Task ExportAsync(MonsterSession session, IStorageFile file, IDatReaderWriter? dats = null,
        PortalDatDocument? portal = null, int? partIndex = null) =>
        WriteAsync(file, Build(session, file.Name, dats, portal, partIndex));

    /// <summary>Writes companions before replacing the OBJ; colliding companion names are retained.</summary>
    public static async Task WriteAsync(IStorageFile file, MonsterObjPackage package) {
        using var folder = await file.GetParentAsync()
            ?? throw new IOException("The selected location does not allow companion files. Choose a folder that can hold the OBJ, MTL, and PNGs.");
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var item in folder.GetItemsAsync()) {
            existing.Add(item.Name);
            item.Dispose();
        }
        if (package.Companions.Keys.Any(existing.Contains))
            package = package.WithCompanionSuffix("_" + Guid.NewGuid().ToString("N")[..8]);
        foreach (var (name, bytes) in package.Companions) {
            using var companion = await folder.CreateFileAsync(name) ?? throw new IOException($"Could not create companion file '{name}'.");
            await using var output = await companion.OpenWriteAsync();
            output.SetLength(0);
            await output.WriteAsync(bytes);
        }
        await using var objOutput = await file.OpenWriteAsync();
        objOutput.SetLength(0);
        await using var writer = new StreamWriter(objOutput);
        await writer.WriteAsync(package.ObjText);
    }

    public static MonsterObjPackage Build(MonsterSession session, string objName, IDatReaderWriter? dats = null,
        PortalDatDocument? portal = null, int? partIndex = null) {
        var records = new ExportRecords(dats, portal);
        return Build(session, objName, records.Get, partIndex);
    }

    /// <summary>The fallback supplies source/overlay records; session records always take precedence.</summary>
    public static MonsterObjPackage Build(MonsterSession session, string objName,
        Func<Type, uint, IDatRecord?> fallback, int? partIndex = null) {
        string original = partIndex.HasValue ? session.ExportPartObj(partIndex.Value) : session.ExportSetupObj();
        string stem = SafeStem(objName);
        string mtlName = stem + ".mtl";
        var companions = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var mtl = new StringBuilder("# ACME Monster Builder materials\n");
        int textureCount = 0;

        foreach (string materialName in ObjPartImport.ScanMaterials(original).Materials) {
            if (!materialName.StartsWith("surface_", StringComparison.Ordinal)
                || !MonsterIds.TryParse(materialName[8..], out uint surfaceId))
                throw new InvalidDataException($"Cannot resolve exported material '{materialName}'.");
            var surface = Get<Surface>(surfaceId);
            if (!float.IsFinite(surface.Translucency))
                throw new InvalidDataException($"Surface 0x{surfaceId:X8} has invalid translucency.");
            float opacity = Math.Clamp(1f - surface.Translucency, 0f, 1f);
            mtl.AppendLine().AppendLine("newmtl " + materialName);
            if (surface.Type.HasFlag(SurfaceType.Base1Solid)) {
                var colour = ColorARGB.FromPacked(surface.ColorValue);
                mtl.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"Kd {colour.Red / 255f:R} {colour.Green / 255f:R} {colour.Blue / 255f:R}"));
            }
            else {
                var texture = Get<SurfaceTexture>(surface.OrigTextureId);
                if (texture.Textures.Count == 0)
                    throw new InvalidDataException($"SurfaceTexture 0x{texture.Id:X8} has no image records.");
                var images = texture.Textures.Select(id => Get<RenderSurface>(id)).ToArray();
                // Retain the largest available level instead of exporting a browser thumbnail/mip.
                var image = images.OrderByDescending(value => (long)value.Width * value.Height).First();
                uint paletteId = surface.OrigPaletteId != 0 ? surface.OrigPaletteId : image.DefaultPaletteId;
                Palette? palette = image.FormatEnum is PixelFormat.PFID_INDEX16 or PixelFormat.PFID_P8 ? Get<Palette>(paletteId) : null;
                byte[] rgba = DecodeImage(image, palette, surface.Type.HasFlag(SurfaceType.Base1ClipMap));
                if (surface.Type.HasFlag(SurfaceType.InvAlpha)) {
                    for (int i = 3; i < rgba.Length; i += 4) rgba[i] = (byte)(255 - rgba[i]);
                }
                string imageName = $"{stem}_surface_{surfaceId:X8}.png";
                using var png = Image.LoadPixelData<Rgba32>(rgba, image.Width, image.Height);
                using var memory = new MemoryStream();
                png.SaveAsPng(memory);
                companions.Add(imageName, memory.ToArray());
                textureCount++;
                mtl.AppendLine("Kd 1 1 1").AppendLine("map_Kd " + imageName);
                bool alpha = Enumerable.Range(0, image.Width * image.Height).Any(index => rgba[index * 4 + 3] < 255);
                if (alpha) mtl.AppendLine("map_d -imfchan a " + imageName);
            }
            mtl.AppendLine(string.Create(CultureInfo.InvariantCulture, $"d {opacity:R}"));
            mtl.AppendLine("Ks 0 0 0").AppendLine("illum 1");
        }
        companions.Add(mtlName, Encoding.UTF8.GetBytes(mtl.ToString()));
        var obj = new StringBuilder().AppendLine(BottomOriginMarker).AppendLine("mtllib " + mtlName);
        foreach (string line in original.Split('\n')) {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("vt ", StringComparison.Ordinal)) {
                var values = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (values.Length < 3 || !float.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float u)
                    || !float.TryParse(values[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
                    || !float.IsFinite(u) || !float.IsFinite(v))
                    throw new InvalidDataException("The model contains an invalid texture coordinate.");
                obj.AppendLine(string.Create(CultureInfo.InvariantCulture, $"vt {u:R} {1f - v:R}"));
            }
            else obj.AppendLine(line.TrimEnd('\r'));
        }
        return new MonsterObjPackage(obj.ToString(), companions, textureCount);

        T Get<T>(uint id) where T : class, IDatRecord {
            if (session.TryGetTextureRecord(typeof(T), id) is T local) return local;
            if (fallback(typeof(T), id) is T source) return source;
            throw new InvalidDataException($"Cannot export material: {typeof(T).Name} 0x{id:X8} is missing from the session and project DATs.");
        }
    }

    static string SafeStem(string name) {
        string stem = Path.GetFileNameWithoutExtension(name);
        stem = new string(stem.Select(character => char.IsLetterOrDigit(character) || character is '_' or '-' ? character : '_').ToArray());
        return string.IsNullOrWhiteSpace(stem) ? "monster" : stem;
    }

    static byte[] DecodeImage(RenderSurface image, Palette? palette, bool clipMap) {
        if (image.Width <= 0 || image.Height <= 0 || (long)image.Width * image.Height > 4096L * 4096)
            throw new InvalidDataException($"Image 0x{image.Id:X8} has invalid or excessive dimensions.");
        int pixels = checked(image.Width * image.Height);
        var source = image.SourceData;
        var rgba = new byte[pixels * 4];
        bool legacy = LegacyDatReader.IsSyntheticRenderSurfaceId(image.Id);
        int bytesPerPixel = image.FormatEnum switch {
            PixelFormat.PFID_A8R8G8B8 or PixelFormat.PFID_X8R8G8B8 => 4,
            PixelFormat.PFID_R8G8B8 => 3,
            PixelFormat.PFID_INDEX16 or PixelFormat.PFID_R5G6B5 => 2,
            PixelFormat.PFID_A8 or PixelFormat.PFID_P8 => 1,
            _ => 0,
        };
        if (bytesPerPixel > 0 && source.Length < (long)pixels * bytesPerPixel)
            throw new InvalidDataException($"Image 0x{image.Id:X8} has incomplete pixel data.");
        if (image.FormatEnum is PixelFormat.PFID_DXT1 or PixelFormat.PFID_DXT3 or PixelFormat.PFID_DXT5) {
            int blocks = checked(((image.Width + 3) / 4) * ((image.Height + 3) / 4));
            int required = checked(blocks * (image.FormatEnum == PixelFormat.PFID_DXT1 ? 8 : 16));
            if (source.Length < required) throw new InvalidDataException($"Image 0x{image.Id:X8} has incomplete compressed data.");
            return image.FormatEnum == PixelFormat.PFID_DXT1
                ? SurfaceBrowserViewModel.DecompressDxt1(source, image.Width, image.Height)
                : SurfaceBrowserViewModel.DecompressDxt5(source, image.Width, image.Height, image.FormatEnum == PixelFormat.PFID_DXT3);
        }
        if (image.FormatEnum == PixelFormat.PFID_CUSTOM_RAW_JPEG) {
            using var jpeg = Image.Load<Rgba32>(source);
            if (jpeg.Width != image.Width || jpeg.Height != image.Height)
                throw new InvalidDataException($"Image 0x{image.Id:X8} dimensions disagree with its JPEG.");
            jpeg.CopyPixelDataTo(rgba);
            return rgba;
        }
        if (bytesPerPixel == 0) throw new NotSupportedException($"Cannot export image 0x{image.Id:X8}: unsupported pixel format {image.FormatEnum}.");
        for (int i = 0; i < pixels; i++) {
            int output = i * 4;
            switch (image.FormatEnum) {
                case PixelFormat.PFID_A8R8G8B8:
                case PixelFormat.PFID_X8R8G8B8:
                    rgba[output] = source[output + 2]; rgba[output + 1] = source[output + 1]; rgba[output + 2] = source[output];
                    rgba[output + 3] = image.FormatEnum == PixelFormat.PFID_X8R8G8B8 ? (byte)255 : source[output + 3];
                    break;
                case PixelFormat.PFID_R8G8B8:
                    // Legacy COLOR_SEP expansion stores RGB planes; retail D3D R8G8B8 is packed BGR.
                    rgba[output] = source[i * 3 + (legacy ? 0 : 2)]; rgba[output + 1] = source[i * 3 + 1];
                    rgba[output + 2] = source[i * 3 + (legacy ? 2 : 0)]; rgba[output + 3] = 255;
                    break;
                case PixelFormat.PFID_R5G6B5:
                    ushort rgb = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(i * 2));
                    rgba[output] = (byte)((rgb >> 11) * 255 / 31); rgba[output + 1] = (byte)(((rgb >> 5) & 63) * 255 / 63);
                    rgba[output + 2] = (byte)((rgb & 31) * 255 / 31); rgba[output + 3] = 255;
                    break;
                case PixelFormat.PFID_A8:
                    rgba[output] = rgba[output + 1] = rgba[output + 2] = 255; rgba[output + 3] = source[i];
                    break;
                case PixelFormat.PFID_INDEX16:
                case PixelFormat.PFID_P8:
                    int index = image.FormatEnum == PixelFormat.PFID_INDEX16 ? BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(i * 2)) : source[i];
                    bool expand = !legacy && image.FormatEnum == PixelFormat.PFID_INDEX16 && palette!.Colors.Count == 256;
                    int paletteIndex = expand ? index / 8 : index;
                    if (paletteIndex >= palette!.Colors.Count)
                        throw new InvalidDataException($"Image 0x{image.Id:X8} references missing palette colour {index}.");
                    var colour = ColorARGB.FromPacked(palette.Colors[paletteIndex]);
                    rgba[output] = colour.Red; rgba[output + 1] = colour.Green; rgba[output + 2] = colour.Blue;
                    // Native INDEX8 palette alpha is not the object's transparency channel.
                    rgba[output + 3] = legacy ? (byte)255 : colour.Alpha;
                    if (clipMap && (legacy ? index == 0 : index < 8)) rgba[output + 3] = 0;
                    break;
            }
        }
        return rgba;
    }

    sealed class ExportRecords {
        readonly IDatReaderWriter? _dats;
        readonly PortalDatDocument? _portal;
        readonly IReadOnlyDictionary<uint, byte[]> _legacy;
        readonly Dictionary<uint, IDatRecord> _decoded = [];

        public ExportRecords(IDatReaderWriter? dats, PortalDatDocument? portal) {
            _dats = dats; _portal = portal;
            _legacy = portal?.GetLegacyPortalFiles() ?? new Dictionary<uint, byte[]>();
        }

        public IDatRecord? Get(Type type, uint id) {
            if (_decoded.TryGetValue(id, out var decoded) && type.IsInstanceOfType(decoded)) return decoded;
            if (type == typeof(Surface)) return Get<Surface>(id);
            if (type == typeof(SurfaceTexture)) return Get<SurfaceTexture>(id);
            if (type == typeof(RenderSurface)) return Get<RenderSurface>(id);
            if (type == typeof(Palette)) return Get<Palette>(id);
            return null;
        }

        T? Get<T>(uint id) where T : class, IDatRecord, new() {
            if (_legacy.TryGetValue(id, out var bytes)) {
                if (typeof(T) == typeof(Surface) && LegacyModelTextureDecoder.TryDecodeSurface(bytes, out var surface)) return surface as T;
                if (typeof(T) == typeof(Palette) && LegacyModelTextureDecoder.TryDecodePalette(bytes, out var palette)) return palette as T;
                if (typeof(T) == typeof(SurfaceTexture) && DecodeLegacyTexture(id, bytes) is T texture) return texture;
                if (typeof(T) == typeof(RenderSurface)
                    && LegacyModelTextureDecoder.TryDecodeRenderSurface(bytes, out var render)) return render as T;
            }
            if (typeof(T) == typeof(RenderSurface) && LegacyModelTextureDecoder.TryGetSourceTextureId(id, out uint textureId)
                && _legacy.TryGetValue(textureId, out var legacyImage)) {
                DecodeLegacyTexture(textureId, legacyImage);
                if (_decoded.TryGetValue(id, out var image)) return image as T;
            }
            if (_portal != null && !_legacy.ContainsKey(id) && _portal.TryGetEntry<T>(id, out var overlay) && overlay != null) return overlay;
            return _dats != null && _dats.TryGet<T>(id, out var source) ? source : null;
        }

        SurfaceTexture? DecodeLegacyTexture(uint id, byte[] bytes) {
            if (!LegacyModelTextureDecoder.TryDecodeTexture(id, bytes, out var texture, out var render)) return null;
            _decoded[id] = texture; _decoded[render.Id] = render;
            return texture;
        }
    }
}
