using System.Numerics;
using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using WorldBuilder.Editors.Dungeon;
using WorldBuilder.Editors.Dungeon.Tools;
using WorldBuilder.Lib;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.App.Tests;

public sealed class DungeonBlueprintTests {
    [Fact]
    public void BlankDungeonClearsStalePieceFilters() {
        var vm = new RoomPaletteViewModel(Mock.Of<IDatReaderWriter>()) {
            CatalogCategory = "Chamber", ShowCompatibleOnly = true,
            SearchText = "missing", ShowFavoritePrefabsMode = true
        };
        vm.PrepareFromScratch();
        Assert.False(vm.ShowFavoritePrefabsMode);
        Assert.True(vm.ShowCatalogMode);
        Assert.False(vm.ShowCompatibleOnly);
        Assert.Empty(vm.SearchText);
        Assert.Equal("Starter kit", vm.CatalogCategory);
        vm.ShowFavoritePrefabsMode = true;
        vm.ShowFavoritePrefabsMode = false;
        Assert.True(vm.ShowCatalogMode);
        vm.ResetPieceFiltersCommand.Execute(null);
        Assert.Equal("All pieces", vm.CatalogCategory);
    }

    [Fact]
    public void BlueprintBrowserUsesTheActiveCellIndexWithoutWaitingForAnalysis() {
        var ids = LocationDatabase.Dungeons.DistinctBy(d => d.LandblockId)
            .Select(d => (uint)d.LandblockId << 16).Take(3).ToArray();
        Assert.Equal(3, ids.Length);
        var dats = new Mock<IDatReaderWriter>(MockBehavior.Strict);
        dats.Setup(x => x.ListFileIds(DatArchive.Cell)).Returns(new[] {
            ids[0] | 0xFFFE, ids[0] | 0x0100, ids[1] | 0xFFFE, ids[2] | 0x0100
        });
        var found = DungeonBlueprint.AvailableSources(dats.Object);
        Assert.NotEmpty(found);
        Assert.All(found, d => Assert.Equal(ids[0] >> 16, (uint)d.LandblockId));
    }

    [TownPlacementTests.Client("ACME_EOR_DAT")]
    public Task NewDungeonRetail() => CheckNewDungeon("ACME_EOR_DAT");

    [TownPlacementTests.Client("ACME_DM_DAT")]
    public Task NewDungeonDarkMajesty() => CheckNewDungeon("ACME_DM_DAT");

    private static async Task CheckNewDungeon(string variable) {
        var directory = System.Environment.GetEnvironmentVariable(variable)!;
        using IDatReaderWriter dats = variable == "ACME_DM_DAT"
            ? new LegacyDatReader(directory) : new DefaultDatReaderWriter(directory, DatAccessType.Read);
        var palette = new RoomPaletteViewModel(dats);
        palette.PrepareFromScratch();
        var loading = palette.LoadRoomsAsync();
        Assert.Same(loading, palette.LoadRoomsAsync());
        var sources = DungeonBlueprint.AvailableSources(dats);
        Assert.Contains(sources, source => source.LandblockId == 0x01D9);
        using var source = DungeonBlueprint.Read(dats, 0x01D9);
        Assert.NotEmpty(source.Cells);
        await loading;
        Assert.True(palette.IsLoaded, palette.StatusText);
        Assert.NotEmpty(palette.PrefabEntries);
        Assert.NotEmpty(DungeonKnowledgeBuilder.LoadCached(dats)!.Templates);
        palette.ShowFavoritePrefabsMode = true;
        palette.SearchText = "zzz__missing";
        palette.PrepareFromScratch();
        Assert.True(palette.ShowPrefabList, palette.StatusText);
        using var doc = new DungeonDocument(NullLogger.Instance);
        doc.SetLandblockKey(0xAA01);
        var tool = new RoomPlacementTool();
        var ctx = new DungeonEditingContext { Dats = dats, Document = doc, PortalIndex = palette.PortalIndex };
        palette.PrefabSelected += (_, prefab) => {
            tool.SetPrefab(prefab);
            tool.PlacePendingAtOrigin(ctx);
        };
        palette.SelectedPrefab = palette.PrefabEntries.First();
        Assert.NotEmpty(doc.Cells);
        Assert.All(doc.Cells, cell => Assert.NotEmpty(cell.Surfaces));
    }

    [Fact]
    public void TrimmingPreservesEntryAndLoopsAndCountsParallelDoorsOnce() {
        var blueprint = new DungeonTemplate {
            EntryIndex = 0,
            Nodes = Enumerable.Range(0, 6).Select(i => new TemplateNode { Index = i }).ToList(),
            Connections = [
                new() { NodeA = 0, NodeB = 1 },
                new() { NodeA = 1, NodeB = 2 },
                new() { NodeA = 2, NodeB = 3 },
                new() { NodeA = 3, NodeB = 1 },
                new() { NodeA = 2, NodeB = 4 },
                new() { NodeA = 4, NodeB = 5 },
                new() { NodeA = 4, NodeB = 5, PolyIdA = 3, PolyIdB = 4 }
            ]
        };
        Assert.Equal([0, 1, 2, 3, 4], DungeonGenerator.TrimBlueprint(blueprint, 5).Order().ToArray());
        Assert.Equal([0, 1, 2, 3], DungeonGenerator.TrimBlueprint(blueprint, 2).Order().ToArray());
        blueprint.Nodes.Add(new TemplateNode { Index = 9 });
        Assert.Empty(DungeonGenerator.TrimBlueprint(blueprint, 5));
    }

    [Fact]
    public void SearchFindsLateEntriesAndUnknownLandblocks() {
        var entries = Enumerable.Range(1, 430).Select(i =>
            new LocationEntry { Name = $"Cavern {i}", CellId = (uint)i << 16 }).ToArray();
        Assert.Equal(430, DungeonBlueprint.Search(entries, "").Count);
        Assert.Equal("Cavern 429", Assert.Single(DungeonBlueprint.Search(entries, "CAVERN 429")).Name);
        Assert.Equal("Cavern 429", Assert.Single(DungeonBlueprint.Search(entries, "0x01ad")).Name);
        Assert.Equal((ushort)0xA9FF, Assert.Single(DungeonBlueprint.Search(entries, "A9FF")).LandblockId);
    }

    [Theory]
    [InlineData("0000")]
    [InlineData("ffff")]
    [InlineData("0000FFFF")]
    [InlineData("0x12340100")]
    [InlineData("x123")]
    [InlineData("  ")]
    public void RejectsInvalidDestinations(string input) {
        Assert.False(DungeonBlueprint.TryParseTarget(input, out _));
    }

    [Fact]
    public void SuggestionSkipsOccupiedDatsAndProjectsAndNeverFallsBackToAAAA() {
        var dats = new Mock<IDatReaderWriter>();
        dats.Setup(d => d.ContainsFile(DatArchive.Cell, 0xAA000100)).Returns(true);
        dats.Setup(d => d.ContainsFile(DatArchive.Cell, 0xAA01FFFE)).Returns(true); // unreadable
        var suggested = DungeonBlueprint.SuggestTarget(k =>
            DungeonBlueprint.IsVacant(dats.Object, k, key => key != 0xAA02));
        Assert.Equal((ushort)0xAA03, suggested);
        Assert.Null(DungeonBlueprint.SuggestTarget(_ => false));
    }

    [Fact]
    public void ReachabilityAndCopyPreserveIndependentDataAndRemapProjectSpawns() {
        using var original = new DungeonDocument(NullLogger.Instance);
        original.SetLandblockKey(0x1280);
        var first = original.AddCell(1, 2, Vector3.Zero, Quaternion.Identity, [1]);
        var second = original.AddCell(1, 2, Vector3.One, Quaternion.Identity, [2]);
        Assert.Equal(1, DungeonBlueprint.ReachableCount(original));
        original.ConnectPortals(first, 3, second, 4);
        Assert.Equal(2, DungeonBlueprint.ReachableCount(original));
        original.Cells[0].StaticObjects.Add(new DungeonStabData { Id = 0x02000100, Scale = new(2, 3, 4) });
        original.InstancePlacements.Add(new DungeonInstancePlacement { CellNumber = second, WeenieClassId = 42 });
        using var copy = new DungeonDocument(NullLogger.Instance);
        copy.SetLandblockKey(0xAA01);
        Assert.True(copy.CopyFrom(original, 0x0200));
        Assert.Equal((ushort)0x0201, Assert.Single(copy.InstancePlacements).CellNumber);
        Assert.Equal((ushort)0x0201, Assert.Single(copy.Cells[0].CellPortals).OtherCellId);
        Assert.Equal(new Vector3(2, 3, 4), Assert.Single(copy.Cells[0].StaticObjects).Scale);
        copy.Cells[0].StaticObjects.Clear();
        Assert.Single(original.Cells[0].StaticObjects);
        Assert.False(original.CopyFrom(original));
        Assert.Equal(2, original.Cells.Count);
    }

    [Fact]
    public void InvalidProjectionDoesNotDiscardOpenRooms() {
        using var doc = new DungeonDocument(NullLogger.Instance);
        doc.SetLandblockKey(0x1234);
        doc.AddCell(1, 2, Vector3.Zero, Quaternion.Identity, [1]);
        Assert.False(doc.LoadFromProjection([0xff]));
        Assert.False(doc.LoadFromProjection([1, 2]));
        Assert.Single(doc.Cells);
        var bytes = doc.SaveToProjection();
        using var other = new DungeonDocument(NullLogger.Instance);
        other.SetLandblockKey(0xABCD);
        Assert.False(other.LoadFromProjection(bytes));
        Assert.Equal((ushort)0xABCD, other.LandblockKey);
        Assert.True(doc.LoadFromProjection(bytes));
    }

    [Fact]
    public async Task InvalidCountsAndTransformsAreRejectedBeforeAnyWrite() {
        using var doc = new DungeonDocument(NullLogger.Instance);
        doc.SetLandblockKey(0x1234);
        doc.AddCell(1, 2, Vector3.Zero, Quaternion.Identity, Enumerable.Repeat((ushort)1, 256).ToList());
        var dats = new Mock<IDatReaderWriter>(MockBehavior.Strict);
        Assert.False(await doc.SaveToDats(dats.Object));
        doc.Cells[0].Surfaces.Clear();
        doc.Cells[0].Origin = new(float.NaN, 0, 0);
        Assert.False(await doc.SaveToDats(dats.Object));
        dats.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SurfaceEditChecksReadbackWithoutInjectingStaticObjects(bool correctReadback) {
        const uint id = 0xAA010100;
        var original = new EnvCell {
            Id = id, IdEcho = id, EnvironmentId = 1, CellStructure = 2,
            Surfaces = [1], VisibleCells = [0x0100, 0x0101], TrailingData = [18, 52]
        };
        var info = new LandBlockInfo { Id = 0xAA01FFFE, NumCells = 1 };
        var block = new LandBlock { Id = 0xAA01FFFF, HasObjects = true };
        var dats = new Mock<IDatReaderWriter>();
        dats.Setup(d => d.TryGetLandblock(block.Id, out block)).Returns(true);
        dats.Setup(d => d.TryGet<LandBlockInfo>(info.Id, out info)).Returns(true);
        dats.Setup(d => d.TryGet<EnvCell>(id, out original)).Returns(true);
        EnvCell? captured = null;
        dats.Setup(d => d.TrySave(It.IsAny<EnvCell>(), 0)).Returns((EnvCell cell, int? _) => {
            captured = cell;
            var decoded = DatNativeRecords.Unpack<EnvCell>(DatNativeRecords.Pack(cell));
            if (correctReadback) dats.Setup(d => d.TryGet<EnvCell>(id, out decoded)).Returns(true);
            return true;
        });
        using var doc = DungeonBlueprint.Read(dats.Object, 0xAA01);
        doc.Cells[0].Surfaces[0] = 3;
        Assert.Equal(correctReadback, await doc.SaveToDats(dats.Object));
        Assert.NotNull(captured);
        Assert.Empty(captured.StaticObjects);
        Assert.Equal(original.VisibleCells, captured.VisibleCells);
        Assert.Equal(original.TrailingData, captured.TrailingData);
        Assert.Equal(3u, Assert.Single(captured.Surfaces));
    }
}
