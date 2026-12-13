using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record IndexPart(int Ordinal, bool Descending);
internal sealed record TableIndex(string Table, string Name, int Page, bool Unique, bool Primary, IndexPart[] Parts);

internal sealed partial class Sdf
{
    TableIndex ReadIndex(byte[] row, Column[] columns)
    {
        int start = 93 + (Short(row, 79) & 32767);
        int end = 93 + (Short(row, 81) & 32767);
        if (start >= end || end > row.Length || (end - start) % 20 != 0)
            throw new InvalidDataException("Invalid index descriptor.");
        var parts = new List<IndexPart>();
        for (int i = start; i < end; i += 20)
        {
            int descriptor = Int(row, i);
            int ordinal = descriptor & 0xfff;
            if (ordinal >= columns.Length || descriptor >> 14 != (int)columns[ordinal].Code)
                throw new NotSupportedException("Unsupported index column.");
            parts.Add(new(ordinal, (descriptor & 4096) != 0));
        }
        int page = Int(row, 55);
        if (!pages.TryGetValue(page, out var leaf) || Int(leaf, 4) >> 20 != 6 ||
            Int(leaf, 16) != 0 || Int(leaf, 20) != 0 || Short(row, 59) > 1)
            throw new NotSupportedException("Writing this index requires a different tree or null policy.");
        return new(Name(row, 0), Name(row, 1), page, (row[13] & 128) != 0, (row[14] & 1) != 0, parts.ToArray());
    }

    static byte[] KeyPart(object value, Column column)
    {
        if (value is DBNull) return [5];
        if (value is string text) return CatalogSortKey(text);
        if (value is bool bit) return [bit ? (byte)0x65 : (byte)0x25];
        if (value is byte b) return [0x45, b];
        if (column.Code is not (CeType.Int or CeType.SmallInt or CeType.BigInt or CeType.Money or CeType.DateTime))
            throw new NotSupportedException($"Unsupported index type {column.Code}.");
        byte[] part = new byte[1 + column.Size];
        part[0] = 0x45;
        column.Encode(part.AsSpan(1), value);
        part.AsSpan(1).Reverse();
        part[1] ^= 128;
        return part;
    }

    void RebuildIndexes(Heap heap, List<int> pointers)
    {
        foreach (var index in heap.Indexes)
        {
            var entries = new List<(int Pointer, byte[] Key)>();
            for (int i = 0; i < heap.Rows.Count; i++)
            {
                var values = heap.Decode(heap.Rows[i]);
                var key = new List<byte>();
                foreach (var part in index.Parts)
                {
                    var bytes = KeyPart(values[part.Ordinal], heap.Columns[part.Ordinal]);
                    if (part.Descending)
                        for (int j = 0; j < bytes.Length; j++) bytes[j] ^= 255;
                    key.AddRange(bytes);
                }
                entries.Add((pointers[i], key.ToArray()));
            }
            var leaf = pages[index.Page];
            WriteEntries(leaf, entries, index);
            Store(leaf);
        }
    }

    static void WriteEntries(byte[] index, List<(int Pointer, byte[] Key)> entries, TableIndex? definition)
    {
        entries.Sort((x, y) =>
        {
            int comparison = x.Key.AsSpan().SequenceCompareTo(y.Key);
            return comparison != 0 ? comparison : ((uint)x.Pointer).CompareTo((uint)y.Pointer);
        });
        Array.Clear(index, 24, Size - 24);
        WriteInt32LittleEndian(index.AsSpan(24), entries.Count);
        int cursor = 32, slot = Size - 2;
        byte[]? previous = null;
        foreach (var entry in entries)
        {
            if (definition is { Unique: true } && previous != null && previous.AsSpan().SequenceEqual(entry.Key))
                throw SqlCeException.Duplicate(definition.Table, definition.Name);
            previous = entry.Key;
            slot -= 2;
            if (cursor + 4 + entry.Key.Length > Size - 2 * (entries.Count + 1))
                throw new NotSupportedException("Index requires a split.");
            WriteInt32LittleEndian(index.AsSpan(cursor), entry.Pointer);
            entry.Key.CopyTo(index, cursor + 4);
            cursor += 4 + entry.Key.Length;
            WriteUInt16LittleEndian(index.AsSpan(slot), (ushort)((cursor - 32) << 4));
        }
    }
}
