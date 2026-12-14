using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class EnvironmentBspHydrationTests {
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CellTree_ReadsTerminalPlaneAndOriginalPortalList(bool aligned) {
        // The cell hull ends in a final plane without any child or leaf index.
        using var hull = new MemoryStream();
        using var h = new BinaryWriter(hull);
        h.Write(0x42506E6Eu); // BPnn
        h.Write(0f); h.Write(1f); h.Write(0f); h.Write(5f);
        h.Write(0x4250464Cu); // BPFL
        h.Write(0f); h.Write(-1f); h.Write(0f); h.Write(6f);

        using var drawing = new MemoryStream();
        using var w = new BinaryWriter(drawing);
        w.Write(1u); // has drawing tree
        w.Write(0x4250496Eu); // BPIn
        w.Write(1f); w.Write(0f); w.Write(0f); w.Write(0f);
        w.Write(0x4270496Eu); // BpIn (terminal polygon list)
        w.Write(new byte[16]);
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
        w.Write(1u); w.Write((ushort)7);
        if (aligned) w.Write((ushort)0);
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(2f);
        w.Write(1u); w.Write((ushort)9);
        if (aligned) w.Write((ushort)0);
        var cell = new CellStruct {
            CellBspBytes = hull.ToArray(), DrawingTailBytes = drawing.ToArray(),
            PolygonsEntries = [new() { Key = 3, Value = new Polygon() }],
            Portals = [3]
        };
        cell.AfterDeserialize();
        Assert.Equal(BSPNodeType.BPFL, cell.CellBSP!.Root!.PosNode!.Type);
        Assert.Equal(6f, cell.CellBSP.Root.PosNode.SplittingPlane.D);
        Assert.Equal((ushort)7, Assert.Single(cell.DrawingBSP!.Root!.PosNode!.Polygons));
        Assert.Equal((ushort)9, Assert.Single(cell.DrawingBSP.Root.Polygons));
        Assert.False(LegacyBspRetailNormalizer.EnsureDrawingBspPortalRefs(cell));
        Assert.Equal(drawing.ToArray(), cell.DrawingTailBytes);
    }
}
