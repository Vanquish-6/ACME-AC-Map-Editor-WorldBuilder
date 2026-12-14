using Acme.Dat;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.Lib;

/// <summary>
/// AC native animation ↔ Blender bridge used by Monster Builder.
/// AC animation frames are direct object-space transforms for rigid Setup parts;
/// Setup.ParentIndex is metadata only and is not used as a Blender transform parent.
/// </summary>
public static class MonsterAnimationBlenderBridge {
    const int ManifestVersion = 1;
    static readonly JsonSerializerOptions Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public sealed record ExportResult(string Folder, int Parts, int Frames, float PreviewFps);
    public sealed record ImportResult(uint AnimationId, uint MotionTableId, int Frames, int RetargetedReferences);
    public sealed record Clip(uint Id, int References, float Rate) {
        public override string ToString() => $"0x{Id:X8}   ·   {MathF.Abs(Rate):0.##} fps   ·   {References} bindings";
    }

    public static IReadOnlyList<Clip> ListClips(IDatReaderWriter dats, PortalDatDocument? portal, uint motionTableId) {
        CheckFamily(motionTableId, 0x09, "MotionTable");
        var table = Get<MotionTable>(dats, portal, motionTableId);
        return EnumerateAnimData(table).GroupBy(a => a.AnimId)
            .Select(g => new Clip(g.Key, g.Count(), g.First().Framerate)).OrderBy(c => c.Id).ToList();
    }

    public static ExportResult Export(
        MonsterSession session,
        IDatReaderWriter dats,
        PortalDatDocument? portal,
        uint motionTableId,
        uint animationId,
        string folder) {

        var setup = session.WorkingSetup ?? throw new InvalidOperationException("Load a Setup first.");
        CheckFamily(motionTableId, 0x09, "MotionTable");
        CheckFamily(animationId, 0x03, "Animation");
        var table = Get<MotionTable>(dats, portal, motionTableId);
        var animation = Get<Animation>(dats, portal, animationId);
        ValidateDonor(setup, animation, table, animationId, motionTableId);

        // A stale output JSON or reused parts folder can silently mix two packages.
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            folder = Path.Combine(folder, $"ACME_{animationId:X8}_{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(folder);
        string partsFolder = Path.Combine(folder, "parts");
        Directory.CreateDirectory(partsFolder);

        var parts = new List<PartDto>();
        for (int i = 0; i < setup.Parts.Count; i++) {
            // A slot can deliberately be empty after whole-model import. Its
            // transform and index must survive even though there is no mesh.
            var gfx = session.GfxForPart(i) ?? throw new InvalidDataException($"Setup part {i} is missing.");
            string objFile = "";
            if (gfx.Polygons.Count != 0) {
                string partDir = Path.Combine(partsFolder, $"part_{i:D2}");
                Directory.CreateDirectory(partDir);
                string objName = $"part_{i:D2}.obj";
                var package = MonsterObjPackageExport.Build(session, objName, dats, portal, i);
                File.WriteAllText(Path.Combine(partDir, objName), package.ObjText, Encoding.UTF8);
                foreach (var (name, bytes) in package.Companions)
                    File.WriteAllBytes(Path.Combine(partDir, name), bytes);
                objFile = Path.GetRelativePath(folder, Path.Combine(partDir, objName)).Replace('\\', '/');
            }

            float[] scale = setup.DefaultScale.Count > i && setup.DefaultScale[i].Length >= 3
                ? setup.DefaultScale[i][..3]
                : [1f, 1f, 1f];
            uint? parent = setup.ParentIndex.Count > i && setup.ParentIndex[i] < setup.Parts.Count
                ? setup.ParentIndex[i]
                : null;
            string? label = session.Project.Parts.FirstOrDefault(part => part.Index == i)?.Label;
            parts.Add(new PartDto {
                Index = i,
                Label = label,
                GfxId = setup.Parts[i],
                ParentIndex = parent,
                Scale = scale,
                ObjFile = objFile,
            });
        }

        var bindings = EnumerateAnimData(table)
            .Where(anim => anim.AnimId == animationId)
            .Select(anim => new BindingDto {
                LowFrame = anim.LowFrame,
                HighFrame = anim.HighFrame,
                Framerate = anim.Framerate,
            })
            .ToList();
        float fps = bindings.Select(binding => MathF.Abs(binding.Framerate))
            .FirstOrDefault(value => float.IsFinite(value) && value > 0f);
        if (!(fps > 0f)) fps = 30f;

        var manifest = new ManifestDto {
            Version = ManifestVersion,
            SetupId = setup.Id,
            MotionTableId = motionTableId,
            AnimationId = animationId,
            Flags = animation.Flags,
            NumParts = animation.NumParts,
            NumFrames = animation.NumFrames,
            PreviewFps = fps,
            Parts = parts,
            Bindings = bindings,
            RootFrames = animation.PosFrames.Select(FrameDto.From).ToList(),
            Frames = animation.PartFrames.Select(frame => new AnimationFrameDto {
                Parts = frame.Frames.Select(FrameDto.From).ToList(),
                Hooks = frame.Hooks.Select(HookDto.From).ToList(),
            }).ToList(),
        };

        File.WriteAllText(Path.Combine(folder, "acme_animation.json"), JsonSerializer.Serialize(manifest, Json), Encoding.UTF8);
        File.WriteAllText(Path.Combine(folder, "acme_blender_import.py"), BlenderImportScript, Encoding.UTF8);
        File.WriteAllText(Path.Combine(folder, "acme_blender_export.py"), BlenderExportScript, Encoding.UTF8);
        File.WriteAllText(Path.Combine(folder, "README.txt"), ReadmeText, Encoding.UTF8);
        return new ExportResult(folder, parts.Count, checked((int)animation.NumFrames), fps);
    }

    public static ImportResult Import(
        MonsterSession session,
        IDatReaderWriter dats,
        PortalDatDocument portal,
        uint sourceMotionTableId,
        uint sourceAnimationId,
        uint newAnimationId,
        uint newMotionTableId,
        string jsonPath,
        bool fitSampledPoses = false) {

        CheckFamily(sourceAnimationId, 0x03, "Animation");
        CheckFamily(newAnimationId, 0x03, "Animation");
        CheckFamily(sourceMotionTableId, 0x09, "MotionTable");
        CheckFamily(newMotionTableId, 0x09, "MotionTable");
        EnsureCustomIdAvailable(dats, portal, newAnimationId, sourceAnimationId);
        EnsureCustomIdAvailable(dats, portal, newMotionTableId, sourceMotionTableId);

        var setup = session.WorkingSetup ?? throw new InvalidOperationException("Load a Setup first.");
        var sourceAnimation = Get<Animation>(dats, portal, sourceAnimationId);
        var sourceTable = Get<MotionTable>(dats, portal, sourceMotionTableId);
        ValidateDonor(setup, sourceAnimation, sourceTable, sourceAnimationId, sourceMotionTableId);
        using var input = File.OpenRead(jsonPath);
        var manifest = JsonSerializer.Deserialize<ManifestDto>(input, Json)
            ?? throw new InvalidDataException("The animation file is empty.");
        if (manifest.Version != ManifestVersion && (!fitSampledPoses || manifest.Version != 0))
            throw new InvalidDataException($"Unsupported animation manifest version {manifest.Version}.");
        if (manifest.SetupId != setup.Id && (!fitSampledPoses || manifest.SetupId != 0))
            throw new InvalidDataException($"Animation belongs to Setup 0x{manifest.SetupId:X8}, not loaded Setup 0x{setup.Id:X8}.");
        if ((manifest.AnimationId != sourceAnimationId && (!fitSampledPoses || manifest.AnimationId != 0))
            || (manifest.MotionTableId != sourceMotionTableId && (!fitSampledPoses || manifest.MotionTableId != 0)))
            throw new InvalidDataException("The animation source IDs do not match the selected donor motion.");
        if (manifest.Frames is not { Count: > 0 })
            throw new InvalidDataException("The imported animation contains no frames.");
        if (manifest.NumFrames != manifest.Frames.Count && (!fitSampledPoses || manifest.NumFrames != 0))
            throw new InvalidDataException("The declared frame count does not match the animation.");
        if ((manifest.NumParts != setup.Parts.Count && (!fitSampledPoses || manifest.NumParts != 0))
            || manifest.Frames.Any(frame => frame?.Parts?.Count != setup.Parts.Count))
            throw new InvalidDataException("Every imported frame must contain exactly one transform per Setup part.");
        if (manifest.Parts == null || (manifest.Parts.Count != 0 &&
            (manifest.Parts.Count != setup.Parts.Count ||
             manifest.Parts.Where((part, i) => part == null || part.Index != i || part.GfxId != setup.Parts[i]).Any())))
            throw new InvalidDataException("The part order or mesh IDs changed. Export a fresh animation package for this Setup.");
        int requiredRoots = !fitSampledPoses && sourceAnimation.PosFrames.Count != 0 ? manifest.Frames.Count : 0;
        if (manifest.RootFrames?.Count != requiredRoots)
            throw new InvalidDataException(fitSampledPoses
                ? "Sampled poses use the donor's root motion. Use Blender import for clips with rootFrames."
                : $"Expected {requiredRoots} root-motion frames for this donor and timeline.");

        var frames = manifest.Frames.Select((frame, i) => new AnimationPartFrame {
            Frames = frame.Parts.Select((part, j) => FrameDto.Decode(part, $"frame {i + 1}, part {j}")).ToList(),
        }).ToList();
        if (fitSampledPoses)
            frames = FitToDonor(frames, sourceAnimation.PartFrames.Count);
        var animation = new Animation {
            Id = newAnimationId,
            Flags = sourceAnimation.Flags,
            NumParts = sourceAnimation.NumParts,
            NumFrames = (uint)frames.Count,
            PosFrames = fitSampledPoses
                ? sourceAnimation.PosFrames.Select(frame => new Frame { Origin = frame.Origin, Orientation = frame.Orientation }).ToList()
                : manifest.RootFrames.Select((frame, i) => FrameDto.Decode(frame, $"root frame {i + 1}")).ToList(),
            PartFrames = frames,
        };
        // Hooks are native events, not user-editable JSON. Map each original
        // event once, in order, even if several old frames collapse onto one.
        for (int i = 0; i < sourceAnimation.PartFrames.Count; i++) {
            int target = MapFrame(i, sourceAnimation.NumFrames, animation.NumFrames);
            foreach (var hook in sourceAnimation.PartFrames[i].Hooks)
                frames[target].Hooks.Add(new AnimationHook {
                    HookType = hook.HookType, Direction = hook.Direction, Payload = hook.Payload.ToArray(),
                });
        }

        var table = DatNativeRecords.CloneMessagePack(sourceTable);
        table.Id = newMotionTableId;
        int changed = Retarget(table, sourceAnimationId, newAnimationId, sourceAnimation.NumFrames, animation.NumFrames);
        // SetEntry caches even an unencodable object. Exercise the actual DAT
        // codecs for both records before changing either project entry.
        VerifyNativeRoundTrip(animation);
        VerifyNativeRoundTrip(table);
        portal.SetEntry(newAnimationId, animation);
        portal.SetEntry(newMotionTableId, table);
        // Keep the cloned/working Setup pointed at the custom table as well.
        // Explicit creature/weenie MotionTable DIDs may still override this and
        // should be changed by the creature-definition workflow when present.
        setup.DefaultMtableId = newMotionTableId;
        return new ImportResult(newAnimationId, newMotionTableId, animation.PartFrames.Count, changed);
    }

    static void ValidateDonor(Setup setup, Animation animation, MotionTable table, uint animationId, uint tableId) {
        if (animation.Id != animationId || table.Id != tableId)
            throw new InvalidDataException("The selected donor record ID does not match its contents.");
        if (animation.NumParts == 0 || animation.NumParts != setup.Parts.Count)
            throw new InvalidDataException($"Animation 0x{animationId:X8} has {animation.NumParts} parts. Setup has {setup.Parts.Count}.");
        if (animation.NumFrames == 0 || animation.PartFrames.Count != animation.NumFrames
            || animation.PartFrames.Any(frame => frame.Frames.Count != animation.NumParts)
            || (animation.PosFrames.Count != 0 && animation.PosFrames.Count != animation.NumFrames))
            throw new InvalidDataException("The donor animation has inconsistent frame or part counts.");
        if (!EnumerateAnimData(table).Any(a => a.AnimId == animationId))
            throw new InvalidDataException($"MotionTable 0x{tableId:X8} does not reference Animation 0x{animationId:X8}.");
    }

    static void VerifyNativeRoundTrip<T>(T record) where T : class, IDatRecord, new() {
        var bytes = DatNativeRecords.Pack(record);
        var decoded = DatNativeRecords.Unpack<T>(bytes);
        if (!bytes.AsSpan().SequenceEqual(DatNativeRecords.Pack(decoded)))
            throw new InvalidDataException($"The {typeof(T).Name} failed native DAT round-trip validation.");
    }

    static void CheckFamily(uint id, uint family, string name) {
        if (id >> 24 != family)
            throw new InvalidDataException($"Use a 0x{family:X2}...... ID for {name}.");
    }

    static void EnsureCustomIdAvailable(IDatReaderWriter dats, PortalDatDocument portal, uint id, uint sourceId) {
        if (dats.ContainsFile(DatArchive.Portal, id))
            throw new InvalidOperationException($"0x{id:X8} already exists in the source DAT. Choose a free custom ID.");
        if (id != sourceId && portal.HasEntry(id))
            throw new InvalidOperationException($"0x{id:X8} already belongs to another project record. Choose a free ID or edit that record as the source.");
    }

    static T Get<T>(IDatReaderWriter dats, PortalDatDocument? portal, uint id)
        where T : class, IDatRecord, new() {
        if (portal?.TryGetEntry<T>(id, out var overlay) == true && overlay != null)
            return overlay;
        if (dats.TryGet<T>(id, out var typed) && typed != null)
            return typed;
        if (dats.TryGetFileBytes(DatArchive.Portal, id, out var bytes) && bytes != null
            && DatNativeRecords.TryUnpack<T>(bytes, out var unpacked) && unpacked != null)
            return unpacked;
        throw new InvalidOperationException($"{typeof(T).Name} 0x{id:X8} was not found or could not be decoded.");
    }

    static IEnumerable<AnimData> EnumerateAnimData(MotionTable table) {
        foreach (var row in table.CyclesEntries)
            foreach (var anim in row.Value.Anims) yield return anim;
        foreach (var row in table.ModifiersEntries)
            foreach (var anim in row.Value.Anims) yield return anim;
        foreach (var link in table.Links)
            foreach (var target in link.Targets)
                foreach (var anim in target.Data.Anims) yield return anim;
    }

    static List<AnimationPartFrame> FitToDonor(List<AnimationPartFrame> samples, int count) {
        if (samples.Count == count) return samples;
        if (count == 1)
            throw new InvalidDataException("Choose a multi-frame donor for a moving clip.");
        var result = new List<AnimationPartFrame>(count);
        for (int index = 0; index < count; index++) {
            double sample = index * (samples.Count - 1d) / (count - 1);
            int lo = (int)sample;
            int hi = Math.Min(lo + 1, samples.Count - 1);
            float amount = (float)(sample - lo);
            var pose = new AnimationPartFrame();
            for (int part = 0; part < samples[lo].Frames.Count; part++) {
                var a = samples[lo].Frames[part];
                var b = samples[hi].Frames[part];
                pose.Frames.Add(new Frame {
                    Origin = Vector3.Lerp(a.Origin, b.Origin, amount),
                    Orientation = Quaternion.Normalize(Quaternion.Slerp(a.Orientation, b.Orientation, amount)),
                });
            }
            result.Add(pose);
        }
        return result;
    }

    static int MapFrame(int frame, uint oldFrames, uint newFrames) {
        if (frame < 0 || oldFrames == newFrames) return frame; // Includes the native -1 end sentinel.
        if (oldFrames <= 1 || newFrames <= 1) return 0;
        return (int)Math.Round(Math.Min(frame, oldFrames - 1d) * (newFrames - 1d) / (oldFrames - 1d));
    }

    static int Retarget(MotionTable table, uint oldId, uint newId, uint oldFrames, uint newFrames) {
        int changed = 0;
        foreach (var anim in EnumerateAnimData(table)) {
            if (anim.AnimId != oldId) continue;
            anim.AnimId = newId;
            anim.LowFrame = MapFrame(anim.LowFrame, oldFrames, newFrames);
            anim.HighFrame = oldFrames == 1 && anim.HighFrame == 0
                ? checked((int)newFrames - 1)
                : MapFrame(anim.HighFrame, oldFrames, newFrames);
            changed++;
        }
        return changed;
    }

    sealed class ManifestDto {
        public int Version { get; set; }
        public uint SetupId { get; set; }
        public uint MotionTableId { get; set; }
        public uint AnimationId { get; set; }
        public uint Flags { get; set; }
        public uint NumParts { get; set; }
        public uint NumFrames { get; set; }
        public float PreviewFps { get; set; }
        public List<PartDto> Parts { get; set; } = [];
        public List<BindingDto> Bindings { get; set; } = [];
        public List<FrameDto> RootFrames { get; set; } = [];
        public List<AnimationFrameDto> Frames { get; set; } = [];
    }

    sealed class PartDto {
        public int Index { get; set; }
        public string? Label { get; set; }
        public uint GfxId { get; set; }
        public uint? ParentIndex { get; set; }
        public float[] Scale { get; set; } = [1f, 1f, 1f];
        public string ObjFile { get; set; } = "";
    }

    sealed class BindingDto {
        public int LowFrame { get; set; }
        public int HighFrame { get; set; }
        public float Framerate { get; set; }
    }

    sealed class AnimationFrameDto {
        public List<FrameDto> Parts { get; set; } = [];
        public List<HookDto> Hooks { get; set; } = [];
    }

    sealed class FrameDto {
        public float[] Origin { get; set; } = [];
        public float[] Orientation { get; set; } = [];

        public static FrameDto From(Frame frame) => new() {
            Origin = [frame.Origin.X, frame.Origin.Y, frame.Origin.Z],
            Orientation = [frame.Orientation.X, frame.Orientation.Y, frame.Orientation.Z, frame.Orientation.W],
        };
        public static Frame Decode(FrameDto? value, string location) {
            if (value?.Origin is not { Length: 3 } xyz || value.Orientation is not { Length: 4 } xyzw
                || !xyz.All(float.IsFinite) || !xyzw.All(float.IsFinite))
                throw new InvalidDataException($"Invalid {location}. Expected finite XYZ position and XYZW rotation.");
            var rotation = new Quaternion(xyzw[0], xyzw[1], xyzw[2], xyzw[3]);
            float norm = rotation.LengthSquared();
            if (!float.IsFinite(norm) || norm < 1e-12f)
                throw new InvalidDataException($"Invalid quaternion at {location}. Use [0, 0, 0, 1] for no rotation.");
            return new Frame {
                Origin = new Vector3(xyz[0], xyz[1], xyz[2]),
                Orientation = Quaternion.Normalize(rotation),
            };
        }
    }

    sealed class HookDto {
        public uint HookType { get; set; }
        public uint Direction { get; set; }
        public byte[] Payload { get; set; } = [];
        public static HookDto From(AnimationHook hook) => new() {
            HookType = hook.HookType,
            Direction = hook.Direction,
            Payload = hook.Payload,
        };
    }

    const string BlenderImportScript = """
import bpy, json
from pathlib import Path
from mathutils import Quaternion

BASE = Path(__file__).resolve().parent
M = json.loads((BASE / "acme_animation.json").read_text(encoding="utf-8-sig"))

if bpy.data.objects.get("AC_ROOT_MOTION") is not None or any("ac_part_index" in obj for obj in bpy.context.scene.objects):
    raise RuntimeError("An ACME rig is already loaded. Open a new Blender file before loading another package.")

root = bpy.data.objects.new("AC_ROOT_MOTION", None)
bpy.context.scene.collection.objects.link(root)
root.rotation_mode = 'QUATERNION'
root["ac_root_motion"] = True
root["ac_setup_id"] = M["setupId"]
root["ac_motion_table_id"] = M["motionTableId"]
root["ac_animation_id"] = M["animationId"]

parts = {}

def import_obj(path):
    before = {o.as_pointer() for o in bpy.context.scene.objects}
    try:
        bpy.ops.wm.obj_import(filepath=str(path), forward_axis='Y', up_axis='Z')
    except Exception:
        bpy.ops.import_scene.obj(filepath=str(path), axis_forward='Y', axis_up='Z')
    imported = [o for o in bpy.context.scene.objects if o.as_pointer() not in before and o.type == 'MESH']
    if not imported:
        raise RuntimeError(f"No mesh imported from {path}")
    bpy.ops.object.select_all(action='DESELECT')
    for o in imported:
        o.select_set(True)
    bpy.context.view_layer.objects.active = imported[0]
    if len(imported) > 1:
        bpy.ops.object.join()
    return bpy.context.view_layer.objects.active

for p in M["parts"]:
    i = p["index"]
    if p["objFile"]:
        obj = import_obj(BASE / p["objFile"])
    else:
        obj = bpy.data.objects.new(f"AC_PART_{i:02d}", None)
        bpy.context.scene.collection.objects.link(obj)
    obj.name = f"AC_PART_{i:02d}"
    obj.parent = root
    obj.rotation_mode = 'QUATERNION'
    obj.location = (0, 0, 0)
    obj.rotation_quaternion = Quaternion((1, 0, 0, 0))
    obj.scale = p["scale"]
    obj["ac_part_index"] = i
    obj["ac_gfx_did"] = p["gfxId"]
    obj["ac_parent_index"] = -1 if p.get("parentIndex") is None else p["parentIndex"]
    if p.get("label"):
        obj["ac_part_label"] = p["label"]
    parts[i] = obj

scene = bpy.context.scene
scene.frame_start = 1
scene.frame_end = max(1, M["numFrames"])
fps = max(1.0, float(M.get("previewFps", 30.0)))
scene.render.fps = max(1, round(fps))
scene.render.fps_base = scene.render.fps / fps

root_frames = M.get("rootFrames", [])
frames = M["frames"]
for i, frame in enumerate(frames):
    blender_frame = i + 1
    scene.frame_set(blender_frame)
    if root_frames:
        rf = root_frames[min(i, len(root_frames) - 1)]
        rq = rf["orientation"]
        root.location = rf["origin"]
        root.rotation_quaternion = Quaternion((rq[3], rq[0], rq[1], rq[2]))
        root.keyframe_insert(data_path="location", frame=blender_frame)
        root.keyframe_insert(data_path="rotation_quaternion", frame=blender_frame)
    for part_index, pf in enumerate(frame["parts"]):
        obj = parts[part_index]
        q = pf["orientation"]
        obj.location = pf["origin"]
        obj.rotation_quaternion = Quaternion((q[3], q[0], q[1], q[2]))
        obj.keyframe_insert(data_path="location", frame=blender_frame)
        obj.keyframe_insert(data_path="rotation_quaternion", frame=blender_frame)
    for hi, hook in enumerate(frame.get("hooks", [])):
        marker = scene.timeline_markers.new(f"AC_HOOK_t{hook['hookType']}_d{hook['direction']}_{hi}")
        marker.frame = blender_frame

scene.frame_set(1)
print(f"ACME: loaded {len(parts)} rigid parts and {len(frames)} native animation frames")
""";

    const string BlenderExportScript = """
import bpy, json
from pathlib import Path

BASE = Path(__file__).resolve().parent
SOURCE = BASE / "acme_animation.json"
OUT = BASE / "acme_animation_out.json"
m = json.loads(SOURCE.read_text(encoding="utf-8-sig"))
scene = bpy.context.scene

root = scene.objects.get("AC_ROOT_MOTION")
if root is None:
    raise RuntimeError("AC_ROOT_MOTION is missing. Re-run acme_blender_import.py.")
if any(root.get(key) != m[field] for key, field in [
        ("ac_setup_id", "setupId"), ("ac_motion_table_id", "motionTableId"), ("ac_animation_id", "animationId")]):
    raise RuntimeError("The loaded rig belongs to a different animation package.")

parts = {}
for obj in scene.objects:
    if "ac_part_index" in obj:
        index = int(obj["ac_part_index"])
        if index in parts:
            raise RuntimeError(f"Duplicate AC part index {index} on {obj.name}")
        parts[index] = obj
expected = int(m["numParts"])
if sorted(parts) != list(range(expected)):
    raise RuntimeError(f"Expected AC parts 0..{expected-1}, found {sorted(parts)}")
for index, obj in parts.items():
    if obj.parent != root:
        raise RuntimeError(f"{obj.name} must remain parented directly to AC_ROOT_MOTION")
    if obj.get("ac_gfx_did") != m["parts"][index]["gfxId"]:
        raise RuntimeError(f"{obj.name} does not match this package's model")

start = scene.frame_start
end = max(start, scene.frame_end)
count = end - start + 1
source_frames = m.get("frames", [])
had_root_motion = len(m.get("rootFrames", [])) > 0
out_frames = []
out_root = []

def encode_transform(matrix, expected_scale, label):
    loc, quat, scale = matrix.decompose()
    if any(abs(a - b) > 1e-5 * max(1, abs(b)) for a, b in zip(scale, expected_scale)):
        raise RuntimeError(f"{label} has unsupported scale at frame {frame_no}. Keep its original scale.")
    quat.normalize()
    return {
        "origin": [float(loc.x), float(loc.y), float(loc.z)],
        "orientation": [float(quat.x), float(quat.y), float(quat.z), float(quat.w)],
    }

for offset, frame_no in enumerate(range(start, end + 1)):
    scene.frame_set(frame_no)
    out_frames.append({
        "parts": [encode_transform(parts[i].matrix_local, m["parts"][i]["scale"], parts[i].name) for i in range(expected)],
        "hooks": [],
    })
    transform = encode_transform(root.matrix_world, (1, 1, 1), root.name)
    if had_root_motion:
        out_root.append(transform)
    elif any(abs(v) > 1e-5 for v in transform["origin"] + transform["orientation"][:3]):
        raise RuntimeError(f"This donor has no root motion. Keep AC_ROOT_MOTION at rest (frame {frame_no}).")

for index, source in enumerate(source_frames):
    target = round(index * (count - 1) / max(1, len(source_frames) - 1))
    out_frames[target]["hooks"].extend(source.get("hooks", []))

m["numFrames"] = count
m["frames"] = out_frames
m["rootFrames"] = out_root
m["previewFps"] = float(scene.render.fps) / max(float(scene.render.fps_base), 1e-9)
OUT.write_text(json.dumps(m, indent=2, allow_nan=False), encoding="utf-8")
scene.frame_set(start)
print(f"ACME: wrote {count} frames to {OUT}")
""";

    const string ReadmeText = """
ACME / Blender native animation package

1. Open an empty Blender file and switch to the Scripting workspace.
2. Open and Run Script: acme_blender_import.py
3. Animate AC_PART_00, AC_PART_01, etc. They are rigid native AC parts.
   - Keep every AC_PART object parented directly to AC_ROOT_MOTION.
   - Do not rename/delete parts.
   - Do not animate scale: native Animation records store translation + rotation only.
   - Setup parent indices are metadata; AC client animation transforms are object-space.
4. You may change the timeline end to make the clip longer or shorter.
   Leave AC_ROOT_MOTION at rest unless the donor has root motion.
5. Open and Run Script: acme_blender_export.py
6. Back in ACME Monster Builder, import acme_animation_out.json.
7. First import: ACME writes a NEW Animation and a cloned/retargeted NEW MotionTable into the project overlay.
   The working Setup is pointed at that table. If the creature/weenie has an explicit MotionTableId, point it there too.
8. Later clips may reuse that project-only MotionTable ID as both source and destination; source DAT IDs remain protected.

ACME retains each original hook once and scales its frame position and playback ranges to the edited length.
Timeline AC_HOOK markers are informational. Editing hook data in the JSON has no effect.
MotionTable playback rates, velocity and omega remain those of the donor table.
""";
}
