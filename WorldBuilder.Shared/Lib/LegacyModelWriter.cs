using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

/// <summary>
/// Writes the original DM client mesh and Setup grammars. This deliberately does
/// not use the retail GfxObj packer: DM counts, polygon padding and BSP traversal
/// differ. Authority: admin 1.0.68 CGfxObj::UnPack (004634c0), CPolygon::UnPack
/// (004691a0), BSPNODE::UnPack/draw_no_check (0046c190/0046c4d0), CSetup::UnPack
/// (0044e2e0). Encoding does not mutate the editor record or prove live rendering.
/// </summary>
public static class LegacyModelWriter {
    public const int MaxVertices = 65535;
    public const int MaxAddressedPolygons = 32768;
    public const int MaxPolygonCorners = 25;
    public const int MaxVertexUvs = 128;
    const uint NativeBranchBoth = 0x4250494E; // BPIN: both children present.
    const uint NativeLeaf = 0x4C454146;

    public static bool TryEncodeGfxObj(GfxObj gfx, out byte[] bytes, out string? error) =>
        TryEncode(() => EncodeGfxObj(gfx), out bytes, out error);

    public static bool TryEncodePainterGfxObj(GfxObj gfx, out byte[] bytes, out string? error) =>
        TryEncode(() => EncodeGfxObj(gfx, painterSorted: true), out bytes, out error);

    // Only used on validation failure. Compare the entire decoded editor state,
    // including vertices and BSP trees omitted by the native interchange format.
    // If the comparison cannot be made, the caller retains the validation error.
    internal static bool IsUneditedDonor(byte[] original, GfxObj edited) {
        if (!LegacyDatDecoders.TryDecodeGfxObj(original, LegacyDatVersion.DarkMajesty, out var donor)
            || donor.Id != edited.Id) return false;
        try {
            var options = new JsonSerializerOptions { IncludeFields = true };
            return JsonSerializer.SerializeToUtf8Bytes(donor, options).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(edited, options));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or NotSupportedException) {
            return false;
        }
    }

    // A DM mesh starts with ID, flags, count, then the surface ID array.
    // Compare canonical exports after applying ONLY that edit to the original.
    // If any geometry, topology or collision data differs, use the full rebuild.
    internal static bool TryPatchSurfaceIds(byte[] original, GfxObj edited, byte[] encoded) {
        if (original.Length < 12 + 4 * edited.Surfaces.Count
            || BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(8)) != edited.Surfaces.Count
            || !LegacyDatDecoders.TryDecodeGfxObj(original, LegacyDatVersion.DarkMajesty, out var donor)
            || donor.Id != edited.Id || donor.Surfaces.Count != edited.Surfaces.Count
            || !donor.DrawingBspBytes.AsSpan().SequenceEqual(edited.DrawingBspBytes)) return false;
        donor.Surfaces = edited.Surfaces;
        if (!TryEncodeGfxObj(donor, out var comparison, out _) || !comparison.AsSpan().SequenceEqual(encoded))
            return false;
        encoded.AsSpan(12, 4 * edited.Surfaces.Count).CopyTo(original.AsSpan(12));
        return true;
    }

    public static bool TryEncodeSetup(Setup setup, out byte[] bytes, out string? error) =>
        TryEncode(() => EncodeSetup(setup), out bytes, out error);

    static bool TryEncode(Func<byte[]> encode, out byte[] bytes, out string? error) {
        bytes = [];
        error = null;
        try {
            bytes = encode();
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException) {
            error = ex.Message;
            return false;
        }
    }

    static byte[] EncodeGfxObj(GfxObj gfx, bool painterSorted = false) {
        ArgumentNullException.ThrowIfNull(gfx);
        LegacyPainterBsp.Node? painterTree = null;
        if (painterSorted) (gfx, painterTree) = LegacyPainterBsp.Build(gfx);
        Require(gfx.Id >> 24 == 1, "A DM mesh needs a 0x01 GfxObj ID.");
        Require((gfx.Flags & ~3u) == 0 && gfx.DegradeDid == null,
            "DM model export does not support retail degradation references or surface strips.");
        Require(gfx.TrailingData.Length == 0, "Mesh has unexplained trailing data; refusing to discard it.");
        var vertices = GetVertices(gfx);
        Require(vertices.Count is > 0 and <= MaxVertices,
            $"A DM mesh must contain 1..{MaxVertices} encoded vertices.");
        Require(gfx.Surfaces.Count <= 32768, "Mesh surface slots exceed the editor's signed 16-bit range.");
        foreach (uint surface in gfx.Surfaces)
            Require(surface >> 24 == 8, $"Mesh surface 0x{surface:X8} is not a Surface ID.");
        var vertexMap = vertices.Keys.OrderBy(id => id).Select((id, index) => (id, index))
            .ToDictionary(pair => pair.id, pair => checked((ushort)pair.index));
        var drawing = gfx.Polygons.Count > 0 ? gfx.Polygons : NarrowPolygons(gfx.DrawingPolygons);
        var physics = gfx.PhysicsPolygons.Count > 0 ? gfx.PhysicsPolygons
            : NarrowPolygons(gfx.Physics?.RawPolygonsEntries.ToDictionary(entry => entry.Key, entry => entry.Value) ?? []);
        var drawOrder = ValidatePolygons(drawing, vertices, gfx.Surfaces.Count, drawing: true);
        var physOrder = ValidatePolygons(physics, vertices, gfx.Surfaces.Count, drawing: false);
        var physicsMap = physOrder.Select((id, index) => (id, index))
            .ToDictionary(pair => pair.id, pair => checked((ushort)pair.index));
        bool hasPhysics = (gfx.Flags & 1) != 0 || physics.Count > 0;
        bool hasDrawing = (gfx.Flags & 2) != 0 || drawing.Count > 0;
        PhysicsBSPNode? physicsRoot = hasPhysics ? PhysicsRoot(gfx) : null;
        Require(!hasPhysics || physicsRoot != null,
            "Mesh collision has no readable physics BSP. Supply a collision tree rather than using visual geometry implicitly.");
        Finite(gfx.SortCenter, "Mesh sort centre");

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(gfx.Id);
        writer.Write((hasPhysics ? 1u : 0u) | (hasDrawing ? 2u : 0u));
        writer.Write(gfx.Surfaces.Count);
        foreach (uint surface in gfx.Surfaces) writer.Write(surface);
        writer.Write((int)VertexType.CSWVertexType);
        writer.Write(vertices.Count);
        foreach (ushort oldId in vertexMap.Keys.OrderBy(id => vertexMap[id])) {
            var vertex = vertices[oldId];
            Finite(vertex.Origin, "Vertex position");
            Finite(vertex.Normal, "Vertex normal");
            Require(vertex.UVs.Count <= MaxVertexUvs,
                "A vertex has more than 128 UV pairs; the DM renderer sign-extends its byte UV selectors.");
            writer.Write(vertexMap[oldId]);
            writer.Write(checked((ushort)vertex.UVs.Count));
            Vec(writer, vertex.Origin);
            Vec(writer, vertex.Normal);
            foreach (var uv in vertex.UVs) {
                Finite(uv.U, "Vertex UV");
                Finite(uv.V, "Vertex UV");
                writer.Write(uv.U);
                writer.Write(uv.V);
            }
            Align(writer);
        }
        if (hasPhysics) {
            WritePolygons(writer, physics, physOrder, vertexMap);
            WritePhysics(writer, physicsRoot!, physicsMap, new HashSet<PhysicsBSPNode>(), 0);
        }
        Vec(writer, gfx.SortCenter);
        if (hasDrawing) {
            WritePolygons(writer, drawing, drawOrder, vertexMap);
            if (painterTree != null) LegacyPainterBsp.Write(writer, painterTree);
            else WriteDrawingList(writer, vertices, drawOrder.Count);
        }
        Align(writer);
        var result = stream.ToArray();
        Require(LegacyDatDecoders.TryDecodeGfxObj(result, LegacyDatVersion.DarkMajesty, out var decoded)
            && decoded != null && decoded.TrailingData.Length == 0,
            "Encoded mesh failed the DM reader round trip.");
        return result;
    }

    static Dictionary<ushort, SWVertex> GetVertices(GfxObj gfx) {
        if (gfx.VertexArray.Vertices.Count > 0) return gfx.VertexArray.Vertices;
        var render = gfx.RenderVertices.Count > 0 ? gfx.RenderVertices
            : gfx.RenderVerticesEntries.ToDictionary(entry => entry.Key, entry => entry.Value);
        return render.ToDictionary(pair => pair.Key, pair => new SWVertex {
            Origin = DatFrames.Vec3(pair.Value.OriginArray),
            Normal = DatFrames.Vec3(pair.Value.NormalArray),
            UVs = pair.Value.Uvs.Select(uv => {
                Require(uv.Length == 2, "Vertex UV must have two components.");
                return new Vec2Duv { U = uv[0], V = uv[1] };
            }).ToList(),
        });
    }

    static Dictionary<ushort, Polygon> NarrowPolygons(Dictionary<uint, Polygon> source) {
        Require(source.Keys.All(id => id <= ushort.MaxValue), "Polygon keys exceed 16 bits.");
        return source.ToDictionary(pair => checked((ushort)pair.Key), pair => pair.Value);
    }

    static List<ushort> ValidatePolygons(Dictionary<ushort, Polygon> polygons,
        Dictionary<ushort, SWVertex> vertices, int surfaceCount, bool drawing) {
        Require(polygons.Count <= MaxAddressedPolygons,
            $"DM BSP indices allow at most {MaxAddressedPolygons} addressed polygons per array.");
        foreach (var polygon in polygons.Values) {
            // Stored num_pts is a byte, but DrawPolyInternal's CSW path copies
            // into 25 D3D vertices (0058146f) without checking the loop count.
            Require(polygon.VertexIds.Count >= 3 && polygon.VertexIds.Count <= (drawing ? MaxPolygonCorners : 255),
                drawing ? "DM rendering permits 3..25 corners per polygon; triangulate larger faces."
                    : "DM collision polygons need 3..255 corners.");
            Require(polygon.SidesType is >= 0 and <= 3, "Polygon has an unsupported sidedness value.");
            if (drawing)
                Require(polygon.PosSurface >= 0 && polygon.PosSurface < surfaceCount,
                    "Polygon positive surface is outside the mesh surface table.");
            // DM's software/clipped rendering path selects neg_surface for
            // sidedness 2. A -1 sentinel is harmless only when that side is unused.
            if (drawing && polygon.SidesType == 2)
                Require(polygon.NegSurface >= 0 && polygon.NegSurface < surfaceCount,
                    "Two-sided polygon negative surface is outside the mesh surface table.");
            for (int corner = 0; corner < polygon.VertexIds.Count; corner++) {
                Require(vertices.TryGetValue(polygon.VertexIds[corner], out var vertex), "Polygon refers to a missing vertex.");
                if (!polygon.Stippling.HasFlag(StipplingType.NoPos))
                    ValidateUv(polygon.PosUVIndices, corner, polygon.VertexIds.Count, vertex!);
                if (polygon.SidesType == 2 && !polygon.Stippling.HasFlag(StipplingType.NoNeg))
                    ValidateUv(polygon.NegUVIndices, corner, polygon.VertexIds.Count, vertex!);
            }
            var a = vertices[polygon.VertexIds[0]].Origin;
            var normal = Vector3.Zero;
            for (int i = 1; i + 1 < polygon.VertexIds.Count; i++)
                normal += Vector3.Cross(vertices[polygon.VertexIds[i]].Origin - a,
                    vertices[polygon.VertexIds[i + 1]].Origin - a);
            Finite(normal, "Polygon plane");
            // CPolygon::make_plane (00469050, CPolygon.c:764-788) divides by
            // sqrt(cross squared) without an epsilon cutoff. Preserve tiny
            // valid faces; reject zero/underflow and non-finite planes.
            float lengthSquared = normal.LengthSquared();
            Require(lengthSquared > 0 && float.IsFinite(lengthSquared),
                "Polygon has zero area or a non-finite plane.");
            Finite(normal / MathF.Sqrt(lengthSquared), "Normalized polygon plane");
        }
        return polygons.Keys.OrderBy(id => id).ToList();
    }

    static void ValidateUv(List<byte> indices, int corner, int count, SWVertex vertex) {
        Require(indices.Count == count, "Polygon UV index list does not match its corners.");
        // Executable 005814d1/005814eb: MOVSX loads UV selectors, followed by
        // float reads at signed index * 8. Values >= 128 address before the list.
        Require(indices[corner] < MaxVertexUvs, "DM UV selectors must stay within 0..127.");
        Require(indices[corner] < vertex.UVs.Count, "Polygon UV index is outside its vertex's UV list.");
    }

    static void WritePolygons(BinaryWriter writer, Dictionary<ushort, Polygon> polygons,
        List<ushort> order, Dictionary<ushort, ushort> vertexMap) {
        writer.Write(order.Count);
        for (int index = 0; index < order.Count; index++) {
            var polygon = polygons[order[index]];
            writer.Write(checked((ushort)index));
            writer.Write(checked((byte)polygon.VertexIds.Count));
            writer.Write((byte)polygon.Stippling);
            writer.Write(polygon.SidesType);
            writer.Write(polygon.PosSurface);
            writer.Write(polygon.NegSurface);
            foreach (ushort vertex in polygon.VertexIds) writer.Write(vertexMap[vertex]);
            if (!polygon.Stippling.HasFlag(StipplingType.NoPos))
                foreach (byte uv in polygon.PosUVIndices) writer.Write(uv);
            if (polygon.SidesType == 2 && !polygon.Stippling.HasFlag(StipplingType.NoNeg))
                foreach (byte uv in polygon.NegUVIndices) writer.Write(uv);
            Align(writer);
        }
    }

    static void WriteDrawingList(BinaryWriter writer, Dictionary<ushort, SWVertex> vertices, int count) {
        // DM BPOL traversals draw only their first polygon, and a childless BpIn
        // root crashes BSPTREE::calc_shadow (1.0.69 0046a767), which assumes
        // every building drawing node has both children. Emit one BPIN whose
        // plane lies far below the mesh (viewer and shadow sphere are always in
        // front) with two empty leaves; draw_no_check emits its whole list.
        var min = vertices.Values.Select(vertex => vertex.Origin).Aggregate(Vector3.Min);
        var max = vertices.Values.Select(vertex => vertex.Origin).Aggregate(Vector3.Max);
        var center = (min + max) * .5f;
        float radius = MathF.Max(.01f, vertices.Values.Max(vertex => Vector3.Distance(center, vertex.Origin)));
        writer.Write(NativeBranchBoth);
        Vec(writer, Vector3.UnitZ);
        writer.Write(10000f - min.Z);
        writer.Write(NativeLeaf);
        writer.Write(0);
        writer.Write(NativeLeaf);
        writer.Write(1);
        Sphere(writer, new Acme.Dat.Sphere { Origin = center, Radius = radius });
        writer.Write(count);
        for (int i = 0; i < count; i++) writer.Write(checked((short)i));
        Align(writer);
    }

    static PhysicsBSPNode? PhysicsRoot(GfxObj gfx) {
        if (gfx.Physics?.PhysicsBspBytes is { Length: > 0 } bytes) {
            // Raw topology edits can supersede an old editor tree. The existing
            // generic hydrator reads signed -1 leaf indices using a checked uint
            // cast; use the signed legacy reader instead. LEAF/BPIN physics
            // layouts are shared here. The standalone retail leaf helper omits
            // final padding, so add only that padding before strict consumption.
            var padded = new byte[(bytes.Length + 3) & ~3];
            bytes.CopyTo(padded, 0);
            var reader = new DatBinReader(padded);
            var root = LegacyBspReader.ReadPhysicsNode(reader);
            Require(reader.Offset == padded.Length, "Mesh physics BSP contains unexplained trailing data.");
            return root;
        }
        return gfx.PhysicsBSP?.Root;
    }

    static void WritePhysics(BinaryWriter writer, PhysicsBSPNode node,
        Dictionary<ushort, ushort> polygonMap, HashSet<PhysicsBSPNode> active, int depth) {
        Require(depth <= 128 && active.Add(node), "Physics BSP has a cycle or excessive depth.");
        if (node.Type == BSPNodeType.Leaf) {
            writer.Write((uint)BSPNodeType.Leaf);
            writer.Write(node.LeafIndex);
            writer.Write(node.Solid);
            Sphere(writer, node.BoundingSphere ?? throw new InvalidDataException("Physics BSP leaf has no bounds."));
            writer.Write(node.Polygons.Count);
            foreach (ushort oldId in node.Polygons) {
                Require(polygonMap.TryGetValue(oldId, out ushort id), "Physics BSP refers to a missing collision polygon.");
                writer.Write(checked((short)id));
            }
            Align(writer);
        }
        else {
            Require(node.Type is BSPNodeType.BPIN or BSPNodeType.BPIn or BSPNodeType.BpIN
                or BSPNodeType.BPnn or BSPNodeType.BPnN or BSPNodeType.BpnN,
                "Physics BSP has an unsupported native branch type.");
            writer.Write((uint)node.Type);
            Finite(node.SplittingPlane.Normal, "Physics BSP plane");
            Finite(node.SplittingPlane.D, "Physics BSP plane offset");
            Vec(writer, node.SplittingPlane.Normal);
            writer.Write(node.SplittingPlane.D);
            if (node.Type is BSPNodeType.BPIN or BSPNodeType.BPnN or BSPNodeType.BPIn or BSPNodeType.BPnn)
                WritePhysics(writer, node.PosNode ?? throw new InvalidDataException("Physics BSP has a missing positive child."), polygonMap, active, depth + 1);
            if (node.Type is BSPNodeType.BPIN or BSPNodeType.BPnN or BSPNodeType.BpIN or BSPNodeType.BpnN)
                WritePhysics(writer, node.NegNode ?? throw new InvalidDataException("Physics BSP has a missing negative child."), polygonMap, active, depth + 1);
            Sphere(writer, node.BoundingSphere ?? throw new InvalidDataException("Physics BSP branch has no bounds."));
        }
        active.Remove(node);
    }

    static byte[] EncodeSetup(Setup setup) {
        ArgumentNullException.ThrowIfNull(setup);
        Require(setup.Id >> 24 == 2, "A DM Setup needs a 0x02 ID.");
        Require((setup.Flags & ~15u) == 0, "Setup has unsupported flags.");
        int count = setup.Parts.Count;
        Require(count > 0 && setup.NumParts == count, "Setup part count does not match its part list.");
        Require(setup.Parts.All(id => id >> 24 == 1), "Setup contains a non-GfxObj part ID.");
        Require((setup.Flags & 1) == 0 || setup.ParentIndex.Count == count, "Setup parent count differs from its parts.");
        Require((setup.Flags & 2) == 0 || setup.DefaultScale.Count == count, "Setup scale count differs from its parts.");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(setup.Id);
        writer.Write(setup.Flags);
        writer.Write(count);
        foreach (uint part in setup.Parts) writer.Write(part);
        if ((setup.Flags & 1) != 0)
            foreach (uint parent in setup.ParentIndex) writer.Write(parent);
        if ((setup.Flags & 2) != 0)
            foreach (float[] scale in setup.DefaultScale) {
                Require(scale.Length == 3, "Setup scale needs three components.");
                Vec(writer, new Vector3(scale[0], scale[1], scale[2]));
            }
        Locations(writer, setup.HoldingLocations, setup.HoldingLocationsEntries, setup.HoldingLocationEntryOrder);
        Locations(writer, setup.ConnectionPoints, setup.ConnectionPointsEntries, setup.ConnectionPointEntryOrder);
        var placements = setup.PlacementFrames.Count > 0
            ? setup.PlacementFrames.Select(pair => (Key: (uint)pair.Key, Placement: pair.Value)).ToList()
            : setup.PlacementFrameList.Select(placement => (Key: placement.Key, Placement: placement)).ToList();
        Require(placements.Select(pair => pair.Key).Distinct().Count() == placements.Count, "Setup has duplicate placement keys.");
        writer.Write(placements.Count);
        foreach (var pair in placements) {
            Require(pair.Placement.PartFrames.Count == count, "Setup placement does not cover every part.");
            writer.Write(pair.Key);
            foreach (var frame in pair.Placement.PartFrames) Frame(writer, frame);
            byte[] hooks = pair.Placement.HookData.Length == 0 ? new byte[4] : pair.Placement.HookData;
            Require(hooks.Length >= 4, "Setup placement hook payload has no count.");
            writer.Write(hooks);
        }
        writer.Write(setup.CylSpheres.Count);
        foreach (var cylinder in setup.CylSpheres) {
            Vec(writer, new Vector3(cylinder.X, cylinder.Y, cylinder.Z));
            Scalar(writer, cylinder.Radius, "Setup cylinder radius");
            Scalar(writer, cylinder.Height, "Setup cylinder height");
        }
        writer.Write(setup.Spheres.Count);
        foreach (var sphere in setup.Spheres) Sphere(writer, sphere);
        Scalar(writer, setup.Height, "Setup height");
        Scalar(writer, setup.Radius, "Setup radius");
        Scalar(writer, setup.StepUpHeight, "Setup step up");
        Scalar(writer, setup.StepDownHeight, "Setup step down");
        Sphere(writer, setup.SortingSphere);
        Sphere(writer, setup.SelectionSphere);
        var lights = Map(setup.Lights, setup.LightsEntries);
        writer.Write(lights.Count);
        foreach (uint key in Keys(lights.Keys, setup.LightEntryOrder)) {
            var light = lights[key];
            Require(light.RetailColorBits == null, "RGB-float Setup lights cannot be silently converted to DM packed colors.");
            writer.Write(key);
            Frame(writer, light.ViewSpaceLocation);
            writer.Write(light.Color.Blue);
            writer.Write(light.Color.Green);
            writer.Write(light.Color.Red);
            writer.Write(light.Color.Alpha);
            Scalar(writer, light.Intensity, "Setup light intensity");
            Scalar(writer, light.Falloff, "Setup light falloff");
            Scalar(writer, light.ConeAngle, "Setup light angle");
        }
        writer.Write(setup.DefaultAnimId);
        writer.Write(setup.DefaultScriptId);
        writer.Write(setup.DefaultMtableId);
        writer.Write(setup.DefaultStableId);
        writer.Write(setup.DefaultPhstableId);
        Align(writer);
        var result = stream.ToArray();
        Require(DatNativeRecords.TryUnpack<Setup>(result, out _), "Encoded Setup failed full native parsing, including its placement hooks.");
        return result;
    }

    static void Locations(BinaryWriter writer, Dictionary<uint, SetupLocation> editor,
        List<MapEntry<uint, SetupLocation>> entries, List<uint> order) {
        var locations = Map(editor, entries);
        writer.Write(locations.Count);
        foreach (uint key in Keys(locations.Keys, order)) {
            writer.Write(key);
            writer.Write(locations[key].PartId);
            Frame(writer, locations[key].Frame);
        }
    }

    static Dictionary<uint, T> Map<T>(Dictionary<uint, T> editor, List<MapEntry<uint, T>> entries) =>
        editor.Count > 0 ? editor : entries.ToDictionary(entry => entry.Key, entry => entry.Value);

    static IEnumerable<uint> Keys(IEnumerable<uint> keys, IEnumerable<uint> order) {
        var remaining = keys.ToHashSet();
        foreach (uint key in order)
            if (remaining.Remove(key)) yield return key;
        foreach (uint key in remaining.OrderBy(key => key)) yield return key;
    }

    static void Frame(BinaryWriter writer, Frame frame) {
        Vec(writer, frame.Origin);
        var q = frame.Orientation;
        Finite(q.X, "Frame quaternion"); Finite(q.Y, "Frame quaternion");
        Finite(q.Z, "Frame quaternion"); Finite(q.W, "Frame quaternion");
        // Frame::IsValid (00465bc0) and AFrame::IsValid (00589240)
        // round the squared norm to float after an x87 sum, then compare its
        // distance from 1 with F_EPSILON * 5. Do not normalize edited values:
        // preserve accepted bytes and reject transforms the client cannot cache.
        float lengthSquared = (float)((double)q.Z * q.Z + (double)q.Y * q.Y
            + (double)q.X * q.X + (double)q.W * q.W);
        Require(Math.Abs((double)lengthSquared - 1d) <= (double)0.0002f * 5d,
            "Frame quaternion is not unit length within the DM client tolerance.");
        writer.Write(q.W); writer.Write(q.X); writer.Write(q.Y); writer.Write(q.Z);
    }

    static void Sphere(BinaryWriter writer, Acme.Dat.Sphere sphere) =>
        Sphere(writer, new SphereBounds { Origin = sphere.Origin, Radius = sphere.Radius });

    static void Sphere(BinaryWriter writer, SphereBounds sphere) {
        Vec(writer, sphere.Origin);
        Require(sphere.Radius >= 0, "Bounding sphere radius is negative.");
        Scalar(writer, sphere.Radius, "Bounding sphere radius");
    }

    static void Vec(BinaryWriter writer, Vector3 value) {
        Finite(value, "Vector");
        writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z);
    }
    static void Scalar(BinaryWriter writer, float value, string name) { Finite(value, name); writer.Write(value); }
    static void Finite(Vector3 value, string name) => Require(float.IsFinite(value.X)
        && float.IsFinite(value.Y) && float.IsFinite(value.Z), $"{name} is not finite.");
    static void Finite(float value, string name) => Require(float.IsFinite(value), $"{name} is not finite.");
    static void Require(bool condition, string error) { if (!condition) throw new InvalidDataException(error); }
    static void Align(BinaryWriter writer) { while ((writer.BaseStream.Position & 3) != 0) writer.Write((byte)0); }
}
