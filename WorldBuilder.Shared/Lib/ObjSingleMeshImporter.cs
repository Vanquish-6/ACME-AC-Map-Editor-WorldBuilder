using Acme.Dat;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.Shared.Lib {

    /// <summary>
    /// Builds static Setups using the same geometry and native record writer as
    /// Monster Builder. No document is modified until every part passes validation.
    /// </summary>
    public static class ObjSingleMeshImporter {

        public sealed record ImportResult(uint GfxObjId, uint SetupId, int TriangleCount, int VertexCount);
        // Worst case is three unique vertices per triangle. Keep each new static
        // part inside the same DM transform budget as the painter BSP exporter.
        internal const int TrianglesPerPart = LegacyPainterBsp.MaxPainterVertices / 3;

        /// <summary>Allocates a free custom DID in the requested record family's 0xXXFF0001..0xXXFFFFFF sub-range.</summary>
        public static uint AllocateNextId(uint rangeBase, IEnumerable<uint> existingIds) {
            if (rangeBase == 0 || (rangeBase & 0x00FFFFFF) != 0)
                throw new ArgumentOutOfRangeException(nameof(rangeBase), "Use a record family base such as 0x06000000.");
            ArgumentNullException.ThrowIfNull(existingIds);
            uint customBase = rangeBase | 0x00FF0000;
            uint last = rangeBase | 0x00FFFFFF;
            // Legacy RenderSurface catalogs also contain synthetic 0xF6 preview IDs.
            // Only records in this family can reserve this family's custom IDs.
            var occupied = existingIds.Where(id => (id & 0xFF000000) == rangeBase && id > customBase).ToHashSet();
            uint maxExisting = occupied.Count == 0 ? customBase : occupied.Max();
            if (maxExisting < last)
                return maxExisting + 1;
            // The last ID can be occupied while earlier custom slots remain free.
            // Iterate offsets rather than incrementing a DID that could overflow.
            for (uint offset = 1; offset <= 0xFFFF; offset++) {
                uint candidate = customBase | offset;
                if (!occupied.Contains(candidate))
                    return candidate;
            }
            throw new InvalidOperationException($"No custom record IDs remain in family 0x{rangeBase:X8}.");
        }

        public static bool TryBuild(string objText, uint surfaceDid, uint gfxObjId, uint setupId,
            out GfxObj? gfxObj, out Setup? setup, out string? error,
            ObjUpAxis upAxis = ObjUpAxis.ZUp, bool flipV = false, bool collision = true) {
            gfxObj = null;
            setup = null;
            if (!ObjPartImport.TryParse(objText, false, out var mesh, out error) || mesh == null)
                return false;
            return TryConvert(mesh, surfaceDid, gfxObjId, setupId, out gfxObj, out setup, out error, upAxis, flipV, collision);
        }

        static bool TryConvert(ObjPartMesh mesh, uint surfaceDid, uint gfxObjId, uint setupId,
            out GfxObj? gfxObj, out Setup? setup, out string? error, ObjUpAxis upAxis, bool flipV, bool collision) {
            gfxObj = null;
            setup = null;
            error = null;
            if (mesh.TriangleCount > GfxObjMesh.MaxPackedTriangles) {
                error = "This OBJ exceeds the single-mesh DAT count limit. Import through Object Debug to split it into parts.";
                return false;
            }
            if (surfaceDid >> 24 != 8 || gfxObjId >> 24 != 1 || setupId >> 24 != 2) {
                error = "Expected a 0x08 Surface, a 0x01 GfxObj and a 0x02 Setup ID.";
                return false;
            }
            ObjPartImport.ConvertUpAxis(mesh, upAxis);
            if (flipV) ObjPartImport.FlipV(mesh);
            ObjPartImport.ApplyMaterialSurfaces(mesh, null, surfaceDid);

            var gfx = new GfxObj { Id = gfxObjId, Flags = collision ? (uint)GfxObjFlags.HasPhysics : 0 };
            try {
                // Commit populates the serialized arrays and BSP bytes as well as the preview mesh.
                GfxObjMesh.ReplaceTriangles(gfx, mesh.Positions, mesh.Normals, mesh.Uvs,
                    mesh.SurfaceIndices, mesh.Surfaces, deduplicate: true);
            }
            catch (InvalidOperationException ex) {
                error = ex.Message;
                return false;
            }

            var (center, radius) = GfxObjMesh.BoundingSphere(gfx);
            if (!float.IsFinite(radius)) {
                error = "Mesh bounds exceed the DAT coordinate range. Scale the model down.";
                return false;
            }
            setup = new Setup {
                Id = setupId,
                NumParts = 1,
                Parts = [gfxObjId],
                PlacementFrames = new() {
                    [Placement.Default] = IdentityPose(),
                    [Placement.Resting] = IdentityPose(),
                },
                SortingSphere = new Sphere { Origin = center, Radius = radius },
                SelectionSphere = new Sphere { Origin = center, Radius = radius },
            };
            gfxObj = gfx;
            return true;
        }

        public sealed record ProjectImport(IReadOnlyList<GfxObj> Meshes, Setup Setup, IReadOnlyList<uint> ReplacedSurfaces, int GeneratedUvs);

        /// <summary>Checks every referenced surface and both native records before changing the project.</summary>
        public static ProjectImport ImportToProject(string text, uint defaultSurface,
            IDatReaderWriter dats, PortalDatDocument portal, ObjUpAxis? upAxis, bool convertTextureV, bool collision,
            bool replaceMissingSurfaces = false) {
            if (!ObjPartImport.TryParse(text, false, out var parsed, out var error) || parsed == null)
                throw new InvalidDataException(error ?? "Cannot read this OBJ.");
            bool HasSurface(uint id) =>
                (portal.TryGetEntry<Surface>(id, out var surface) && surface != null)
                || (dats.TryGet<Surface>(id, out var original) && original != null);
            var replaced = new List<uint>();
            for (int slot = 0; slot < parsed.Surfaces.Count; slot++) {
                uint id = parsed.Surfaces[slot];
                if (id == 0 || HasSurface(id)) continue;
                if (!replaceMissingSurfaces)
                    throw new InvalidDataException($"Missing Surface 0x{id:X8}. Correct the material or enable fallback for missing surfaces.");
                replaced.Add(id);
                // An unresolved slot will be merged with the default by ApplyMaterialSurfaces.
                parsed.Surfaces[slot] = 0;
            }
            if ((parsed.Surfaces.Count == 0 || parsed.Surfaces.Contains(0)) &&
                (defaultSurface >> 24 != 8 || !HasSurface(defaultSurface)))
                throw new InvalidDataException($"Choose an existing fallback Surface. 0x{defaultSurface:X8} is unavailable.");
            var occupied = dats.ListFileIds(DatArchive.Portal).Concat(portal.GetEntryIds())
                .Where(id => id >> 24 is 1 or 2).ToHashSet();
            var usedMeshes = occupied.Where(id => id >> 24 == 1 && id > 0x01FF0000).ToHashSet();
            uint setupId = AllocateNextId(0x02000000, occupied);
            var axis = upAxis ?? ObjPartImport.DetectUpAxis(text);
            bool flip = convertTextureV && (axis == ObjUpAxis.YUp || ObjPartImport.UsesBottomOriginTextureV(text));
            var savedMeshes = new List<GfxObj>();
            var setup = new Setup { Id = setupId };
            foreach (var part in Split(parsed)) {
                uint gfxId = AllocateNextId(0x01000000, usedMeshes);
                usedMeshes.Add(gfxId);
                if (!TryConvert(part, defaultSurface, gfxId, setupId, out var mesh, out _, out error, axis, flip, collision)
                    || mesh == null)
                    throw new InvalidDataException(error ?? "Cannot build this OBJ.");
                // The project cache uses the retail codec even in DM projects.
                var saved = DatNativeRecords.Unpack<GfxObj>(DatNativeRecords.Pack(mesh));
                if (saved.Polygons.Count != mesh.Polygons.Count ||
                    saved.VertexArray.Vertices.Count != mesh.VertexArray.Vertices.Count ||
                    saved.PhysicsPolygons.Count != mesh.PhysicsPolygons.Count ||
                    !saved.Surfaces.SequenceEqual(mesh.Surfaces))
                    throw new InvalidDataException("DAT round trip changed the imported mesh.");
                if (dats.Mode == DatProjectMode.LegacyPreTod && !LegacyModelWriter.TryEncodeGfxObj(saved, out _, out error))
                    throw new InvalidDataException(error);
                savedMeshes.Add(saved);
                setup.Parts.Add(gfxId);
            }
            setup.NumParts = (uint)savedMeshes.Count;
            setup.PlacementFrames[Placement.Resting] = IdentityPose(savedMeshes.Count);
            setup.PlacementFrames[Placement.Default] = IdentityPose(savedMeshes.Count);
            var byId = savedMeshes.ToDictionary(m => m.Id);
            ObjMonsterImport.GrowSpheres(setup, id => byId[id]);
            if (!float.IsFinite(setup.SortingSphere.Radius))
                throw new InvalidDataException("Mesh bounds exceed the DAT coordinate range. Scale the model down.");
            var savedSetup = DatNativeRecords.Unpack<Setup>(DatNativeRecords.Pack(setup));
            if (!savedSetup.Parts.SequenceEqual(setup.Parts))
                throw new InvalidDataException("DAT round trip changed the imported Setup.");
            if (dats.Mode == DatProjectMode.LegacyPreTod && !LegacyModelWriter.TryEncodeSetup(savedSetup, out _, out error))
                throw new InvalidDataException(error);
            foreach (var saved in savedMeshes) portal.SetEntry(saved.Id, saved);
            portal.SetEntry(setupId, savedSetup);
            return new ProjectImport(savedMeshes, savedSetup, replaced, parsed.GeneratedUvCount);
        }

        static IEnumerable<ObjPartMesh> Split(ObjPartMesh source) {
            if (source.TriangleCount <= TrianglesPerPart) {
                yield return source;
                yield break;
            }
            for (int first = 0; first < source.Positions.Count; first += TrianglesPerPart * 3) {
                int count = Math.Min(TrianglesPerPart * 3, source.Positions.Count - first);
                var part = new ObjPartMesh();
                part.Positions.AddRange(source.Positions.GetRange(first, count));
                part.Normals.AddRange(source.Normals.GetRange(first, count));
                part.Uvs.AddRange(source.Uvs.GetRange(first, count));
                part.SurfaceIndices.AddRange(source.SurfaceIndices.GetRange(first, count));
                part.Surfaces.AddRange(source.Surfaces);
                yield return part;
            }
        }

        static SetupPlacement IdentityPose(int count = 1) => new() {
            HookData = new byte[4],
            Frames = Enumerable.Range(0, count).Select(_ => new Frame {
                Origin = System.Numerics.Vector3.Zero, Orientation = System.Numerics.Quaternion.Identity,
            }).ToList(),
        };
    }
}
