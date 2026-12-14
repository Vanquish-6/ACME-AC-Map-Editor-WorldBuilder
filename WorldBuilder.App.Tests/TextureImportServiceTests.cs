using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using WorldBuilder.Services;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Models;
using WorldBuilder.Shared.Services;

namespace WorldBuilder.App.Tests;

public sealed class TextureImportServiceTests : IDisposable {
    readonly string _folder = Directory.CreateTempSubdirectory("acme-texture-").FullName;

    [Theory]
    [InlineData(DatProjectMode.Retail)]
    [InlineData(DatProjectMode.LegacyPreTod)]
    public void CustomSurfaceSurvivesProjectReopenAndNativeRecordRoundTrip(DatProjectMode mode) {
        var writer = Writer(mode);
        writer.Setup(d => d.GetAllIdsOfType<RenderSurface>()).Returns([0xF6001100u]);
        var service = Open(writer.Object);
        var entry = service.ImportDungeonSurface(ImagePath(), "Tile");
        Assert.Equal(0x06FF0001u, entry.RenderSurfaceGid);
        var records = new Dictionary<uint, byte[]>();
        writer.Setup(d => d.TryWriteFileBytes(DatArchive.Portal, It.IsAny<uint>(), It.IsAny<byte[]>(), 123))
            .Returns((DatArchive archive, uint id, byte[] data, int iteration) => records.TryAdd(id, data));
        Open(writer.Object).WriteToDats(writer.Object, 123);
        if (mode == DatProjectMode.LegacyPreTod) {
            Assert.Equal(2, records.Count);
            Assert.True(LegacyModelTextureDecoder.TryDecodeSurface(records[entry.SurfaceGid], out var surface));
            Assert.Equal(entry.SurfaceTextureGid, surface.OrigTextureId);
            Assert.True(surface.Type.HasFlag(SurfaceType.Alpha));
            Assert.True(LegacyModelTextureDecoder.TryDecodeTexture(entry.SurfaceTextureGid,
                records[entry.SurfaceTextureGid], out _, out var image));
            Assert.Equal(new byte[] { 0, 0, 255, 255, 255, 0, 0, 136 }, image.SourceData);
        }
        else {
            Assert.Equal(3, records.Count);
            var surface = DatNativeRecords.Unpack<Surface>(records[entry.SurfaceGid]);
            Assert.True(surface.Type.HasFlag(SurfaceType.Alpha));
            Assert.Equal(entry.SurfaceTextureGid, surface.OrigTextureId);
            var st = DatNativeRecords.Unpack<SurfaceTexture>(records[entry.SurfaceTextureGid]);
            Assert.Equal(entry.RenderSurfaceGid, Assert.Single(st.Textures));
            var image = DatNativeRecords.Unpack<RenderSurface>(records[entry.RenderSurfaceGid]);
            Assert.Equal(new byte[] { 0, 0, 255, 255, 255, 0, 0, 136 }, image.SourceData);
        }
    }

    [Fact]
    public void IndividualLegacyUiImageEditsUseDirectRgbRecords() {
        var reader = Writer(DatProjectMode.LegacyPreTod);
        const uint id = 0x06000051;
        byte[]? original = LegacyDirectRenderSurface.Encode(id, 2, 1, new byte[6]);
        reader.Setup(d => d.TryGetFileBytes(DatArchive.Portal, id, out original)).Returns(true);
        var portal = new PortalDatDocument(NullLogger.Instance);
        Assert.True(Open(reader.Object).TryOverwriteUiRenderSurface(ImagePath(), id, portal, out var detail), detail);
        byte[] updated = portal.GetLegacyPortalFiles()[id];
        Assert.Equal(original![..12], updated[..12]);
        Assert.Equal(new byte[] { 255, 0, 0, 0, 0, 255 }, updated[12..]);
        Assert.Equal(new byte[6], original[12..]);
    }

    [Fact]
    public void FailedReplacementLeavesPriorImageAndMetadataIntact() {
        var writer = Writer(DatProjectMode.Retail);
        var original = new RenderSurface { Id = 0x06000011, Width = 2, Height = 1,
            DataCategory = 7, Format = (uint)PixelFormat.PFID_R8G8B8, SourceData = new byte[6] };
        writer.Setup(d => d.TryGet<RenderSurface>(original.Id, out original)).Returns(true);
        var service = Open(writer.Object);
        string source = ImagePath();
        Assert.True(service.TryImportRenderSurfaceReplacement(source, original.Id, "Good", out var error), error);
        var entry = Assert.Single(service.Store.Entries);
        string image = service.Store.GetImagePath(entry);
        byte[] stored = File.ReadAllBytes(image);
        File.WriteAllText(source, "broken image");
        Assert.False(service.TryImportRenderSurfaceReplacement(source, original.Id, "Bad", out _));
        Assert.Throws<IOException>(() => service.Store.StoreImage(new CustomTextureEntry(), stream => {
            stream.WriteByte(1);
            throw new IOException("simulated encoder failure");
        }, entry));
        var reopened = Open(writer.Object);
        Assert.Equal(entry.Id, Assert.Single(reopened.Store.Entries).Id);
        Assert.Equal(stored, File.ReadAllBytes(image));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(image)!, "*.png"));
        writer.Setup(d => d.TrySave(It.IsAny<RenderSurface>(), 5)).Returns(true);
        reopened.WriteToDats(writer.Object, 5);
        writer.Verify(d => d.TrySave(It.Is<RenderSurface>(rs => rs.DataCategory == 7 && rs.Id == original.Id
            && rs.Format == original.Format && rs.SourceData.SequenceEqual(new byte[] { 0, 0, 255, 255, 0, 0 })), 5), Times.Once);
        Assert.All(original.SourceData, b => Assert.Equal(0, b));
    }

    [Fact]
    public void ExportFailsExplicitlyForCollisionMissingImageOrFailedWrite() {
        var writer = Writer(DatProjectMode.Retail);
        var service = Open(writer.Object);
        var entry = service.ImportDungeonSurface(ImagePath(), "Stone");
        writer.Setup(d => d.ContainsFile(DatArchive.Portal, entry.SurfaceGid)).Returns(true);
        Assert.Contains("already in use", Assert.Throws<InvalidDataException>(() => service.WriteToDats(writer.Object)).Message);
        writer.Verify(d => d.TryWriteFileBytes(It.IsAny<DatArchive>(), It.IsAny<uint>(), It.IsAny<byte[]>(), It.IsAny<int>()), Times.Never);
        writer.Setup(d => d.ContainsFile(DatArchive.Portal, entry.SurfaceGid)).Returns(false);
        Assert.Contains("Stone", Assert.Throws<InvalidDataException>(() => service.WriteToDats(writer.Object)).Message);
        File.Delete(service.Store.GetImagePath(entry));
        Assert.Throws<FileNotFoundException>(() => service.WriteToDats(writer.Object));
    }

    [Fact]
    public void TerrainAliasesShareOneStoredImageAndUseNativeDmPlanes() {
        var writer = Writer(DatProjectMode.LegacyPreTod);
        const uint texture = 0x05000051;
        var region = new Region { LandSurf = new LandSurf { TexMerge = new TexMerge { TerrainDesc = [
            new TMTerrainDesc { TerrainType = TerrainTextureType.Grassland, TerrainTex = new TerrainTex { TextureId = texture } },
            new TMTerrainDesc { TerrainType = TerrainTextureType.Moss, TerrainTex = new TerrainTex { TextureId = texture } }
        ] } } };
        writer.Setup(d => d.TryGet<Region>(0x13000000, out region)).Returns(true);
        byte[]? original = [0x51, 0, 0, 5, 10, 0, 0, 0, 2, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        writer.Setup(d => d.TryGetFileBytes(DatArchive.Portal, texture, out original)).Returns(true);
        var service = Open(writer.Object);
        service.ImportTerrainReplacement(ImagePath(), "Grass", TerrainTextureType.Grassland);
        service.ImportTerrainReplacement(ImagePath(), "Moss", TerrainTextureType.Moss);
        var reopened = Open(writer.Object);
        Assert.Equal("Moss", Assert.Single(reopened.Store.Entries).Name);
        Assert.Equal("Moss", reopened.Store.GetTerrainReplacement((int)TerrainTextureType.Grassland)!.Name);
        byte[]? updated = null;
        writer.Setup(d => d.TryWriteFileBytes(DatArchive.Portal, texture, It.IsAny<byte[]>(), 0))
            .Callback((DatArchive archive, uint id, byte[] bytes, int iteration) => updated = bytes).Returns(true);
        reopened.WriteToDats(writer.Object);
        Assert.Equal(new byte[] { 255, 0, 0, 0, 0, 255 }, updated![16..22]);
    }

    private TextureImportService Open(IDatReaderWriter dats) =>
        new(new CustomTextureStore(_folder), new Project { DatReaderWriter = dats, DatMode = dats.Mode });

    private static Mock<IDatReaderWriter> Writer(DatProjectMode mode) {
        var writer = new Mock<IDatReaderWriter>();
        writer.SetupGet(d => d.Mode).Returns(mode);
        return writer;
    }

    private string ImagePath() {
        string source = Path.Combine(_folder, "tile.png");
        using var image = new Image<Rgba32>(2, 1);
        image[0, 0] = new Rgba32(255, 0, 0, 255);
        image[1, 0] = new Rgba32(0, 0, 255, 136);
        image.SaveAsPng(source);
        return source;
    }

    public void Dispose() => Directory.Delete(_folder, true);
}
