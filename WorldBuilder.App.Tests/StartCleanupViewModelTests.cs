using System.Globalization;
using Acme.Dat;
using WorldBuilder.Editors.CharGen;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.App.Tests;

public sealed class StartCleanupViewModelTests {
    [TownPlacementTests.Client("ACME_EOR_DAT")]
    public void InvalidDestinationAndEmptyAreaAreBlockedAndPartialRepairCanBeCancelled() {
        using var dats = OpenRetail();
        var stock = ReadStock(dats);
        var draft = MissingTutorials(dats, stock);
        var results = new List<CharGen?>();
        var vm = new StartCleanupViewModel(dats, draft, results.Add);
        Assert.Equal(20, vm.MissingCount);
        var preview = vm.Areas.Single(a => a.AreaIndex == 0);
        vm.SelectedArea = preview;
        Assert.Equal(5, preview.Issues.Count);
        Assert.NotEmpty(preview.Heritages);
        Assert.Equal(draft.StartingAreas[0].Locations.Select(p => p.CellId), preview.Issues.Select(i => i.CellId));
        Assert.False(vm.RemoveCommand.CanExecute(null));

        var before = DatNativeRecords.Pack(draft);
        SetDestination(vm, draft.StartingAreas[0].Locations[0]);
        if (vm.ReplaceCommand.CanExecute(null)) vm.ReplaceCommand.Execute(null);
        Assert.Equal(before, DatNativeRecords.Pack(draft));
        Assert.Equal(20, vm.MissingCount);

        SetDestination(vm, stock.StartingAreas[0].Locations[0]);
        Assert.True(vm.ReplaceCommand.CanExecute(null));
        vm.ReplaceCommand.Execute(null);
        Assert.Equal(15, vm.MissingCount);
        Assert.False(vm.ApplyCommand.CanExecute(null));
        Assert.Empty(results);
        vm.CancelCommand.Execute(null);
        Assert.Null(Assert.Single(results));
    }

    [TownPlacementTests.Client("ACME_EOR_DAT")]
    public void RepairAllFourTownsKeepsAreaOrderHeritagesHeadingsAndOutdoorStart() {
        using var dats = OpenRetail();
        var stock = ReadStock(dats);
        var draft = MissingTutorials(dats, stock);
        var expected = DatNativeRecords.CloneMessagePack(stock);
        // A row with a distinct heading must keep its own facing when its position changes.
        draft.StartingAreas[0].Locations[1].OrientationArray = [0, 0, 1, 0];
        expected.StartingAreas[0].Locations[1].OrientationArray = [0, 0, 1, 0];
        var results = new List<CharGen?>();
        var vm = new StartCleanupViewModel(dats, draft, results.Add);
        for (int i = 0; i < 4; i++) {
            vm.SelectedArea = vm.Areas.Single(a => a.AreaIndex == i);
            var target = stock.StartingAreas[i].Locations[0];
            SetDestination(vm, target);
            Assert.True(vm.ReplaceCommand.CanExecute(null));
            vm.ReplaceCommand.Execute(null);
            Assert.Equal(20 - (i + 1) * 5, vm.MissingCount);
            foreach (var row in expected.StartingAreas[i].Locations) {
                row.CellId = target.CellId;
                row.OriginArray = target.OriginArray.ToArray();
            }
        }

        Assert.Empty(results);
        Assert.True(vm.ApplyCommand.CanExecute(null));
        vm.ApplyCommand.Execute(null);
        var applied = Assert.IsType<CharGen>(Assert.Single(results));
        Assert.Equal(DatNativeRecords.Pack(expected), DatNativeRecords.Pack(applied));
    }

    [TownPlacementTests.Client("ACME_EOR_DAT")]
    public void RemoveDropsOnlyBrokenRowsWhenAValidStartRemains() {
        using var dats = OpenRetail();
        var stock = ReadStock(dats);
        var draft = DatNativeRecords.CloneMessagePack(stock);
        draft.StartingAreas[0].Locations.Add(new Position { CellId = 0 });
        var results = new List<CharGen?>();
        var vm = new StartCleanupViewModel(dats, draft, results.Add);
        vm.SelectedArea = vm.Areas.Single(a => a.AreaIndex == 0);
        Assert.Equal(1, vm.MissingCount);
        Assert.True(vm.RemoveCommand.CanExecute(null));
        vm.RemoveCommand.Execute(null);
        Assert.Equal(0, vm.MissingCount);
        Assert.True(vm.ApplyCommand.CanExecute(null));
        vm.ApplyCommand.Execute(null);
        var applied = Assert.IsType<CharGen>(Assert.Single(results));
        Assert.Equal(DatNativeRecords.Pack(stock), DatNativeRecords.Pack(applied));
    }

    static IDatReaderWriter OpenRetail() => new DefaultDatReaderWriter(
        System.Environment.GetEnvironmentVariable("ACME_EOR_DAT")!, DatAccessType.Read);

    static CharGen ReadStock(IDatReaderWriter dats) {
        Assert.True(dats.TryGet<CharGen>(LegacyDatCharGenMapper.CharGenId, out var stock));
        return stock;
    }

    static CharGen MissingTutorials(IDatReaderWriter dats, CharGen stock) {
        var draft = DatNativeRecords.CloneMessagePack(stock);
        var starts = draft.StartingAreas.SelectMany(a => a.Locations)
            .Where(p => (ushort)p.CellId == 0x01AD).ToArray();
        Assert.Equal(20, starts.Length);
        // Alter only the in-memory draft. Each new block has terrain but no interior table.
        var ids = dats.ListFileIds(DatArchive.Cell).ToHashSet();
        var blocks = Enumerable.Range(0x4000, 0x4000).Select(i => (uint)i << 16)
            .Where(b => ids.Contains(b | 0xFFFFu) && !ids.Contains(b | 0xFFFEu) && !ids.Contains(b | 0x01ADu))
            .Take(starts.Length).ToArray();
        Assert.Equal(starts.Length, blocks.Length);
        for (int i = 0; i < starts.Length; i++) {
            starts[i].CellId = blocks[i] | 0x01ADu;
            starts[i].OriginArray = [1, 2, 3];
        }
        return draft;
    }

    static void SetDestination(StartCleanupViewModel vm, Position target) {
        vm.Destination.CellId = $"0x{target.CellId:X8}";
        vm.Destination.X = target.OriginArray[0].ToString("R", CultureInfo.InvariantCulture);
        vm.Destination.Y = target.OriginArray[1].ToString("R", CultureInfo.InvariantCulture);
        vm.Destination.Z = target.OriginArray[2].ToString("R", CultureInfo.InvariantCulture);
    }
}
