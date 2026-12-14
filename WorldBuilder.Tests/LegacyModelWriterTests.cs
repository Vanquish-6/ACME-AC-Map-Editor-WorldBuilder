using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.Tests;

public class LegacyModelWriterTests {
    [Fact]
    public void GfxObj_WritesDenseIdsAndNativeListWithoutChangingSource() {
        var gfx = Mesh();
        gfx.Polygons[700] = Face(42, 90, 7);
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out var error), error);
        Assert.Equal(256, bytes.Length);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes, LegacyDatVersion.DarkMajesty, out var decoded));
        Assert.Equal(new ushort[] { 0, 1, 2 }, decoded!.VertexEntryOrder);
        Assert.Equal(new ushort[] { 0, 1 }, decoded.Polygons.Keys.OrderBy(id => id));
        Assert.Equal(new ushort[] { 0, 1, 2 }, decoded.Polygons[0].VertexIds);
        var root = decoded.DrawingBSP!.Root!;
        Assert.Equal(BSPNodeType.BPIN, root.Type);
        Assert.Equal(BSPNodeType.Leaf, root.PosNode!.Type);
        Assert.Equal(BSPNodeType.Leaf, root.NegNode!.Type);
        Assert.Equal(new ushort[] { 0, 1 }, root.Polygons);
        Assert.Empty(decoded.TrailingData);
        // Check native tags as well as the normalized editor representation.
        // The DM shadow walker requires both children on this drawing branch.
        Assert.Equal(0x4250494Eu, BitConverter.ToUInt32(bytes, 196));
        Assert.Equal(0x4C454146u, BitConverter.ToUInt32(bytes, 216));
        Assert.Equal(0x4C454146u, BitConverter.ToUInt32(bytes, 224));
        Assert.Equal(new ushort[] { 7, 42, 90 }, gfx.VertexArray.Vertices.Keys.OrderBy(id => id));
        Assert.Equal(new ushort[] { 7, 42, 90 }, gfx.Polygons[600].VertexIds);
        Assert.Equal(new ushort[] { 600, 700 }, gfx.Polygons.Keys.OrderBy(id => id));
        Assert.Empty(gfx.VertexEntryOrder);
    }

    [Fact]
    public void GfxObj_PreservesCollisionLeafAndRemapsItsPolygonReferences() {
        var gfx = Mesh();
        gfx.Flags |= 1;
        gfx.PhysicsPolygons[900] = Face(7, 42, 90);
        gfx.PhysicsBSP = new PhysicsBSPTree { Root = new PhysicsBSPNode {
            Type = BSPNodeType.Leaf, LeafIndex = 17, Solid = 1,
            BoundingSphere = new SphereBounds { Origin = Vector3.Zero, Radius = 2 }, Polygons = [900],
        } };
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out var error), error);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes, LegacyDatVersion.DarkMajesty, out var decoded));
        Assert.Equal(new ushort[] { 0 }, decoded!.PhysicsPolygons.Keys);
        var leaf = decoded.PhysicsBSP!.Root!;
        Assert.Equal(BSPNodeType.Leaf, leaf.Type);
        Assert.Equal(17, leaf.LeafIndex);
        Assert.Equal(1, leaf.Solid);
        Assert.Equal(new ushort[] { 0 }, leaf.Polygons);
        Assert.Equal(new ushort[] { 900 }, gfx.PhysicsBSP.Root!.Polygons);
    }

    [Fact]
    public void GfxObj_CollisionOnlyDoesNotRequireMaterialsOrSuppressedUvs() {
        var gfx = Mesh();
        gfx.Flags = 1;
        gfx.Surfaces.Clear();
        gfx.Polygons.Clear();
        foreach (var vertex in gfx.VertexArray.Vertices.Values) vertex.UVs.Clear();
        gfx.PhysicsPolygons[900] = new Polygon {
            VertexIds = [7, 42, 90], PosSurface = -1, NegSurface = -1,
            SidesType = 0, Stippling = StipplingType.NoPos | StipplingType.NoNeg,
        };
        gfx.PhysicsBSP = new PhysicsBSPTree { Root = new PhysicsBSPNode {
            Type = BSPNodeType.Leaf, LeafIndex = 0, Solid = 1,
            BoundingSphere = new SphereBounds { Origin = Vector3.Zero, Radius = 2 }, Polygons = [900],
        } };
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out var error), error);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes, LegacyDatVersion.DarkMajesty, out var decoded));
        Assert.Empty(decoded!.Surfaces);
        Assert.Empty(decoded.Polygons);
        Assert.Empty(decoded.PhysicsPolygons[0].PosUVIndices);
        Assert.Equal(-1, decoded.PhysicsPolygons[0].PosSurface);
        Assert.Equal(-1, decoded.PhysicsPolygons[0].NegSurface);
        Assert.Equal(1u, BitConverter.ToUInt32(bytes, 4));
    }

    [Fact]
    public void GfxObj_PrefersRawPhysicsAfterTopologyChanged() {
        var gfx = Mesh();
        gfx.Flags |= 1;
        gfx.PhysicsPolygons[600] = Face(7, 42, 90);
        gfx.Physics = new GfxObjPhysics {
            PhysicsBspBytes = RetailBspBytes.PhysicsLeaf([600], Vector3.Zero, 3),
        };
        gfx.PhysicsBSP = new PhysicsBSPTree { Root = new PhysicsBSPNode {
            Type = BSPNodeType.Leaf, Polygons = [999], // stale donor tree must not win
        } };
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out var error), error);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes, LegacyDatVersion.DarkMajesty, out var decoded));
        Assert.Equal(3f, decoded!.PhysicsBSP!.Root!.BoundingSphere!.Radius);
        Assert.Equal(new ushort[] { 0 }, decoded.PhysicsBSP.Root.Polygons);
        Assert.Equal(new ushort[] { 999 }, gfx.PhysicsBSP.Root!.Polygons);
    }

    [Fact]
    public void GfxObj_RejectsNarrowIndexOverflowAndInvalidUv() {
        var gfx = Mesh();
        gfx.Polygons.Clear();
        var face = Face(7, 42, 90);
        for (int i = 0; i <= LegacyModelWriter.MaxAddressedPolygons; i++)
            gfx.Polygons[(ushort)i] = face;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out var error));
        Assert.Empty(bytes);
        Assert.Contains("32768", error);
        gfx = Mesh();
        gfx.VertexArray.Vertices[7].UVs[0].U = float.NaN;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out error));
        Assert.Contains("not finite", error);
        gfx = Mesh();
        gfx.Polygons[600].PosUVIndices[0] = 1;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out error));
        Assert.Contains("UV index", error);
    }

    [Fact]
    public void GfxObj_RejectsPhysicsWithNoTreeAndDoesNotInventCollision() {
        var gfx = Mesh();
        gfx.Flags |= 1;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out var error));
        Assert.Contains("no readable physics BSP", error);
        gfx.Flags = 2;
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out error), error);
        Assert.Equal(2u, BitConverter.ToUInt32(bytes, 4));
    }

    [Fact]
    public void GfxObj_RejectsMissingBackMaterialOnlyWhenNativePathUsesIt() {
        var gfx = Mesh();
        gfx.Polygons[600].NegSurface = -1;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out var error));
        Assert.Contains("Two-sided polygon negative surface", error);
        gfx.Polygons[600].SidesType = 0;
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out error), error);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes, LegacyDatVersion.DarkMajesty, out var decoded));
        Assert.Equal(-1, decoded!.Polygons[0].NegSurface);
        Assert.Equal(0, decoded.Polygons[0].SidesType);
    }

    [Fact]
    public void GfxObj_RejectsRendererBufferAndSignedUvOverflow() {
        var gfx = Mesh();
        gfx.Polygons[600].VertexIds = Enumerable.Repeat((ushort)7, 26).ToList();
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out var error));
        Assert.Contains("3..25 corners", error);
        gfx = Mesh();
        gfx.VertexArray.Vertices[7].UVs = Enumerable.Range(0, 129).Select(_ => new Vec2Duv()).ToList();
        gfx.Polygons[600].PosUVIndices[0] = 128;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out error));
        Assert.Contains("0..127", error);
        gfx.Polygons[600].PosUVIndices[0] = 127;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out error));
        Assert.Contains("more than 128 UV pairs", error);
        gfx.VertexArray.Vertices[7].UVs.RemoveAt(128);
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out error), error);
    }

    [Fact]
    public void GfxObj_PreservesTinyFiniteFacesButRejectsUnrepresentablePlanes() {
        var gfx = Mesh();
        gfx.VertexArray.Vertices[42].Origin = Vector3.UnitX * 1e-5f;
        gfx.VertexArray.Vertices[90].Origin = Vector3.UnitY * 1e-5f;
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out var error), error);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes, LegacyDatVersion.DarkMajesty, out var decoded));
        Assert.Single(decoded!.Polygons);
        Assert.Equal(gfx.VertexArray.Vertices[42].Origin, decoded.VertexArray.Vertices[1].Origin);

        gfx.VertexArray.Vertices[42].Origin = Vector3.UnitX * 1e-15f;
        gfx.VertexArray.Vertices[90].Origin = Vector3.UnitY * 1e-15f;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out error));
        Assert.Contains("zero area", error); // cross squared underflows to zero.
        gfx.VertexArray.Vertices[42].Origin = Vector3.UnitX * 1e15f;
        gfx.VertexArray.Vertices[90].Origin = Vector3.UnitY * 1e15f;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out error));
        Assert.Contains("non-finite plane", error); // cross is finite; its square is not.
        gfx.VertexArray.Vertices[42].Origin = Vector3.Zero;
        gfx.VertexArray.Vertices[90].Origin = Vector3.UnitY;
        Assert.False(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out error));
        Assert.Contains("zero area", error);
    }

    [Fact]
    public void Setup_PreservesNativeMetadataHooksAndWxyzQuaternion() {
        var setup = DonorSetup();
        Assert.True(LegacyModelWriter.TryEncodeSetup(setup, out var bytes, out var error), error);
        var decoded = DatNativeRecords.Unpack<Setup>(bytes);
        Assert.Equal(setup.Flags, decoded.Flags);
        Assert.Equal(setup.Parts, decoded.Parts);
        Assert.Equal(setup.ParentIndex, decoded.ParentIndex);
        Assert.Equal(setup.DefaultScale[0], decoded.DefaultScale[0]);
        Assert.Equal(setup.HoldingLocations[12].Frame.Orientation, decoded.HoldingLocations[12].Frame.Orientation);
        Assert.Equal(setup.PlacementFrames[Placement.Resting].HookData,
            decoded.PlacementFrames[Placement.Resting].HookData);
        Assert.Equal(setup.PlacementFrames[Placement.Resting].Frames[0].Orientation,
            decoded.PlacementFrames[Placement.Resting].Frames[0].Orientation);
        Assert.Equal(setup.DefaultMtableId, decoded.DefaultMtableId);
        Assert.Equal(setup.DefaultAnimId, decoded.DefaultAnimId);
        Assert.Equal(setup.DefaultScriptId, decoded.DefaultScriptId);
        Assert.Equal(setup.DefaultStableId, decoded.DefaultStableId);
        Assert.Equal(setup.DefaultPhstableId, decoded.DefaultPhstableId);
        Assert.Equal(0x55, decoded.Lights[3].Color.Red);
        Assert.Equal(setup.CylSpheres[0].Height, decoded.CylSpheres[0].Height);
        // The writer never calls BeforeSerialize on its donor: these remain unset.
        Assert.Empty(setup.PlacementFrameList);
        Assert.Empty(setup.HoldingLocationsEntries);
        Assert.Equal(0u, setup.PlacementFrames[Placement.Resting].Key);
    }

    [Fact]
    public void Setup_RejectsLostFramesOrMalformedHookBytes() {
        var setup = DonorSetup();
        setup.PlacementFrames[Placement.Resting].Frames.Clear();
        Assert.False(LegacyModelWriter.TryEncodeSetup(setup, out _, out var error));
        Assert.Contains("every part", error);
        setup = DonorSetup();
        setup.PlacementFrames[Placement.Resting].HookData = [1, 0, 0, 0]; // count one, missing hook
        Assert.False(LegacyModelWriter.TryEncodeSetup(setup, out _, out error));
        Assert.Contains("full native parsing", error);
    }

    [Fact]
    public void AvailableCarenziDonor_SetupRoundTripsExactNativeBytes() {
        // Local corpus evidence is optional on CI; synthetic grammar tests above
        // are unconditional. Use the same legacy archive measured in the spec.
        var directory = System.Environment.GetEnvironmentVariable("ACME_DM_DISC_DAT");
        if (string.IsNullOrWhiteSpace(directory)) return;
        if (!File.Exists(Path.Combine(directory, "portal.dat"))) return;
        using var dats = new LegacyDatReader(directory);
        Assert.True(dats.TryGetFileBytes(DatArchive.Portal, 0x02000A95, out var original));
        var setup = DatNativeRecords.Unpack<Setup>(original!);
        Assert.True(LegacyModelWriter.TryEncodeSetup(setup, out var encoded, out var error), error);
        Assert.Equal(original, encoded);
        Assert.Equal(23, setup.Parts.Count);
        foreach (uint id in setup.Parts.Distinct()) {
            Assert.True(dats.TryGetFileBytes(DatArchive.Portal, id, out var raw));
            Assert.True(LegacyDatDecoders.TryDecodeGfxObj(raw!, LegacyDatVersion.DarkMajesty, out var gfx));
            Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx!, out var bytes, out error), $"0x{id:X8}: {error}");
            Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes, LegacyDatVersion.DarkMajesty, out var copy));
            Assert.Equal(gfx!.Polygons.Count, copy!.Polygons.Count);
            Assert.Equal(gfx.VertexArray.Vertices.Count, copy.VertexArray.Vertices.Count);
            Assert.Empty(copy.TrailingData);
        }
    }

    static GfxObj Mesh() => new() {
        Id = 0x01FF1234, Flags = 2, Surfaces = [0x08000001],
        VertexArray = new VertexArray { Vertices = new Dictionary<ushort, SWVertex> {
            [7] = Vertex(Vector3.Zero), [42] = Vertex(Vector3.UnitX), [90] = Vertex(Vector3.UnitY),
        } },
        Polygons = new Dictionary<ushort, Polygon> { [600] = Face(7, 42, 90) },
    };

    static SWVertex Vertex(Vector3 position) => new() {
        Origin = position, Normal = Vector3.UnitZ, UVs = [new Vec2Duv { U = position.X, V = position.Y }],
    };

    static Polygon Face(ushort a, ushort b, ushort c) => new() {
        VertexIds = [a, b, c], PosSurface = 0, NegSurface = 0,
        SidesType = 2, Stippling = StipplingType.Positive,
        PosUVIndices = [0, 0, 0], NegUVIndices = [0, 0, 0],
    };

    static Setup DonorSetup() => new() {
        Id = 0x02FF1234, Flags = 3, NumParts = 1, Parts = [0x01FF1234],
        ParentIndex = [uint.MaxValue], DefaultScale = [new float[] { 1, 2, 3 }],
        HoldingLocations = new Dictionary<uint, SetupLocation> { [12] = new() {
            PartId = 0, Frame = new Frame { Origin = new Vector3(1, 2, 3), Orientation = Quaternion.Identity },
        } },
        PlacementFrames = new Dictionary<Placement, SetupPlacement> { [Placement.Resting] = new() {
            Frames = [new Frame { Origin = new Vector3(4, 5, 6), Orientation = new Quaternion(.5f, .5f, .5f, .5f) }],
            HookData = [1, 0, 0, 0, 0, 0, 0, 0], // one native AnimDone hook
        } },
        CylSpheres = [new CylSphere { Radius = 1, Height = 2 }],
        Spheres = [new Acme.Dat.Sphere { Radius = 1 }],
        Height = 2, Radius = 1, StepUpHeight = .2f, StepDownHeight = .3f,
        SortingSphere = new Acme.Dat.Sphere { Radius = 3 }, SelectionSphere = new Acme.Dat.Sphere { Radius = 4 },
        Lights = new Dictionary<uint, LightInfo> { [3] = new() {
            Color = new SetupLightColor { Red = 0x55, Alpha = 0xFF }, Intensity = 1, Falloff = 2, ConeAngle = 3,
        } },
        DefaultAnimId = 0x03000001, DefaultScriptId = 0x33000002, DefaultMtableId = 0x090000BD,
        DefaultStableId = 0x20000001, DefaultPhstableId = 0x34000001,
    };
}
