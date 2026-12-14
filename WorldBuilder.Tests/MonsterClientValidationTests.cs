using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Lib.MonsterBuilder;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public class MonsterClientValidationTests {
    [LocalClientCorpusFact]
    public void LocalCarenziCorpusKeepsSetupBytesAndValidMeshReferences() {
        string directory = System.Environment.GetEnvironmentVariable("ACME_CLIENT_VALIDATION_DAT_DIR")!;
        using var dats = new LegacyDatReader(directory);
        Assert.True(dats.TryGetFileBytes(DatArchive.Portal, 0x02000A95, out var original));
        var setup = DatNativeRecords.Unpack<Setup>(original!);
        Assert.Equal(23, setup.Parts.Count);
        Assert.True(LegacyModelWriter.TryEncodeSetup(setup, out var encoded, out var error), error);
        Assert.Equal(original, encoded);
        var meshes = new Dictionary<uint, GfxObj>();
        foreach (uint id in setup.Parts.Distinct()) {
            Assert.True(dats.TryGetFileBytes(DatArchive.Portal, id, out var raw));
            Assert.True(LegacyDatDecoders.TryDecodeGfxObj(raw!, LegacyDatVersion.DarkMajesty, out var mesh));
            meshes.Add(id, mesh!);
            Assert.True(LegacyModelWriter.TryEncodeGfxObj(mesh!, out var copy, out error), $"0x{id:X8}: {error}");
            Assert.True(LegacyDatDecoders.TryDecodeGfxObj(copy, LegacyDatVersion.DarkMajesty, out var decoded));
            Assert.Equal(mesh!.Polygons.Count, decoded!.Polygons.Count);
            Assert.Empty(decoded.TrailingData);
        }
        var report = MonsterValidation.Check(setup, meshes,
            id => dats.TryGetFileBytes(DatArchive.Portal, id, out _), null, null);
        Assert.False(report.HasFatal, string.Join("\n", report.Fatals.Select(issue => issue.Message)));
        var preview = MonsterPreviewAssets.Capture(setup, meshes);
        Assert.True(LegacyModelWriter.TryEncodeSetup(preview.Setup, out var capturedBytes, out error), error);
        Assert.Equal(original, capturedBytes);
        foreach (var pair in meshes) {
            Assert.True(LegacyModelWriter.TryEncodeGfxObj(pair.Value, out var sourceBytes, out error), error);
            Assert.True(LegacyModelWriter.TryEncodeGfxObj(preview.Gfx[pair.Key], out var previewBytes, out error), error);
            Assert.Equal(sourceBytes, previewBytes);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    public void ActivePositiveUvListMustCoverExactlyEveryCorner(int count) {
        var gfx = Mesh(Vector3.Zero, Vector3.UnitX, Vector3.UnitY);
        gfx.Polygons[0].PosUVIndices = Enumerable.Repeat((byte)0, count).ToList();
        Assert.Contains(Check(gfx).Fatals, issue => issue.Message.Contains("positive texture coordinate"));
    }

    [Fact]
    public void SuppressedPositiveUvsAreNotConsumed() {
        var gfx = Mesh(Vector3.Zero, Vector3.UnitX, Vector3.UnitY);
        gfx.Polygons[0].Stippling |= StipplingType.NoPos;
        gfx.Polygons[0].PosUVIndices = [255]; // stale editor data, absent on wire
        foreach (var vertex in gfx.VertexArray.Vertices.Values) vertex.UVs.Clear();
        Assert.False(Check(gfx).HasFatal);
    }

    [Fact]
    public void TwoSidedBackUvsMustCoverExactlyEveryCornerUnlessSuppressed() {
        var gfx = Mesh(Vector3.Zero, Vector3.UnitX, Vector3.UnitY);
        gfx.Polygons[0].SidesType = 2;
        gfx.Polygons[0].NegUVIndices = [0, 0, 0, 0];
        Assert.Contains(Check(gfx).Fatals, issue => issue.Message.Contains("back-face texture coordinate"));
        gfx.Polygons[0].Stippling |= StipplingType.NoNeg;
        Assert.False(Check(gfx).HasFatal);
    }

    [Fact]
    public void CollinearFirstThreeCornersDoNotMakeWholePolygonDegenerate() {
        var gfx = Mesh(Vector3.Zero, Vector3.UnitX, Vector3.UnitX * 2, Vector3.UnitY);
        Assert.DoesNotContain(Check(gfx).Warnings, issue => issue.Message.Contains("degenerate"));
    }

    [Fact]
    public void OpposingFanTrianglesWithZeroTotalAreaAreDegenerate() {
        var gfx = Mesh(Vector3.Zero, Vector3.One with { Z = 0 }, Vector3.UnitY, Vector3.UnitX);
        Assert.Contains(Check(gfx).Warnings, issue => issue.Message.Contains("degenerate"));
    }

    [Fact]
    public void MissingLaterCornerReportsMissingVertexWithoutThrowing() {
        var gfx = Mesh(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, -Vector3.UnitX);
        gfx.VertexArray.Vertices.Remove(3);
        Assert.Contains(Check(gfx).Fatals, issue => issue.Message.Contains("references vertex 3"));
    }

    static MonsterValidationReport Check(GfxObj gfx) => MonsterValidation.Check(
        new Setup { Id = 0x02FF0010, NumParts = 1, Parts = [gfx.Id] },
        new Dictionary<uint, GfxObj> { [gfx.Id] = gfx }, null, null, null);

    static GfxObj Mesh(params Vector3[] points) => new() {
        Id = 0x01FF0010, Flags = 2, Surfaces = [0x08000001],
        VertexArray = new VertexArray { Vertices = points.Select((point, index) => (point, index))
            .ToDictionary(pair => (ushort)pair.index, pair => new SWVertex {
                Origin = pair.point, Normal = Vector3.UnitZ, UVs = [new Vec2Duv()],
            }) },
        Polygons = new Dictionary<ushort, Polygon> { [0] = new() {
            VertexIds = Enumerable.Range(0, points.Length).Select(index => (ushort)index).ToList(),
            PosSurface = 0, NegSurface = 0, SidesType = 0,
            PosUVIndices = Enumerable.Repeat((byte)0, points.Length).ToList(),
        } },
    };
}

public sealed class LocalClientCorpusFactAttribute : FactAttribute {
    public LocalClientCorpusFactAttribute() {
        if (string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("ACME_CLIENT_VALIDATION_DAT_DIR")))
            Skip = "Set ACME_CLIENT_VALIDATION_DAT_DIR to a legacy DAT directory containing Carenzi Setup 02000A95.";
    }
}
