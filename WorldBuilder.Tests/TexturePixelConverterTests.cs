using Acme.Dat;
using System.Buffers.Binary;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Services;

namespace WorldBuilder.Tests;

public class TexturePixelConverterTests {
    private static readonly byte[] RedBlue = [0, 0, 255, 255, 255, 0, 0, 0x88];

    [Theory]
    [InlineData(PixelFormat.PFID_A8R8G8B8, "0000FFFFFF000088")]
    [InlineData(PixelFormat.PFID_X8R8G8B8, "0000FF42FF000042")]
    [InlineData(PixelFormat.PFID_R8G8B8, "0000FFFF0000")]
    [InlineData(PixelFormat.PFID_R5G6B5, "00F81F00")]
    [InlineData(PixelFormat.PFID_A8, "FF88")]
    public void RetailPixelsPreserveStorageLayoutAndUnusedChannels(PixelFormat format, string expectedHex) {
        var expected = Convert.FromHexString(expectedHex);
        var original = new RenderSurface { Width = 2, Height = 1, Format = (uint)format,
            SourceData = Enumerable.Repeat((byte)0x42, expected.Length).ToArray() };
        Assert.Equal(expected, TexturePixelConverter.ToRetail(original, RedBlue));
        Assert.All(original.SourceData, b => Assert.Equal((byte)0x42, b));
    }

    [Theory]
    [InlineData(4, "00FF0F80")]
    [InlineData(7, "00F81F00")]
    [InlineData(8, "FF00000000FF")]
    [InlineData(10, "FF00000000FF")]
    [InlineData(11, "FF88")]
    public void LegacyImageRetainsItsOriginalKindHeaderAndAlignment(int kind, string expectedHex) {
        var expected = Convert.FromHexString(expectedHex);
        byte[] original = InlineImage(kind, expected.Length);
        var before = original.ToArray();
        byte[] updated = TexturePixelConverter.ToLegacy(0x05000001, original, RedBlue);
        Assert.Equal(before, original);
        Assert.Equal(before[..16], updated[..16]);
        Assert.Equal(expected, updated[16..(16 + expected.Length)]);
        Assert.Equal(before[(16 + expected.Length)..], updated[(16 + expected.Length)..]);
        Assert.True(LegacyModelTextureDecoder.TryDecodeTexture(0x05000001, updated, out _, out var image));
        Assert.Equal(2, image.Width);
        if (kind == 4) Assert.Equal(RedBlue, image.SourceData);
        if (kind == 11) Assert.Equal(2, image.SourceData.Length);
    }

    [Fact]
    public void LegacyTerrainSeparatesColorPlanesWhileDirectImagesInterleaveRgb() {
        byte[] bgra = [3, 2, 1, 255, 6, 5, 4, 255];
        byte[] terrain = TexturePixelConverter.ToLegacy(0x05000001, InlineImage(10, 6), bgra);
        Assert.Equal(new byte[] { 1, 4, 2, 5, 3, 6 }, terrain[16..22]);
        Assert.True(LegacyModelTextureDecoder.TryDecodeTexture(0x05000001, terrain, out _, out var decoded));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, decoded.SourceData);
        var original = LegacyDirectRenderSurface.Encode(0x06000001, 2, 1, new byte[6]);
        var direct = TexturePixelConverter.ToLegacy(0x06000001, original, bgra);
        Assert.Equal(decoded.SourceData, direct[12..]);
        Assert.True(LegacyModelTextureDecoder.TryDecodeRenderSurface(direct, out var image));
        Assert.Equal(bgra, image.SourceData);
        Assert.False(LegacyModelTextureDecoder.TryDecodeRenderSurface(direct[..^1], out _));
        BinaryPrimitives.WriteInt32LittleEndian(direct.AsSpan(4), int.MaxValue);
        Assert.False(LegacyModelTextureDecoder.TryDecodeRenderSurface(direct, out _));
    }

    [Fact]
    public void InvalidAndIndexedTargetsFailBeforeWriting() {
        Assert.Throws<InvalidDataException>(() => TexturePixelConverter.ToLegacy(0x05000001, InlineImage(2, 6), RedBlue));
        Assert.Throws<InvalidDataException>(() => TexturePixelConverter.ToLegacy(0x05000002, InlineImage(4, 4), RedBlue));
        Assert.Throws<InvalidDataException>(() => TexturePixelConverter.ToLegacy(0x05000001, InlineImage(10, 4), RedBlue));
        Assert.Throws<InvalidDataException>(() => TexturePixelConverter.ToLegacy(0x05000001, InlineImage(10, 6), RedBlue[..^1]));
        Assert.Throws<InvalidDataException>(() => TexturePixelConverter.ValidateTarget(int.MaxValue, int.MaxValue));
        Assert.Throws<InvalidDataException>(() => TexturePixelConverter.ValidateRetail(new RenderSurface {
            Width = 2, Height = 1, Format = (uint)PixelFormat.PFID_R8G8B8, SourceData = [1, 2] }));
    }

    [Fact]
    public void NewIdsCannotEscapeTheirRecordFamily() {
        Assert.Equal(0x06FF0001u, CustomTextureStore.AllocateGid(0x06000000, [0xF6000002, 0x06FFFFFF]));
        Assert.Equal(0x0800F002u, CustomTextureStore.AllocateSurfaceGid([0x0800F001, 0x0800FFFF]));
        Assert.Throws<InvalidOperationException>(() =>
            CustomTextureStore.AllocateSurfaceGid(Enumerable.Range(0x0800F001, 4095).Select(i => (uint)i)));
    }

    [Theory]
    [InlineData("ACME_DM_DAT", true)]
    [InlineData("ACME_EOR_DAT", false)]
    public void AvailableTerrainFixturesRoundTripAllReferencedPixelPayloads(string variable, bool legacy) {
        string? path = System.Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path)) return;
        using IDatReaderWriter reader = legacy ? new LegacyDatReader(path) : new DefaultDatReaderWriter(path, DatAccessType.Read);
        Assert.True(reader.TryGet<Region>(0x13000000, out var region));
        Assert.NotNull(region.LandSurf);
        var records = region.LandSurf.TexMerge.TerrainDesc;
        Assert.NotEmpty(records);
        foreach (var desc in records) {
            uint texture = desc.TerrainTex.TextureId;
            Assert.True(reader.TryGet<SurfaceTexture>(texture, out var st));
            uint image = Assert.Single(st.Textures);
            Assert.True(reader.TryGet<RenderSurface>(image, out var rs));
            if (legacy) {
                Assert.True(reader.TryGetFileBytes(DatArchive.Portal, texture, out var bytes));
                Assert.Equal(PixelFormat.PFID_R8G8B8, rs.FormatEnum);
                var bgra = new byte[rs.Width * rs.Height * 4];
                for (int i = 0; i < rs.Width * rs.Height; i++) {
                    bgra[4 * i] = rs.SourceData[3 * i + 2];
                    bgra[4 * i + 1] = rs.SourceData[3 * i + 1];
                    bgra[4 * i + 2] = rs.SourceData[3 * i];
                    bgra[4 * i + 3] = 255;
                }
                Assert.Equal(bytes, TexturePixelConverter.ToLegacy(texture, bytes!, bgra));
            }
            else {
                Assert.Equal(PixelFormat.PFID_A8R8G8B8, rs.FormatEnum);
                byte[] encoded = TexturePixelConverter.ToRetail(rs, rs.SourceData);
                Assert.True(rs.SourceData.AsSpan().SequenceEqual(encoded), $"Changed retail terrain image 0x{image:X8}.");
                Assert.True(reader.TryGetFileBytes(DatArchive.Portal, image, out var bytes)
                    || reader.TryGetFileBytes(DatArchive.Highres, image, out bytes));
                Assert.True(bytes.AsSpan().SequenceEqual(DatNativeRecords.Pack(rs)), $"Changed retail record 0x{image:X8}.");
            }
        }
    }

    private static byte[] InlineImage(int kind, int bytes) {
        var result = Enumerable.Repeat((byte)0xAA, (16 + bytes + 3) & ~3).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result, 0x05000001);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), kind);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), 2);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), 1);
        return result;
    }
}
