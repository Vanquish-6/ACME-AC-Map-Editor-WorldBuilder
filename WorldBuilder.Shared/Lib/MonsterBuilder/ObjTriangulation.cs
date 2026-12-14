using System.Numerics;

namespace WorldBuilder.Shared.Lib.MonsterBuilder;

/// <summary>Returns indices into the face, so UV and normal seams survive triangulation.</summary>
internal static class ObjTriangulation {
    public static bool TryTriangulate(List<Vector3> positions, List<(int V, int Vt, int Vn)> face,
        out List<(int A, int B, int C, Vector3 Normal)> triangles, out string? error) {
        triangles = [];
        error = "Face has zero area or an unrepresentable plane. Check duplicate corners and scale.";
        Vector3 Point(int i) => positions[face[i].V];
        Vector3 Cross(int a, int b, int c) => Vector3.Cross(Point(b) - Point(a), Point(c) - Point(a));
        var output = triangles;
        bool Add(int a, int b, int c) {
            Vector3 normal = Cross(a, b, c);
            float length = normal.LengthSquared();
            if (!(length > 0 && float.IsFinite(length))) return false;
            output.Add((a, b, c, normal / MathF.Sqrt(length)));
            return true;
        }

        if (face.Count == 3) {
            if (!Add(0, 1, 2)) return false;
            error = null;
            return true;
        }

        // Project onto the largest component of the area vector. This retains
        // winding even when the source lies in a vertical or tilted plane.
        var area = Vector3.Zero;
        for (int i = 2; i < face.Count; i++)
            area += Cross(0, i - 1, i);
        var magnitude = Vector3.Abs(area);
        int axis = magnitude.X > magnitude.Y ? 0 : 1;
        if (magnitude.Z > magnitude[axis]) axis = 2;
        if (!float.IsFinite(area[axis]) || area[axis] == 0) return false;
        int sign = Math.Sign(area[axis]);
        float Turn(int a, int b, int c) => sign * Cross(a, b, c)[axis];
        bool convex = true;
        for (int i = 0; i < face.Count; i++) {
            if (Turn(i, (i + 1) % face.Count, (i + 2) % face.Count) <= 0) {
                convex = false;
                break;
            }
        }
        if (convex) {
            for (int i = 2; i < face.Count; i++)
                if (!Add(0, i - 1, i)) return false;
            error = null;
            return true;
        }

        // Concave faces need ear clipping. Limit work on malformed and very
        // large outlines, which are better triangulated by the source tool.
        int budget = 2_000_000;
        var remaining = Enumerable.Range(0, face.Count).ToList();
        while (remaining.Count > 3) {
            bool found = false;
            for (int i = 0; i < remaining.Count; i++) {
                int a = remaining[(i + remaining.Count - 1) % remaining.Count];
                int b = remaining[i];
                int c = remaining[(i + 1) % remaining.Count];
                if (Turn(a, b, c) <= 0) continue;
                bool occupied = false;
                foreach (int p in remaining) {
                    if (--budget < 0) {
                        error = "Complex face exceeds the import budget. Triangulate it before export.";
                        return false;
                    }
                    if (p == a || p == b || p == c) continue;
                    if (Turn(a, b, p) >= 0 && Turn(b, c, p) >= 0 && Turn(c, a, p) >= 0) {
                        occupied = true;
                        break;
                    }
                }
                if (occupied) continue;
                if (!Add(a, b, c)) return false;
                remaining.RemoveAt(i);
                found = true;
                break;
            }
            if (!found) {
                error = "Cannot triangulate face. Check for overlapping edges or repeated vertices.";
                return false;
            }
        }
        if (Turn(remaining[0], remaining[1], remaining[2]) <= 0 ||
            !Add(remaining[0], remaining[1], remaining[2])) return false;
        error = null;
        return true;
    }
}
