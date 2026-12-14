using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorldBuilder.Lib;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.App.Tests;

public sealed class AnimationNativeRoundTripTests {
    static Frame F(float x, float y, float z) => new() {
        Origin = new Vector3(x, y, z),
        Orientation = Quaternion.Identity,
    };

    [Fact]
    public void AnimationAndMotionTableRoundTripThroughNativeDtoBoundary() {
        var animation = new Animation {
            Id = 0x03FF1001,
            Flags = 0x03,
            NumParts = 2,
            NumFrames = 2,
            PosFrames = [F(0, 0, 0), F(0, 0.25f, 0)],
            PartFrames = [
                new AnimationPartFrame {
                    Frames = [F(0, 0, 0), F(1, 0, 0)],
                    Hooks = [new AnimationHook {
                        HookType = 2,
                        Direction = 0,
                        Payload = BitConverter.GetBytes((uint)15),
                    }],
                },
                new AnimationPartFrame {
                    Frames = [F(0, 0.1f, 0), F(1, 0.1f, 0)],
                    Hooks = [],
                },
            ],
        };

        byte[] animationBytes = DatNativeRecords.Pack(animation);
        var decodedAnimation = DatNativeRecords.Unpack<Animation>(animationBytes);
        Assert.Equal(animation.Id, decodedAnimation.Id);
        Assert.Equal(2u, decodedAnimation.NumParts);
        Assert.Equal(2u, decodedAnimation.NumFrames);
        Assert.Equal(animationBytes, DatNativeRecords.Pack(decodedAnimation));
        Assert.Equal(new Vector3(0, 0.25f, 0), decodedAnimation.PosFrames[1].Origin);
        Assert.Equal((uint)2, decodedAnimation.PartFrames[0].Hooks[0].HookType);
        Assert.Equal(BitConverter.GetBytes((uint)15), decodedAnimation.PartFrames[0].Hooks[0].Payload);

        var motion = new MotionTable {
            Id = 0x09FF1001,
            DefaultStyle = 0x8000003D,
            StyleDefaultsEntries = [new MapEntry<uint, uint> { Key = 0x8000003D, Value = 0x41000003 }],
            CyclesEntries = [new MapEntry<uint, MotionData> {
                Key = 0x003D0003,
                Value = new MotionData {
                    Bitfield = 0,
                    PhysicsFlags = 1,
                    Anims = [new AnimData {
                        AnimId = animation.Id,
                        LowFrame = 0,
                        HighFrame = -1,
                        Framerate = 30f,
                    }],
                    Velocity = [0f, 1f, 0f],
                    Omega = [0f, 0f, 0f],
                },
            }],
        };

        byte[] motionBytes = DatNativeRecords.Pack(motion);
        var decodedMotion = DatNativeRecords.Unpack<MotionTable>(motionBytes);
        Assert.Equal(motion.Id, decodedMotion.Id);
        Assert.Equal(animation.Id, decodedMotion.CyclesEntries.Single().Value.Anims.Single().AnimId);
        Assert.Equal(30f, decodedMotion.CyclesEntries.Single().Value.Anims.Single().Framerate);
        Assert.Equal(motionBytes, DatNativeRecords.Pack(decodedMotion));
    }

    [Fact]
    public void CarenziDonorExportsRealBlenderPackageWhenDmClientIsInstalled() {
        string datDir = System.Environment.GetEnvironmentVariable("ACME_DM_DAT_DIR") ?? @"C:\asheronscalldm";
        if (!File.Exists(Path.Combine(datDir, "portal.dat"))) return;
        using var dats = new LegacyDatReader(datDir);
        CheckBlenderPackage(dats);
    }

    [Fact]
    public void CarenziDonorExportsRealBlenderPackageWhenEorClientIsInstalled() {
        string datDir = System.Environment.GetEnvironmentVariable("ACME_EOR_DAT_DIR") ?? @"C:\Turbine\Asheron's Call";
        if (!File.Exists(Path.Combine(datDir, "client_portal.dat"))) return;
        using var dats = new DefaultDatReaderWriter(datDir, DatAccessType.Read);
        CheckBlenderPackage(dats);
    }

    static void CheckBlenderPackage(IDatReaderWriter dats) {
        var session = MonsterSession.Load(dats, 0x02000A95);
        string folder = Path.Combine(Path.GetTempPath(), "acme-animation-smoke-" + Guid.NewGuid().ToString("N"));
        try {
            var result = MonsterAnimationBlenderBridge.Export(
                session, dats, null, 0x090000BD, 0x0300086B, folder);
            Assert.Equal(session.WorkingSetup!.Parts.Count, result.Parts);
            Assert.True(result.Frames > 0);
            Assert.True(File.Exists(Path.Combine(folder, "acme_animation.json")));
            Assert.True(File.Exists(Path.Combine(folder, "acme_blender_import.py")));
            Assert.True(File.Exists(Path.Combine(folder, "acme_blender_export.py")));
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "acme_animation.json")));
            Assert.Equal(0x02000A95u, doc.RootElement.GetProperty("setupId").GetUInt32());
            Assert.Equal(0x090000BDu, doc.RootElement.GetProperty("motionTableId").GetUInt32());
            Assert.Equal(0x0300086Bu, doc.RootElement.GetProperty("animationId").GetUInt32());
            Assert.Equal(result.Parts, doc.RootElement.GetProperty("parts").GetArrayLength());
            Assert.Equal(result.Frames, doc.RootElement.GetProperty("frames").GetArrayLength());

            string blenderOut = Path.Combine(folder, "acme_animation_out.json");
            string blender = System.Environment.GetEnvironmentVariable("ACME_BLENDER_EXE")
                ?? @"C:\Program Files\Blender Foundation\Blender 5.2\blender.exe";
            if (File.Exists(blender)) {
                var psi = new ProcessStartInfo(blender) {
                    WorkingDirectory = folder,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                psi.ArgumentList.Add("--background");
                psi.ArgumentList.Add("--factory-startup");
                psi.ArgumentList.Add("--python-exit-code");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("--python");
                psi.ArgumentList.Add(Path.Combine(folder, "acme_blender_import.py"));
                psi.ArgumentList.Add("--python");
                psi.ArgumentList.Add(Path.Combine(folder, "acme_blender_export.py"));
                using var process = Process.Start(psi)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                string output = stdout.GetAwaiter().GetResult() + System.Environment.NewLine + stderr.GetAwaiter().GetResult();
                Assert.True(process.ExitCode == 0, output);
                Assert.True(File.Exists(blenderOut), output);
            }
            else {
                File.Copy(Path.Combine(folder, "acme_animation.json"), blenderOut);
            }
            var portal = new WorldBuilder.Shared.Documents.PortalDatDocument(NullLogger.Instance);
            var imported = MonsterAnimationBlenderBridge.Import(
                session, dats, portal, 0x090000BD, 0x0300086B,
                0x03FEF001, 0x09FEF001, blenderOut);
            Assert.Equal(result.Frames, imported.Frames);
            Assert.True(imported.RetargetedReferences > 0);
            Assert.True(portal.TryGetEntry<Animation>(0x03FEF001, out var newAnimation));
            Assert.NotNull(newAnimation);
            Assert.Equal((uint)result.Frames, newAnimation!.NumFrames);
            Assert.True(dats.TryGet<Animation>(0x0300086B, out var donorAnimation));
            Assert.NotNull(donorAnimation);
            Assert.Equal(donorAnimation!.PartFrames.Count, newAnimation.PartFrames.Count);
            Assert.Equal(donorAnimation.PosFrames.Count, newAnimation.PosFrames.Count);
            for (int i = 0; i < donorAnimation.PosFrames.Count; i++) {
                var before = donorAnimation.PosFrames[i];
                var after = newAnimation.PosFrames[i];
                Assert.InRange(Vector3.Distance(before.Origin, after.Origin), 0f, 0.00001f);
                Assert.InRange(MathF.Abs(Quaternion.Dot(before.Orientation, after.Orientation)), 0.99999f, 1.00001f);
            }
            for (int frame = 0; frame < donorAnimation.PartFrames.Count; frame++) {
                Assert.Equal(donorAnimation.PartFrames[frame].Hooks.Count, newAnimation.PartFrames[frame].Hooks.Count);
                for (int hook = 0; hook < donorAnimation.PartFrames[frame].Hooks.Count; hook++) {
                    Assert.Equal(donorAnimation.PartFrames[frame].Hooks[hook].HookType, newAnimation.PartFrames[frame].Hooks[hook].HookType);
                    Assert.Equal(donorAnimation.PartFrames[frame].Hooks[hook].Direction, newAnimation.PartFrames[frame].Hooks[hook].Direction);
                    Assert.Equal(donorAnimation.PartFrames[frame].Hooks[hook].Payload, newAnimation.PartFrames[frame].Hooks[hook].Payload);
                }
                for (int part = 0; part < donorAnimation.PartFrames[frame].Frames.Count; part++) {
                    var expected = donorAnimation.PartFrames[frame].Frames[part];
                    var actual = newAnimation.PartFrames[frame].Frames[part];
                    Assert.InRange(Vector3.Distance(expected.Origin, actual.Origin), 0f, 0.00001f);
                    Assert.InRange(MathF.Abs(Quaternion.Dot(expected.Orientation, actual.Orientation)), 0.99999f, 1.00001f);
                }
            }
            Assert.True(portal.TryGetEntry<MotionTable>(0x09FEF001, out var newMotion));
            Assert.NotNull(newMotion);
            Assert.DoesNotContain(
                newMotion!.CyclesEntries.SelectMany(row => row.Value.Anims)
                    .Concat(newMotion.ModifiersEntries.SelectMany(row => row.Value.Anims))
                    .Concat(newMotion.Links.SelectMany(link => link.Targets).SelectMany(target => target.Data.Anims)),
                anim => anim.AnimId == 0x0300086B);
            Assert.Contains(
                newMotion.CyclesEntries.SelectMany(row => row.Value.Anims)
                    .Concat(newMotion.ModifiersEntries.SelectMany(row => row.Value.Anims))
                    .Concat(newMotion.Links.SelectMany(link => link.Targets).SelectMany(target => target.Data.Anims)),
                anim => anim.AnimId == 0x03FEF001);
            Assert.Equal(0x09FEF001u, session.WorkingSetup!.DefaultMtableId);

            var manifest = JsonNode.Parse(File.ReadAllText(blenderOut))!.AsObject();
            manifest["motionTableId"] = 0x09FEF001u;
            manifest["animationId"] = 0x03FEF001u;
            File.WriteAllText(blenderOut, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            var repeated = MonsterAnimationBlenderBridge.Import(
                session, dats, portal, 0x09FEF001, 0x03FEF001,
                0x03FEF001, 0x09FEF001, blenderOut);
            Assert.Equal(0x03FEF001u, repeated.AnimationId);
            Assert.Equal(0x09FEF001u, repeated.MotionTableId);
            Assert.True(repeated.RetargetedReferences > 0);
        }
        finally {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}
