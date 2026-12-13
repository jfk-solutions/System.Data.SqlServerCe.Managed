using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record IndexPart(int Ordinal, bool Descending);
internal sealed record TableIndex(string Table, string Name, int Page, bool Unique, bool Primary, IndexPart[] Parts);

internal sealed partial class Sdf
{
    void AddKey(string table, List<Column> columns, KeyDefinition key, int ordinal, ref int objectId)
    {
        var prefix = key.Primary ? "PK" : "UQ";
        string name = key.Name ?? $"{prefix}__{table}__{++objectId:X16}";
        if (name.Length > 128 || catalog.Any(r => Short(r, 15) == 8 &&
            Name(r, 1).Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Invalid or duplicate constraint name.");
        if (key.Columns.Count is < 1 or > 16 ||
            key.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != key.Columns.Count)
            throw new ArgumentException("Invalid key column list.");

        var parts = new byte[20 * key.Columns.Count];
        var stats = new byte[68 + 8 * key.Columns.Count];
        WriteInt32LittleEndian(stats, stats.Length - 8);
        WriteInt16LittleEndian(stats.AsSpan(30), (short)key.Columns.Count);
        WriteInt32LittleEndian(stats.AsSpan(64), 1);
        for (int i = 0; i < key.Columns.Count; i++)
        {
            int id = columns.FindIndex(c => c.Name.Equals(key.Columns[i], StringComparison.OrdinalIgnoreCase));
            if (id < 0) throw new ArgumentException("Unknown key column.");
            var c = columns[id];
            WriteInt32LittleEndian(parts.AsSpan(20 * i), id | (int)c.Code << 14);
            WriteInt32LittleEndian(parts.AsSpan(20 * i + 8), 0x30001);
            WriteSingleLittleEndian(stats.AsSpan(72 + i * 8), 1f);
            if (i == 0)
            {
                int kind = c.Code switch
                {
                    CeType.Int => 0, CeType.TinyInt => 1, CeType.SmallInt => 2,
                    CeType.BigInt => 3, CeType.NVarChar => 7,
                    _ => throw new NotSupportedException($"Unsupported key type {c.Code}.")
                };
                WriteInt32LittleEndian(stats.AsSpan(52), kind);
                if (c.Variable) WriteInt32LittleEndian(stats.AsSpan(56), c.Size);
            }
        }

        var leaf = AllocatePage(6, 0);
        Store(leaf);
        var record = CatalogRecord(table, name);
        int start = record.Length;
        Array.Resize(ref record, start + parts.Length + stats.Length);
        record[8] = 128;
        record[9] = record[10] = record[12] = 255;
        record[11] = 192;
        record[13] = 128;
        record[14] = 1;
        record[15] = 2;
        WriteInt64BigEndian(record.AsSpan(17), objectId + 3);
        WriteUInt16LittleEndian(record.AsSpan(25), (ushort)ordinal);
        WriteInt32LittleEndian(record.AsSpan(55), Int(leaf, 4) & Mask);
        record[59] = key.Primary ? (byte)1 : (byte)0;
        parts.CopyTo(record, start);
        stats.CopyTo(record, start + parts.Length);
        WriteUInt16LittleEndian(record.AsSpan(81), (ushort)(start - 93 + parts.Length));
        for (int i = 83; i <= 91; i += 2)
            WriteUInt16LittleEndian(record.AsSpan(i), (ushort)(record.Length - 93));
        catalog.Add(record);

        var constraint = CatalogRecord(table, name);
        start = constraint.Length;
        Array.Resize(ref constraint, start + name.Length + 1);
        constraint[8] = 128;
        constraint[9] = constraint[10] = 255;
        constraint[11] = 63;
        constraint[12] = 243;
        constraint[15] = 8;
        WriteInt64BigEndian(constraint.AsSpan(17), objectId + 2);
        constraint[25] = constraint[26] = 255;
        constraint[61] = key.Primary ? (byte)0 : (byte)1;
        constraint.AsSpan(65, 8).Fill(255);
        constraint[84] |= 128;
        Encoding.ASCII.GetBytes(name, constraint.AsSpan(start));
        for (int i = 85; i <= 91; i += 2)
            WriteUInt16LittleEndian(constraint.AsSpan(i), (ushort)(constraint.Length - 93));
        catalog.Add(constraint);
        objectId += 4;
    }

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
        return new(Name(row, 0), Name(row, 1), page, (row[13] & 128) != 0, Short(row, 59) == 1, parts.ToArray());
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
