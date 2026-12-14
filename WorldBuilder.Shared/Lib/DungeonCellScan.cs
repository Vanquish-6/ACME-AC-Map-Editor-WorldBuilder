using Acme.Dat;
using System.Diagnostics.CodeAnalysis;

namespace WorldBuilder.Shared.Lib;

/// <summary>
/// A single read-only pass over the base cell archive. A full dungeon catalog
/// visits hundreds of thousands of cells. Index their sectors once during this
/// pass, then decode each payload with the same Aeth-DAT codecs as the editor.
/// </summary>
public sealed class DungeonCellScan : IDisposable {
    private readonly IDatReaderWriter _source;
    private readonly LegacyDatDatabase? _index;

    public DungeonCellScan(IDatReaderWriter source) {
        _source = source;
        // Leave custom readers, legacy formats, and pending edits to their owner.
        if (source.GetType() != typeof(DefaultDatReaderWriter) || source.CanWrite ||
            source.Mode != DatProjectMode.Retail) return;
        try {
            var path = Path.Combine(source.DatDirectory, DatDirectoryLayout.RetailFileName(DatArchive.Cell));
            _index = LegacyDatDatabase.OpenRetailCatalog(path, isCell: true, id: null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) {
            Console.WriteLine($"[Dungeon] Unable to index cell archive, using project reader: {ex.Message}");
        }
    }

    public bool TryGet<T>(uint id, [MaybeNullWhen(false)] out T record) where T : class, IDatRecord, new() {
        if (_index != null && (typeof(T) == typeof(EnvCell) || typeof(T) == typeof(LandBlockInfo))) {
            if (!_index.TryReadFileBytes(id, out var bytes)) {
                record = null;
                return false;
            }
            return LegacyDatDecoders.TryDecode(bytes, out record);
        }
        return _source.TryGet(id, out record);
    }

    public void Dispose() => _index?.Dispose();
}
