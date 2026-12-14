using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal void DropColumn(string name, string column)
    {
        ValidateCatalog();
        var old = Table(name, true);
        if (Tracking(name) != null)
            throw new SqlCeException(new SqlCeError(28605, -2147467259,
                $"Disable tracking before running DDL operations. [ Table name = {name} ]", [name, "", ""]));
        int ordinal = Array.FindIndex(old.Columns, c => Same(c.Name, column));
        if (ordinal < 0)
            throw new SqlCeException(new SqlCeError(0, -2147217903, $"Invalid column ID. [ {column} ]", ["", column, ""]));
        if (old.Columns.Length == 1)
            throw new SqlCeException(new SqlCeError(25073, -2147467259,
                "Tables must contain at least one column.", ["", "", ""]));
        RemoveColumns(name, old, ordinal, 1);
    }

    // Column IDs and identity counters survive removal. Ordinals in keys
    // and offsets in the three independent row sections must move together.
    void RemoveColumns(string name, Heap old, int first, int count)
    {
        int bits = 0, variables = 0, bytes = 0;
        var columns = new Column[old.Columns.Length - count];
        for (int i = 0; i < columns.Length; i++)
        {
            var c = old.Columns[i < first ? i : i + count];
            columns[i] = c with { Position = c.Bit ? bits++ : c.Variable ? variables++ : bytes };
            if (!c.Bit && !c.Variable) bytes += c.Size;
        }
        var objects = catalog.Where(r => Short(r, 15) != 1 && Same(Name(r, 0), name)).ToArray();
        foreach (var r in objects)
        {
            int kind = Short(r, 15);
            if (kind == 4)
            {
                int ordinal = Short(r, 25);
                if (ordinal < first) continue;
                if (ordinal < first + count) { catalog.Remove(r); continue; }
                WriteUInt16LittleEndian(r.AsSpan(25), checked((ushort)(ordinal - count)));
                WriteUInt16LittleEndian(r.AsSpan(53), checked((ushort)columns[ordinal - count].Position));
            }
            else if (kind == 8 && Int(r, 61) == 3)
            {
                string field = Name(r, 9);
                if (Array.FindIndex(old.Columns, first, count, c => Same(c.Name, field)) >= 0) catalog.Remove(r);
            }
            else if (kind == 2 || kind == 8 && Int(r, 61) == 2)
            {
                int offset = kind == 2 ? 79 : 89;
                int start = 93 + (Short(r, offset) & 32767);
                int end = 93 + (Short(r, offset + 2) & 32767);
                if (end > r.Length || start >= end || (end - start) % 20 != 0)
                    throw new InvalidDataException("Invalid key descriptor.");
                for (int i = start; i < end; i += 20)
                {
                    int descriptor = Int(r, i);
                    int ordinal = descriptor & 4095;
                    if (ordinal < first) continue;
                    if (ordinal >= old.Columns.Length) throw new InvalidDataException("Invalid key ordinal.");
                    if (ordinal < first + count)
                    {
                        string column = old.Columns[ordinal].Name;
                        throw new SqlCeException(new SqlCeError(0, -2147217776,
                            $"A dependent index or constraint uses this column. [ {column} ]", [column, "", ""]));
                    }
                    WriteInt32LittleEndian(r.AsSpan(i), descriptor - count);
                }
            }
        }
        var reduced = new Heap(columns, [], old.Root)
        {
            Name = name, LongValues = old.LongValues,
            Indexes = objects.Where(r => Short(r, 15) == 2).Select(r => ReadIndex(r, columns)).ToArray()
        };
        foreach (var row in old.Rows)
            reduced.Rows.Add(reduced.RemoveFields(old, row, first, count));
        Save(reduced);
        SaveCatalog(Int(pages[0], 24));
    }
}
