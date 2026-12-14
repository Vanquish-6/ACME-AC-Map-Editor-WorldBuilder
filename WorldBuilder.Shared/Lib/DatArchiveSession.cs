using Acme.Dat;
using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace WorldBuilder.Shared.Lib;

/// <summary>
/// Catalog view over one archive in an <see cref="IDatReaderWriter"/>.
/// Bytes and codecs stay in the native DAT library; this only names Portal/Cell/Local/Highres.
/// </summary>
public sealed class DatArchiveSession : IDatReaderWriter {
    private readonly IDatReaderWriter _inner;

    public DatArchiveSession(IDatReaderWriter inner, DatArchive archive) {
        _inner = inner is DatArchiveSession session ? session._inner : inner;
        Archive = archive;
        Tree = new DatCatalogTree(this);
        Iteration = new DatIterationInfo(this);
    }

    public DatArchive Archive { get; }
    internal DefaultDatReaderWriter? Retail => _inner is DefaultDatReaderWriter { Mode: DatProjectMode.Retail } reader ? reader : null;
    public DatCatalogTree Tree { get; }
    public DatIterationInfo Iteration { get; }
    public int CurrentIteration => _inner.GetIteration(Archive);

    public DatProjectMode Mode => _inner.Mode;
    public bool CanWrite => _inner.CanWrite;
    public string CacheNamespace => _inner.CacheNamespace;
    public string DatDirectory => _inner.DatDirectory;

    public bool ContainsFile(DatArchive archive, uint id) => _inner.ContainsFile(archive, id);
    public uint[] ListFileIds(DatArchive archive) => _inner.ListFileIds(archive);
    public bool TryGetFileBytes(DatArchive archive, uint id, out byte[]? bytes) =>
        _inner.TryGetFileBytes(archive, id, out bytes);
    public bool TryWriteFileBytes(DatArchive archive, uint id, byte[] bytes, int iteration = 0) =>
        _inner.TryWriteFileBytes(archive, id, bytes, iteration);
    public int GetIteration(DatArchive archive) => _inner.GetIteration(archive);
    public void SetIteration(DatArchive archive, int iteration) => _inner.SetIteration(archive, iteration);
    public void ResetTree(DatArchive archive) => _inner.ResetTree(archive);
    public LandBlock[] ReadLandblocks() => _inner.ReadLandblocks();
    public void Flush() => _inner.Flush();
    public bool TryGetLandblock(uint id, out LandBlock file) => _inner.TryGetLandblock(id, out file);
    public bool TrySaveLandblock(LandBlock file, int iteration = 0) => _inner.TrySaveLandblock(file, iteration);
    public bool TryGet<T>(uint id, [MaybeNullWhen(false)] out T file) where T : class, IDatRecord, new() =>
        _inner.TryGet(id, out file);
    public bool TrySave<T>(T file, int? iteration = 0) where T : class, IDatRecord, new() =>
        _inner.TrySave(file, iteration);
    public IEnumerable<uint> GetAllIdsOfType<T>() where T : class, IDatRecord, new() =>
        _inner.GetAllIdsOfType<T>();
    public IDatReaderWriter Dats => this;

    public bool HasFile(uint id) => _inner.ContainsFile(Archive, id);

    public bool TryGetFileBytes(uint id, out byte[]? bytes, bool autoDecompress = false) {
        _ = autoDecompress;
        return _inner.TryGetFileBytes(Archive, id, out bytes);
    }

    public bool TryWriteFileBytes(uint id, byte[] bytes, int length, int iteration) {
        return DatByteAccess.Write(_inner, Archive, id, bytes, length, iteration);
    }

    public bool TryWriteFileBytes(uint id, byte[] bytes, int length, DatBTreeFile? template) {
        if (template != null && Retail is { } reader) {
            if ((uint)length > (uint)bytes.Length) return false;
            return reader.TryWriteWithTemplate(Archive, id, length == bytes.Length ? bytes : bytes[..length], template);
        }
        int iteration = template?.Iteration ?? CurrentIteration;
        return TryWriteFileBytes(id, bytes, length, iteration);
    }

    public bool TryWriteFile<T>(T file, int iteration) where T : class, IDatRecord, new() =>
        _inner.TrySave(file, iteration);

    public bool TryWriteFile<T>(T file, DatBTreeFile? template) where T : class, IDatRecord, new() =>
        template != null && Retail is { } reader
            ? reader.TrySaveWithTemplate(file, template)
            : _inner.TrySave(file, template?.Iteration ?? CurrentIteration);

    public void Dispose() { }
}

public sealed class DatIterationInfo {
    private readonly DatArchiveSession _session;
    public DatIterationInfo(DatArchiveSession session) => _session = session;
    public int CurrentIteration => _session.CurrentIteration;
}

internal readonly record struct DatRecordTemplate(ushort Version, ushort? Flags, uint? Date);

/// <summary>Snapshot of one catalog row. Offset and size describe the source, never the write target.</summary>
public sealed class DatBTreeFile {
    public uint Id { get; set; }
    public int Iteration { get; set; }
    public ushort Version { get; set; }
    public ushort? Flags { get; set; }
    public uint? Date { get; set; }
    public uint Offset { get; set; }
    public uint Size { get; set; }
}

public sealed class DatCatalogTree : IEnumerable<DatBTreeFile> {
    private readonly DatArchiveSession _session;

    public DatCatalogTree(DatArchiveSession session) => _session = session;

    public bool HasFile(uint id) => _session.HasFile(id);

    private static DatBTreeFile Row(uint id, int iteration, IReadOnlyDictionary<uint, LegacyDatFileEntry>? entries) {
        if (entries == null) return new DatBTreeFile { Id = id, Iteration = iteration };
        if (!entries.TryGetValue(id, out var entry))
            throw new InvalidDataException($"Native record 0x{id:X8} is missing from the physical catalog.");
        return new DatBTreeFile {
            Id = id, Version = entry.Version, Iteration = entry.Iteration, Flags = entry.Flags,
            Date = entry.Date, Offset = entry.Offset, Size = entry.Size
        };
    }

    public bool TryGetFile(uint id, out DatBTreeFile file) {
        if (!_session.HasFile(id)) {
            file = null!;
            return false;
        }

        var entries = _session.Retail?.ReadCatalog(_session.Archive, id);
        file = Row(id, entries == null ? _session.CurrentIteration : 0, entries);
        return true;
    }

    public bool TryDelete(uint id, out DatBTreeFile file) {
        if (!TryGetFile(id, out file)) {
            return false;
        }

        LegacyDatCatalogEntryReplacer.RemoveExistingEntry(_session, _session.Archive, id);
        return true;
    }

    public IEnumerator<DatBTreeFile> GetEnumerator() {
        var ids = _session.ListFileIds(_session.Archive);
        if (ids.Length == 0) yield break;
        var entries = _session.Retail?.ReadCatalog(_session.Archive);
        int iteration = entries == null ? _session.CurrentIteration : 0;
        foreach (uint id in ids) {
            yield return Row(id, iteration, entries);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public static class DatArchiveViews {
    public static DatArchiveSession Portal(this IDatReaderWriter dats) => new(dats, DatArchive.Portal);
    public static DatArchiveSession Cell(this IDatReaderWriter dats) => new(dats, DatArchive.Cell);
    public static DatArchiveSession Local(this IDatReaderWriter dats) => new(dats, DatArchive.Local);
    public static DatArchiveSession HighRes(this IDatReaderWriter dats) => new(dats, DatArchive.Highres);

    public static DatArchiveSession Catalog(this IDatReaderWriter dats) =>
        dats as DatArchiveSession ?? dats.Portal();

    public static DatArchive ArchiveFromDatFileName(string datFileName) => DatCatalog.ArchiveFromFileName(datFileName);
}

internal static class DatFlagExtensions {
    public static bool HasFlag(this int value, EmitterType flag) => (value & (int)flag) != 0;
    public static bool HasFlag(this ushort value, PortalFlags flag) => (value & (ushort)flag) != 0;
}
