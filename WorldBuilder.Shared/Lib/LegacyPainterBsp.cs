using System.Numerics;
using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

// Polygon-plane BSP for the DM painter path. Spanning faces must be split;
// assigning them by centroid does not establish a valid drawing order.
internal static class LegacyPainterBsp {
    const float Epsilon = 0.000001f;
    // DM PrimSWRender::XformStack contains 16384 screen vertices, independently
    // of Render::PolyList. Reserve space for clipping and parent transforms.
    internal const int MaxPainterVertices = 12000;
    internal sealed class Node {
        public Vector3 Normal, Center;
        public float D, Radius;
        public Node? Positive, Negative;
        public List<ushort> Faces = [];
    }
    readonly record struct Vertex(Vector3 P, Vector3 N, Vector2 Uv);
    sealed record Face(List<Vertex> V, Polygon Material);

    internal static (GfxObj Mesh, Node Tree) Build(GfxObj source) {
        bool hasPhysics=source.PhysicsPolygons.Count>0;
        if ((source.Flags & 1) != 0 && !hasPhysics) throw new InvalidDataException("Painter export needs collision as editable physics polygons.");
        var mesh = new GfxObj { Id=source.Id, Flags=hasPhysics?3u:2u, Surfaces=source.Surfaces.ToList(), SortCenter=source.SortCenter };
        const int MaxVertexUvs=128;
        var vertexIds = new Dictionary<(Vector3,Vector3),ushort>();
        bool HasUv(ushort id,Vector2 uv)=>mesh.VertexArray.Vertices[id].UVs.Exists(u=>u.U==uv.X&&u.V==uv.Y);
        var faces = source.Polygons.Values.Select(p => new Face(p.VertexIds.Select((id,i) => {
            var v=source.VertexArray.Vertices[id];
            // NoPos (untextured) faces carry no UV selectors.
            var uv=i<p.PosUVIndices.Count&&p.PosUVIndices[i]<v.UVs.Count?v.UVs[p.PosUVIndices[i]]:new Vec2Duv();
            return new Vertex(v.Origin,v.Normal,new Vector2(uv.U,uv.V));
        }).ToList(),p)).ToList();
        double originalArea=faces.Sum(Area), outputArea=0;
        faces=MergeCoplanar(faces);
        Node BuildNode(List<Face> list,int depth) {
            if(depth>128)throw new InvalidDataException("Painter BSP exceeds safe depth.");
            if(list.Count==0)return new Node { Normal=Vector3.UnitZ, Radius=.01f };
            var points=list.SelectMany(f=>f.V).Select(v=>v.P).ToArray();
            var center=(points.Aggregate(Vector3.Min)+points.Aggregate(Vector3.Max))*.5f;
            var node=new Node { Center=center, Radius=MathF.Max(.01f,points.Max(p=>Vector3.Distance(center,p))) };
            // Back-face-culled faces of a convex set never overlap on screen,
            // so any draw order is correct and no further split is needed.
            if(Convex(list)){node.Normal=Vector3.UnitZ;foreach(var f in list)Emit(f,node);return node;}
            float best=float.MaxValue;Face? chosen=list[0];Vector3 chosenNormal=Vector3.Zero;float chosenD=0;
            float Score(Vector3 n,float d){int pos=0,neg=0,split=0;
                foreach(var f in list){int side=Side(f,n,d);if((side&1)!=0)pos++;if((side&2)!=0)neg++;if(side==3)split++;}
                return Math.Abs(pos-neg)+split*(depth < 32 ? 24 : 4);
            }
            // Deterministic bounded candidates avoid quadratic exhaustive searches.
            // Large planar faces (walls, floors) separate architecture with the
            // fewest cuts, so try them alongside an even sample.
            const int Candidates=64;
            var candidates=list.OrderByDescending(Area).Take(Candidates)
                .Concat(Enumerable.Range(0,Math.Min(Candidates,list.Count)).Select(k=>list[k*(list.Count-1)/Math.Max(1,Math.Min(Candidates,list.Count)-1)]))
                .Distinct();
            foreach(var candidate in candidates) {
                var (n,d)=Plane(candidate);float score=Score(n,d);
                if(score<best){best=score;chosen=candidate;chosenNormal=n;chosenD=d;}
            }
            // Curved convex shells otherwise form one node per surface face.
            // Spatial planes keep those chains bounded, with real face splitting.
            foreach(var axis in new[]{Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ}){
                var centers=list.Select(f=>f.V.Average(v=>Vector3.Dot(axis,v.P))).OrderBy(x=>x).ToArray();
                float d=-centers[centers.Length/2];float score=Score(axis,d);
                if(score<best){best=score;chosen=null;chosenNormal=axis;chosenD=d;}
            }
            (node.Normal,node.D)=(chosenNormal,chosenD);
            var front=new List<Face>();var back=new List<Face>();
            foreach(var f in list) {
                int side=ReferenceEquals(f,chosen)?0:Side(f,node.Normal,node.D);
                if(side==0){Emit(f,node);continue;}
                if(side==1){front.Add(f);continue;}
                if(side==2){back.Add(f);continue;}
                var a=new List<Vertex>();var b=new List<Vertex>();
                for(int i=0;i<f.V.Count;i++){
                    var v=f.V[i];var w=f.V[(i+1)%f.V.Count];
                    float dv=Vector3.Dot(node.Normal,v.P)+node.D,dw=Vector3.Dot(node.Normal,w.P)+node.D;
                    if(dv>=-Epsilon)a.Add(v);if(dv<=Epsilon)b.Add(v);
                    if((dv>Epsilon&&dw < -Epsilon)||(dv < -Epsilon&&dw>Epsilon)){
                        float t=dv/(dv-dw);var normal=Vector3.Lerp(v.N,w.N,t);
                        if(normal.LengthSquared()>1e-12f)normal=Vector3.Normalize(normal);else normal=v.N;
                        var cut=new Vertex(Vector3.Lerp(v.P,w.P,t),normal,Vector2.Lerp(v.Uv,w.Uv,t));a.Add(cut);b.Add(cut);
                    }
                }
                AddFragment(a,f.Material,front);AddFragment(b,f.Material,back);
            }
            if(front.Count>0||back.Count>0){node.Positive=BuildNode(front,depth+1);node.Negative=BuildNode(back,depth+1);}
            return node;
        }
        void AddFragment(List<Vertex> vertices,Polygon material,List<Face> into){
            for(int i=vertices.Count-1;i>=0;i--)if(vertices.Count>1&&Vector3.DistanceSquared(vertices[i].P,vertices[(i+1)%vertices.Count].P)<1e-18f)vertices.RemoveAt(i);
            if(vertices.Count>=3){var f=new Face(vertices,material);if(Area(f)>1e-14)into.Add(f);}
        }
        void Emit(Face f,Node node){
            // Keep convex fragments intact. Unnecessary fan triangulation can
            // exhaust DM Render::PolyList[16384] (007b1238..007d1238).
            var pieces=f.V.Count<=25?new[]{f.V.ToArray()}:Enumerable.Range(1,f.V.Count-2).Select(j=>new[]{f.V[0],f.V[j],f.V[j+1]});
            foreach(var tri in pieces){
                double area=Area(new Face(tri.ToList(),f.Material));
                if(area<=1e-14)continue;
                if(mesh.Polygons.Count>=16384)throw new InvalidDataException("Painter BSP exceeds the DM drawing queue.");
                // Transforms are per vertex, not per UV: share one vertex per
                // position+normal and select its UV pair per corner, as native
                // DM meshes do (selectors stay below 128).
                var ids=new List<ushort>();var uvs=new List<byte>();
                foreach(var v in tri){
                    var key=(v.P,v.N);
                    if(!vertexIds.TryGetValue(key,out ushort id)||mesh.VertexArray.Vertices[id].UVs.Count>=MaxVertexUvs&&!HasUv(id,v.Uv)){
                        if(mesh.VertexArray.Vertices.Count>=MaxPainterVertices)throw new InvalidDataException($"Painter BSP 0x{source.Id:X8} exceeds the reserved DM vertex transform budget ({faces.Count} source faces, {mesh.Polygons.Count} emitted).");
                        id=(ushort)mesh.VertexArray.Vertices.Count;vertexIds[key]=id;
                        mesh.VertexArray.Vertices.Add(id,new SWVertex{Origin=v.P,Normal=v.N,UVs=[]});
                    }
                    var list=mesh.VertexArray.Vertices[id].UVs;
                    int uv=list.FindIndex(u=>u.U==v.Uv.X&&u.V==v.Uv.Y);
                    if(uv<0){uv=list.Count;list.Add(new Vec2Duv{U=v.Uv.X,V=v.Uv.Y});}
                    ids.Add(id);uvs.Add((byte)uv);
                }
                ushort faceId=(ushort)mesh.Polygons.Count;var m=f.Material;
                mesh.Polygons.Add(faceId,new Polygon{VertexIds=ids,PosSurface=m.PosSurface,NegSurface=m.NegSurface,SidesType=m.SidesType,Stippling=m.Stippling,PosUVIndices=uvs,NegUVIndices=uvs.ToList()});
                node.Faces.Add(faceId);outputArea+=area;
            }
        }
        var tree=BuildNode(faces,0);
        if(hasPhysics) {
            // Collision keeps its own polygons and tree; only its corners are
            // rebound to the shared vertex array, preferring drawn positions.
            var byPosition=new Dictionary<Vector3,ushort>();
            foreach(var (v,id) in vertexIds) byPosition.TryAdd(v.Item1,id);
            foreach(var (key,p) in source.PhysicsPolygons) {
                var ids=p.VertexIds.Select(old=>{
                    var origin=source.VertexArray.Vertices[old].Origin;
                    if(byPosition.TryGetValue(origin,out ushort id))return id;
                    if(mesh.VertexArray.Vertices.Count>=MaxPainterVertices)throw new InvalidDataException($"Painter BSP 0x{source.Id:X8} exceeds the reserved DM vertex transform budget ({faces.Count} source faces, {mesh.Polygons.Count} emitted).");
                    id=(ushort)mesh.VertexArray.Vertices.Count;
                    mesh.VertexArray.Vertices.Add(id,new SWVertex{Origin=origin,Normal=source.VertexArray.Vertices[old].Normal,UVs=[new Vec2Duv()]});
                    byPosition.Add(origin,id);
                    return id;
                }).ToList();
                mesh.PhysicsPolygons.Add(key,new Polygon{VertexIds=ids,PosSurface=p.PosSurface,NegSurface=p.NegSurface,SidesType=p.SidesType,Stippling=p.Stippling,
                    PosUVIndices=Enumerable.Repeat((byte)0,ids.Count).ToList(),NegUVIndices=Enumerable.Repeat((byte)0,ids.Count).ToList()});
            }
            mesh.PhysicsBSP=source.PhysicsBSP;
        }
        // Keep a valid vertex array for an intentionally empty animation slot.
        // The empty drawing tree emits no polygons in the native renderer.
        if(mesh.VertexArray.Vertices.Count==0)
            mesh.VertexArray.Vertices.Add(0,new SWVertex{Origin=Vector3.Zero,Normal=Vector3.UnitZ,UVs=[]});
        // Splitting a slightly non-planar authored face re-measures its fan
        // area, so allow 0.5% drift; lost faces exceed that.
        if(Math.Abs(outputArea-originalArea)>Math.Max(1e-7,originalArea*0.005))throw new InvalidDataException($"Painter splitting changed mesh 0x{source.Id:X8} surface area {originalArea:R} -> {outputArea:R}.");
        return(mesh,tree);
    }
    static (Vector3,float) Plane(Face f){
        Vector3 n=Vector3.Zero;for(int i=1;i+1<f.V.Count;i++)n+=Vector3.Cross(f.V[i].P-f.V[0].P,f.V[i+1].P-f.V[0].P);
        if(n.LengthSquared()<=1e-25f)throw new InvalidDataException("Degenerate BSP splitter.");
        n=Vector3.Normalize(n);return(n,-Vector3.Dot(n,f.V[0].P));
    }
    // Triangulated imports split every wall into many faces; each one is cut
    // separately by the painter planes. Rejoin coplanar neighbours into convex
    // polygons (DM draws up to 25 corners) when their texture mapping is one
    // affine map, so the renderer's own fan reproduces the same texels.
    static List<Face> MergeCoplanar(List<Face> faces){
        const float PlaneTolerance=1e-4f,UvTolerance=1e-4f;
        var groups=faces.GroupBy(f=>{var (n,d)=Plane(f);var m=f.Material;
            return (m.PosSurface,m.NegSurface,m.SidesType,m.Stippling,
                MathF.Round(n.X,3),MathF.Round(n.Y,3),MathF.Round(n.Z,3),MathF.Round(d,3));});
        var result=new List<Face>();
        foreach(var group in groups){
            var open=group.ToList();
            for(bool merged=true;merged;){
                merged=false;
                for(int a=0;a<open.Count&&!merged;a++)
                    for(int b=a+1;b<open.Count&&!merged;b++)
                        if(TryJoin(open[a],open[b],out var joined)){open[a]=joined;open.RemoveAt(b);merged=true;}
            }
            result.AddRange(open);
        }
        return result;

        bool TryJoin(Face a,Face b,out Face joined){
            joined=a;
            for(int i=0;i<a.V.Count;i++){
                var p0=a.V[i].P;var p1=a.V[(i+1)%a.V.Count].P;
                for(int j=0;j<b.V.Count;j++){
                    if(Vector3.DistanceSquared(b.V[j].P,p1)>1e-10f||Vector3.DistanceSquared(b.V[(j+1)%b.V.Count].P,p0)>1e-10f)continue;
                    var loop=new List<Vertex>();
                    for(int k=0;k<=i;k++)loop.Add(a.V[k]);
                    for(int k=2;k<b.V.Count;k++)loop.Add(b.V[(j+k)%b.V.Count]);
                    for(int k=i+1;k<a.V.Count;k++)loop.Add(a.V[k]);
                    if(loop.Count>25||!ConvexLoop(loop)||!OneUvMap(loop))return false;
                    var (n,d)=Plane(a);
                    if(loop.Any(v=>MathF.Abs(Vector3.Dot(n,v.P)+d)>PlaneTolerance))return false;
                    joined=new Face(loop,a.Material);return true;
                }
            }
            return false;
        }
        static bool ConvexLoop(List<Vertex> loop){
            var n=Vector3.Zero;for(int i=1;i+1<loop.Count;i++)n+=Vector3.Cross(loop[i].P-loop[0].P,loop[i+1].P-loop[0].P);
            for(int i=0;i<loop.Count;i++){
                var e0=loop[(i+1)%loop.Count].P-loop[i].P;var e1=loop[(i+2)%loop.Count].P-loop[(i+1)%loop.Count].P;
                if(Vector3.Dot(Vector3.Cross(e0,e1),n)< -1e-9f)return false;
            }
            return true;
        }
        static bool OneUvMap(List<Vertex> loop){
            // Solve uv = A*(p-p0) on the polygon plane from the first non-degenerate triangle.
            var p0=loop[0].P;
            for(int i=1;i+1<loop.Count;i++){
                var e1=loop[i].P-p0;var e2=loop[i+1].P-p0;
                float d11=Vector3.Dot(e1,e1),d12=Vector3.Dot(e1,e2),d22=Vector3.Dot(e2,e2),det=d11*d22-d12*d12;
                if(det<=1e-12f)continue;
                var t1=loop[i].Uv-loop[0].Uv;var t2=loop[i+1].Uv-loop[0].Uv;
                foreach(var v in loop){
                    var q=v.P-p0;float q1=Vector3.Dot(q,e1),q2=Vector3.Dot(q,e2);
                    float s=(q1*d22-q2*d12)/det,t=(q2*d11-q1*d12)/det;
                    if(Vector2.DistanceSquared(loop[0].Uv+s*t1+t*t2,v.Uv)>UvTolerance*UvTolerance)return false;
                    if(Vector3.DistanceSquared(v.N,loop[0].N)>1e-6f)return false;
                }
                return true;
            }
            return false;
        }
    }
    const float ConvexTolerance=0.001f;
    static bool Convex(List<Face> list){
        if(list.Count>2048||list.Any(f=>f.Material.SidesType!=0))return false;
        foreach(var f in list){
            var (n,d)=Plane(f);
            foreach(var g in list)
                if(!ReferenceEquals(f,g))
                    foreach(var v in g.V)if(Vector3.Dot(n,v.P)+d>ConvexTolerance)return false;
        }
        return true;
    }
    static int Side(Face f,Vector3 n,float d){int side=0;foreach(var v in f.V){float x=Vector3.Dot(n,v.P)+d;if(x>Epsilon)side|=1;else if(x < -Epsilon)side|=2;}return side;}
    static double Area(Face f){double area=0;for(int i=1;i+1<f.V.Count;i++)area+=Vector3.Cross(f.V[i].P-f.V[0].P,f.V[i+1].P-f.V[0].P).Length()*.5;return area;}

    internal static void Write(BinaryWriter w,Node root){
        // Only BPIN branches and LEAF terminals: DM 1.0.69 BSPTREE::calc_shadow
        // (0046a6a0) dereferences both children of every non-LEAF node, so a
        // childless BpIn terminal crashes it. draw_no_check/build_draw_in emit
        // BPIN as far child, coplanar faces, near child (painter order).
        const uint Branch=0x4250494Eu,Leaf=0x4C454146u;
        int leaves=0;
        WriteNode(root,true);
        void WriteNode(Node n,bool isRoot){
            if(!isRoot&&n.Positive==null&&n.Faces.Count==0){w.Write(Leaf);w.Write(leaves++);return;}
            w.Write(Branch);V(n.Normal);w.Write(n.D);
            if(n.Positive!=null){WriteNode(n.Positive,false);WriteNode(n.Negative!,false);}
            else{w.Write(Leaf);w.Write(leaves++);w.Write(Leaf);w.Write(leaves++);}
            V(n.Center);w.Write(n.Radius);w.Write(n.Faces.Count);
            foreach(ushort id in n.Faces)w.Write((short)id);
            while(w.BaseStream.Position%4!=0)w.Write((byte)0);
        }
        void V(Vector3 v){w.Write(v.X);w.Write(v.Y);w.Write(v.Z);}
    }
}
