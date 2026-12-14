using System.Buffers.Binary;
using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

/// <summary>
/// Converts editor material records to the original DM client grammar. This produces records,
/// not an archive, and deliberately emits no retail RenderSurface records.
/// Authority: DM admin 1.0.68 CSurface::UnPack (0x004652C0), ImgTex::UnPack (0x00471100),
/// ImgTex::InitOther (0x00470580), and ACRender::SetSurface (0x0057BA90).
/// </summary>
public static class LegacyModelTextureWriter {
    private const uint IndexedImage = 2;
    private const uint Argb4444Image = 4;
    private const uint Rgb565Image = 7;
    private const uint TextureFlags = (uint)(SurfaceType.Base1Image | SurfaceType.Base1ClipMap);

    /// <summary>
    /// Keeps Surface/SurfaceTexture IDs and inlines each supplied texture's one pixel image.
    /// A Surface referencing a texture absent from <paramref name="textures"/> retains that
    /// reference to the existing native record. The caller must validate base-archive closure
    /// and reserve these IDs before inserting records. Pixel precision is reduced to native
    /// RGB565 or ARGB4444; indexed images retain their indices and palette references.
    /// </summary>
    public static IReadOnlyDictionary<uint, byte[]> Encode(
        IReadOnlyDictionary<uint, Surface> surfaces,
        IReadOnlyDictionary<uint, SurfaceTexture> textures,
        IReadOnlyDictionary<uint, RenderSurface> renders) {
        ArgumentNullException.ThrowIfNull(surfaces);
        ArgumentNullException.ThrowIfNull(textures);
        ArgumentNullException.ThrowIfNull(renders);

        var result = new Dictionary<uint, byte[]>();
        var imageAlpha = new Dictionary<uint, bool>();
        foreach (var (id, texture) in textures.OrderBy(pair => pair.Key)) {
            ValidateId(id, texture.Id, 0x05, "SurfaceTexture");
            if (texture.TextureType is not (0 or 2))
                throw Invalid(id, "requires a 2D image texture");
            if (texture.Textures.Count != 1)
                throw Invalid(id, "requires exactly one pixel image; mip/variant selection must be resolved first");
            uint renderId = texture.Textures[0];
            if (!renders.TryGetValue(renderId, out var render))
                throw Invalid(id, $"references missing RenderSurface 0x{renderId:X8}");
            if (render.Id != renderId)
                throw Invalid(id, $"RenderSurface key 0x{renderId:X8} differs from its record ID 0x{render.Id:X8}");
            uint paletteId = render.DefaultPaletteId;
            if (paletteId == 0 && IsIndexed(render.Format)) {
                var overrides = surfaces.Values.Where(surface => surface.OrigTextureId == id)
                    .Select(surface => surface.OrigPaletteId).Where(value => value != 0).Distinct().ToArray();
                if (overrides.Length == 1) paletteId = overrides[0];
            }
            var encoded = EncodeImage(id, render, paletteId);
            result.Add(id, encoded.Bytes);
            imageAlpha.Add(id, encoded.HasAlpha);
        }

        foreach (var (id, surface) in surfaces.OrderBy(pair => pair.Key)) {
            // Retail Surface payloads omit the record ID; a deserialized Surface can have Id=0.
            ValidateId(id, surface.Id, 0x08, "Surface", allowUnsetRecordId: true);
            bool textured = (surface.Stype & TextureFlags) != 0;
            uint flags = surface.Stype;
            if (textured) {
                ValidateId(surface.OrigTextureId, surface.OrigTextureId, 0x05, "texture reference");
                if (surface.OrigPaletteId != 0)
                    ValidateId(surface.OrigPaletteId, surface.OrigPaletteId, 0x04, "palette reference");
                // DM ACRender::SetSurface enables blending for flag 0x100 (source alpha),
                // using source/destination modes 5/6. A 32-bit editor image's alpha would
                // otherwise be ignored by a plain Base1Image material in that native path.
                if (imageAlpha.GetValueOrDefault(surface.OrigTextureId)
                    && (flags & (uint)(SurfaceType.Alpha | SurfaceType.InvAlpha | SurfaceType.Base1ClipMap)) == 0)
                    flags |= (uint)SurfaceType.Alpha;
            }
            if (!float.IsFinite(surface.Translucency) || !float.IsFinite(surface.Luminosity) || !float.IsFinite(surface.Diffuse))
                throw Invalid(id, "material values must be finite");

            var bytes = new byte[textured ? 28 : 24];
            WriteUInt(bytes, 0, id);
            WriteUInt(bytes, 4, flags);
            int scalarOffset;
            if (textured) {
                WriteUInt(bytes, 8, surface.OrigTextureId);
                WriteUInt(bytes, 12, surface.OrigPaletteId);
                scalarOffset = 16;
            }
            else {
                WriteUInt(bytes, 8, surface.ColorValue);
                scalarOffset = 12;
            }
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(scalarOffset), surface.Translucency);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(scalarOffset + 4), surface.Luminosity);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(scalarOffset + 8), surface.Diffuse);
            result.Add(id, bytes);
        }
        return result;
    }

    public static bool TryEncode(
        IReadOnlyDictionary<uint, Surface> surfaces,
        IReadOnlyDictionary<uint, SurfaceTexture> textures,
        IReadOnlyDictionary<uint, RenderSurface> renders,
        out IReadOnlyDictionary<uint, byte[]> records,
        out string? error) {
        try {
            records = Encode(surfaces, textures, renders);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException) {
            records = new Dictionary<uint, byte[]>();
            error = ex.Message;
            return false;
        }
    }

    private static (byte[] Bytes, bool HasAlpha) EncodeImage(uint id, RenderSurface image, uint paletteId) {
        long count = (long)image.Width * image.Height;
        if (image.Width <= 0 || image.Height <= 0 || count > (int.MaxValue - 20) / 4)
            throw Invalid(id, "image dimensions are invalid or its payload is too large");
        int pixels = (int)count;
        var source = image.SourceData;
        uint nativeType;
        byte[] payload;
        bool hasAlpha = false;
        switch ((PixelFormat)image.Format) {
            case PixelFormat.PFID_A8R8G8B8:
            case PixelFormat.PFID_X8R8G8B8: {
                RequireSize(id, source, pixels * 4);
                bool useAlpha = image.Format == (uint)PixelFormat.PFID_A8R8G8B8;
                hasAlpha = useAlpha && Enumerable.Range(0, pixels).Any(i => source[i * 4 + 3] != 255);
                nativeType = hasAlpha ? Argb4444Image : Rgb565Image;
                payload = new byte[pixels * 2];
                for (int i = 0; i < pixels; i++) {
                    int offset = i * 4;
                    ushort value = hasAlpha
                        ? (ushort)(Nibble(source[offset + 3]) << 12 | Nibble(source[offset + 2]) << 8
                            | Nibble(source[offset + 1]) << 4 | Nibble(source[offset]))
                        : Pack565(source[offset + 2], source[offset + 1], source[offset]);
                    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(i * 2), value);
                }
                break;
            }
            case PixelFormat.PFID_R8G8B8:
                RequireSize(id, source, pixels * 3);
                nativeType = Rgb565Image;
                payload = new byte[pixels * 2];
                for (int i = 0; i < pixels; i++)
                    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(i * 2), Pack565(source[i * 3], source[i * 3 + 1], source[i * 3 + 2]));
                break;
            case PixelFormat.PFID_R5G6B5:
                RequireSize(id, source, pixels * 2);
                nativeType = Rgb565Image;
                payload = source.ToArray();
                break;
            case PixelFormat.PFID_P8:
            case PixelFormat.PFID_INDEX16: {
                RequireSize(id, source, pixels * (image.Format == (uint)PixelFormat.PFID_P8 ? 1 : 2));
                ValidateId(paletteId, paletteId, 0x04, "indexed-image default palette");
                nativeType = IndexedImage;
                payload = new byte[pixels + 4];
                for (int i = 0; i < pixels; i++) {
                    ushort index = image.Format == (uint)PixelFormat.PFID_P8
                        ? source[i] : BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(i * 2));
                    if (index > 255)
                        throw Invalid(id, $"palette index {index} cannot be represented as native INDEX8");
                    payload[i] = (byte)index;
                }
                WriteUInt(payload, pixels, paletteId);
                break;
            }
            case PixelFormat.PFID_A8:
                RequireSize(id, source, pixels);
                // ALPHA_ONLY is a native merge input without a standalone hardware color
                // texture. Expand it to white plus alpha, matching the editor's A8 preview.
                nativeType = Argb4444Image;
                payload = new byte[pixels * 2];
                for (int i = 0; i < pixels; i++)
                    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(i * 2), (ushort)(Nibble(source[i]) << 12 | 0x0FFF));
                hasAlpha = source.Any(alpha => alpha != 255);
                break;
            default:
                throw Invalid(id, $"pixel format 0x{image.Format:X8} requires an explicit supported DM conversion");
        }
        // ImgTex::UnPack consumes tightly packed pixels (and the INDEX8 palette), then ALIGN_PTR.
        var bytes = new byte[checked((16 + payload.Length + 3) & ~3)];
        WriteUInt(bytes, 0, id);
        WriteUInt(bytes, 4, nativeType);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), image.Width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), image.Height);
        payload.CopyTo(bytes, 16);
        return (bytes, hasAlpha);
    }

    private static bool IsIndexed(uint format) => format is (uint)PixelFormat.PFID_INDEX16 or (uint)PixelFormat.PFID_P8;
    private static int Nibble(byte value) => (value + 8) / 17;
    private static ushort Pack565(byte red, byte green, byte blue) =>
        (ushort)((red >> 3) << 11 | (green >> 2) << 5 | blue >> 3);
    private static void WriteUInt(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
    private static void RequireSize(uint id, byte[] source, int expected) {
        if (source.Length != expected)
            throw Invalid(id, $"requires exactly {expected} source bytes, got {source.Length}");
    }
    private static void ValidateId(uint id, uint recordId, byte prefix, string kind, bool allowUnsetRecordId = false) {
        if ((id >> 24) != prefix || (id != recordId && !(allowUnsetRecordId && recordId == 0)))
            throw Invalid(id, $"invalid {kind} ID or dictionary key/record-ID mismatch");
    }
    private static InvalidDataException Invalid(uint id, string reason) =>
        new($"DM texture/material 0x{id:X8}: {reason}.");
}
