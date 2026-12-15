using System.Numerics;
using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

/// <summary>Reviews one area at a time. Never changes the area list or the heritage indices into it.</summary>
public static class CharGenStartCleanup {
    public sealed record Issue(int Index, uint CellId, string Reason);

    public sealed class Preview {
        readonly (uint Cell, Vector3 Origin, Quaternion Heading)[] locations;

        internal Preview(int index, StartArea area, List<Issue> issues, List<string> heritages) {
            AreaIndex = index;
            AreaName = area.Name;
            Issues = issues.AsReadOnly();
            Heritages = heritages.AsReadOnly();
            locations = area.Locations.Select(p => (p.CellId, DatFrames.Vec3(p.OriginArray),
                DatFrames.Quat(p.OrientationArray))).ToArray();
        }

        public int AreaIndex { get; }
        public string AreaName { get; }
        public IReadOnlyList<Issue> Issues { get; }
        public IReadOnlyList<string> Heritages { get; }
        public int Total => locations.Length;
        public int ValidCount => Total - Issues.Count;
        public bool CanRemove => Issues.Count > 0 && ValidCount > 0;

        internal bool Matches(Preview current) =>
            AreaName == current.AreaName && locations.SequenceEqual(current.locations)
            && Issues.SequenceEqual(current.Issues) && Heritages.SequenceEqual(current.Heritages);
    }

    /// <summary>Checks DAT membership and outdoor cell coordinates. Interior walkability requires in-game testing.</summary>
    public static string? Validate(IDatReaderWriter dats, uint cellId, Vector3 origin) {
        ushort low = (ushort)cellId;
        if (cellId < 0x10000 || cellId >> 24 == 0xFF || (byte)(cellId >> 16) == 0xFF)
            return "Enter the full cell ID, including the landblock.";
        if (low is 0 or (> 0x40 and < 0x100) or >= 0xFFFE)
            return $"0x{low:X4} is a reserved cell number.";
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
            return "X, Y and Z must be finite numbers.";

        uint terrainId = LegacyDatCharGenMapper.LandBlockFileIdForCell(cellId);
        if (!dats.TryGet<LandBlock>(terrainId, out var land) || land.Id != terrainId)
            return $"Landblock 0x{terrainId >> 16:X4} is missing or unreadable.";

        if (low <= 0x40) {
            // Outdoor coordinates are relative to the block. Wilderness need not have an LBI.
            if (origin.X is < 0 or >= 192 || origin.Y is < 0 or >= 192)
                return "Outdoor X and Y must each be at least 0 and less than 192.";
            uint expected = (cellId & 0xFFFF0000) | (uint)((int)origin.X / 24 * 8 + (int)origin.Y / 24 + 1);
            return cellId == expected ? null : $"These outdoor coordinates belong to cell 0x{expected:X8}.";
        }

        uint infoId = LegacyDatCharGenMapper.LandBlockInfoFileIdForCell(cellId);
        if (!dats.TryGet<LandBlockInfo>(infoId, out var info) || info.Id != infoId)
            return $"LandBlockInfo 0x{infoId:X8} is missing or unreadable.";
        if (!land.HasObjects)
            return $"Landblock 0x{terrainId >> 16:X4} does not flag its interior records.";
        // The client enumerates NumCells starting at 0x0100. 0xFFFE and 0xFFFF are metadata.
        if (info.NumCells is 0 or > 0xFEFE || low - 0x0100 >= info.NumCells)
            return $"Cell 0x{low:X4} is outside the interior range in LandBlockInfo 0x{infoId:X8}.";
        if (!dats.TryGet<EnvCell>(cellId, out var cell) || cell.Id != cellId || cell.IdEcho != cellId)
            return $"EnvCell 0x{cellId:X8} is missing, unreadable or has a mismatched ID.";
        return null;
    }

    public static Preview Inspect(IDatReaderWriter dats, CharGen charGen, int areaIndex) {
        if ((uint)areaIndex >= (uint)charGen.StartingAreas.Count)
            throw new InvalidOperationException("Select an existing starting area.");

        var area = charGen.StartingAreas[areaIndex];
        var issues = new List<Issue>();
        for (int i = 0; i < area.Locations.Count; i++) {
            var p = area.Locations[i];
            string? reason = p.OriginArray is { Length: 3 }
                ? Validate(dats, p.CellId, DatFrames.Vec3(p.OriginArray))
                : "Missing position coordinates.";
            if (reason != null) issues.Add(new Issue(i, p.CellId, reason));
        }

        var heritages = charGen.HeritageGroups.Values
            .Where(h => h.PrimaryStartAreas.Contains(areaIndex) || h.SecondaryStartAreas.Contains(areaIndex))
            .Select(h => h.Name).Order(StringComparer.Ordinal).ToList();
        return new Preview(areaIndex, area, issues, heritages);
    }

    /// <summary>Run on the edited table before saving and again against the staged DATs.</summary>
    public static string? CheckForSave(IDatReaderWriter dats, CharGen table) {
        int count = table.StartingAreas.Count;
        if (count == 0) return "At least one starting area is required.";
        foreach (var heritage in table.HeritageGroups.Values) {
            if (heritage.PrimaryStartAreas.Concat(heritage.SecondaryStartAreas).Any(i => (uint)i >= (uint)count))
                return $"{heritage.Name} references a starting area that does not exist.";
        }
        for (int i = 0; i < count; i++) {
            var area = Inspect(dats, table, i);
            if (area.Total == 0) return $"{area.AreaName} has no starting locations.";
            if (area.Issues.FirstOrDefault() is { } issue)
                return $"{area.AreaName}, location {issue.Index + 1} (0x{issue.CellId:X8}). {issue.Reason}";
        }
        return null;
    }

    static StartArea RequireCurrent(IDatReaderWriter dats, CharGen charGen, Preview preview) {
        if (!preview.Matches(Inspect(dats, charGen, preview.AreaIndex)))
            throw new InvalidOperationException("The starting area changed. Review the locations again.");
        if (preview.Issues.Count == 0)
            throw new InvalidOperationException("No invalid locations were found in this starting area.");
        return charGen.StartingAreas[preview.AreaIndex];
    }

    public static int Replace(IDatReaderWriter dats, CharGen charGen, Preview preview,
        uint cellId, Vector3 origin, Quaternion? orientation = null) {
        var area = RequireCurrent(dats, charGen, preview);
        if (Validate(dats, cellId, origin) is string reason)
            throw new InvalidOperationException(reason);

        // Stage the whole edit before changing any row. Preserve each original heading by default.
        var updated = area.Locations.ToList();
        foreach (var issue in preview.Issues) {
            var heading = orientation ?? DatFrames.Quat(updated[issue.Index].OrientationArray);
            if (!float.IsFinite(heading.LengthSquared()) || heading.LengthSquared() <= 0)
                throw new InvalidOperationException("The destination needs a valid orientation.");
            updated[issue.Index] = new Position {
                CellId = cellId,
                OriginArray = DatFrames.From(origin),
                OrientationArray = DatFrames.From(heading)
            };
        }
        area.Locations = updated;
        return preview.Issues.Count;
    }

    public static int Remove(IDatReaderWriter dats, CharGen charGen, Preview preview) {
        var area = RequireCurrent(dats, charGen, preview);
        if (!preview.CanRemove)
            throw new InvalidOperationException("This would empty the starting area. Replace the invalid locations instead.");
        var remove = preview.Issues.Select(issue => issue.Index).ToHashSet();
        area.Locations = area.Locations.Where((_, i) => !remove.Contains(i)).ToList();
        return remove.Count;
    }
}
