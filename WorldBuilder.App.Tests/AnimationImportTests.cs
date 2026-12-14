using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorldBuilder.Editors.MonsterBuilder;
using WorldBuilder.Lib;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.App.Tests;

public sealed class AnimationImportTests : IDisposable {
    const uint Clip = 0x03000001, Table = 0x09000001, NewClip = 0x03FF0001, NewTable = 0x09FF0001;
    const uint Rig = 0x02000001, Mesh = 0x01000001;
    readonly PortalDatDocument portal = new(NullLogger.Instance);
    readonly Mock<IDatReaderWriter> reader = new();
    readonly MonsterSession session;
    readonly string folder = Path.Combine(Path.GetTempPath(), "acme-pose-test-" + Guid.NewGuid().ToString("N"));

    public AnimationImportTests() {
        Directory.CreateDirectory(folder);
        session = MonsterSession.FromRecords(
            new Setup { Id = Rig, NumParts = 1, Parts = [Mesh], DefaultMtableId = Table },
            new Dictionary<uint, GfxObj> { [Mesh] = new() { Id = Mesh } });
        Frame Pose(int n) => new() { Origin = new Vector3(n, 0, 0), Orientation = Quaternion.Identity };
        var donor = new Animation {
            Id = Clip, Flags = 3, NumParts = 1, NumFrames = 5,
            PosFrames = Enumerable.Range(0, 5).Select(Pose).ToList(),
            PartFrames = Enumerable.Range(0, 5).Select(i => new AnimationPartFrame {
                Frames = [Pose(i)],
                Hooks = [new AnimationHook { HookType = 2, Direction = 0, Payload = BitConverter.GetBytes(i) }],
            }).ToList(),
        };
        MotionData Binding(int low, int high, float rate) => new() {
            Anims = [new AnimData { AnimId = Clip, LowFrame = low, HighFrame = high, Framerate = rate }],
            Velocity = [0, 0, 0], Omega = [0, 0, 0],
        };
        var table = new MotionTable {
            Id = Table,
            CyclesEntries = [new() { Key = 3, Value = Binding(0, -1, 20) }],
            ModifiersEntries = [new() { Key = 4, Value = Binding(2, 4, -20) }],
            Links = [new() { Key = 5, Targets = [new() { Key = 6, Data = Binding(0, 2, 30) }] }],
        };
        portal.SetEntry(Clip, donor);
        portal.SetEntry(Table, table);
    }

    public void Dispose() => Directory.Delete(folder, true);

    static object Transform(int x) => new { origin = new[] { x, 0, 0 }, orientation = new[] { 0, 0, 0, 1 } };
    static JsonObject Manifest() => JsonSerializer.SerializeToNode(new {
        version = 1, setupId = Rig, motionTableId = Table, animationId = Clip, numParts = 1, numFrames = 3,
        parts = new[] { new { index = 0, gfxId = Mesh } },
        frames = Enumerable.Range(0, 3).Select(i => new { parts = new[] { Transform(i) } }),
        rootFrames = Enumerable.Range(0, 3).Select(Transform),
    })!.AsObject();

    MonsterAnimationBlenderBridge.ImportResult Import(JsonObject file, bool fit = false, uint clip = NewClip, uint table = NewTable) {
        string path = Path.Combine(folder, "poses.json");
        File.WriteAllText(path, file.ToJsonString());
        return MonsterAnimationBlenderBridge.Import(session, reader.Object, portal, Table, Clip, clip, table, path, fit);
    }

    [Fact]
    public void ClipPickerSkipsTakenIdsAndReusesTheSelectedProjectTable() {
        var vm = new MonsterBuilderViewModel();
        void SetField(string name, object value) =>
            typeof(MonsterBuilderViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, value);
        SetField("_dats", reader.Object);
        SetField("_portal", portal);
        SetField("_session", session);
        reader.Setup(d => d.GetAllIdsOfType<Animation>()).Returns([0x03FF0004]);
        reader.Setup(d => d.GetAllIdsOfType<MotionTable>()).Returns([0x09FF0002]);
        reader.Setup(d => d.ContainsFile(DatArchive.Portal, Table)).Returns(true);
        portal.SetLegacyPortalFile(0x03FF0005, [1]);
        vm.MotionTableIdText = "0x09000001";
        vm.FindAnimationClipsCommand.Execute(null);
        vm.SelectedAnimationClip = Assert.Single(vm.AnimationClips);
        Assert.Equal("0x03000001", vm.AnimationIdText);
        Assert.Equal("0x03FF0006", vm.NewAnimationIdText);
        Assert.Equal("0x09FF0003", vm.NewMotionTableIdText);
        Import(Manifest());
        vm.MotionTableIdText = "0x09FF0001";
        Assert.Empty(vm.AnimationClips);
        vm.FindAnimationClipsCommand.Execute(null);
        vm.SelectedAnimationClip = Assert.Single(vm.AnimationClips);
        Assert.Equal("0x03FF0001", vm.AnimationIdText);
        Assert.Equal("0x09FF0001", vm.NewMotionTableIdText);
    }

    [Fact]
    public void SampledPoseConversionInterpolatesAndRetainsNativeTiming() {
        var poses = JsonNode.Parse("""
            {"frames":[
              {"parts":[{"origin":[0,1,0],"orientation":[0,0,0,2]}]},
              {"parts":[{"origin":[4,1,0],"orientation":[0,0,1,0]}]}
            ]}
            """)!.AsObject();
        var result = Import(poses, fit: true);
        Assert.Equal(5, result.Frames);
        Assert.True(portal.TryGetEntry<Animation>(NewClip, out var clip));
        var middle = clip!.PartFrames[2].Frames.Single();
        Assert.Equal(new Vector3(2, 1, 0), middle.Origin);
        Assert.InRange(middle.Orientation.Z, .70710f, .70711f);
        Assert.InRange(middle.Orientation.W, .70710f, .70711f);
        Assert.Equal(Enumerable.Range(0, 5), clip.PosFrames.Select(f => (int)f.Origin.X));
        Assert.All(clip.PartFrames, f => Assert.Single(f.Hooks));
        Assert.Equal(NewTable, session.WorkingSetup!.DefaultMtableId);
    }

    [Fact]
    public async Task EditedAnimationSurvivesProjectSaveAndFreshRetailDatReopen() {
        Import(Manifest());
        using var reopened = new PortalDatDocument(NullLogger.Instance);
        Assert.True(reopened.LoadFromProjection(portal.SaveToProjection()));
        string output = Directory.CreateDirectory(Path.Combine(folder, "export")).FullName;
        using (var writer = DefaultDatReaderWriter.CreateEmpty(output)) {
            Assert.True(await reopened.SaveToDats(writer));
            writer.Flush();
        }

        using var dats = new DefaultDatReaderWriter(output, DatAccessType.Read);
        Assert.True(dats.TryGet<Animation>(NewClip, out var edited));
        Assert.Equal(3u, edited.NumFrames);
        Assert.Equal(5, edited.PartFrames.Sum(f => f.Hooks.Count));
        Assert.Equal(NewClip, Assert.Single(MonsterAnimationBlenderBridge.ListClips(dats, null, NewTable)).Id);
        Assert.Equal(Clip, Assert.Single(MonsterAnimationBlenderBridge.ListClips(dats, null, Table)).Id);
    }

    [Fact]
    public void EditedTimelineMapsEveryHookOnceAndRetargetsAllMotionRanges() {
        var source = Assert.Single(MonsterAnimationBlenderBridge.ListClips(reader.Object, portal, Table));
        Assert.Equal(3, source.References);
        var input = Manifest();
        input["frames"]![0]!["hooks"] = JsonNode.Parse("""[{"hookType":999,"direction":1,"payload":"AQ=="}]""");
        var result = Import(input);
        Assert.Equal(3, result.RetargetedReferences);
        Assert.True(portal.TryGetEntry<Animation>(NewClip, out var clip));
        var hooks = clip!.PartFrames.SelectMany(f => f.Hooks).ToArray();
        Assert.All(hooks, h => Assert.Equal(2u, h.HookType));
        Assert.Equal(Enumerable.Range(0, 5), hooks.Select(h => BitConverter.ToInt32(h.Payload)));
        Assert.Equal(new[] { 2, 1, 2 }, clip.PartFrames.Select(f => f.Hooks.Count));
        Assert.True(portal.TryGetEntry<MotionTable>(NewTable, out var table));
        var cycle = table!.CyclesEntries.Single().Value.Anims.Single();
        var modifier = table.ModifiersEntries.Single().Value.Anims.Single();
        var link = table.Links.Single().Targets.Single().Data.Anims.Single();
        Assert.Equal((NewClip, 0, -1, 20f), (cycle.AnimId, cycle.LowFrame, cycle.HighFrame, cycle.Framerate));
        Assert.Equal((NewClip, 1, 2, -20f), (modifier.AnimId, modifier.LowFrame, modifier.HighFrame, modifier.Framerate));
        Assert.Equal((NewClip, 0, 1, 30f), (link.AnimId, link.LowFrame, link.HighFrame, link.Framerate));
        Assert.Equal(Clip, Assert.Single(MonsterAnimationBlenderBridge.ListClips(reader.Object, portal, Table)).Id);
    }

    [Theory]
    [InlineData("zero quaternion")]
    [InlineData("missing transform")]
    [InlineData("missing root motion")]
    [InlineData("wrong count")]
    [InlineData("stale part")]
    [InlineData("null frame")]
    public void MalformedInputLeavesProjectAndSetupAlone(string error) {
        var json = Manifest();
        switch (error) {
            case "zero quaternion": json["frames"]![0]!["parts"]![0]!["orientation"] = JsonNode.Parse("[0,0,0,0]"); break;
            case "missing transform": json["frames"]![1]!["parts"]![0] = new JsonObject(); break;
            case "missing root motion": json["rootFrames"] = new JsonArray(); break;
            case "wrong count": json["numFrames"] = 2; break;
            case "stale part": json["parts"]![0]!["gfxId"] = 0x01000002; break;
            case "null frame": json["frames"]![0] = null; break;
        }
        Assert.Throws<InvalidDataException>(() => Import(json));
        Assert.Equal(2, portal.EntryCount);
        Assert.Equal(Table, session.WorkingSetup!.DefaultMtableId);
    }

    [Fact]
    public void DestinationIdsCannotClobberSourceDatOrUnrelatedProjectRecords() {
        Assert.Throws<InvalidDataException>(() => Import(Manifest(), clip: 0x02000003));
        Assert.Throws<InvalidDataException>(() => Import(Manifest(), table: 0x03000004));
        reader.Setup(d => d.ContainsFile(DatArchive.Portal, NewTable)).Returns(true);
        Assert.Throws<InvalidOperationException>(() => Import(Manifest()));
        portal.SetLegacyPortalFile(NewClip, [1, 2, 3]);
        Assert.Throws<InvalidOperationException>(() => Import(Manifest(), table: Table));
        Assert.False(portal.HasEntry(NewTable));
        Assert.Equal(new byte[] { 1, 2, 3 }, portal.GetLegacyPortalFiles()[NewClip]);
        Assert.Equal(Table, session.WorkingSetup!.DefaultMtableId);
    }

    [Fact]
    public void EmptySlotsStillExportTransformsWithoutOverwritingEarlierPackage() {
        var first = MonsterAnimationBlenderBridge.Export(session, reader.Object, portal, Table, Clip, folder);
        var second = MonsterAnimationBlenderBridge.Export(session, reader.Object, portal, Table, Clip, folder);
        Assert.NotEqual(first.Folder, second.Folder);
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(second.Folder, "acme_animation.json")))!.AsObject();
        Assert.Equal("", json["parts"]![0]!["objFile"]!.GetValue<string>());
        Assert.Equal(5, Import(json).Frames);
    }
}
