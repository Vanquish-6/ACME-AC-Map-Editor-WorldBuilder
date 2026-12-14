using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using System;
using System.Collections.Generic;
using System.Linq;
using WorldBuilder.Shared.Documents;

namespace WorldBuilder.Editors.Dungeon.Views;

/// <summary>Plan view of the actual candidate document, before the project is changed.</summary>
internal sealed class DungeonBlueprintPreview : Control {
    private readonly IBrush _background = new SolidColorBrush(Color.Parse("#120e20"));
    private readonly IBrush _room = new SolidColorBrush(Color.Parse("#cebaf4"));
    private readonly IBrush _first = new SolidColorBrush(Color.Parse("#f7c775"));
    private readonly Pen _link = new(new SolidColorBrush(Color.Parse("#8979bc")), 1.6);
    private DungeonDocument? _doc;

    public void ShowPlan(DungeonDocument? doc) {
        _doc = doc;
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx) {
        base.Render(ctx);
        ctx.DrawRectangle(_background, null, new Rect(0, 0, Bounds.Width, Bounds.Height));
        if (_doc == null || _doc.Cells.Count == 0 || Bounds.Width < 24 || Bounds.Height < 24) return;
        var cells = _doc.Cells;
        var minX = cells.Min(c => c.Origin.X);
        var maxX = cells.Max(c => c.Origin.X);
        var minY = cells.Min(c => c.Origin.Y);
        var maxY = cells.Max(c => c.Origin.Y);
        var scale = Math.Min((Bounds.Width - 22) / Math.Max(1, maxX - minX),
            (Bounds.Height - 22) / Math.Max(1, maxY - minY));
        if (!double.IsFinite(scale)) return;
        var points = new Dictionary<ushort, Point>();
        foreach (var cell in cells) {
            points[cell.CellNumber] = new Point(
                Bounds.Width / 2 + (cell.Origin.X - (minX + maxX) / 2) * scale,
                Bounds.Height / 2 - (cell.Origin.Y - (minY + maxY) / 2) * scale);
        }
        var links = new StreamGeometry();
        using (var gc = links.Open()) {
            foreach (var cell in cells) {
                foreach (var portal in cell.CellPortals) {
                    if (!points.TryGetValue(portal.OtherCellId, out var other)) continue;
                    gc.BeginFigure(points[cell.CellNumber], false);
                    gc.LineTo(other);
                    gc.EndFigure(false);
                }
            }
        }
        ctx.DrawGeometry(null, _link, links);
        var radius = Math.Clamp(2 * scale, 1.3, 4);
        foreach (var point in points.Values) ctx.DrawEllipse(_room, null, point, radius, radius);
        ctx.DrawEllipse(_first, null, points[cells[0].CellNumber], 5, 5);
    }
}
