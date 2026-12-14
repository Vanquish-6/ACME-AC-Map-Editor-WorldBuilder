using System.Collections.ObjectModel;
using Acme.Dat;
using MessagePack;

namespace WorldBuilder.Shared.Lib.MonsterBuilder;

/// <summary>
/// Captured on the editing thread and then owned exclusively by the renderer.
/// Records remain mutable for existing render infrastructure, but share no mutable
/// data with the session. Do not hand these records back to editing controls.
/// </summary>
public sealed class MonsterPreviewAssets {
    public Setup Setup { get; }
    public IReadOnlyDictionary<uint, GfxObj> Gfx { get; }
    readonly Dictionary<(Type Type, uint Id), IDatRecord> _records = [];

    MonsterPreviewAssets(Setup setup, IReadOnlyDictionary<uint, GfxObj> gfx,
        IReadOnlyDictionary<uint, Surface> surfaces,
        IReadOnlyDictionary<uint, SurfaceTexture> textures,
        IReadOnlyDictionary<uint, RenderSurface> images) {
        Setup = Copy(setup);
        Setup.HoldingLocations = Copy(setup.HoldingLocations);
        Setup.ConnectionPoints = Copy(setup.ConnectionPoints);
        Setup.Lights = Copy(setup.Lights);
        Setup.PlacementFrames = Copy(setup.PlacementFrames);
        var meshes = gfx.ToDictionary(p => p.Key, p => CopyMesh(p.Value));
        Gfx = new ReadOnlyDictionary<uint, GfxObj>(meshes);
        _records[(typeof(Setup), Setup.Id)] = Setup;
        foreach (var pair in meshes) _records[(typeof(GfxObj), pair.Key)] = pair.Value;
        foreach (var pair in surfaces) {
            var surface = Copy(pair.Value);
            surface.Id = pair.Value.Id; // compatibility-only ID is not MessagePack data.
            _records[(typeof(Surface), pair.Key)] = surface;
        }
        foreach (var pair in textures) _records[(typeof(SurfaceTexture), pair.Key)] = Copy(pair.Value);
        foreach (var pair in images) _records[(typeof(RenderSurface), pair.Key)] = Copy(pair.Value);
    }

    public static MonsterPreviewAssets Capture(MonsterSession session) => Capture(
        session.WorkingSetup ?? throw new InvalidOperationException("Load a Setup before capturing its preview."),
        session.GfxById, session.Surfaces, session.SurfaceTextures, session.RenderSurfaces);

    public static MonsterPreviewAssets Capture(Setup setup, IReadOnlyDictionary<uint, GfxObj> gfx,
        IReadOnlyDictionary<uint, Surface>? surfaces = null,
        IReadOnlyDictionary<uint, SurfaceTexture>? textures = null,
        IReadOnlyDictionary<uint, RenderSurface>? images = null) =>
        new(setup, gfx, surfaces ?? new Dictionary<uint, Surface>(),
            textures ?? new Dictionary<uint, SurfaceTexture>(), images ?? new Dictionary<uint, RenderSurface>());

    /// <summary>Renderer overlay lookup; deliberately captures no session or UI state.</summary>
    public IDatRecord? Lookup(Type type, uint id) => _records.GetValueOrDefault((type, id));

    public IDatRecord? TryGetTextureRecord(Type type, uint id) => Lookup(type, id);

    // Unlike DatNativeRecords.CloneMessagePack, never call BeforeSerialize on
    // the source: it rewrites entry lists and placement keys in the live editor.
    static T Copy<T>(T source) => MessagePackSerializer.Deserialize<T>(MessagePackSerializer.Serialize(source));

    static GfxObj CopyMesh(GfxObj source) {
        var mesh = Copy(source);
        mesh.Vertices = Copy(source.Vertices);
        mesh.RenderVertices = Copy(source.RenderVertices);
        mesh.DrawingPolygons = Copy(source.DrawingPolygons);
        mesh.Polygons = Copy(source.Polygons);
        mesh.PhysicsPolygons = Copy(source.PhysicsPolygons);
        mesh.VertexArray = new VertexArray {
            VertexType = source.VertexArray.VertexType,
            Vertices = source.VertexArray.Vertices.ToDictionary(p => p.Key, p => new SWVertex {
                Origin = p.Value.Origin, Normal = p.Value.Normal,
                UVs = p.Value.UVs.Select(uv => new Vec2Duv { U = uv.U, V = uv.V }).ToList(),
            }),
        };
        if (source.PhysicsBSP != null) mesh.PhysicsBSP = new PhysicsBSPTree {
            Root = CopyPhysics(source.PhysicsBSP.Root, []),
        };
        if (source.DrawingBSP != null) mesh.DrawingBSP = new DrawingBSPTree {
            Root = CopyDrawing(source.DrawingBSP.Root, []),
        };
        return mesh;
    }

    static SphereBounds? CopyBounds(SphereBounds? bounds) => bounds == null ? null
        : new SphereBounds { Origin = bounds.Origin, Radius = bounds.Radius };

    static PhysicsBSPNode? CopyPhysics(PhysicsBSPNode? source, Dictionary<PhysicsBSPNode, PhysicsBSPNode> copied) {
        if (source == null) return null;
        if (copied.TryGetValue(source, out var existing)) return existing;
        var node = new PhysicsBSPNode {
            Type = source.Type, SplittingPlane = source.SplittingPlane, LeafIndex = source.LeafIndex,
            Solid = source.Solid, BoundingSphere = CopyBounds(source.BoundingSphere), Polygons = [.. source.Polygons],
        };
        copied[source] = node;
        node.PosNode = CopyPhysics(source.PosNode, copied);
        node.NegNode = CopyPhysics(source.NegNode, copied);
        return node;
    }

    static DrawingBSPNode? CopyDrawing(DrawingBSPNode? source, Dictionary<DrawingBSPNode, DrawingBSPNode> copied) {
        if (source == null) return null;
        if (copied.TryGetValue(source, out var existing)) return existing;
        var node = new DrawingBSPNode {
            Type = source.Type, SplittingPlane = source.SplittingPlane, LeafIndex = source.LeafIndex,
            BoundingSphere = CopyBounds(source.BoundingSphere), Polygons = [.. source.Polygons],
            Portals = source.Portals.Select(p => new PortalRef { PortalIndex = p.PortalIndex, PolygonId = p.PolygonId }).ToList(),
        };
        copied[source] = node;
        node.PosNode = CopyDrawing(source.PosNode, copied);
        node.NegNode = CopyDrawing(source.NegNode, copied);
        return node;
    }
}
