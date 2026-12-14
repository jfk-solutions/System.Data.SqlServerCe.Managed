using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    static SqlCeException TrackedDdl(string name) => AlterError(28605,
        "Data Definition Language (DDL) operations are not allowed on this table, or on any system table or tracked user table. " +
        $" Disable tracking before you run DDL operations. [ Table name = {name} ]", name);

    (Heap Table, int Ordinal) ColumnForAlter(string name, string column, bool allowTracked = false)
    {
        ValidateCatalog();
        var old = Table(name, true);
        if (!allowTracked && Tracking(name) != null) throw TrackedDdl(name);
        int ordinal = Array.FindIndex(old.Columns, c => Same(c.Name, column));
        if (ordinal < 0)
            throw new SqlCeException(new SqlCeError(0, -2147217903, $"Invalid column ID. [ {column} ]", ["", column, ""]));
        return (old, ordinal);
    }

    internal void DropColumn(string name, string column)
    {
        var (old, ordinal) = ColumnForAlter(name, column);
        if (old.Columns.Length == 1)
            throw new SqlCeException(new SqlCeError(25073, -2147467259,
                "Tables must contain at least one column.", ["", "", ""]));
        RemoveColumns(name, old, ordinal, 1);
    }

    // Column IDs and identity counters survive removal. Ordinals in keys
    // and offsets in the three independent row sections must move together.
    void RemoveColumns(string name, Heap old, int first, int count)
    {
        Column[] columns = [.. old.Columns[..first], .. old.Columns[(first + count)..]];
        Heap.Layout(columns);
        var objects = catalog.Where(r => Short(r, 15) != 1 && Same(Name(r, 0), name)).ToArray();
        foreach (var r in objects)
        {
            int kind = Short(r, 15);
            if (kind == 4)
            {
                int ordinal = Short(r, 25);
                if (ordinal >= first && ordinal < first + count) { catalog.Remove(r); continue; }
                int next = ordinal < first ? ordinal : ordinal - count;
                WriteUInt16LittleEndian(r.AsSpan(25), checked((ushort)next));
                WriteUInt16LittleEndian(r.AsSpan(53), checked((ushort)columns[next].Position));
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
