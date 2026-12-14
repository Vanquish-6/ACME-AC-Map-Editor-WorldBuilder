using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.Tests;

public class MonsterPreviewAssetsTests {
    [Fact]
    public void Capture_DetachesEditorGeometryAndSetupWithoutSynchronizingSource() {
        var frame = new Frame { Origin = new Vector3(1, 2, 3) };
        var placement = new SetupPlacement { Key = 999, PartFrames = [frame], HookData = [0, 0, 0, 0] };
        var setup = new Setup {
            Id = 0x02000001, NumParts = 1, Parts = [0x01000001], Flags = 2,
            DefaultScale = [new float[] { 1, 2, 3 }],
            PlacementFrames = new() { [Placement.Resting] = placement },
        };
        var vertex = new SWVertex { Origin = Vector3.UnitX, UVs = [new Vec2Duv { U = .25f, V = .75f }] };
        var polygon = new Polygon { VertexIds = [4, 5, 6], PosUVIndices = [0, 0, 0] };
        var gfx = new GfxObj {
            Id = 0x01000001, Surfaces = [0x08000001], TrailingData = [7],
            VertexArray = new VertexArray { Vertices = new() { [4] = vertex } },
            Polygons = new() { [7] = polygon },
            DrawingBSP = new DrawingBSPTree { Root = new DrawingBSPNode {
                Type = BSPNodeType.BPOL, Polygons = [7], BoundingSphere = new SphereBounds { Radius = 3 },
            } },
        };
        var sources = new Dictionary<uint, GfxObj> { [gfx.Id] = gfx };
        var snapshot = MonsterPreviewAssets.Capture(setup, sources);

        // Capture must not run BeforeSerialize/Commit on live records, including
        // the compatibility-only placement key and geometry entry arrays.
        Assert.Empty(setup.PlacementFrameList);
        Assert.Equal(999u, placement.Key);
        Assert.Empty(gfx.RenderVerticesEntries);
        Assert.Empty(gfx.DrawingPolygonsEntries);
        Assert.Same(frame, setup.PlacementFrames[Placement.Resting].PartFrames[0]);

        frame.Origin = Vector3.Zero;
        setup.DefaultScale[0][0] = 9;
        placement.HookData[0] = 9;
        vertex.Origin = Vector3.Zero;
        vertex.UVs[0].U = 1;
        polygon.VertexIds[0] = 99;
        gfx.TrailingData[0] = 9;
        gfx.DrawingBSP.Root!.BoundingSphere!.Radius = 99;
        sources.Clear();
        setup.PlacementFrames.Clear();

        Assert.Equal(new Vector3(1, 2, 3), snapshot.Setup.PlacementFrames[Placement.Resting].PartFrames[0].Origin);
        Assert.Equal(1f, snapshot.Setup.DefaultScale[0][0]);
        Assert.Equal(0, snapshot.Setup.PlacementFrames[Placement.Resting].HookData[0]);
        var captured = snapshot.Gfx[gfx.Id];
        Assert.Equal(Vector3.UnitX, captured.VertexArray.Vertices[4].Origin);
        Assert.Equal(.25f, captured.VertexArray.Vertices[4].UVs[0].U);
        Assert.Equal((ushort)4, captured.Polygons[7].VertexIds[0]);
        Assert.Equal(7, captured.TrailingData[0]);
        Assert.Equal(3, captured.DrawingBSP!.Root!.BoundingSphere!.Radius);
        captured.Polygons[7].PosUVIndices[0] = 7;
        Assert.Equal(0, polygon.PosUVIndices[0]);
    }

    [Fact]
    public void Capture_LookupKeepsOnlyDetachedSessionTextureRecords() {
        var setup = new Setup { Id = 0x02000001, NumParts = 1, Parts = [0x01000001] };
        var session = MonsterSession.FromRecords(setup, new Dictionary<uint, GfxObj> {
            [0x01000001] = new GfxObj { Id = 0x01000001 },
        });
        var surface = new Surface { Id = 0x08000001, OrigTextureId = 0x05000001, Diffuse = .75f };
        var texture = new SurfaceTexture { Id = 0x05000001, Textures = [0x06000001] };
        var image = new RenderSurface { Id = 0x06000001, Width = 1, Height = 1, SourceData = [1, 2, 3, 4] };
        session.Surfaces[surface.Id] = surface;
        session.SurfaceTextures[texture.Id] = texture;
        session.RenderSurfaces[image.Id] = image;
        var snapshot = MonsterPreviewAssets.Capture(session);

        surface.Diffuse = 0;
        texture.Textures.Clear();
        image.SourceData[0] = 99;
        session.Surfaces.Clear();
        session.SurfaceTextures.Clear();
        session.RenderSurfaces.Clear();
        session.GfxById.Clear();

        var capturedSurface = Assert.IsType<Surface>(snapshot.TryGetTextureRecord(typeof(Surface), surface.Id));
        Assert.Equal(surface.Id, capturedSurface.Id);
        Assert.Equal(.75f, capturedSurface.Diffuse);
        Assert.Equal(new uint[] { image.Id }, Assert.IsType<SurfaceTexture>(snapshot.TryGetTextureRecord(typeof(SurfaceTexture), texture.Id)).Textures);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, Assert.IsType<RenderSurface>(snapshot.TryGetTextureRecord(typeof(RenderSurface), image.Id)).SourceData);
        Assert.Null(snapshot.TryGetTextureRecord(typeof(Surface), image.Id));
        Assert.Null(snapshot.TryGetTextureRecord(typeof(RenderSurface), 0x06009999));
        Assert.Single(snapshot.Gfx);
    }

    [Fact]
    public void Capture_DoesNotResurrectClearedEditorMapsFromStaleSerializedEntries() {
        var setup = new Setup { Id = 0x02000001, PlacementFrameList = [new SetupPlacement {
            Key = (uint)Placement.Resting, PartFrames = [new Frame { Origin = Vector3.UnitZ }],
        }] };
        var gfx = new GfxObj { Id = 0x01000001, VerticesEntries = [new MapEntry<ushort, float[]> { Key = 3, Value = [1, 2, 3] }] };
        var snapshot = MonsterPreviewAssets.Capture(setup, new Dictionary<uint, GfxObj> { [gfx.Id] = gfx });
        Assert.Empty(setup.PlacementFrames);
        Assert.Empty(gfx.Vertices);
        Assert.Empty(snapshot.Setup.PlacementFrames);
        Assert.Empty(snapshot.Gfx[gfx.Id].Vertices);
        Assert.Empty(snapshot.Gfx[gfx.Id].VertexArray.Vertices);
        Assert.Empty(snapshot.Gfx[gfx.Id].Polygons);
        gfx.VerticesEntries[0].Value[0] = 99;
        Assert.Equal(1f, snapshot.Gfx[gfx.Id].VerticesEntries[0].Value[0]);
    }
}
