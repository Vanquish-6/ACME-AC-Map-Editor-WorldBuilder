using Acme.Dat;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using WorldBuilder.Shared.Lib;
using DatCharGen = Acme.Dat.CharGen;
using Preview = WorldBuilder.Shared.Lib.CharGenStartCleanup.Preview;

namespace WorldBuilder.Editors.CharGen;

/// <summary>Stages edits on the editor's detached draft until the user applies or cancels the whole review.</summary>
public partial class StartCleanupViewModel : ObservableObject {
    readonly IDatReaderWriter _dats;
    readonly DatCharGen _draft;
    readonly Action<DatCharGen?> _finish;

    [ObservableProperty] private IReadOnlyList<Preview> _areas = [];
    [ObservableProperty] private Preview? _selectedArea;
    [ObservableProperty] private int _missingCount;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _heritages = "";
    [ObservableProperty] private string _selectionHint = "";
    [ObservableProperty] private bool _hasIssues;
    public ObservableCollection<string> Changes { get; } = new();
    public bool HasChanges => Changes.Count != 0;
    public LocationViewModel Destination { get; } = new(new Position()) {
        CellId = "", X = "", Y = "", Z = ""
    };

    public StartCleanupViewModel(IDatReaderWriter dats, DatCharGen draft, Action<DatCharGen?> finish) {
        _dats = dats;
        _draft = draft;
        _finish = finish;
        Destination.PropertyChanged += (_, _) => Message = "";
        Refresh();
    }

    void Refresh() {
        var areas = Enumerable.Range(0, _draft.StartingAreas.Count)
            .Select(i => CharGenStartCleanup.Inspect(_dats, _draft, i)).ToList();
        int index = SelectedArea?.AreaIndex ?? 0;
        Areas = areas;
        MissingCount = areas.Sum(a => a.Issues.Count);
        int total = areas.Sum(a => a.Total);
        Summary = MissingCount == 0
            ? $"Checked {total} locations across {areas.Count} areas. No broken locations found."
            : $"{MissingCount} of {total} locations need attention across {areas.Count(a => a.Issues.Count > 0)} areas.";
        SelectedArea = areas.FirstOrDefault(a => a.Issues.Count != 0) ?? areas.ElementAtOrDefault(index);
        Message = areas.Any(a => a.Total == 0)
            ? "An area has no locations. Return to the editor to add one or remove the unused area." : "";
        OnPropertyChanged(nameof(HasChanges));
        ApplyCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedAreaChanged(Preview? value) {
        HasIssues = value?.Issues.Count > 0;
        Heritages = value?.Heritages.Count > 0
            ? "Used by " + string.Join(", ", value.Heritages) : "No heritage references this area.";
        SelectionHint = value == null ? "" : value.Total == 0 ? "This area has no locations."
            : !HasIssues ? $"All {value.Total} locations have valid records."
            : value.CanRemove ? $"Removing broken rows will keep {value.ValidCount} valid location(s)."
            : "No valid start would remain. Choose a replacement instead of removing these rows.";
        Destination.CellId = Destination.X = Destination.Y = Destination.Z = "";
        Message = "";
        ReplaceCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }

    bool CanRemove() => SelectedArea?.CanRemove == true;
    bool CanReplace() => HasIssues;
    bool CanApply() => Changes.Count > 0 && MissingCount == 0 && Areas.All(a => a.Total > 0);

    [RelayCommand(CanExecute = nameof(CanRemove))]
    void Remove() => Stage(remove: true);

    [RelayCommand(CanExecute = nameof(CanReplace))]
    void Replace() => Stage(remove: false);

    void Stage(bool remove) {
        if (SelectedArea is not { } area) return;
        try {
            if (remove) {
                int count = CharGenStartCleanup.Remove(_dats, _draft, area);
                Changes.Add($"{area.AreaName} — removed {count} broken location(s), kept {area.ValidCount}.");
            }
            else {
                if (!Destination.TryRead(out var id, out var origin, out var error)) {
                    Message = error;
                    return;
                }
                int count = CharGenStartCleanup.Replace(_dats, _draft, area, id, origin);
                Changes.Add($"{area.AreaName} — {count} to 0x{id:X8} at {origin.X:R}, {origin.Y:R}, {origin.Z:R}");
            }
            Refresh();
        }
        catch (Exception ex) {
            Message = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanApply))]
    void Apply() {
        if (!CanApply()) return;
        try {
            if (CharGenStartCleanup.CheckForSave(_dats, _draft) is string problem) {
                Message = problem;
                return;
            }
            _finish(_draft);
        }
        catch (Exception ex) {
            Message = ex.Message;
        }
    }

    [RelayCommand]
    void Cancel() => _finish(null);
}
