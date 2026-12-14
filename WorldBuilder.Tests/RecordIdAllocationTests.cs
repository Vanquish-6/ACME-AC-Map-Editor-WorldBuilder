using Acme.Dat;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.Tests;

public class RecordIdAllocationTests {
    [Theory]
    [InlineData(0x01000000u)]
    [InlineData(0x02000000u)]
    [InlineData(0x05000000u)]
    [InlineData(0x06000000u)]
    public void AllocateNextId_OnlySameFamilyRecordsReserveCustomIds(uint family) {
        uint[] existing = [0xF60025EF, 0xF60025F0, 0xFFFFFFFF, 0x08FF1234, family | 0x00000010, family | 0x00FF0003];
        Assert.Equal(family | 0x00FF0004, ObjSingleMeshImporter.AllocateNextId(family, existing));
    }

    [Fact]
    public void AllocateNextId_EmptyFamilyStartsAtFirstUsableCustomSlot() {
        Assert.Equal(0x06FF0001u, ObjSingleMeshImporter.AllocateNextId(0x06000000, [0xF60025EF, 0x08FFFFFF, 0x06FF0000]));
    }

    [Fact]
    public void AllocateNextId_OccupiedFamilyEndUsesAFreeEarlierSlot() {
        Assert.Equal(0x06FF0003u, ObjSingleMeshImporter.AllocateNextId(0x06000000, [0x06FFFFFF, 0x06FF0001, 0x06FF0002]));
    }

    [Theory]
    [InlineData(0x06000000u)]
    [InlineData(0xFF000000u)]
    public void AllocateNextId_FullCustomRangeFailsWithoutCrossingFamilyOrOverflow(uint family) {
        var existing = Enumerable.Range(1, 0xFFFF).Select(offset => family | 0x00FF0000u | (uint)offset);
        Assert.Throws<InvalidOperationException>(() => ObjSingleMeshImporter.AllocateNextId(family, existing));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x06000001u)]
    public void AllocateNextId_RequiresARecordFamilyBase(uint family) {
        Assert.Throws<ArgumentOutOfRangeException>(() => ObjSingleMeshImporter.AllocateNextId(family, []));
    }

    [Fact]
    public void AddTexture_WithLegacyPreviewIds_PersistsNativeFamilyPixelsThroughProjectReopen() {
        var setup = new Setup { Id = 0x02000034, NumParts = 1, Parts = [0x01000010] };
        var session = MonsterSession.FromRecords(setup, new Dictionary<uint, GfxObj> {
            [0x01000010] = new GfxObj { Id = 0x01000010, Surfaces = [0x08000001] },
        });
        byte[] pixels = [0x10, 0x20, 0x30, 0xFF, 0x40, 0x50, 0x60, 0x80];
        uint surfaceId = session.AddTexture("Willow", pixels, 2, 1, [], [], [0xF60025EF, 0xF60025F0]);
        uint textureId = session.Surfaces[surfaceId].OrigTextureId;
        uint renderId = session.SurfaceTextures[textureId].Textures.Single();
        Assert.Equal(0x06FF0001u, renderId);

        var reopened = MonsterSession.FromJson(session.ToJson());
        Assert.Equal(textureId, reopened.Surfaces[surfaceId].OrigTextureId);
        Assert.Equal(renderId, reopened.SurfaceTextures[textureId].Textures.Single());
        Assert.Equal(pixels, reopened.RenderSurfaces[renderId].SourceData);
        Assert.Equal(2, reopened.RenderSurfaces[renderId].Width);
        Assert.Equal(1, reopened.RenderSurfaces[renderId].Height);
    }
}
