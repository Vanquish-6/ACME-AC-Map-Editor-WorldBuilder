using System.Buffers.Binary;
using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public class LegacyModelTextureWriterTests {
    private const uint SurfaceId = 0x08000042;
    private const uint TextureId = 0x05000042;
    private const uint RenderId = 0x06000042;
    private const uint PaletteId = 0x04000042;

    [Fact]
    public void OpaqueBgraBecomesNative565WithoutRetailImageReference() {
        var graph = Graph(PixelFormat.PFID_A8R8G8B8, 2, 1, [0, 0, 255, 255, 0, 255, 0, 255]);
        var records = Encode(graph);

        Assert.Equal(new[] { TextureId, SurfaceId }, records.Keys.OrderBy(id => id));
        var bytes = records[TextureId];
        Assert.Equal(new byte[] { 0, 0xF8, 0xE0, 7 }, bytes[16..]);
        Assert.Equal(7u, UInt(bytes, 4));
        Assert.True(LegacyDatDecoders.TryDecodeSurfaceTexture(bytes, LegacyDatVersion.DarkMajesty,
            LegacyDatDecoders.CreateSyntheticRenderSurfaceId(TextureId), out var texture, out var image));
        Assert.Equal(TextureId, texture.Id);
        Assert.Equal(2, image.Width);
        Assert.Equal(1, image.Height);
        Assert.Equal(new byte[] { 0, 0, 255, 255, 0, 255, 0, 255 }, image.SourceData);
        Assert.True(LegacyDatDecoders.TryDecodeLegacySurface(records[SurfaceId], out var surface));
        Assert.Equal(TextureId, surface.OrigTextureId);
        Assert.Equal((uint)SurfaceType.Base1Image, surface.Stype);
    }

    [Fact]
    public void AlphaBgraBecomes4444AndEnablesNativeImageAlphaWithoutMutatingEditorRecords() {
        var graph = Graph(PixelFormat.PFID_A8R8G8B8, 1, 1, [0x33, 0x66, 0x99, 0x88]);
        graph.Surface.Translucency = 0.25f;
        graph.Surface.Luminosity = 0.2f;
        graph.Surface.Diffuse = 0.8f;
        var records = Encode(graph);
        var bytes = records[TextureId];

        Assert.Equal(4u, UInt(bytes, 4));
        Assert.Equal(new byte[] { 0x63, 0x89, 0, 0 }, bytes[16..]);
        Assert.True(LegacyDatDecoders.TryDecodeSurfaceTexture(bytes, LegacyDatVersion.DarkMajesty,
            LegacyDatDecoders.CreateSyntheticRenderSurfaceId(TextureId), out _, out var image));
        Assert.Equal(new byte[] { 0x33, 0x66, 0x99, 0x88 }, image.SourceData);
        Assert.True(LegacyDatDecoders.TryDecodeLegacySurface(records[SurfaceId], out var surface));
        Assert.Equal((uint)(SurfaceType.Base1Image | SurfaceType.Alpha), surface.Stype);
        Assert.Equal(0.25f, surface.Translucency);
        Assert.Equal(0.2f, surface.Luminosity);
        Assert.Equal(0.8f, surface.Diffuse);
        Assert.Equal(SurfaceType.Base1Image, graph.Surface.Type);
        Assert.Equal((uint)PixelFormat.PFID_A8R8G8B8, graph.Image.Format);
    }

    [Fact]
    public void ExplicitInverseAlphaAndClipmapFlagsArePreserved() {
        var graph = Graph(PixelFormat.PFID_A8R8G8B8, 1, 1, [0, 0, 255, 0]);
        graph.Surface.Type = SurfaceType.Base1ClipMap | SurfaceType.InvAlpha | SurfaceType.Additive;
        var records = Encode(graph);

        Assert.Equal((uint)graph.Surface.Type, UInt(records[SurfaceId], 4));
        Assert.Equal(0x0F00, BinaryPrimitives.ReadUInt16LittleEndian(records[TextureId].AsSpan(16)));
    }

    [Fact]
    public void IndexedClipmapPreservesNativeIndexZeroAndSharedPalette() {
        var graph = Graph(PixelFormat.PFID_INDEX16, 2, 2, [0, 0, 255, 0, 8, 0, 1, 0]);
        graph.Image.DefaultPaletteId = PaletteId;
        graph.Surface.OrigPaletteId = PaletteId;
        graph.Surface.Type = SurfaceType.Base1ClipMap;
        var records = Encode(graph);
        var bytes = records[TextureId];

        Assert.Equal(2u, UInt(bytes, 4));
        Assert.Equal(new byte[] { 0, 255, 8, 1 }, bytes[16..20]);
        Assert.Equal(PaletteId, UInt(bytes, 20));
        Assert.True(LegacyDatDecoders.TryDecodeSurfaceTexture(bytes, LegacyDatVersion.DarkMajesty,
            LegacyDatDecoders.CreateSyntheticRenderSurfaceId(TextureId), out _, out var image));
        Assert.Equal(graph.Image.SourceData, image.SourceData);
        Assert.Equal(PaletteId, image.DefaultPaletteId);
        Assert.Equal((uint)SurfaceType.Base1ClipMap, UInt(records[SurfaceId], 4));
    }

    [Fact]
    public void IndexedImageCanUseUnambiguousSurfacePaletteAsDefault() {
        var graph = Graph(PixelFormat.PFID_P8, 2, 2, [0, 1, 2, 3]);
        graph.Surface.OrigPaletteId = PaletteId;

        Assert.Equal(PaletteId, UInt(Encode(graph)[TextureId], 20));
    }

    [Fact]
    public void OddPixelIndexedImageKeepsPaletteBeforeNativeAlignmentPadding() {
        var graph = Graph(PixelFormat.PFID_P8, 3, 1, [0, 1, 2]);
        graph.Image.DefaultPaletteId = PaletteId;
        var bytes = Encode(graph)[TextureId];

        Assert.Equal(24, bytes.Length);
        Assert.Equal(PaletteId, UInt(bytes, 19));
        Assert.Equal(0, bytes[23]);
        Assert.True(LegacyDatDecoders.TryDecodeSurfaceTexture(bytes, LegacyDatVersion.DarkMajesty,
            LegacyDatDecoders.CreateSyntheticRenderSurfaceId(TextureId), out _, out var image));
        Assert.Equal(PaletteId, image.DefaultPaletteId);
        Assert.Equal(new byte[] { 0, 0, 1, 0, 2, 0 }, image.SourceData);
    }

    [Fact]
    public void AlphaOnlyEditorImageBecomesStandaloneWhite4444Texture() {
        var graph = Graph(PixelFormat.PFID_A8, 2, 1, [0, 255]);
        var records = Encode(graph);

        Assert.Equal(4u, UInt(records[TextureId], 4));
        Assert.Equal(new byte[] { 0xFF, 0x0F, 0xFF, 0xFF }, records[TextureId][16..]);
        Assert.Equal((uint)(SurfaceType.Base1Image | SurfaceType.Alpha), UInt(records[SurfaceId], 4));
    }

    [Fact]
    public void RetailPaletteIndicesAreRejectedInsteadOfTruncated() {
        var graph = Graph(PixelFormat.PFID_INDEX16, 2, 2, [0, 1, 0, 0, 0, 0, 0, 0]);
        graph.Image.DefaultPaletteId = PaletteId;

        Assert.Contains("palette index 256", Assert.Throws<InvalidDataException>(() => Encode(graph)).Message);
    }

    [Fact]
    public void SolidSurfaceAndExistingNativeTextureReferencesNeedNoNewPixelRecords() {
        var solid = new Surface { Id = SurfaceId, Type = SurfaceType.Base1Solid,
            ColorValue = 0xFFAABBCC, Translucency = 0.5f, Luminosity = 0.1f, Diffuse = 0.9f };
        var records = LegacyModelTextureWriter.Encode(new Dictionary<uint, Surface> { [SurfaceId] = solid },
            new Dictionary<uint, SurfaceTexture>(), new Dictionary<uint, RenderSurface>());
        Assert.Single(records);
        Assert.Equal(24, records[SurfaceId].Length);
        Assert.True(LegacyDatDecoders.TryDecodeLegacySurface(records[SurfaceId], out var surface));
        Assert.Equal(solid.ColorValue, surface.ColorValue);
        Assert.Equal(solid.Translucency, surface.Translucency);

        var graph = Graph(PixelFormat.PFID_R8G8B8, 1, 1, [255, 0, 0]);
        records = LegacyModelTextureWriter.Encode(new Dictionary<uint, Surface> { [SurfaceId] = graph.Surface },
            new Dictionary<uint, SurfaceTexture>(), new Dictionary<uint, RenderSurface>());
        Assert.Single(records);
        Assert.Equal(TextureId, UInt(records[SurfaceId], 8));
    }

    [Fact]
    public void UnsupportedOrIncompleteTextureProducesNoPartialResult() {
        var graph = Graph(PixelFormat.PFID_DXT1, 4, 4, new byte[8]);
        Assert.False(LegacyModelTextureWriter.TryEncode(
            new Dictionary<uint, Surface> { [SurfaceId] = graph.Surface },
            new Dictionary<uint, SurfaceTexture> { [TextureId] = graph.Texture },
            new Dictionary<uint, RenderSurface> { [RenderId] = graph.Image }, out var records, out var error));
        Assert.Empty(records);
        Assert.Contains("explicit supported DM conversion", error);

        Assert.Contains("missing RenderSurface", Assert.Throws<InvalidDataException>(() =>
            LegacyModelTextureWriter.Encode(new Dictionary<uint, Surface>(),
                new Dictionary<uint, SurfaceTexture> { [TextureId] = graph.Texture },
                new Dictionary<uint, RenderSurface>())).Message);
    }

    [Fact]
    public void RecordIdMismatchAndShortPayloadAreRejected() {
        var graph = Graph(PixelFormat.PFID_R8G8B8, 1, 1, [255, 0]);
        Assert.Contains("exactly 3", Assert.Throws<InvalidDataException>(() => Encode(graph)).Message);
        graph.Texture.Id++;
        Assert.Contains("mismatch", Assert.Throws<InvalidDataException>(() => Encode(graph)).Message);
    }

    private static (Surface Surface, SurfaceTexture Texture, RenderSurface Image) Graph(
        PixelFormat format, int width, int height, byte[] bytes) => (
        new Surface { Id = SurfaceId, Type = SurfaceType.Base1Image, OrigTextureId = TextureId, Diffuse = 1 },
        new SurfaceTexture { Id = TextureId, Type = TextureType.Texture2D, Textures = [RenderId] },
        new RenderSurface { Id = RenderId, Width = width, Height = height, Format = (uint)format, SourceData = bytes });

    private static IReadOnlyDictionary<uint, byte[]> Encode((Surface Surface, SurfaceTexture Texture, RenderSurface Image) graph) =>
        LegacyModelTextureWriter.Encode(new Dictionary<uint, Surface> { [SurfaceId] = graph.Surface },
            new Dictionary<uint, SurfaceTexture> { [TextureId] = graph.Texture },
            new Dictionary<uint, RenderSurface> { [RenderId] = graph.Image });
    private static uint UInt(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
}
