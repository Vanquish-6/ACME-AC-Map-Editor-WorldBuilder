using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Acme.Dat;
using Microsoft.Extensions.Logging.Abstractions;
using WorldBuilder.Lib;
using WorldBuilder.Shared.Documents;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Editors.Dungeon;

public static class DungeonBlueprint {
    public static bool TryParseTarget(string? input, out ushort key) {
        var text = input?.Trim() ?? "";
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        key = 0;
        return text.Length is > 0 and <= 4 &&
            ushort.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out key) &&
            key is not (0 or 0xFFFF);
    }

    // Browsing a source layout must work before any prefab analysis has run. Check
    // the actual cell index, since the embedded names also include later releases.
    public static List<LocationEntry> AvailableSources(IDatReaderWriter dats) {
        var firstCells = new HashSet<ushort>();
        var blocks = new HashSet<ushort>();
        foreach (var id in dats.ListFileIds(DatArchive.Cell)) {
            if ((id & 0xFFFF) == 0x0100) firstCells.Add((ushort)(id >> 16));
            else if ((id & 0xFFFF) == 0xFFFE) blocks.Add((ushort)(id >> 16));
        }
        blocks.IntersectWith(firstCells);
        var named = LocationDatabase.Dungeons.Where(d => blocks.Contains(d.LandblockId))
            .DistinctBy(d => (d.LandblockId, d.Name))
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        // A custom world may have no entries in the bundled location list.
        if (named.Count == 0)
            foreach (var key in blocks.Order()) {
                if (dats.TryGet<LandBlockInfo>(((uint)key << 16) | 0xFFFE, out var info)
                    && info.NumCells > 0 && info.Buildings.Count == 0)
                    named.Add(new LocationEntry { Name = $"Dungeon {key:X4}", Type = "Dungeon", CellId = ((uint)key << 16) | 0x0100 });
            }
        return named;
    }

    public static List<LocationEntry> Search(IEnumerable<LocationEntry> entries, string? search) {
        var query = search?.Trim() ?? "";
        var hex = query.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? query[2..] : query;
        var matches = entries.Where(d => d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            d.LandblockHex.Contains(hex, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hex.Length == 4 && TryParseTarget(hex, out var key) && matches.All(d => d.LandblockId != key))
            matches.Insert(0, new LocationEntry { Name = "Look up in current DAT", CellId = (uint)key << 16 });
        return matches;
    }

    public static bool IsVacant(IDatReaderWriter dats, ushort key, Func<ushort, bool> isProjectFree) {
        if (key is 0 or 0xFFFF) return false;
        var prefix = (uint)key << 16;
        if (dats.ContainsFile(DatArchive.Cell, prefix | 0x0100)) return false;
        var id = prefix | 0xFFFE;
        if (dats.ContainsFile(DatArchive.Cell, id) &&
            (!dats.TryGet<LandBlockInfo>(id, out var info) || info.NumCells != 0 || info.Buildings.Count != 0))
            return false;
        return isProjectFree(key);
    }

    public static ushort? SuggestTarget(Func<ushort, bool> isFree) {
        for (int key = 0xAA00; key <= 0xAAFF; key++) {
            if (isFree((ushort)key)) return (ushort)key;
        }
        return null;
    }

    // Never reload a project document to inspect a DAT template. That discards local edits.
    public static DungeonDocument Read(IDatReaderWriter dats, ushort key) {
        var doc = new DungeonDocument(NullLogger.Instance);
        doc.SetLandblockKey(key);
        doc.ReloadFromDat(dats);
        return doc;
    }

    public static int ReachableCount(DungeonDocument doc) {
        if (doc.Cells.Count == 0) return 0;
        var cells = new Dictionary<ushort, DungeonCellData>();
        foreach (var cell in doc.Cells) cells.TryAdd(cell.CellNumber, cell);
        var seen = new HashSet<ushort> { doc.Cells[0].CellNumber };
        var queue = new Queue<ushort>(seen);
        while (queue.TryDequeue(out var id)) {
            foreach (var p in cells[id].CellPortals) {
                if (cells.ContainsKey(p.OtherCellId) && seen.Add(p.OtherCellId))
                    queue.Enqueue(p.OtherCellId);
            }
        }
        return seen.Count;
    }

    public static string Summary(DungeonDocument doc) {
        int objects = doc.Cells.Sum(c => c.StaticObjects.Count);
        int reachable = ReachableCount(doc);
        return $"{doc.Cells.Count:N0} rooms   ·   {reachable:N0} reachable from the first   ·   {objects:N0} objects";
    }
}
