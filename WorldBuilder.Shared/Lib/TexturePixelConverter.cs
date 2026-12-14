using Acme.Dat;
using System.Buffers.Binary;

namespace WorldBuilder.Shared.Lib;

/// <summary>Replaces one existing image without changing its storage layout or ID.</summary>
public static class TexturePixelConverter {
    public static bool HasTransparency(ReadOnlySpan<byte> bgra) {
        for (int i = 3; i < bgra.Length; i += 4)
            if (bgra[i] != 255) return true;
        return false;
    }

    public static void ValidateTarget(int width, int height) {
        if (width is < 1 or > 4096 || height is < 1 or > 4096)
            throw new InvalidDataException($"Invalid texture size {width}×{height}. Each dimension must be 1–4096 pixels.");
    }

    public static void ValidateRetail(RenderSurface target) {
        ValidateTarget(target.Width, target.Height);
        int count = target.Width * target.Height;
        int length = target.FormatEnum switch {
            PixelFormat.PFID_A8R8G8B8 or PixelFormat.PFID_X8R8G8B8 => count * 4,
            PixelFormat.PFID_R8G8B8 => count * 3,
            PixelFormat.PFID_R5G6B5 => count * 2,
            PixelFormat.PFID_A8 => count,
            _ => throw new InvalidDataException($"Replacing {target.FormatEnum} is unsupported. Import a new surface instead.")
        };
        if (target.SourceData.Length != length)
            throw new InvalidDataException($"Image 0x{target.Id:X8} requires {length} bytes, found {target.SourceData.Length}.");
    }

    public static byte[] ToRetail(RenderSurface target, ReadOnlySpan<byte> bgra) {
        ValidateRetail(target);
        int count = target.Width * target.Height;
        if (bgra.Length != count * 4) throw new InvalidDataException("Expected exactly four BGRA bytes per pixel.");
        if (target.FormatEnum == PixelFormat.PFID_A8R8G8B8) return bgra.ToArray();
        var result = new byte[target.SourceData.Length];
        for (int i = 0; i < count; i++) {
            var pixel = bgra.Slice(i * 4, 4);
            switch (target.FormatEnum) {
                case PixelFormat.PFID_X8R8G8B8:
                    pixel[..3].CopyTo(result.AsSpan(i * 4));
                    result[i * 4 + 3] = target.SourceData[i * 4 + 3];
                    break;
                case PixelFormat.PFID_R8G8B8:
                    pixel[..3].CopyTo(result.AsSpan(i * 3));
                    break;
                case PixelFormat.PFID_R5G6B5:
                    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(i * 2), Rgb565(pixel));
                    break;
                case PixelFormat.PFID_A8:
                    result[i] = pixel[3];
                    break;
            }
        }
        return result;
    }

    public static (int Width, int Height) ValidateLegacy(uint id, ReadOnlySpan<byte> original) {
        if (id >> 24 == 0x06 && LegacyDirectRenderSurface.TryParse(original, out uint directId, out int w, out int h)
            && directId == id) {
            ValidateTarget(w, h);
            return (w, h);
        }
        if (id >> 24 != 0x05 || original.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(original) != id)
            throw new InvalidDataException($"Invalid DM image record 0x{id:X8}.");
        int width = BinaryPrimitives.ReadInt32LittleEndian(original[8..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(original[12..]);
        ValidateTarget(width, height);
        uint kind = BinaryPrimitives.ReadUInt32LittleEndian(original[4..]);
        int bytesPerPixel = kind switch {
            4 or 7 => 2,
            5 or 0x15 => 4,
            8 or 10 or 0x14 => 3,
            11 or 0x1C => 1,
            2 => throw new InvalidDataException("This DM texture uses palette indices. Import a new surface to preserve its palette and clip map."),
            _ => throw new InvalidDataException($"Unsupported DM ImgTex type {kind}.")
        };
        int expected = 16 + width * height * bytesPerPixel;
        if (original.Length != expected && original.Length != ((expected + 3) & ~3))
            throw new InvalidDataException($"DM image 0x{id:X8} has an unexpected payload length.");
        return (width, height);
    }

    public static byte[] ToLegacy(uint id, ReadOnlySpan<byte> original, ReadOnlySpan<byte> bgra) {
        var (width, height) = ValidateLegacy(id, original);
        int count = width * height;
        if (bgra.Length != count * 4) throw new InvalidDataException("Expected exactly four BGRA bytes per pixel.");
        byte[] result = original.ToArray(); // Preserve the original header, kind and trailing alignment.
        bool direct = id >> 24 == 0x06;
        uint kind = direct ? 8u : BinaryPrimitives.ReadUInt32LittleEndian(original[4..]);
        var data = result.AsSpan(direct ? LegacyDirectRenderSurface.HeaderSize : 16);
        for (int i = 0; i < count; i++) {
            var pixel = bgra.Slice(i * 4, 4);
            switch (kind) {
                case 4:
                    ushort value = (ushort)(Nibble(pixel[3]) << 12 | Nibble(pixel[2]) << 8 | Nibble(pixel[1]) << 4 | Nibble(pixel[0]));
                    BinaryPrimitives.WriteUInt16LittleEndian(data[(i * 2)..], value);
                    break;
                case 5 or 0x15:
                    pixel.CopyTo(data[(i * 4)..]);
                    break;
                case 7:
                    BinaryPrimitives.WriteUInt16LittleEndian(data[(i * 2)..], Rgb565(pixel));
                    break;
                case 8 or 0x14:
                    data[i * 3] = pixel[2];
                    data[i * 3 + 1] = pixel[1];
                    data[i * 3 + 2] = pixel[0];
                    break;
                case 10: // DM terrain has separate R, G and B planes.
                    data[i] = pixel[2];
                    data[count + i] = pixel[1];
                    data[count * 2 + i] = pixel[0];
                    break;
                case 11 or 0x1C:
                    data[i] = pixel[3];
                    break;
            }
        }
        return result;
    }

    private static ushort Rgb565(ReadOnlySpan<byte> pixel) =>
        (ushort)((pixel[2] >> 3) << 11 | (pixel[1] >> 2) << 5 | pixel[0] >> 3);
    private static int Nibble(byte value) => (value + 8) / 17;
}
