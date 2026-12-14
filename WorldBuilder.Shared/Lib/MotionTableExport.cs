using System.Buffers.Binary;
using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

internal static class MotionTableExport {
    // Both DM and EOR archives store entries in their original bucket order.
    // The native encoder sorts map keys. Keep the source bytes on a no-op or
    // a default-style-only change, after ruling out edits to any other field.
    public static byte[] PreserveOrder(byte[] source, MotionTable edited, byte[] encoded) {
        if (source.Length < 8 || source.Length != encoded.Length
            || !DatNativeRecords.TryUnpack<MotionTable>(source, out var donor)
            || donor.Id != edited.Id) return encoded;
        donor.DefaultStyle = edited.DefaultStyle;
        if (!DatNativeRecords.Pack(donor).AsSpan().SequenceEqual(encoded)) return encoded;
        byte[] preserved = (byte[])source.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(preserved.AsSpan(4), edited.DefaultStyle);
        return preserved;
    }
}
