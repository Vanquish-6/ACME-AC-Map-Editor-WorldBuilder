using System.Text;
using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

// The EOR local archive uses a one-byte bucket index and compressed counts
// for the map and UTF-16 strings. ABI 2 expects a fixed-width hash header
// and aligned strings. Its decoder can treat text as an allocation size.
internal static class RetailStringTableCodec {
    private static readonly UnicodeEncoding Utf16 = new(false, false, throwOnInvalidBytes: true);

    public static StringTable Decode(byte[] bytes, uint expectedId) {
        using var reader = new BinaryReader(new MemoryStream(bytes, writable: false));
        var table = new StringTable {
            Id = reader.ReadUInt32(),
            Language = reader.ReadUInt32(),
            Buckets = reader.ReadByte(),
        };
        if (table.Id != expectedId || !DatRecordTable.StringTable.Matches(table.Id))
            throw new InvalidDataException($"Unexpected string table ID 0x{table.Id:X8}.");

        // Even an empty row has a key, data ID, two counts and a flag.
        int rows = CheckCount(reader, ReadCompressed(reader), 17);
        for (int i = 0; i < rows; i++) {
            uint key = reader.ReadUInt32();
            var row = new StringTableString { DataId = reader.ReadUInt32() };
            int strings = CheckCount(reader, reader.ReadUInt32(), 1);
            for (int j = 0; j < strings; j++) {
                int units = CheckCount(reader, ReadCompressed(reader), sizeof(char));
                row.Strings.Add(Utf16.GetString(reader.ReadBytes(units * sizeof(char))));
            }
            int variables = CheckCount(reader, reader.ReadUInt32(), sizeof(uint));
            for (int j = 0; j < variables; j++) row.Variables.Add(reader.ReadUInt32());
            row.IsVarNameTableWorthPacking = reader.ReadByte() switch {
                0 => false,
                1 => true,
                _ => throw new InvalidDataException("Invalid string table variable flag."),
            };
            if (!table.Entries.TryAdd(key, row))
                throw new InvalidDataException($"Duplicate string table key 0x{key:X8}.");
            table.EntryOrder.Add(key);
            table.EntriesEntries.Add(new() { Key = key, Value = row });
        }
        if (reader.BaseStream.Position != bytes.Length)
            throw new InvalidDataException("Unexpected bytes after the string table.");
        return table;
    }

    public static byte[] Encode(StringTable table) {
        if (!DatRecordTable.StringTable.Matches(table.Id))
            throw new InvalidDataException($"Invalid string table ID 0x{table.Id:X8}.");
        table.BeforeSerialize();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Utf16);
        writer.Write(table.Id);
        writer.Write(table.Language);
        writer.Write(checked((byte)table.Buckets));
        WriteCompressed(writer, table.EntriesEntries.Count);
        foreach (var entry in table.EntriesEntries) {
            var row = entry.Value;
            writer.Write(entry.Key);
            writer.Write(row.DataId);
            writer.Write(row.Strings.Count);
            foreach (string text in row.Strings) {
                WriteCompressed(writer, text.Length);
                writer.Write(text.AsSpan());
            }
            writer.Write(row.Variables.Count);
            foreach (uint variable in row.Variables) writer.Write(variable);
            writer.Write(row.IsVarNameTableWorthPacking);
        }
        return stream.ToArray();
    }

    private static int CheckCount(BinaryReader reader, uint count, int minSize) {
        long remaining = reader.BaseStream.Length - reader.BaseStream.Position;
        if (count > remaining / minSize)
            throw new InvalidDataException("String table count exceeds the remaining record size.");
        return (int)count;
    }

    // The long form has a big-endian prefix followed by a little-endian word.
    private static uint ReadCompressed(BinaryReader reader) {
        uint first = reader.ReadByte();
        if (first < 0x80) return first;
        uint high = ((first & 0x3F) << 8) | reader.ReadByte();
        return first < 0xC0 ? high : (high << 16) | reader.ReadUInt16();
    }

    internal static void WriteCompressed(BinaryWriter writer, int value) {
        if (value < 0x80) {
            writer.Write((byte)value);
        }
        else if (value < 0x4000) {
            writer.Write((byte)(0x80 | (value >> 8)));
            writer.Write((byte)value);
        }
        else if (value < 0x40000000) {
            writer.Write((byte)(0xC0 | (value >> 24)));
            writer.Write((byte)(value >> 16));
            writer.Write((ushort)value);
        }
        else throw new InvalidDataException("String table length cannot be represented.");
    }
}
