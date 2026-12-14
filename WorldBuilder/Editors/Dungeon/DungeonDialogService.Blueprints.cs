using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using DialogHostAvalonia;
using WorldBuilder.Editors.Dungeon.Views;
using WorldBuilder.Lib;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Editors.Dungeon;

public partial class DungeonDialogService {
    internal enum ReviewChoice { Cancel, Reroll, Accept }

    private static StackPanel BlueprintActions() => new() {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8
    };

    private static TextBlock BlueprintText(string text, int size = 12) => new() {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap
    };

    private static ScrollViewer ScrollDialog(Control panel) => new() {
        Content = panel, MaxHeight = 580,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
    };

    internal async Task<string?> NamePiece(DungeonPrefab piece) {
        string? name = null;
        var input = new TextBox { Text = piece.DisplayName, MaxLength = 80 };
        var cancel = new Button { Content = "Cancel" };
        var save = new Button { Content = "Save to favorites" };
        input.TextChanged += (_, _) => save.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        cancel.Click += (_, _) => DialogHost.Close("DungeonDialogHost");
        save.Click += (_, _) => {
            if (string.IsNullOrWhiteSpace(input.Text)) return;
            name = input.Text.Trim();
            DialogHost.Close("DungeonDialogHost");
        };
        var actions = BlueprintActions();
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        await DialogHost.Show(new StackPanel {
            Width = 370, Spacing = 10, Margin = new Thickness(16),
            Children = {
                BlueprintText("Name this reusable piece", 16),
                BlueprintText($"{piece.Cells.Count} rooms · {piece.OpenFaces.Count} open doors"),
                input,
                BlueprintText("Includes room shapes, connections and surfaces. Objects and server spawns stay in the dungeon.", 11),
                actions
            }
        }, "DungeonDialogHost");
        return name;
    }

    internal async Task<(DungeonDocument source, ushort target)?> ShowStartFromTemplateDialog(
        IDatReaderWriter dats, ushort? suggestion, Func<ushort, bool> isFree) {
        (DungeonDocument source, ushort target)? result = null;
        var all = await Task.Run(() => DungeonBlueprint.AvailableSources(dats));
        var matches = all;
        var search = new TextBox { Watermark = "Search by name or enter a four-digit hex ID" };
        var list = new ListBox { Height = 146, FontSize = 12 };
        var count = BlueprintText("");
        var preview = new DungeonBlueprintPreview { Height = 136 };
        var stats = BlueprintText("Select a dungeon to preview its layout.");
        var target = new TextBox { Text = suggestion?.ToString("X4"), Width = 90, Watermark = "AA01" };
        var include = new CheckBox { Content = "Include static objects", IsChecked = true };
        var error = BlueprintText("");
        error.Foreground = new SolidColorBrush(Color.Parse("#ffaea0"));
        var copy = new Button { Content = "Create copy", IsEnabled = false };
        var cancel = new Button { Content = "Cancel" };
        DungeonDocument? candidate = null;
        int version = 0;
        void Reset() {
            version++;
            candidate = null;
            copy.IsEnabled = false;
            preview.ShowPlan(null);
            error.Text = "";
        }
        void Filter() {
            Reset();
            matches = DungeonBlueprint.Search(all, search.Text);
            list.SelectedIndex = -1;
            list.ItemsSource = matches.Select(d => $"{d.Name}    [{d.LandblockHex}]").ToArray();
            count.Text = $"{matches.Count:N0} matching layouts in this project";
            stats.Text = matches.Count == 0
                ? all.Count == 0 ? "No named dungeons found. Enter a four-digit landblock ID to read it directly." : "Try a shorter name or a landblock ID."
                : "Select a dungeon to preview its layout.";
            if (matches.Count == 1 || (matches.Count > 0 && string.IsNullOrWhiteSpace(search.Text)))
                list.SelectedIndex = 0;
        }
        list.SelectionChanged += async (_, _) => {
            Reset();
            var idx = list.SelectedIndex;
            if (idx < 0 || idx >= matches.Count) return;
            int request = version;
            var id = matches[idx].LandblockId;
            stats.Text = $"Reading {id:X4} from the current DAT…";
            try {
                var doc = await Task.Run(() => DungeonBlueprint.Read(dats, id));
                if (request != version) return;
                if (doc.Cells.Count == 0) {
                    stats.Text = $"No dungeon cells found in {id:X4} for this DAT.";
                    return;
                }
                stats.Text = DungeonBlueprint.Summary(doc);
                preview.ShowPlan(doc);
                var firstError = doc.ValidateComprehensive().FirstOrDefault(r => r.Severity == DungeonDocument.ValidationSeverity.Error);
                if (firstError != null) {
                    error.Text = firstError.Message;
                    return;
                }
                candidate = doc;
                copy.IsEnabled = true;
            }
            catch (Exception ex) {
                if (request == version) stats.Text = $"Could not read {id:X4}. {ex.Message}";
            }
        };
        search.TextChanged += (_, _) => Filter();
        target.TextChanged += (_, _) => error.Text = "";
        cancel.Click += (_, _) => DialogHost.Close("DungeonDialogHost");
        copy.Click += (_, _) => {
            if (candidate == null) return;
            if (!DungeonBlueprint.TryParseTarget(target.Text, out var key) || key == candidate.LandblockKey) {
                error.Text = "Choose a different landblock between 0001 and FFFE.";
                return;
            }
            if (!isFree(key)) {
                error.Text = $"Landblock {key:X4} is occupied or unreadable. Choose an empty destination.";
                return;
            }
            if (include.IsChecked != true)
                foreach (var cell in candidate.Cells) cell.StaticObjects.Clear();
            result = (candidate, key);
            DialogHost.Close("DungeonDialogHost");
        };
        Filter();
        var actions = BlueprintActions();
        actions.Children.Add(cancel);
        actions.Children.Add(copy);
        var panel = new StackPanel {
            Margin = new Thickness(18), Width = 460, Spacing = 7,
            Children = {
                BlueprintText("Start from a dungeon blueprint", 17),
                search, count, list, preview, stats,
                BlueprintText("Top view · Gold marks the first room. Copies rooms and doors from the DAT. Server spawns stay in the original.", 11),
                new StackPanel {
                    Orientation = Orientation.Horizontal, Spacing = 10,
                    Children = { new TextBlock { Text = "Target", VerticalAlignment = VerticalAlignment.Center }, target, include }
                },
                error, actions
            }
        };
        await DialogHost.Show(ScrollDialog(panel), "DungeonDialogHost");
        version++;
        return result;
    }

    internal async Task<ReviewChoice> ReviewGenerated(DungeonDocument doc, int seed, string source, int openDoors) {
        var choice = ReviewChoice.Cancel;
        var preview = new DungeonBlueprintPreview { Height = 256 };
        preview.ShowPlan(doc);
        var actions = BlueprintActions();
        void AddAction(string label, ReviewChoice value) {
            var button = new Button { Content = label };
            button.Click += (_, _) => { choice = value; DialogHost.Close("DungeonDialogHost"); };
            actions.Children.Add(button);
        }
        AddAction("Cancel", ReviewChoice.Cancel);
        AddAction("Try another seed", ReviewChoice.Reroll);
        AddAction($"Use at {doc.LandblockKey:X4}", ReviewChoice.Accept);
        var panel = new StackPanel {
            Margin = new Thickness(18), Width = 460, Spacing = 10,
            Children = {
                BlueprintText("Review generated dungeon", 17),
                BlueprintText($"{(string.IsNullOrEmpty(source) ? "New layout" : source)}   ·   Seed {seed}"),
                preview, BlueprintText(DungeonBlueprint.Summary(doc)),
                BlueprintText("Top view · Gold marks the first room. Your current dungeon stays unchanged.", 11),
                BlueprintText(openDoors == 0 ? "All doorways are connected." :
                    $"{openDoors} open doorways. Attach rooms or use Build → Cap all open doorways before export."),
                actions
            }
        };
        await DialogHost.Show(ScrollDialog(panel), "DungeonDialogHost");
        return choice;
    }
}
