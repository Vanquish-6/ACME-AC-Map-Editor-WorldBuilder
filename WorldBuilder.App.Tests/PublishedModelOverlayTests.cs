using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WorldBuilder.Editors.Landscape;
using WorldBuilder.Editors.MonsterBuilder;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.App.Tests;

public class PublishedModelOverlayTests {
    const uint SetupId = 0x02FF0001;
    const uint GfxId = 0x01FF0001;
    const uint SurfaceId = 0x08FF0001;
    const uint TextureId = 0x05FF0001;
    const uint ImageId = 0x06FF0001;

    [Fact]
    public void ReadOnlyLegacyProject_FindsAndReloadsPublishedSetupWithItsTexture() {
        var dats = ReadOnlyDats();
        var portal = PublishedPortal();
        var vm = new MonsterBuilderViewModel();
        Field(vm, "_dats", dats.Object);
        Field(vm, "_portal", portal);
        vm.SetupFilter = "02FF0001";
        vm.FindSetupsCommand.Execute(null);
        Assert.Equal("0x02FF0001", Assert.Single(vm.SetupMatches));

        vm.SetupIdText = "0x02FF0001";
        vm.LoadSetupCommand.Execute(null);
        Assert.True(vm.Session != null, vm.StatusText);
        Assert.Equal(SetupId, vm.Session.WorkingSetup!.Id);
        Assert.Single(vm.Session.GfxById[GfxId].Polygons);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, vm.Session.RenderSurfaces[ImageId].SourceData);
        Assert.NotSame(Entry<Setup>(portal, SetupId), vm.Session.WorkingSetup);
        Assert.NotSame(Entry<RenderSurface>(portal, ImageId), vm.Session.RenderSurfaces[ImageId]);

        // Saving a reopened Monster Builder project must retain the pixels.
        var saved = MonsterSession.FromJson(vm.Session.ToJson());
        Assert.Equal(vm.Session.RenderSurfaces[ImageId].SourceData, saved.RenderSurfaces[ImageId].SourceData);
        Assert.False(dats.Object.CanWrite);
        dats.VerifyGet(reader => reader.CanWrite, Times.Once);
        dats.Verify(reader => reader.GetAllIdsOfType<Setup>(), Times.Once);
        dats.VerifyNoOtherCalls();
    }

    [Fact]
    public void RendererLookup_ResolvesPublishedGeometryAndTextureChainBeforeBaseDat() {
        var dats = ReadOnlyDats();
        var portal = PublishedPortal();
        // Exercise the CPU record resolution used by both GPU preparation
        // paths. Its renderer/shader constructor requires an actual GL context.
        var manager = (StaticObjectManager)RuntimeHelpers.GetUninitializedObject(typeof(StaticObjectManager));
        Field(manager, "_dats", dats.Object);
        Field(manager, "_portalDoc", portal);
        Assert.Same(Entry<Setup>(portal, SetupId), Lookup<Setup>(manager, SetupId));
        Assert.Same(Entry<GfxObj>(portal, GfxId), Lookup<GfxObj>(manager, GfxId));
        var surface = Lookup<Surface>(manager, SurfaceId);
        var texture = Lookup<SurfaceTexture>(manager, surface.OrigTextureId);
        var image = Lookup<RenderSurface>(manager, Assert.Single(texture.Textures));
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, image.SourceData);
        dats.VerifyNoOtherCalls();
    }

    [Fact]
    public void InSessionTexture_TakesPrecedenceOverItsPublishedCopy() {
        var manager = (StaticObjectManager)RuntimeHelpers.GetUninitializedObject(typeof(StaticObjectManager));
        Field(manager, "_dats", ReadOnlyDats().Object);
        Field(manager, "_portalDoc", PublishedPortal());
        var edited = new RenderSurface { Id = ImageId, Width = 1, Height = 1, SourceData = [255, 0, 0, 255] };
        manager.RecordOverlay = (type, id) => type == typeof(RenderSurface) && id == ImageId ? edited : null;
        Assert.Same(edited, Lookup<RenderSurface>(manager, ImageId));
    }

    static Mock<IDatReaderWriter> ReadOnlyDats() {
        var dats = new Mock<IDatReaderWriter>(MockBehavior.Strict);
        dats.SetupGet(reader => reader.CanWrite).Returns(false);
        dats.Setup(reader => reader.GetAllIdsOfType<Setup>()).Returns([]);
        return dats;
    }

    static PortalDatDocument PublishedPortal() {
        var portal = new PortalDatDocument(NullLogger.Instance);
        var gfx = new GfxObj { Id = GfxId, Surfaces = [SurfaceId],
            VertexArray = new VertexArray { VertexType = VertexType.CSWVertexType, Vertices = new() {
                [0] = Vertex(Vector3.Zero), [1] = Vertex(Vector3.UnitX), [2] = Vertex(Vector3.UnitY),
            } }, Polygons = new() { [0] = GfxObjMesh.Triangle(0, 1, 2, 0) } };
        GfxObjMesh.Commit(gfx, topologyChanged: true);
        portal.SetEntry(SetupId, new Setup { Id = SetupId, NumParts = 1, Parts = [GfxId] });
        portal.SetEntry(GfxId, gfx);
        portal.SetEntry(SurfaceId, new Surface { Id = SurfaceId, Type = SurfaceType.Base1Image, OrigTextureId = TextureId });
        portal.SetEntry(TextureId, new SurfaceTexture { Id = TextureId, Textures = [ImageId] });
        portal.SetEntry(ImageId, new RenderSurface { Id = ImageId, Width = 1, Height = 1,
            Format = (uint)PixelFormat.PFID_A8R8G8B8, SourceData = [0, 0, 255, 255] });
        var reopened = new PortalDatDocument(NullLogger.Instance);
        Assert.True(reopened.LoadFromProjection(portal.SaveToProjection()));
        return reopened;
    }

    static SWVertex Vertex(Vector3 position) => new() {
        Origin = position, Normal = Vector3.UnitZ, UVs = [new Vec2Duv { U = 0, V = 0 }],
    };

    static T Entry<T>(PortalDatDocument portal, uint id) where T : class, IDatRecord, new() {
        Assert.True(portal.TryGetEntry<T>(id, out var record));
        return record!;
    }

    static T Lookup<T>(StaticObjectManager manager, uint id) where T : class, IDatRecord, new() {
        var lookup = typeof(StaticObjectManager).GetMethod("TryGetRecord", BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(typeof(T));
        object?[] arguments = [id, null];
        Assert.True((bool)lookup.Invoke(manager, arguments)!);
        return (T)arguments[1]!;
    }

    static void Field(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
