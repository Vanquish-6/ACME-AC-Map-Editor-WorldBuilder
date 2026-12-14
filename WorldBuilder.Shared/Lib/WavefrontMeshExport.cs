using Acme.Dat;
using WorldBuilder.Shared.Lib.MonsterBuilder;
using System.Globalization;
using System.IO;
using System.Numerics;

namespace WorldBuilder.Shared.Lib {

    /// <summary>
    /// Wavefront OBJ export for portal <see cref="GfxObj"/> / <see cref="Setup"/> geometry.
    /// Export to OBJ for inspection and editing in Blender; rebuilding <see cref="GfxObj"/> for DAT is a separate step.
    /// </summary>
    public static class WavefrontMeshExport {

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>
        /// Writes one GfxObj: all renderable faces (positive and negative surfaces), fan-triangulated.
        /// Skips <see cref="StipplingType.NoPos"/> (portal openings). Negative-face polygons
        /// are emitted with reversed vertex order so normals point correctly in DCC tools.
        /// Coordinates are AC / DAT space (same as WorldBuilder GL preview); rotate in DCC if needed.
        /// </summary>
        public static void WriteGfxObj(GfxObj gfx, uint gfxObjId, TextWriter w) {
            w.WriteLine("# AC GfxObj → Wavefront OBJ (WorldBuilder)");
            w.WriteLine($"# GfxObj 0x{gfxObjId:X8}");
            w.WriteLine("o gfxobj");

            TriangulateFaces(gfx, Matrix4x4.Identity, out var positions, out var normals, out var uvs, out var surfaceRanges);
            WriteVerticesAndFaces(w, positions, normals, uvs, 1, surfaceRanges);
        }

        /// <summary>
        /// Writes an in-memory Setup. Each part is an OBJ group in the resting placement pose.
        /// </summary>
        public static void WriteSetupParts(Setup setup, Func<uint, GfxObj?> getGfx, TextWriter w) {
            w.WriteLine("# AC Setup → Wavefront OBJ (WorldBuilder)");
            w.WriteLine($"# Setup 0x{setup.Id:X8}");
            int nextObjIndex = 1;
            for (int pi = 0; pi < setup.Parts.Count; pi++) {
                uint partId = setup.Parts[pi];
                var gfx = getGfx(partId);
                if (gfx == null) {
                    w.WriteLine($"# skip part {pi}: GfxObj 0x{partId:X8} missing");
                    continue;
                }

                var transform = SetupAssembly.LocalToSetup(setup, pi);
                w.WriteLine($"g setup_{setup.Id:X8}_part{pi}_0x{partId:X8}");
                TriangulateFaces(gfx, transform, out var positions, out var normals, out var uvs, out var surfaceRanges);
                nextObjIndex = WriteVerticesAndFaces(w, positions, normals, uvs, nextObjIndex, surfaceRanges);
            }
        }

        /// <summary>
        /// Each Setup part becomes an OBJ <c>g</c> group; vertices use the default placement frame (Resting → Default → first).
        /// </summary>
        public static bool TryWriteSetup(IDatReaderWriter dats, uint setupId, TextWriter w, out string? error) {
            error = null;
            if (!dats.TryGet<Setup>(setupId, out var setup) || setup == null) {
                error = "Setup not found in DATs.";
                return false;
            }

            WriteSetupParts(setup, id => dats.TryGet<GfxObj>(id, out var mesh) ? mesh : null, w);
            return true;
        }

        // A material can appear both on front faces and on distinct back faces.
        static void TriangulateFaces(GfxObj gfx, Matrix4x4 transform,
            out List<Vector3> positions, out List<Vector3> normals, out List<Vector2> uvs,
            out List<(uint SurfaceDid, int TriStart, int TriCount)> surfaceRanges) {

            positions = new List<Vector3>();
            normals = new List<Vector3>();
            uvs = new List<Vector2>();
            surfaceRanges = new List<(uint, int, int)>();

            if (!Matrix4x4.Invert(transform, out var inverse))
                throw new InvalidDataException($"GfxObj 0x{gfx.Id:X8} has a singular placement transform.");
            var normalMatrix = Matrix4x4.Transpose(inverse);

            var polysBySurface = new Dictionary<uint, List<(Polygon Polygon, bool Back)>>();
            void Group(Polygon poly, short slot, bool back) {
                if (slot < 0 || slot >= gfx.Surfaces.Count) return;
                uint surfaceDid = gfx.Surfaces[slot];
                if (!polysBySurface.TryGetValue(surfaceDid, out var list))
                    polysBySurface[surfaceDid] = list = [];
                list.Add((poly, back));
            }
            foreach (var poly in gfx.Polygons.Values) {
                if (poly.VertexIds.Count < 3) continue;
                if (!poly.Stippling.HasFlag(StipplingType.NoPos))
                    Group(poly, poly.PosSurface, false);
                if (poly.SidesType == 2 && !poly.Stippling.HasFlag(StipplingType.NoNeg))
                    Group(poly, poly.NegSurface, true);
            }

            foreach (var (surfaceDid, polys) in polysBySurface) {
                int triStart = positions.Count / 3;
                foreach (var (poly, back) in polys)
                    EmitFace(poly, gfx, transform, normalMatrix, back, positions, normals, uvs);
                int triCount = positions.Count / 3 - triStart;
                if (triCount > 0)
                    surfaceRanges.Add((surfaceDid, triStart, triCount));
            }
        }

        static void EmitFace(Polygon poly, GfxObj gfx, Matrix4x4 transform, Matrix4x4 normalMatrix,
            bool reversed,
            List<Vector3> positions, List<Vector3> normals, List<Vector2> uvs) {

            var corners = new List<(Vector3 p, Vector3 n, Vector2 uv)>();
            for (int i = 0; i < poly.VertexIds.Count; i++) {
                ushort vertId = poly.VertexIds[i];
                ushort uvIdx = 0;
                var uvList = reversed ? poly.NegUVIndices : poly.PosUVIndices;
                if (uvList != null && i < uvList.Count)
                    uvIdx = uvList[i];

                if (!gfx.VertexArray.Vertices.TryGetValue(vertId, out var vertex)) { corners.Clear(); break; }
                if (uvIdx >= vertex.UVs.Count) uvIdx = 0;

                var uv = vertex.UVs.Count > 0
                    ? new Vector2(vertex.UVs[uvIdx].U, vertex.UVs[uvIdx].V)
                    : Vector2.Zero;

                var localN = Vector3.TransformNormal(vertex.Normal, normalMatrix);
                float len = localN.Length();
                if (len > 1e-6f) localN /= len;
                if (reversed) localN = -localN;

                corners.Add((Vector3.Transform(vertex.Origin, transform), localN, uv));
            }

            if (corners.Count < 3) return;

            if (reversed) corners.Reverse();

            for (int i = 2; i < corners.Count; i++) {
                // EOR 0x0100493B, polygon 4, repeats vertex IDs within a valid
                // quad. Skip only the collapsed fan steps. Retain the original
                // corner UVs on both of the triangles with nonzero area.
                if (Vector3.Cross(corners[i - 1].p - corners[0].p,
                    corners[i].p - corners[0].p).LengthSquared() == 0)
                    continue;
                positions.Add(corners[0].p); normals.Add(corners[0].n); uvs.Add(corners[0].uv);
                positions.Add(corners[i - 1].p); normals.Add(corners[i - 1].n); uvs.Add(corners[i - 1].uv);
                positions.Add(corners[i].p); normals.Add(corners[i].n); uvs.Add(corners[i].uv);
            }
        }

        /// <returns>Next 1-based OBJ index after this block.</returns>
        static int WriteVerticesAndFaces(TextWriter w,
            List<Vector3> positions, List<Vector3> normals, List<Vector2> uvs, int indexBase,
            List<(uint SurfaceDid, int TriStart, int TriCount)>? surfaceRanges = null) {

            foreach (var p in positions)
                w.WriteLine(string.Create(Inv, $"v {p.X} {p.Y} {p.Z}"));
            foreach (var n in normals)
                w.WriteLine(string.Create(Inv, $"vn {n.X} {n.Y} {n.Z}"));
            foreach (var uv in uvs)
                w.WriteLine(string.Create(Inv, $"vt {uv.X} {uv.Y}"));

            if (surfaceRanges != null && surfaceRanges.Count > 0) {
                foreach (var (surfaceDid, triStart, triCount) in surfaceRanges) {
                    w.WriteLine($"usemtl surface_0x{surfaceDid:X8}");
                    for (int t = 0; t < triCount; t++) {
                        int vi = (triStart + t) * 3;
                        int a = indexBase + vi, b = indexBase + vi + 1, c = indexBase + vi + 2;
                        w.WriteLine($"f {a}/{a}/{a} {b}/{b}/{b} {c}/{c}/{c}");
                    }
                }
            }
            else {
                for (int i = 0; i < positions.Count; i += 3) {
                    int a = indexBase + i, b = indexBase + i + 1, c = indexBase + i + 2;
                    w.WriteLine($"f {a}/{a}/{a} {b}/{b}/{b} {c}/{c}/{c}");
                }
            }

            return indexBase + positions.Count;
        }
    }
}
