using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using WorldBuilder.Editors.CharGen;
using WorldBuilder.Lib.Settings;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.App.Tests;

public sealed class StartingAreaEditorTests {
    const uint Id = 0x0E000002;

    [Fact]
    public void BuildingAnAreaDoesNotRoundOrMutateUntouchedCoordinates() {
        var original = new Position { CellId = 0x860201AD, OriginArray = [12.319987f, -28.482f, 0.005f] };
        var area = new StartingAreaViewModel(new StartArea { Locations = [original] });
        var saved = Assert.Single(area.BuildArea().Locations);
        Assert.Equal(original.OriginArray, saved.OriginArray);
        Assert.NotSame(original.OriginArray, saved.OriginArray);
        Assert.NotSame(original.OrientationArray, saved.OrientationArray);
        area.Locations[0].X = "99";
        area.Locations[0].Y = "NaN";
        Assert.Throws<FormatException>(() => area.BuildArea());
        Assert.Equal(12.319987f, original.OriginArray[0]);
        Assert.False(area.RemoveLocationCommand.CanExecute(area.Locations[0]));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e100")]
    [InlineData("")]
    public void InvalidFieldsDoNotPartiallyUpdateThePosition(string text) {
        var vm = new LocationViewModel(new Position { CellId = 0x860201AD }) { CellId = "0x860301AD", X = text };
        Assert.False(vm.TryRead(out _, out _, out _));
        Assert.Equal(0x860201ADu, vm.BackingPosition.CellId);
    }

    [TownPlacementTests.Client("ACME_EOR_DAT")]
    public void ManualEditsReachTheProjectTogetherAndReviewCanBeCancelled() {
        using var dats = new DefaultDatReaderWriter(System.Environment.GetEnvironmentVariable("ACME_EOR_DAT")!, DatAccessType.Read);
        using var portal = new PortalDatDocument(NullLogger.Instance);
        var editor = new CharGenEditorViewModel(new WorldBuilderSettings());
        editor.Load(dats, portal);
        var first = editor.StartingAreas[0].Locations[0];
        var origin = first.BackingPosition.OriginArray.ToArray();
        first.CellId = "0X860301ad";
        first.X = "12.319987";
        first.Y = "-28.4823";
        first.Z = "0.007";
        editor.StartingAreas[1].Locations[0].CellId = "0x400001AD";
        editor.ReviewStartsCommand.Execute(null);
        var review = Assert.IsType<StartCleanupViewModel>(editor.Cleanup);
        Assert.True(review.RemoveCommand.CanExecute(null));
        review.RemoveCommand.Execute(null);
        review.CancelCommand.Execute(null);
        Assert.Null(editor.Cleanup);
        Assert.Equal(5, editor.StartingAreas[1].Locations.Count);
        Assert.False(portal.HasEntry(Id));
        editor.SaveCommand.Execute(null);
        Assert.False(portal.HasEntry(Id));
        Assert.Equal(origin, first.BackingPosition.OriginArray);
        editor.ReviewStartsCommand.Execute(null);
        review = Assert.IsType<StartCleanupViewModel>(editor.Cleanup);
        review.RemoveCommand.Execute(null);
        review.ApplyCommand.Execute(null);
        Assert.False(portal.HasEntry(Id));
        editor.SaveCommand.Execute(null);
        Assert.True(portal.TryGetEntry<CharGen>(Id, out var saved), editor.StatusText);
        var reread = DatNativeRecords.Unpack<CharGen>(DatNativeRecords.Pack(saved!));
        var position = reread.StartingAreas[0].Locations[0];
        Assert.Equal(0x860301ADu, position.CellId);
        Assert.Equal(new float[] { 12.319987f, -28.4823f, 0.007f }, position.OriginArray);
        Assert.Equal(4, reread.StartingAreas[1].Locations.Count);
        editor.StartingAreas[0].Locations[0].X = "33";
        Assert.Equal(12.319987f, saved!.StartingAreas[0].Locations[0].OriginArray[0]);
        Assert.True(dats.TryGet<CharGen>(Id, out var source));
        Assert.Equal(origin, source.StartingAreas[0].Locations[0].OriginArray);
    }

    [TownPlacementTests.Client("ACME_EOR_DAT")]
    public void AreaRemovalProtectsBothKindsOfReferenceAndShiftsLaterIndexes() {
        using var dats = new DefaultDatReaderWriter(System.Environment.GetEnvironmentVariable("ACME_EOR_DAT")!, DatAccessType.Read);
        Assert.True(dats.TryGet<CharGen>(Id, out var stock));
        var copy = DatNativeRecords.CloneMessagePack(stock);
        foreach (var group in copy.HeritageGroups.Values) {
            group.PrimaryStartAreas = [0];
            group.SecondaryStartAreas = [2, 3, 4];
        }
        using var portal = new PortalDatDocument(NullLogger.Instance);
        portal.SetEntry(Id, copy);
        var editor = new CharGenEditorViewModel(new WorldBuilderSettings());
        editor.Load(dats, portal);
        editor.RemoveStartingAreaCommand.Execute(editor.StartingAreas[0]);
        editor.RemoveStartingAreaCommand.Execute(editor.StartingAreas[2]);
        Assert.Equal(5, editor.StartingAreas.Count);
        editor.RemoveStartingAreaCommand.Execute(editor.StartingAreas[1]);
        Assert.Equal(4, editor.StartingAreas.Count);
        Assert.Equal(5, copy.StartingAreas.Count);
        editor.SaveCommand.Execute(null);
        Assert.True(portal.TryGetEntry<CharGen>(Id, out var saved));
        Assert.Equal(4, saved!.StartingAreas.Count);
        Assert.All(saved.HeritageGroups.Values, h => {
            Assert.Equal(new[] { 0 }, h.PrimaryStartAreas);
            Assert.Equal(new[] { 1, 2, 3 }, h.SecondaryStartAreas);
        });
    }
}
