using Acme.Dat;
using System.Diagnostics.CodeAnalysis;

namespace WorldBuilder.Shared.Lib;

/// <summary>Reads native Dark Majesty model materials and inline texture records for portable exports.</summary>
public static class LegacyModelTextureDecoder {
    public static bool TryDecodeSurface(byte[] bytes, [MaybeNullWhen(false)] out Surface surface) =>
        LegacyDatDecoders.TryDecodeLegacySurface(bytes, out surface);

    public static bool TryDecodePalette(byte[] bytes, [MaybeNullWhen(false)] out Palette palette) =>
        LegacyDatDecoders.TryDecodeLegacyPalette(bytes, out palette);

    public static bool TryDecodeTexture(uint textureId, byte[] bytes,
        [MaybeNullWhen(false)] out SurfaceTexture texture, [MaybeNullWhen(false)] out RenderSurface image) =>
        LegacyDatDecoders.TryDecodeSurfaceTexture(bytes, LegacyDatVersion.DarkMajesty,
            LegacyDatDecoders.CreateSyntheticRenderSurfaceId(textureId), out texture, out image);

    public static bool TryDecodeRenderSurface(byte[] bytes, [MaybeNullWhen(false)] out RenderSurface image) =>
        LegacyDatDecoders.TryDecodeDirectRenderSurface(bytes, LegacyDatVersion.DarkMajesty, out image);

    public static bool TryGetSourceTextureId(uint imageId, out uint textureId) =>
        LegacyDatDecoders.TryResolveSyntheticRenderSurfaceId(imageId, out textureId);
}
