using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public class LegacyPainterBspTests {
    [Fact]
    public void EmptyAnimationSlotHasAValidNativeTreeWithNoDrawnPolygons(){
        var g=new GfxObj{Id=0x01007C04,Flags=2,Surfaces=[0x08000001]};
        Assert.True(LegacyModelWriter.TryEncodePainterGfxObj(g,out var bytes,out var error),error);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes,LegacyDatVersion.DarkMajesty,out var copy));
        Assert.Single(copy!.VertexArray.Vertices);
        Assert.Empty(copy.Polygons);
        Assert.Empty(copy.DrawingBSP!.Root!.Polygons);
        Assert.Empty(copy.TrailingData);
    }
    [Fact]
    public void VertexTransformBudgetIsEnforcedEvenBelowPolygonQueueLimit(){
        var triangles=Enumerable.Range(0,LegacyPainterBsp.MaxPainterVertices/3+1)
            .Select(i=>new[]{new Vector3(i*2,0,0),new Vector3(i*2+1,0,0),new Vector3(i*2,1,0)}).ToArray();
        var g=Mesh(triangles);
        Assert.True(g.Polygons.Count<16384);
        Assert.False(LegacyModelWriter.TryEncodePainterGfxObj(g,out var bytes,out var error));
        Assert.Empty(bytes);
        Assert.Contains("vertex transform budget",error);
    }
    static GfxObj Mesh(params Vector3[][] triangles) {
        var g=new GfxObj{Id=0x01007C03,Flags=2,Surfaces=[0x08000001]};
        foreach(var tri in triangles){var ids=new List<ushort>();foreach(var p in tri){ushort id=(ushort)g.VertexArray.Vertices.Count;ids.Add(id);g.VertexArray.Vertices.Add(id,new SWVertex{Origin=p,Normal=Vector3.UnitZ,UVs=[new Vec2Duv{U=p.X,V=p.Y}]});}
            g.Polygons.Add((ushort)g.Polygons.Count,new Polygon{VertexIds=ids,PosSurface=0,NegSurface=0,SidesType=2,Stippling=StipplingType.None,PosUVIndices=[0,0,0],NegUVIndices=[0,0,0]});}
        return g;
    }
    [Fact]
    public void ParallelLayersReverseDrawOrderAcrossTheCameraPlane(){
        var g=Mesh([new(0,0,0),new(1,0,0),new(0,1,0)],[new(0,0,1),new(1,0,1),new(0,1,1)]);
        var (mesh,tree)=LegacyPainterBsp.Build(g);
        var above=Traverse(tree,new(0,0,5)).Select(id=>mesh.VertexArray.Vertices[mesh.Polygons[id].VertexIds[0]].Origin.Z).ToArray();
        var below=Traverse(tree,new(0,0,-5)).Select(id=>mesh.VertexArray.Vertices[mesh.Polygons[id].VertexIds[0]].Origin.Z).ToArray();
        Assert.Equal(new float[]{0,1},above);Assert.Equal(new float[]{1,0},below);
        Assert.True(LegacyModelWriter.TryEncodePainterGfxObj(g,out var bytes,out var error),error);
        Assert.True(LegacyDatDecoders.TryDecodeGfxObj(bytes,LegacyDatVersion.DarkMajesty,out var copy));
        Assert.Empty(copy!.TrailingData);Assert.NotNull(copy.DrawingBSP!.Root!.PosNode);
        Assert.Equal(2,g.Polygons.Count);Assert.Equal(6,g.VertexArray.Vertices.Count);
    }
    [Fact]
    public void CrossingFacesAreSplitAndEveryFragmentStaysInItsHalfSpace(){
        var g=Mesh([new(-1,-1,0),new(1,-1,0),new(0,1,0)],[new(0,-.5f,-1),new(0,-.5f,1),new(0,.5f,0)]);
        var (mesh,tree)=LegacyPainterBsp.Build(g);
        Assert.True(mesh.Polygons.Count>2);
        Check(tree,[]);
        var ids=Traverse(tree,new(2,3,4)).ToArray();Assert.Equal(mesh.Polygons.Count,ids.Distinct().Count());
        foreach(var v in mesh.VertexArray.Vertices.Values){Assert.InRange(Math.Abs(v.UVs[0].U-v.Origin.X),0,1e-5);Assert.InRange(Math.Abs(v.UVs[0].V-v.Origin.Y),0,1e-5);}
        void Check(LegacyPainterBsp.Node node,List<(Vector3 N,float D,int Sign)> constraints){
            foreach(var id in node.Faces)foreach(var vi in mesh.Polygons[id].VertexIds)foreach(var c in constraints)
                Assert.True((Vector3.Dot(c.N,mesh.VertexArray.Vertices[vi].Origin)+c.D)*c.Sign>=-0.000003f);
            if(node.Positive!=null){Check(node.Positive,[..constraints,(node.Normal,node.D,1)]);Check(node.Negative!,[..constraints,(node.Normal,node.D,-1)]);}
        }
    }
    static IEnumerable<ushort> Traverse(LegacyPainterBsp.Node n,Vector3 eye){
        bool positive=Vector3.Dot(n.Normal,eye)+n.D>0;
        var far=positive?n.Negative:n.Positive;var near=positive?n.Positive:n.Negative;
        if(far!=null)foreach(var id in Traverse(far,eye))yield return id;
        foreach(var id in n.Faces)yield return id;
        if(near!=null)foreach(var id in Traverse(near,eye))yield return id;
    }
}
