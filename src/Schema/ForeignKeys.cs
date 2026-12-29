using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal enum ReferenceAction { NoAction, Cascade, SetNull, SetDefault }

internal sealed record ForeignKeyDefinition(string? Name, List<string> Columns, string Parent,
    List<string> Targets, ReferenceAction Delete, ReferenceAction Update);

internal sealed partial class Sdf
{
    static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    void AddForeignKey(string table, List<Column> columns, ForeignKeyDefinition key, ref int objectId)
    {
        bool self = Same(table, key.Parent);
        if (key.Columns.Count != key.Targets.Count || key.Columns.Count is < 1 or > 16)
            throw new ArgumentException("Foreign key column count mismatch.");
        string name = key.Name ?? $"FK__{table}__{++objectId:X16}";
        if (name.Length > 128 || catalog.Any(r => Short(r, 15) == 8 && Same(Name(r, 0), table) && Same(Name(r, 1), name)))
            throw new ArgumentException("Invalid or duplicate constraint name.");

        if (self && (key.Delete != ReferenceAction.NoAction || key.Update != ReferenceAction.NoAction))
            throw new SqlCeException(new SqlCeError(25553, -2147467259,
                "A foreign key constraint that has an UPDATE or a DELETE CASCADE rule, and self-references " +
                $"a column in the same table, is not allowed. [ Constraint name = {name} ]", [name, "", ""]));

        // The new table root is not published yet, so resolve a self reference
        // from the key descriptors just added to the private catalog.
        var parent = self ? new Heap(columns.ToArray(), [], null) : Table(key.Parent, true);
        if (self)
            parent.Indexes = catalog.Where(r => Short(r, 15) == 2 && Same(Name(r, 0), table))
                .Select(r => ReadIndex(r, parent.Columns)).ToArray();
        var target = key.Targets.Select(parent.Index).ToArray();
        var index = parent.Indexes.FirstOrDefault(ix => ix.Unique &&
            ix.Parts.Select(p => p.Ordinal).SequenceEqual(target)) ??
            throw new SqlCeException(new SqlCeError(28599, -2147467259,
                $"The referenced table must have a primary or candidate key. [ FK Name = {name} ]", [name, "", ""]));
        var record = CatalogRecord(table, name);
        AppendCatalogText(ref record, 6, index.Name);
        AppendCatalogText(ref record, 7, index.Table);
        int parts = record.Length;
        Array.Resize(ref record, parts + 20 * target.Length);
        record[8] = 128;
        record[9] = record[10] = 255;
        record[11] = 191;
        record[12] = 224;
        record[15] = 8;
        WriteInt64BigEndian(record.AsSpan(17), objectId + 2);
        record[25] = record[26] = 255;
        record[61] = 2;
        record[65] = (byte)key.Delete;
        record[69] = (byte)key.Update;
        WriteUInt16LittleEndian(record.AsSpan(91), (ushort)(record.Length - 93));
        for (int i = 0; i < target.Length; i++)
        {
            int id = columns.FindIndex(c => Same(c.Name, key.Columns[i]));
            var referenced = parent.Columns[target[i]];
            if (id < 0 || columns[id].Code != referenced.Code || columns[id].Size != referenced.Size ||
                referenced.Code == CeType.Numeric &&
                (columns[id].Precision != referenced.Precision || columns[id].Scale != referenced.Scale))
                throw new SqlCeException(new SqlCeError(25084, -2147467259,
                    "The data types of the columns in the relationship do not match.", ["", "", ""]));
            int offset = parts + 20 * i;
            WriteInt32LittleEndian(record.AsSpan(offset), id | (int)columns[id].Code << 14);
            WriteInt32LittleEndian(record.AsSpan(offset + 8), IndexComparisonFlags);
        }
        // A single statement may reach a dependent table through only one path.
        foreach (bool delete in new[] { false, true })
        {
            if ((delete ? key.Delete : key.Update) == ReferenceAction.NoAction) continue;
            foreach (var root in catalog.Where(r => Short(r, 15) == 1))
            {
                string origin = Name(root, 1);
                var affected = CascadeTargets(origin, delete);
                if (affected.Contains(key.Parent) && affected.Contains(table))
                    throw new SqlCeException(new SqlCeError(25083, -2147467259,
                        "The referential relationship will result in a cyclical reference that is not allowed. " +
                        $"[ Constraint name = {name} ]", [name, "", ""]));
            }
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

    static string? ReferenceKey(Heap heap, TableIndex index, int[] columns, byte[] row)
    {
        var values = heap.DecodeKeys(row, columns);
        if (columns.Any(i => values[i] == DBNull.Value)) return null;
        return Convert.ToHexString(IndexBytes(index, heap.Columns, values, columns));
    }

    // Capture original keys before Save repacks pages or releases old LOBs.
    // Updates preserve row order until the entire statement is published.
    Dictionary<string, Dictionary<string, int>> UpdatedKeys(Heap updated)
    {
        var changes = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        Heap? before = null;
        foreach (var fk in catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) == 2 &&
                     Int(r, 69) != 0 && Same(Name(r, 7), updated.Name!)))
        {
            string key = Name(fk, 6);
            if (changes.ContainsKey(key)) continue;
            before ??= Table(updated.Name!, false);
            if (before.Rows.Count != updated.Rows.Count) throw new InvalidDataException("Update changed the row count.");
            var index = updated.Indexes.Single(i => i.Unique && Same(i.Name, key));
            var columns = index.Parts.Select(p => p.Ordinal).ToArray();
            var map = changes[key] = new();
            for (int i = 0; i < before.Rows.Count; i++)
            {
                if (before.Rows[i].AsSpan().SequenceEqual(updated.Rows[i])) continue;
                string? old = ReferenceKey(before, index, columns, before.Rows[i]);
                if (old != null && old != ReferenceKey(updated, index, columns, updated.Rows[i])) map.Add(old, i);
            }
        }
        return changes;
    }

    // Validate related tables on the private statement image. Recursive changes
    // are published together with the initiating statement or discarded together.
    void CheckReferences(string changed, bool deleting, HashSet<string> path,
        Dictionary<string, Dictionary<string, int>>? changes = null)
    {
        if (!path.Add(changed)) throw new NotSupportedException("Cyclic cascading foreign keys.");
        var references = catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) == 2);
        // Check a parent's NO ACTION constraints before recursively saving
        // children. A veto is a parent error (25025), while an invalid new
        // child key such as a missing SET DEFAULT target is still 25026.
        if (changes is { Count: > 0 })
            references = references.OrderByDescending(r => Int(r, 69) == 0 && Same(Name(r, 7), changed));
        foreach (var fk in references)
        {
            string childName = Name(fk, 0), parentName = Name(fk, 7);
            bool parentChanged = Same(changed, parentName);
            if (!parentChanged && !Same(changed, childName)) continue;
            var action = (ReferenceAction)Int(fk, deleting ? 65 : 69);
            if (!Enum.IsDefined(action)) throw new NotSupportedException("Unsupported referential action.");
            var parent = Table(parentName, true);
            var child = Same(childName, parentName) ? parent : Table(childName, true);
            var index = parent.Indexes.Single(ix => ix.Unique && Same(ix.Name, Name(fk, 6)));
            var target = index.Parts.Select(p => p.Ordinal).ToArray();
            int parts = 93 + (Short(fk, 89) & 32767);
            if (parts + target.Length * 20 != fk.Length)
                throw new InvalidDataException("Foreign key descriptor length mismatch.");
            var source = Enumerable.Range(0, target.Length).Select(i => Int(fk, parts + i * 20) & 4095).ToArray();
            var valid = parent.Rows.Select(r => ReferenceKey(parent, index, target, r)).ToHashSet();
            var removed = new HashSet<int>();
            bool updated = false;
            var replacements = parentChanged ? changes?.GetValueOrDefault(index.Name) : null;
            for (int i = 0; i < child.Rows.Count; i++)
            {
                var key = ReferenceKey(child, index, source, child.Rows[i]);
                if (key == null) continue;
                int replacement = -1;
                bool moved = replacements != null && replacements.TryGetValue(key, out replacement);
                if (!moved && valid.Contains(key)) continue;
                if (!parentChanged || action == ReferenceAction.NoAction || (!deleting && !moved))
                    throw ReferenceError(Name(fk, 1), parentChanged && (deleting || child != parent));
                if (deleting && action == ReferenceAction.Cascade)
                {
                    removed.Add(i);
                    continue;
                }
                var values = child.Decode(child.Rows[i]);
                var before = child.LongValues == null ? null : (object[])values.Clone();
                var parentValues = action == ReferenceAction.Cascade ? parent.Decode(parent.Rows[replacement]) : null;
                for (int j = 0; j < source.Length; j++)
                {
                    var column = child.Columns[source[j]];
                    object value = action switch
                    {
                        ReferenceAction.Cascade => parentValues![target[j]],
                        ReferenceAction.SetDefault => Statement.DefaultValue(column),
                        ReferenceAction.SetNull => DBNull.Value,
                        _ => throw new InvalidDataException("Unexpected foreign key action.")
                    };
                    if (value is DBNull && !column.Nullable)
                        throw new SqlCeException(new SqlCeError(25005, -2147467259,
                            $"The column cannot contain null values. [ Column name = {column.Name},Table name = {childName} ]",
                            [column.Name, childName, ""]));
                    values[source[j]] = value;
                }
                Stamp(child, values, false);
                ReplaceRow(child, i, child.Encode(values, child.Rows[i], before));
                updated = true;
            }
            if (removed.Count > 0) DeleteRows(child, removed);
            if (updated || removed.Count > 0) Save(child, removed.Count > 0, path, updating: updated);
        }
        path.Remove(changed);
    }
}
