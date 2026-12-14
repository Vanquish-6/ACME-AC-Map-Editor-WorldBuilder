using System.Numerics;
using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.Tests;

public class ObjConversionTests {
    const uint GfxId = 0x01FF0001;
    const uint SetupId = 0x02FF0001;
    const uint SurfaceId = 0x08000001;
    const string Triangle = "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n";

    [Fact]
    public async Task StaticImport_ChecksEverySurfaceBeforePublicationAndSurvivesArchiveReopen() {
        string directory = Path.Combine(Path.GetTempPath(), $"acme-obj-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try {
            using (var writer = DefaultDatReaderWriter.CreateEmpty(directory)) {
                var portal = new PortalDatDocument(NullLogger.Instance);
                portal.SetEntry(SurfaceId, new Surface { Id = SurfaceId, Type = SurfaceType.Base1Solid, ColorValue = 0xFFFFFFFF });
                var failure = Assert.Throws<InvalidDataException>(() => ObjSingleMeshImporter.ImportToProject(
                    "usemtl surface_0x08000003\n" + Triangle, SurfaceId, writer, portal, null, true, true));
                Assert.Contains("0x08000003", failure.Message);
                Assert.Equal(1, portal.EntryCount);
                var import = ObjSingleMeshImporter.ImportToProject("usemtl surface_0x08000003\n" + Triangle,
                    SurfaceId, writer, portal, null, true, true, replaceMissingSurfaces: true);
                Assert.Equal(0x08000003u, Assert.Single(import.ReplacedSurfaces));
                Assert.Equal(3, import.GeneratedUvs);
                Assert.Equal(GfxId, Assert.Single(import.Meshes).Id);
                Assert.Equal(SetupId, import.Setup.Id);
                var copy = new PortalDatDocument(NullLogger.Instance);
                Assert.True(copy.LoadFromProjection(portal.SaveToProjection()));
                Assert.True(await copy.SaveToDats(writer));
                writer.Flush();
            }
            using var reopened = new DefaultDatReaderWriter(directory, DatAccessType.Read);
            Assert.True(reopened.TryGet<Setup>(SetupId, out var setup));
            Assert.Equal(GfxId, Assert.Single(setup.Parts));
            Assert.True(reopened.TryGet<GfxObj>(GfxId, out var mesh));
            Assert.Single(mesh.Polygons);
            Assert.Single(mesh.PhysicsPolygons);
            Assert.Equal(SurfaceId, Assert.Single(mesh.Surfaces));
            Assert.Equal(Vector3.UnitZ, mesh.VertexArray.Vertices[2].Origin);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SingleMesh_SurvivesRetailAndDmWithIndependentIndexStreams(bool collision) {
        const string obj = """
            v 0 0 0
            v 1 0 0
            v 0 1 0
            vt 0.1 0.25
            vt 0.9 0.75
            vn 0 0 2
            f 1/2/1 2/1/1 3/1/1
            v 1 1 0
            usemtl surface_0x08000007
            f -3/-2/-1 -1/-1/-1 -2/-2/-1 # negative indices follow source declarations
            usemtl ordinary_material
            f 1/1/1 2/1/1 3/1/1
            """;
        Assert.True(ObjSingleMeshImporter.TryBuild(obj, SurfaceId, GfxId, SetupId,
            out var mesh, out var setup, out var error, ObjUpAxis.YUp, flipV: true, collision: collision), error);
        var retail = DatNativeRecords.Unpack<GfxObj>(DatNativeRecords.Pack(mesh!));
        var pose = DatNativeRecords.Unpack<Setup>(DatNativeRecords.Pack(setup!));
        Assert.Equal(GfxId, Assert.Single(pose.Parts));
        Assert.Equal(2, pose.PlacementFrames.Count);
        Assert.All(pose.PlacementFrames.Values, p => Assert.Equal(new byte[4], p.HookData));
        Assert.True(LegacyModelWriter.TryEncodeSetup(pose, out _, out error), error);
        Assert.True(LegacyModelWriter.TryEncodeGfxObj(retail, out var bytes, out error), error);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes, LegacyDatVersion.DarkMajesty, out var dm));
        foreach (var gfx in new[] { retail, dm! }) {
            Assert.Equal(3, gfx.Polygons.Count);
            Assert.Equal(collision ? 3 : 0, gfx.PhysicsPolygons.Count);
            Assert.Equal(5, gfx.VertexArray.Vertices.Count);
            Assert.Equal(new uint[] { SurfaceId, 0x08000007 }, gfx.Surfaces);
            Assert.Equal(new short[] { 0, 1, 0 }, gfx.Polygons.Values.Select(p => p.PosSurface));
            var a = gfx.VertexArray.Vertices[gfx.Polygons[0].VertexIds[0]];
            var d = gfx.VertexArray.Vertices[gfx.Polygons[1].VertexIds[1]];
            Assert.Equal(new Vector3(1, 0, 1), d.Origin);
            Assert.Equal(-Vector3.UnitY, a.Normal);
            Assert.Equal(.9f, a.UVs[0].U);
            Assert.Equal(.25f, a.UVs[0].V);
            Assert.NotEqual(gfx.Polygons[0].VertexIds[0], gfx.Polygons[2].VertexIds[0]);
            Assert.All(gfx.VertexArray.Vertices.Values, v =>
                Assert.True(Vector3.Distance(v.Origin, pose.SelectionSphere.Origin) <= pose.SelectionSphere.Radius));
        }
    }

    [Fact]
    public void LargeStaticModel_SplitsWithoutChangingPoseOrLosingTriangles() {
        string directory = Path.Combine(Path.GetTempPath(), $"acme-split-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try {
            using var dats = DefaultDatReaderWriter.CreateEmpty(directory);
            var portal = new PortalDatDocument(NullLogger.Instance);
            portal.SetEntry(SurfaceId, new Surface { Id = SurfaceId, Type = SurfaceType.Base1Solid, ColorValue = 0xFFFFFFFF });
            const int count = 21030;
            string text = "v 0 0 0\nv 1 0 0\nv 0 1 0\n" + string.Concat(Enumerable.Repeat("f 1 2 3\n", count));
            Assert.False(ObjSingleMeshImporter.TryBuild(text, SurfaceId, GfxId, SetupId, out _, out _, out var error));
            Assert.Contains("split", error);
            var import = ObjSingleMeshImporter.ImportToProject(text, SurfaceId, dats, portal, null, true, false);
            Assert.Equal(6, import.Meshes.Count);
            Assert.Equal(count, import.Meshes.Sum(gfx => gfx.Polygons.Count));
            Assert.Equal(import.Meshes.Select(mesh => mesh.Id), import.Setup.Parts);
            Assert.Equal(6, import.Setup.Parts.Distinct().Count());
            Assert.All(import.Setup.PlacementFrames.Values, pose => Assert.Equal(6, pose.Frames.Count));
            foreach (var gfx in import.Meshes) {
                Assert.True(gfx.Polygons.Count <= ObjSingleMeshImporter.TrianglesPerPart);
                Assert.True(LegacyModelWriter.TryEncodeGfxObj(gfx, out _, out var dmError), dmError);
                Assert.Equal(Vector3.UnitZ, gfx.VertexArray.Vertices[2].Origin);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("v NaN 0 0")]
    [InlineData("vn 0 0 Infinity")]
    [InlineData("vt 1e90 0")]
    [InlineData("f 1 2 4")]
    [InlineData("f 1 2 3/1")]
    [InlineData("f 1 2 3//1")]
    [InlineData("f 1 2 3///")]
    [InlineData("f 1 2 2")]
    [InlineData("f 1 2")]
    public void InvalidObj_DoesNotPublishPartialGeometry(string lastLine) {
        Assert.False(ObjSingleMeshImporter.TryBuild(Triangle + lastLine, SurfaceId, GfxId, SetupId,
            out var mesh, out var setup, out var error));
        Assert.Null(mesh);
        Assert.Null(setup);
        Assert.StartsWith("OBJ line 5:", error);
    }

    [Fact]
    public void PartialUvs_KeepExplicitZeroAndProjectOnlyMissingCorners() {
        const string obj = "v\t0 0 0\nv 2 0 0\nv 0 1 0\nvt 0 0\nvn 0 0 0\nf\t1 2/1 3//1";
        Assert.True(ObjPartImport.TryParse(obj, false, out var part, out var error), error);
        Assert.Equal(2, part!.GeneratedUvCount);
        Assert.Equal(Vector2.Zero, part.Uvs[1]);
        Assert.Equal(Vector2.UnitY, part.Uvs[2]);
        Assert.All(part.Normals, n => Assert.Equal(Vector3.UnitZ, n));
    }

    [Theory]
    [InlineData("1 2 3 4 5 6", 1)]
    [InlineData("6 5 4 3 2 1", -1)]
    public void ConcaveFace_TriangulatesInsideOutlineAndKeepsWinding(string face, int winding) {
        const string obj = "v 3 0 0\nv 3 1 0\nv 1 1 0\nv 1 3 0\nv 0 3 0\nv 0 0 0\nf ";
        Assert.True(ObjPartImport.TryParse(obj + face, false, out var part, out var error), error);
        Assert.Equal(4, part!.TriangleCount);
        float area = 0;
        var p = part.Positions;
        for (int i = 0; i < p.Count; i += 3) {
            var z = Vector3.Cross(p[i + 1] - p[i], p[i + 2] - p[i]).Z;
            Assert.Equal(winding, Math.Sign(z));
            area += MathF.Abs(z) / 2;
        }
        Assert.Equal(5f, area);
    }

    [Fact]
    public void AssembledExport_RespectsScaleNormalsAndDistinctBackMaterial() {
        const string obj = "v 0 0 0\nv 1 0 0\nv 0 1 1\nvn 0 -1 1\nf 1//1 2//1 3//1";
        Assert.True(ObjSingleMeshImporter.TryBuild(obj, SurfaceId, GfxId, SetupId, out var mesh, out var setup, out var error), error);
        setup!.Flags = SetupAssembly.HasDefaultScale;
        setup.DefaultScale = [[2, 3, 4]];
        setup.PlacementFrames[Placement.Resting].Frames[0].Origin = Vector3.UnitX;
        mesh!.Surfaces.Add(0x08000002);
        mesh.Polygons[0].SidesType = 2;
        mesh.Polygons[0].NegSurface = 1;
        foreach (var v in mesh.VertexArray.Vertices.Values) v.UVs.Add(new Vec2Duv { U = .125f, V = .75f });
        mesh.Polygons[0].NegUVIndices = [1, 1, 1];
        using var output = new StringWriter();
        WavefrontMeshExport.WriteSetupParts(setup, _ => mesh, output);
        Assert.True(ObjPartImport.TryParse(output.ToString(), false, out var part, out error), error);
        Assert.Equal(new uint[] { SurfaceId, 0x08000002 }, part!.Surfaces);
        Assert.Equal(new Vector3(1, 3, 4), part.Positions[2]);
        Assert.Equal(part.Positions[2], part.Positions[3]);
        Assert.Equal(new Vector2(.125f, .75f), part.Uvs[3]);
        Assert.True(Vector3.Distance(new Vector3(0, -.8f, .6f), part.Normals[0]) < 1e-5f);
        Assert.Equal(-part.Normals[0], part.Normals[3]);
        ObjPartImport.ConvertAssembledToLocal(part, SetupAssembly.LocalToSetup(setup, 0));
        Assert.True(Vector3.Distance(new Vector3(0, 1, 1), part.Positions[2]) < 1e-5f);
        Assert.True(Vector3.Distance(mesh.VertexArray.Vertices[0].Normal, part.Normals[0]) < 1e-5f);
    }

    [Fact]
    public void RetailRepeatedCorners_ExportOnlyTheTwoVisibleTriangles() {
        const string obj = "v 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nf 1 2 3 4";
        Assert.True(ObjSingleMeshImporter.TryBuild(obj, SurfaceId, GfxId, SetupId, out var mesh, out _, out var error), error);
        mesh!.Polygons.Remove(1);
        mesh.Polygons[0].VertexIds = [0, 0, 0, 1, 1, 1, 2, 2, 2, 3];
        mesh.Polygons[0].PosUVIndices = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        using var output = new StringWriter();
        WavefrontMeshExport.WriteGfxObj(mesh, GfxId, output);
        Assert.True(ObjPartImport.TryParse(output.ToString(), false, out var part, out error), error);
        Assert.Equal(2, part!.TriangleCount);
        Assert.Equal(new Vector3(1, 1, 0), part.Positions[2]);
        Assert.Equal(new Vector3(0, 1, 0), part.Positions[5]);
    }

    [Fact]
    public void WrongPart_DoesNotReplaceOnePartWithWholeMonster() {
        Assert.True(ObjSingleMeshImporter.TryBuild(Triangle, SurfaceId, GfxId, SetupId, out var mesh, out var setup, out var error), error);
        var session = MonsterSession.FromRecords(setup!, new Dictionary<uint, GfxObj> { [GfxId] = mesh! });
        var original = session.GfxForPart(0);
        Assert.False(session.ReplacePartFromObj(0, "g setup_02000001_part3_0x01000003\n" + Triangle, true, true, out error));
        Assert.Contains("part 0", error);
        Assert.Same(original, session.GfxForPart(0));
        Assert.False(session.CanUndo);
    }
}
