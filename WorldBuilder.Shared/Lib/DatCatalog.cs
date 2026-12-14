using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

public static class DatCatalog {
    public static DatArchive ArchiveFromFileName(string datFileName) => Path.GetFileName(datFileName) switch {
        "client_portal.dat" or "portal.dat" => DatArchive.Portal,
        "client_cell_1.dat" or "cell.dat" => DatArchive.Cell,
        "client_local_English.dat" or "language.dat" => DatArchive.Local,
        "client_highres.dat" => DatArchive.Highres,
        _ => throw new ArgumentException($"Unsupported DAT file '{datFileName}'.", nameof(datFileName)),
    };

    public static bool CopyFile(
        IDatReaderWriter source,
        IDatReaderWriter dest,
        DatArchive archive,
        uint id,
        int iteration) {
        if (id == 0 || id == DatRecordTable.IterationId) {
            return false;
        }

        if (!source.TryGetFileBytes(archive, id, out var bytes) || bytes == null) {
            return false;
        }

        return dest.TryWriteFileBytes(archive, id, bytes, iteration);
    }

    public static int RebuildKeepSet(
        IDatReaderWriter writer,
        DatArchive archive,
        IReadOnlySet<uint> keepIds) {
        if (!writer.CanWrite) throw new InvalidOperationException("Cannot rebuild a read-only archive.");
        var session = new DatArchiveSession(writer, archive);
        var ids = writer.ListFileIds(archive);
        var retained = new HashSet<uint>();
        foreach (uint id in ids)
            if (id == DatRecordTable.IterationId || keepIds.Contains(id)) retained.Add(id);
        bool hasIteration = retained.Contains(DatRecordTable.IterationId);
        if (hasIteration && retained.Count == ids.Length) return retained.Count - 1;

        // Keep the physical row and the original iteration list with every
        // surviving payload. Read the catalog once before the destructive reset.
        int iteration = hasIteration ? 0 : writer.GetIteration(archive);
        var payloads = new List<(DatBTreeFile Row, byte[] Bytes)>(retained.Count);
        foreach (var row in session.Tree) {
            uint id = row.Id;
            if (!retained.Remove(id)) continue;
            if (!writer.TryGetFileBytes(archive, id, out var bytes) || bytes == null)
                throw new InvalidDataException($"Cannot read retained {archive} record 0x{id:X8} before rebuilding the catalog.");
            payloads.Add((row, bytes));
        }
        if (retained.Count != 0) throw new InvalidDataException($"The {archive} catalog changed during rebuild.");

        writer.ResetTree(archive);
        foreach (var (row, bytes) in payloads) {
            if (!session.TryWriteFileBytes(row.Id, bytes, bytes.Length, row))
                throw new IOException($"Could not restore {archive} record 0x{row.Id:X8} in the rebuilt catalog.");
        }

        if (!hasIteration) writer.SetIteration(archive, iteration);
        return payloads.Count - (hasIteration ? 1 : 0);
    }

    public static void ClearCatalog(IDatReaderWriter writer, DatArchive archive) {
        int iteration = writer.GetIteration(archive);
        writer.ResetTree(archive);
        writer.SetIteration(archive, iteration);
    }
}
