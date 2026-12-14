using System.Globalization;
using System.Numerics;

namespace WorldBuilder.Shared.Lib.MonsterBuilder;

public sealed class ObjPartMesh {
    public List<Vector3> Positions { get; } = [];
    public List<Vector3> Normals { get; } = [];
    public List<Vector2> Uvs { get; } = [];
    public List<int> SurfaceIndices { get; } = [];
    public List<uint> Surfaces { get; } = [];
    /// <summary>Index into <see cref="GroupNames"/> per corner. -1 when the face was outside any <c>g</c>/<c>o</c>.</summary>
    public List<int> GroupIndices { get; } = [];
    public List<string> GroupNames { get; } = [];
    /// <summary>Index into <see cref="MaterialNames"/> per corner. -1 before the first <c>usemtl</c>.</summary>
    public List<int> MaterialIndices { get; } = [];
    public List<string> MaterialNames { get; } = [];
    /// <summary><c>mtllib</c> file names as written in the OBJ.</summary>
    public List<string> MaterialLibraries { get; } = [];
    public int SourceTriangles { get; set; }
    public bool Deduplicated { get; set; }
    public bool HadNormals { get; set; }
    public bool HadUvs { get; set; }
    public int GeneratedUvCount { get; set; }

    public int TriangleCount => Positions.Count / 3;

    public (Vector3 Min, Vector3 Max) Bounds() {
        if (Positions.Count == 0)
            return (Vector3.Zero, Vector3.Zero);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var p in Positions) {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return (min, max);
    }
}

/// <summary>
/// Which axis points up in the OBJ file. Asheron's Call is Z up with Y forward.
/// Blender, Maya, and most downloaded models export Y up.
/// </summary>
public enum ObjUpAxis {
    ZUp,
    YUp,
}

/// <summary>
/// Wavefront OBJ reader for one body part. Faces are triangulated. Vertices stay
/// expanded until the GfxObj is built, preserving per-corner attributes. Index forms
/// <c>v</c>, <c>v/vt</c>, <c>v//vn</c>, and <c>v/vt/vn</c> are accepted.
/// </summary>
public static class ObjPartImport {
    public static bool TryParse(string text, bool deduplicate, out ObjPartMesh? mesh, out string? error) =>
        TryParse(text, deduplicate, partIndex: null, out mesh, out error);

    public static bool TryParse(string text, bool deduplicate, int? partIndex, out ObjPartMesh? mesh, out string? error) {
        mesh = null;
        error = null;
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var corners = new List<(Vector3 P, Vector3 N, Vector2 Uv, uint Surface, int Group, int Material)>();
        var groupNames = new List<string>();
        var materialNames = new List<string>();
        var libraries = new List<string>();
        uint currentSurface = 0;
        bool useSurface = false;
        int currentGroup = -1;
        int currentMaterial = -1;
        int objectPartGroup = -1;
        bool hasPartMarkers = false;
        int smoothingGroup = 1;
        var smooth = new Dictionary<(int Group, int Vertex), Vector3>();
        var toSmooth = new List<(int Index, (int Group, int Vertex) Key)>();
        var missingUvs = new List<int>();
        int sourceTriangles = 0;
        bool usedNormals = false;
        bool usedUvs = false;

        using var reader = new StringReader(text);
        int lineNumber = 0;
        while (reader.ReadLine() is string raw) {
            lineNumber++;
            var line = CleanLine(raw);
            if (line.Length == 0)
                continue;
            if (line.StartsWith("g ", StringComparison.Ordinal) || line.StartsWith("o ", StringComparison.Ordinal)
                || line == "g" || line == "o") {
                var name = line.Length > 2 ? line[2..].Trim() : "";
                currentGroup = groupNames.IndexOf(name);
                if (currentGroup < 0) {
                    currentGroup = groupNames.Count;
                    groupNames.Add(name);
                }
                // Some exporters split each object into material groups. An unmarked
                // subgroup still belongs to the enclosing ACME part.
                bool marked = TryPartIndexFromMarker(name, out _);
                hasPartMarkers |= marked;
                if (line[0] == 'o') objectPartGroup = marked ? currentGroup : -1;
                else if (!marked && objectPartGroup >= 0) currentGroup = objectPartGroup;
                continue;
            }
            if (line.StartsWith("s ", StringComparison.Ordinal)) {
                var token = line[2..].Trim();
                smoothingGroup = token == "on" ? 1 :
                    int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int group) ? group : 0;
                continue;
            }
            if (line.StartsWith("mtllib ", StringComparison.Ordinal)) {
                var library = line[7..].Trim();
                if (library.Length > 0 && !libraries.Contains(library))
                    libraries.Add(library);
                continue;
            }
            if (line == "usemtl" || line.StartsWith("usemtl ", StringComparison.Ordinal)) {
                var material = line.Length > 6 ? line[6..].Trim() : "";
                currentMaterial = materialNames.IndexOf(material);
                if (currentMaterial < 0) {
                    currentMaterial = materialNames.Count;
                    materialNames.Add(material);
                }
                currentSurface = TryParseSurface(material, out uint surface) && surface >> 24 == 8 ? surface : 0;
                useSurface |= currentSurface != 0;
                continue;
            }
            if (line.StartsWith("v ", StringComparison.Ordinal)) {
                if (!TryVec3(line, out var position, out error))
                    return Fail(lineNumber, error, out error);
                positions.Add(position);
                continue;
            }
            if (line.StartsWith("vn ", StringComparison.Ordinal)) {
                if (!TryVec3(line, out var normal, out error))
                    return Fail(lineNumber, error, out error);
                normals.Add(normal);
                continue;
            }
            if (line.StartsWith("vt ", StringComparison.Ordinal)) {
                if (!TryVec2(line, out var uv, out error))
                    return Fail(lineNumber, error, out error);
                uvs.Add(uv);
                continue;
            }
            if (!line.StartsWith("f ", StringComparison.Ordinal))
                continue;

            var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var face = new List<(int V, int Vt, int Vn)>();
            for (int i = 1; i < tokens.Length; i++) {
                if (!TryFaceIndex(tokens[i], positions.Count, uvs.Count, normals.Count, out var corner, out error))
                    return Fail(lineNumber, error, out error);
                face.Add(corner);
            }
            if (face.Count < 3) {
                return Fail(lineNumber, "Face has fewer than 3 vertices.", out error);
            }
            if (!ObjTriangulation.TryTriangulate(positions, face, out var triangles, out error))
                return Fail(lineNumber, error, out error);
            foreach (var (a, b, c, normal) in triangles) {
                AddCorner(face[a], normal);
                AddCorner(face[b], normal);
                AddCorner(face[c], normal);
                sourceTriangles++;
            }
        }

        foreach (var (index, key) in toSmooth) {
            Vector3 sum = smooth[key];
            if (sum.LengthSquared() > 1e-12f)
                corners[index] = corners[index] with { N = Vector3.Normalize(sum) };
        }
        if (missingUvs.Count > 0) {
            // Only project missing corners. Explicit (0,0) UVs are meaningful.
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            foreach (var corner in corners) {
                min = Vector3.Min(min, corner.P);
                max = Vector3.Max(max, corner.P);
            }
            var span = max - min;
            var axes = new[] { 0, 1, 2 }.OrderByDescending(axis => span[axis]).ToArray();
            float Project(Vector3 p, int axis) => span[axis] > 0 ? (p[axis] - min[axis]) / span[axis] : 0;
            foreach (int index in missingUvs) {
                var p = corners[index].P;
                corners[index] = corners[index] with { Uv = new Vector2(Project(p, axes[0]), Project(p, axes[1])) };
            }
        }
        if (partIndex.HasValue && hasPartMarkers) {
            corners.RemoveAll(corner => corner.Group < 0 ||
                !TryPartIndexFromMarker(groupNames[corner.Group], out int part) || part != partIndex.Value);
            sourceTriangles = corners.Count / 3;
            if (corners.Count == 0) {
                error = $"This assembled OBJ has no faces for part {partIndex}. Select a matching part or import the whole monster.";
                return false;
            }
        }
        if (corners.Count == 0) {
            error = "OBJ has no faces.";
            return false;
        }

        var surfaces = new List<uint>();
        var surfaceLookup = new Dictionary<uint, int>();
        mesh = new ObjPartMesh {
            SourceTriangles = sourceTriangles,
            Deduplicated = deduplicate,
            HadNormals = usedNormals,
            HadUvs = usedUvs,
            GeneratedUvCount = missingUvs.Count,
        };
        mesh.GroupNames.AddRange(groupNames);
        mesh.MaterialNames.AddRange(materialNames);
        mesh.MaterialLibraries.AddRange(libraries);
        foreach (var corner in corners) {
            mesh.Positions.Add(corner.P);
            mesh.Normals.Add(corner.N);
            mesh.Uvs.Add(corner.Uv);
            mesh.GroupIndices.Add(corner.Group);
            mesh.MaterialIndices.Add(corner.Material);
            uint surface = useSurface ? corner.Surface : 0;
            if (!surfaceLookup.TryGetValue(surface, out int index)) {
                index = surfaces.Count;
                surfaces.Add(surface);
                surfaceLookup[surface] = index;
            }
            mesh.SurfaceIndices.Add(index);
        }
        if (useSurface)
            mesh.Surfaces.AddRange(surfaces);
        return true;

        void AddCorner((int V, int Vt, int Vn) corner, Vector3 faceNormal) {
            var position = positions[corner.V];
            Vector3 normal;
            if (corner.Vn >= 0 && normals[corner.Vn].LengthSquared() is > 0 and < float.PositiveInfinity) {
                normal = Vector3.Normalize(normals[corner.Vn]);
                usedNormals = true;
            }
            else {
                normal = faceNormal;
                if (smoothingGroup > 0) {
                    var key = (smoothingGroup, corner.V);
                    smooth[key] = smooth.GetValueOrDefault(key) + normal;
                    toSmooth.Add((corners.Count, key));
                }
            }
            var uv = Vector2.Zero;
            if (corner.Vt >= 0 && corner.Vt < uvs.Count) {
                uv = uvs[corner.Vt];
                usedUvs = true;
            }
            else missingUvs.Add(corners.Count);
            corners.Add((position, normal, uv, currentSurface, currentGroup, currentMaterial));
        }
    }

    static bool Fail(int line, string? message, out string? error) {
        error = $"OBJ line {line}: {message}";
        return false;
    }

    static string CleanLine(string raw) {
        int comment = raw.IndexOf('#');
        return (comment < 0 ? raw : raw[..comment]).TrimStart('\uFEFF').Trim().Replace('\t', ' ');
    }

    /// <summary>
    /// Cheap pass that reports the <c>mtllib</c> files and <c>usemtl</c> names in an OBJ
    /// so textures can be resolved before the full parse.
    /// </summary>
    public static (List<string> Libraries, List<string> Materials) ScanMaterials(string text) {
        var libraries = new List<string>();
        var materials = new List<string>();
        foreach (var raw in text.Split('\n')) {
            var line = CleanLine(raw);
            if (line.StartsWith("mtllib ", StringComparison.Ordinal)) {
                var library = line[7..].Trim();
                if (library.Length > 0 && !libraries.Contains(library))
                    libraries.Add(library);
            }
            else if (line == "usemtl" || line.StartsWith("usemtl ", StringComparison.Ordinal)) {
                var material = line.Length > 6 ? line[6..].Trim() : "";
                if (!materials.Contains(material))
                    materials.Add(material);
            }
        }
        return (libraries, materials);
    }

    /// <summary>
    /// Assigns Asheron's Call surfaces from OBJ material names. Corners whose material is in
    /// <paramref name="materialToSurface"/> take that surface. Other corners keep a
    /// <c>surface_0x…</c> surface when the file named one, otherwise fall back to
    /// <paramref name="defaultSurface"/>, otherwise to the first mapped surface.
    /// Returns false when nothing could be assigned and the mesh is left as parsed.
    /// </summary>
    public static bool ApplyMaterialSurfaces(ObjPartMesh mesh, IReadOnlyDictionary<string, uint>? materialToSurface, uint? defaultSurface) {
        if ((materialToSurface == null || materialToSurface.Count == 0) && !defaultSurface.HasValue)
            return false;
        var perCorner = new uint?[mesh.Positions.Count];
        uint? firstMapped = null;
        bool any = false;
        for (int i = 0; i < mesh.Positions.Count; i++) {
            int material = i < mesh.MaterialIndices.Count ? mesh.MaterialIndices[i] : -1;
            if (material >= 0 && materialToSurface != null
                && materialToSurface.TryGetValue(mesh.MaterialNames[material], out uint mapped)) {
                perCorner[i] = mapped;
                firstMapped ??= mapped;
                any = true;
                continue;
            }
            if (mesh.Surfaces.Count > 0 && i < mesh.SurfaceIndices.Count && mesh.Surfaces[mesh.SurfaceIndices[i]] != 0) {
                perCorner[i] = mesh.Surfaces[mesh.SurfaceIndices[i]];
                any = true;
                continue;
            }
            if (defaultSurface.HasValue) {
                perCorner[i] = defaultSurface.Value;
                any = true;
            }
        }
        if (!any)
            return false;
        uint fallback = defaultSurface ?? firstMapped ?? 0x08000001u;
        var surfaces = new List<uint>();
        var lookup = new Dictionary<uint, int>();
        mesh.SurfaceIndices.Clear();
        mesh.Surfaces.Clear();
        for (int i = 0; i < perCorner.Length; i++) {
            uint surface = perCorner[i] ?? fallback;
            if (!lookup.TryGetValue(surface, out int slot)) {
                slot = surfaces.Count;
                surfaces.Add(surface);
                lookup[surface] = slot;
            }
            mesh.SurfaceIndices.Add(slot);
        }
        mesh.Surfaces.AddRange(surfaces);
        return true;
    }

    /// <summary>
    /// OBJ and Blender put V = 0 at the bottom of the image; Asheron's Call (Direct3D) puts it
    /// at the top. Flip so a DCC texture lands the right way up.
    /// </summary>
    public static void FlipV(ObjPartMesh mesh) {
        for (int i = 0; i < mesh.Uvs.Count; i++)
            mesh.Uvs[i] = new Vector2(mesh.Uvs[i].X, 1f - mesh.Uvs[i].Y);
    }

    /// <summary>
    /// Rewrites a Y-up file (Blender, Maya, most downloads) into Asheron's Call Z-up.
    /// File X stays X, file Y becomes Z, and file -Z becomes Y so the model still faces forward.
    /// </summary>
    public static void ConvertUpAxis(ObjPartMesh mesh, ObjUpAxis upAxis) {
        if (upAxis == ObjUpAxis.ZUp)
            return;
        for (int i = 0; i < mesh.Positions.Count; i++) {
            mesh.Positions[i] = YUpToZUp(mesh.Positions[i]);
            mesh.Normals[i] = YUpToZUp(mesh.Normals[i]);
        }
    }

    static Vector3 YUpToZUp(Vector3 v) => new(v.X, -v.Z, v.Y);

    /// <summary>
    /// Textured ACME packages keep Z-up positions but use standard OBJ,
    /// bottom-origin texture V. Earlier geometry-only ACME exports retain
    /// native top-origin V, so the convention cannot be inferred from the axis.
    /// </summary>
    public static bool UsesBottomOriginTextureV(string text) =>
        text.Split('\n').Any(line => line.Trim().Equals(
            "# ACME texture V: bottom-origin", StringComparison.OrdinalIgnoreCase)
            || line.Trim().Equals("# WorldBuilder generated photo model (Z up)", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Guesses the file's up axis. ACME exports (header comment or <c>_partN</c> groups,
    /// which Blender keeps as object names on a round trip) are Z up; anything else is
    /// treated as a Y-up DCC export.
    /// </summary>
    public static ObjUpAxis DetectUpAxis(string text) {
        foreach (var raw in text.Split('\n')) {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (line[0] == '#') {
                if (line.Contains("WorldBuilder", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("AC Setup", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("AC GfxObj", StringComparison.OrdinalIgnoreCase))
                    return ObjUpAxis.ZUp;
                continue;
            }
            if ((line.StartsWith("g ", StringComparison.Ordinal) || line.StartsWith("o ", StringComparison.Ordinal))
                && TryPartIndexFromMarker(line[2..], out _))
                return ObjUpAxis.ZUp;
        }
        return ObjUpAxis.YUp;
    }

    /// <summary>Applies a uniform scale, a yaw about Z, and a translation to every corner, in that order.</summary>
    public static void TransformInPlace(ObjPartMesh mesh, float scale, float yawDegrees, Vector3 translation) {
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yawDegrees * (MathF.PI / 180f));
        var matrix = Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateFromQuaternion(rotation)
            * Matrix4x4.CreateTranslation(translation);
        var normalMatrix = Matrix4x4.CreateFromQuaternion(rotation);
        for (int i = 0; i < mesh.Positions.Count; i++) {
            mesh.Positions[i] = Vector3.Transform(mesh.Positions[i], matrix);
            var normal = Vector3.TransformNormal(mesh.Normals[i], normalMatrix);
            float length = normal.Length();
            mesh.Normals[i] = length > 1e-8f ? normal / length : Vector3.UnitZ;
        }
    }

    /// <summary>
    /// Scales the mesh uniformly so its height matches <paramref name="targetMin"/>..<paramref name="targetMax"/>,
    /// centres it on X and Y, and puts its lowest point on the target floor.
    /// </summary>
    public static float FitToBounds(ObjPartMesh mesh, Vector3 targetMin, Vector3 targetMax, float yawDegrees) {
        if (mesh.Positions.Count == 0)
            return 1f;
        // Yaw first so the fitted bounds describe the oriented model.
        if (MathF.Abs(yawDegrees) > 1e-4f)
            TransformInPlace(mesh, 1f, yawDegrees, Vector3.Zero);
        var (min, max) = mesh.Bounds();
        var size = max - min;
        var targetSize = targetMax - targetMin;
        // A horizontal mesh has no height. Fit its longest extent instead
        // of magnifying it by a million and overflowing the creature bounds.
        float sourceHeight = size.Z > 1e-6f ? size.Z : MathF.Max(size.X, size.Y);
        float targetHeight = targetSize.Z > 1e-4f ? targetSize.Z : MathF.Max(targetSize.X, MathF.Max(targetSize.Y, 1f));
        float scale = targetHeight / sourceHeight;
        var sourceCenter = (min + max) * 0.5f;
        var targetCenter = (targetMin + targetMax) * 0.5f;
        var translation = new Vector3(
            targetCenter.X - sourceCenter.X * scale,
            targetCenter.Y - sourceCenter.Y * scale,
            targetMin.Z - min.Z * scale);
        TransformInPlace(mesh, scale, 0f, translation);
        return scale;
    }

    /// <summary>
    /// Scales the mesh uniformly so its longest dimension matches the target box's longest
    /// dimension, then moves its centre onto the target centre. Used for single parts,
    /// whose long axis is rarely Z.
    /// </summary>
    public static float FitCentered(ObjPartMesh mesh, Vector3 targetMin, Vector3 targetMax) {
        if (mesh.Positions.Count == 0)
            return 1f;
        var (min, max) = mesh.Bounds();
        var size = max - min;
        var targetSize = targetMax - targetMin;
        float sourceMax = MathF.Max(size.X, MathF.Max(size.Y, size.Z));
        float targetMaxDim = MathF.Max(targetSize.X, MathF.Max(targetSize.Y, targetSize.Z));
        if (sourceMax < 1e-6f || targetMaxDim < 1e-6f)
            return 1f;
        float scale = targetMaxDim / sourceMax;
        var sourceCenter = (min + max) * 0.5f;
        var targetCenter = (targetMin + targetMax) * 0.5f;
        TransformInPlace(mesh, scale, 0f, targetCenter - sourceCenter * scale);
        return scale;
    }

    public static void ConvertAssembledToLocal(ObjPartMesh mesh, Matrix4x4 localToSetup) {
        if (!Matrix4x4.Invert(localToSetup, out var setupToLocal))
            throw new InvalidOperationException("The part placement transform cannot be inverted.");
        var normalMatrix = Matrix4x4.Transpose(localToSetup);
        for (int i = 0; i < mesh.Positions.Count; i++) {
            mesh.Positions[i] = Vector3.Transform(mesh.Positions[i], setupToLocal);
            var normal = Vector3.TransformNormal(mesh.Normals[i], normalMatrix);
            float length = normal.Length();
            mesh.Normals[i] = length > 1e-8f ? normal / length : Vector3.UnitZ;
        }
    }

    /// <summary>Reads N from names like <c>setup_02000034_part7_0x0100ABCD</c>.</summary>
    public static bool TryPartIndexFromMarker(string group, out int partIndex) {
        partIndex = -1;
        const string marker = "_part";
        int at = group.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return false;
        int start = at + marker.Length;
        int end = start;
        while (end < group.Length && char.IsDigit(group[end]))
            end++;
        return end > start
            && int.TryParse(group[start..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out partIndex);
    }

    /// <summary>
    /// Resolves an OBJ group name to a Setup part. Accepts the ACME export marker
    /// (<c>_part3</c>), plain <c>part3</c> / <c>part_3</c> / <c>3</c>, an editor label,
    /// or a role name such as <c>head</c> or <c>Upper Arm L</c>.
    /// </summary>
    public static bool TryResolveGroup(
        string group,
        int partCount,
        IReadOnlyDictionary<string, int>? labels,
        IReadOnlyDictionary<string, int>? roles,
        out int partIndex) {
        partIndex = -1;
        var name = group.Trim();
        if (name.Length == 0)
            return false;
        if (TryPartIndexFromMarker(name, out int marked) && marked >= 0 && marked < partCount) {
            partIndex = marked;
            return true;
        }
        var lowered = name.ToLowerInvariant();
        var plain = lowered;
        if (plain.StartsWith("part", StringComparison.Ordinal))
            plain = plain[4..].TrimStart('_', '-', ' ');
        if (int.TryParse(plain, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            && parsed >= 0 && parsed < partCount) {
            partIndex = parsed;
            return true;
        }
        // Blender appends ".001"-style suffixes to duplicated names.
        int dot = lowered.LastIndexOf('.');
        var stem = dot > 0 && lowered.Length - dot <= 4 && lowered[(dot + 1)..].All(char.IsDigit) ? lowered[..dot] : lowered;
        var key = Normalize(stem);
        if (labels != null && labels.TryGetValue(key, out partIndex))
            return true;
        if (roles != null && roles.TryGetValue(key, out partIndex))
            return true;
        partIndex = -1;
        return false;
    }

    public static string Normalize(string text) {
        var chars = text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    static bool TryFaceIndex(string token, int positionCount, int uvCount, int normalCount,
        out (int V, int Vt, int Vn) corner, out string? error) {
        corner = default;
        error = null;
        var parts = token.Split('/');
        if (parts.Length > 3) {
            error = $"Invalid face corner '{token}'. Use v/vt/vn.";
            return false;
        }
        if (!TryResolve(parts[0], positionCount, out int vertex)) {
            error = $"OBJ face vertex index '{parts[0]}' is outside 1..{positionCount}.";
            return false;
        }
        int vt = -1;
        int vn = -1;
        if (parts.Length > 1 && parts[1].Length > 0) {
            if (!TryResolve(parts[1], uvCount, out vt)) {
                error = $"OBJ texture index '{parts[1]}' is outside 1..{uvCount}.";
                return false;
            }
        }
        if (parts.Length > 2 && parts[2].Length > 0) {
            if (!TryResolve(parts[2], normalCount, out vn)) {
                error = $"OBJ normal index '{parts[2]}' is outside 1..{normalCount}.";
                return false;
            }
        }
        corner = (vertex, vt, vn);
        return true;
    }

    static bool TryResolve(string text, int count, out int index) {
        index = -1;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int raw) || raw == 0)
            return false;
        index = raw > 0 ? raw - 1 : count + raw;
        return index >= 0 && index < count;
    }

    static bool TryVec3(string line, out Vector3 value, out string? error) {
        value = default;
        error = null;
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)
            || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) {
            error = $"Could not parse OBJ vector '{line}'.";
            return false;
        }
        value = new Vector3(x, y, z);
        return true;
    }

    static bool TryVec2(string line, out Vector2 value, out string? error) {
        value = default;
        error = null;
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
            || !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            || !float.IsFinite(x) || !float.IsFinite(y)) {
            error = $"Could not parse OBJ texture coordinate '{line}'.";
            return false;
        }
        value = new Vector2(x, y);
        return true;
    }

    static bool TryParseSurface(string name, out uint surface) {
        surface = 0;
        const string prefixed = "surface_0x";
        if (name.StartsWith(prefixed, StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(name.AsSpan(prefixed.Length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out surface);
        const string plain = "surface_";
        if (name.StartsWith(plain, StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(name.AsSpan(plain.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out surface);
        return false;
    }
}
