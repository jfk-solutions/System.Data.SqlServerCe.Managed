using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record ForeignKeyDefinition(string? Name, List<string> Columns, string Parent,
    List<string> Targets, bool Cascade);

internal sealed partial class Sdf
{
    static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    void AddForeignKey(string table, List<Column> columns, ForeignKeyDefinition key, ref int objectId)
    {
        bool self = Same(table, key.Parent);
        if (self && key.Cascade) throw new NotSupportedException("Self-referencing cascades are not supported.");
        if (key.Columns.Count != key.Targets.Count || key.Columns.Count is < 1 or > 16)
            throw new ArgumentException("Foreign key column count mismatch.");
        string name = key.Name ?? $"FK__{table}__{++objectId:X16}";
        if (name.Length > 128 || catalog.Any(r => Short(r, 15) == 8 && Same(Name(r, 1), name)))
            throw new ArgumentException("Invalid or duplicate constraint name.");

        // The new table root is not published yet, so resolve a self reference
        // from the key descriptors just added to the private catalog.
        var parent = self ? new Heap(columns.ToArray(), [], null) : Table(key.Parent, true);
        if (self)
            parent.Indexes = catalog.Where(r => Short(r, 15) == 2 && Same(Name(r, 0), table))
                .Select(r => ReadIndex(r, parent.Columns)).ToArray();
        var target = key.Targets.Select(parent.Index).ToArray();
        var index = parent.Indexes.FirstOrDefault(ix => ix.Unique &&
            ix.Parts.Select(p => p.Ordinal).SequenceEqual(target)) ??
            throw new ArgumentException("The referenced columns require a unique key.");
        var record = CatalogRecord(table, name);
        int start = record.Length;
        int parentAt = start + index.Name.Length + 1;
        int parts = parentAt + index.Table.Length + 1;
        Array.Resize(ref record, parts + 20 * target.Length);
        record[8] = 128;
        record[9] = record[10] = 255;
        record[11] = 191;
        record[12] = 224;
        record[15] = 8;
        WriteInt64BigEndian(record.AsSpan(17), objectId + 2);
        record[25] = record[26] = 255;
        record[61] = 2;
        record[65] = key.Cascade ? (byte)1 : (byte)0;
        record[86] |= 128;
        WriteUInt16LittleEndian(record.AsSpan(87), (ushort)(0x8000 | (parentAt - 93)));
        WriteUInt16LittleEndian(record.AsSpan(89), (ushort)(parts - 93));
        WriteUInt16LittleEndian(record.AsSpan(91), (ushort)(record.Length - 93));
        Encoding.ASCII.GetBytes(index.Name, record.AsSpan(start));
        Encoding.ASCII.GetBytes(index.Table, record.AsSpan(parentAt));
        for (int i = 0; i < target.Length; i++)
        {
            int id = columns.FindIndex(c => Same(c.Name, key.Columns[i]));
            if (id < 0 || columns[id].Code != parent.Columns[target[i]].Code)
                throw new ArgumentException("Foreign key type mismatch.");
            int offset = parts + 20 * i;
            WriteInt32LittleEndian(record.AsSpan(offset), id | (int)columns[id].Code << 14);
            WriteInt32LittleEndian(record.AsSpan(offset + 8), 0x30001);
        }
        catalog.Add(record);
        objectId += 3;
    }

    static SqlCeException ReferenceError(string constraint, bool parent)
    {
        string message = parent
            ? "The primary key value cannot be deleted because references to this key still exist."
            : "A foreign key value cannot be inserted because a corresponding primary key value does not exist.";
        return new SqlCeException(new SqlCeError(parent ? 25025 : 25026, -2147217873,
            $"{message} [ Foreign key constraint name = {constraint} ]", [constraint, "", ""]));
    }

    static string? ReferenceKey(Heap heap, int[] columns, byte[] row)
    {
        var values = heap.Decode(row);
        if (columns.Any(i => values[i] == DBNull.Value)) return null;
        return Convert.ToHexString(columns.SelectMany(i => KeyPart(values[i], heap.Columns[i])).ToArray());
    }

    // Validate related tables on the private statement image. Recursive changes
    // are published together with the initiating statement or discarded together.
    void CheckReferences(string changed, bool deleting, HashSet<string> path)
    {
        if (!path.Add(changed)) throw new NotSupportedException("Cyclic cascading foreign keys.");
        foreach (var fk in catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) == 2))
        {
            string childName = Name(fk, 0), parentName = Name(fk, 7);
            bool parentChanged = Same(changed, parentName);
            if (!parentChanged && !Same(changed, childName)) continue;
            if (Int(fk, 65) is not (0 or 1) || Int(fk, 69) != 0 || (Same(childName, parentName) && Int(fk, 65) != 0))
                throw new NotSupportedException("Unsupported referential action.");
            var parent = Table(parentName, true);
            var child = Same(childName, parentName) ? parent : Table(childName, true);
            var index = parent.Indexes.Single(ix => ix.Unique && Same(ix.Name, Name(fk, 6)));
            var target = index.Parts.Select(p => p.Ordinal).ToArray();
            int parts = 93 + (Short(fk, 89) & 32767);
            if (parts + target.Length * 20 != fk.Length)
                throw new InvalidDataException("Foreign key descriptor length mismatch.");
            var source = Enumerable.Range(0, target.Length).Select(i => Int(fk, parts + i * 20) & 4095).ToArray();
            var valid = parent.Rows.Select(r => ReferenceKey(parent, target, r)).ToHashSet();
            var removed = new HashSet<int>();
            for (int i = 0; i < child.Rows.Count; i++)
            {
                var key = ReferenceKey(child, source, child.Rows[i]);
                if (key == null || valid.Contains(key)) continue;
                if (!parentChanged || !deleting || Int(fk, 65) != 1)
                    throw ReferenceError(Name(fk, 1), parentChanged && (deleting || child != parent));
                removed.Add(i);
            }
            if (removed.Count == 0) continue;
            DeleteRows(child, removed);
            Save(child, true, path);
        }
        path.Remove(changed);
    }
}
