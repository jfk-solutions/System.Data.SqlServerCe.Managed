using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record KeyDefinition(string? Name, bool Primary, List<string> Columns,
    bool Unique = true, List<bool>? Descending = null, bool Constraint = true);

internal sealed partial class Sdf
{
    internal void CreateTable(string name, List<Column> columns, List<KeyDefinition> keys,
        List<ForeignKeyDefinition> references, bool system = false,
        Dictionary<string, string>? defaultNames = null)
    {
        if ((!system && name.StartsWith("__", StringComparison.Ordinal)) || name.Length is 0 or > 128 ||
            columns.Any(c => c.Name.Length is 0 or > 128) ||
            columns.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Count)
            throw new ArgumentException("Invalid or duplicate identifier.");
        if (catalog.Any(r => Short(r, 15) == 1 && Name(r, 1).Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Table already exists.");

        if (columns.Count == 0 || keys.Count(k => k.Primary) > 1)
            throw new ArgumentException("Expected columns and at most one primary key.");
        foreach (var key in keys.Where(k => k.Primary))
            foreach (var column in key.Columns)
            {
                int i = columns.FindIndex(c => c.Name.Equals(column, StringComparison.OrdinalIgnoreCase));
                if (i < 0) throw new ArgumentException("Unknown primary key column.");
                columns[i] = columns[i] with { Nullable = false };
            }

        Heap.ValidateLayout(columns);
        ValidateCatalog();
        var root = AllocatePage(3, 0);
        int objectId = Int(pages[0], 24);
        var table = CatalogRecord("__SysObjects", name);
        table[9] = 0xe0;
        table[10] = table[11] = table[12] = 0xff;
        if (system) table[13] |= 1;
        table[15] = 1;
        table[25] = table[26] = 0xff;
        WriteInt32LittleEndian(table.AsSpan(31), Int(root, 4) & Mask);
        catalog.Add(table);

        ValidateGeneratedColumns(name, columns);
        if (columns.Find(c => c.Identity != null) is { } generated)
            generated.Identity!.Initialize(root, generated.Code, generated.Name);
        AddColumns(name, columns, 0, ref objectId, system, defaultNames: defaultNames);
        for (int i = 0; i < keys.Count; i++)
            AddKey(name, columns, keys[i], i, ref objectId, system);
        WriteInt32LittleEndian(root.AsSpan(308), keys.Count);
        foreach (var reference in references)
            AddForeignKey(name, columns, reference, ref objectId);

        WriteInt64BigEndian(table.AsSpan(17), objectId);
        SaveCatalog(objectId);
    }

    static bool IsRowGuid(byte[] descriptor) =>
        (CeType)Short(descriptor, 45) == CeType.UniqueIdentifier && Short(descriptor, 51) == 1;

    static void ValidateGeneratedColumns(string name, List<Column> columns)
    {
        bool hasVersion = false;
        foreach (var column in columns.Where(c => c.Code == CeType.RowVersion))
        {
            if (hasVersion)
                throw AlterError(25064, "Another column of same special column type found.  ROWGUID, IDENTITY, rowversion are special column types.  " +
                    $"For each special column type, there can be only column of that type. [ Object name = {column.Name} ]", column.Name);
            if (column.Default != null)
                throw AlterError(25625, $"Defaults cannot be created on row version columns. [ Name of table = {name},Name of column = {column.Name} ]",
                    name, column.Name);
            hasVersion = true;
        }
        if (columns.Count(c => c.Identity != null) > 1)
            throw AlterError(25550, "Too many identity columns are specified for the table. Only one identity column for each table is allowed.");
        if (columns.Find(c => c.Identity != null && c.Default != null) is { } invalid)
            throw AlterError(25554, $"Defaults cannot be created on identity columns. [ Name of table = {name},Name of column = {invalid.Name} ]",
                name, invalid.Name);
    }

    internal void AppendColumns(string name, List<Column> additions, bool system = false,
        KeyDefinition? primary = null, HashSet<string>? explicitNulls = null, Action<long>? generated = null)
    {
        ValidateCatalog();
        var table = catalog.Single(r => Short(r, 15) == 1 && Same(Name(r, 1), name));
        name = Name(table, 1);
        if (primary != null && Tracking(name)?.Type == TrackingKeyType.PrimaryKey)
            throw TrackedDdl(name);
        var original = Table(name, true);
        var columns = original.Columns.ToList();
        int bits = columns.Count(c => c.Bit);
        int variables = columns.Count(c => c.Variable);
        int bytes = columns.Where(c => !c.Bit && !c.Variable).Sum(c => c.Size);
        for (int i = 0; i < additions.Count; i++)
        {
            var column = additions[i];
            if (column.Name.Length is 0 or > 128 || columns.Any(c => Same(c.Name, column.Name)))
                throw new ArgumentException("Invalid or duplicate column name.");
            bool key = primary?.Columns.Any(k => Same(k, column.Name)) == true;
            if (key && explicitNulls?.Contains(column.Name) == true)
                throw AlterError(25072, $"Primary keys cannot be created on columns that support null values. [ Column name = {column.Name} ]",
                    column.Name);
            if (key) additions[i] = column = column with { Nullable = false };
            if (!column.Nullable && column.Default == null && column.Identity == null && column.Code != CeType.RowVersion)
            {
                if (key && original.Rows.Count != 0) throw AlterError(25022, "Null values are not allowed in indexes.");
                throw AlterError(25582, "Alter table only allows columns to be added which can contain null values. " +
                    "The column cannot be added to the table because it does not allow null values.");
            }
            int position = column.Bit ? bits : column.Variable ? variables : bytes;
            columns.Add(column with { Position = position + column.Position });
        }
        ValidateGeneratedColumns(name, columns);
        Heap.ValidateLayout(columns);
        int addedIdentity = additions.FindIndex(c => c.Identity != null);
        int ordinal = original.Columns.Length + addedIdentity;
        IdentityCounter counter = default;
        if (addedIdentity >= 0)
        {
            var column = columns[ordinal];
            column.Identity!.Initialize(original.Root!, column.Code, column.Name);
            counter = IdentityCounter.Read(original.Root!, column.Code);
        }

        var expanded = new Heap(columns.ToArray(), [], original.Root)
        {
            Name = name,
            Indexes = original.Indexes,
            LongValues = original.LongValues
        };
        // ALTER uses the current counter for its first descriptor. CREATE
        // reserves that value for the table itself. Each backfilled version
        // consumes a number before the next descriptor is assigned.
        int objectId = checked(Int(pages[0], 24) - 1);
        int nextVersion = AddColumns(name, columns, original.Columns.Length, ref objectId, system, original.Rows.Count);
        int versionOrdinal = expanded.RowVersionOrdinal;
        bool fill = additions.Any(c => c.Default != null || c.RowGuid);
        foreach (var row in original.Rows)
        {
            object? value = null;
            if (addedIdentity >= 0)
            {
                long current = counter.Value;
                counter = counter.Advance(columns[ordinal].Identity!.Increment);
                generated?.Invoke(current);
                value = counter.Type == CeType.Int ? (object)(int)current : current;
            }
            byte[]? version = null;
            if (versionOrdinal >= original.Columns.Length)
            {
                version = new byte[8];
                WriteInt64BigEndian(version, nextVersion++);
            }
            if (fill)
            {
                object[] values = [.. original.DecodeStorage(row), .. additions.Select(Statement.DefaultValue)];
                if (value != null) values[ordinal] = value;
                if (version != null) values[versionOrdinal] = version;
                for (int i = original.Columns.Length; i < columns.Count; i++)
                    if (values[i] is DBNull && !columns[i].Nullable)
                        throw AlterError(25005, $"The column cannot contain null values. [ Column name = {columns[i].Name},Table name = {name} ]",
                            columns[i].Name, name);
                expanded.Rows.Add(expanded.Encode(values));
            }
            else
            {
                var record = expanded.Expand(original, row);
                if (value != null) expanded.SetAddedFixedValue(record, ordinal, value);
                if (version != null) expanded.SetAddedFixedValue(record, versionOrdinal, version);
                expanded.Rows.Add(record);
            }
        }
        if (addedIdentity >= 0) counter.Write(original.Root!);

        Save(expanded);
        SaveCatalog(objectId);
    }

    int AddColumns(string name, List<Column> columns, int start, ref int objectId, bool system, int existingRows = 0,
        Dictionary<string, string>? defaultNames = null)
    {
        int firstVersion = 0;
        // Column IDs survive ordinal changes. Reuse holes left by DROP COLUMN.
        var ids = catalog.Where(r => Short(r, 15) == 4 && Same(Name(r, 0), name))
            .Select(r => Short(r, 29)).ToHashSet();
        int columnId = 0;
        for (int i = start; i < columns.Count; i++)
        {
            var c = columns[i];
            var r = CatalogRecord(name, c.Name);
            r[8] = 0x80;
            r[9] = 0x1f;
            r[10] = 0x40;
            r[11] = r[12] = 0xff;
            r[13] = 0x20;
            if (system || c.SystemColumn) r[13] |= 1;
            r[15] = 4;
            WriteInt64BigEndian(r.AsSpan(17), checked(objectId + 1));
            objectId = checked(objectId + 2);
            if (c.Code == CeType.RowVersion)
            {
                firstVersion = objectId;
                objectId = checked(objectId + existingRows);
            }
            WriteUInt16LittleEndian(r.AsSpan(25), (ushort)i);
            do { columnId++; } while (ids.Contains(columnId));
            WriteUInt16LittleEndian(r.AsSpan(29), checked((ushort)columnId));
            SetColumnType(r, c);
            if (c.Default != null)
                AddDefault(name, c, ref r, ref objectId, validate: defaultNames == null,
                    constraintName: defaultNames?.GetValueOrDefault(c.Name));
            catalog.Add(r);
        }
        return firstVersion;
    }

    static void SetColumnType(byte[] r, Column c)
    {
        r[13] = (byte)((r[13] & ~24) | (c.Nullable ? 16 : 0) | (c.Variable ? 0 : 8));
        r[27] = c.Code switch
        {
            CeType.SmallInt or CeType.TinyInt => 2,
            CeType.Int or CeType.Money => 3,
            CeType.Real or CeType.Float or CeType.Numeric => 5,
            CeType.Bit => 11,
            CeType.NChar or CeType.NVarChar => 31,
            CeType.DateTime => 64,
            CeType.RowVersion or CeType.Binary or CeType.VarBinary => 65,
            CeType.Image or CeType.NText => 100,
            CeType.UniqueIdentifier => 101,
            CeType.BigInt => 104,
            _ => throw new NotSupportedException()
        };
        r[45] = (byte)c.Code;
        WriteUInt16LittleEndian(r.AsSpan(47), (ushort)c.Size);
        r[49] = c.Precision;
        r[50] = c.Scale;
        if (c.Code == CeType.RowVersion)
        {
            r[13] &= 0xdf;
            WriteUInt16LittleEndian(r.AsSpan(51), 2);
        }
        else if (c.Identity == null) WriteUInt16LittleEndian(r.AsSpan(51), c.RowGuid ? (ushort)1 : (ushort)1000);
        else r[13] = 8;
        WriteUInt16LittleEndian(r.AsSpan(53), checked((ushort)c.Position));
    }

    internal void DropTable(string name)
    {
        ValidateCatalog();
        if (!Same(name, ObjectTable) && Definitions().Any(d => d.Kind == "TRIGGER" && Same(d.Target, name)))
            throw new InvalidOperationException("Drop the triggers on this table before dropping it.");
        if (catalog.Any(r => Short(r, 15) == 8 && Int(r, 61) == 2 &&
            Same(Name(r, 7), name) && !Same(Name(r, 0), name)))
            throw new InvalidOperationException("The table is referenced by a foreign key.");

        if (!Same(name, ObjectTable) && HasTable(ObjectTable))
            foreach (var rule in Checks(name).Concat(ComputedColumns(name)).Concat(ManagedIndexes(name)).ToArray()) DropDefinition(rule.Name, rule.Kind);
        var heap = Table(name, true);
        int rootId = Int(heap.Root!, 4) & Mask;
        var leaves = Leaves(rootId).ToList();
        var bitmap = DirectoryBitmap(heap.Root!, leaves);
        // Release long-value pages through the same ownership checks used by DELETE.
        if (Tracking(name) != null) ClearTracking(name);
        ForgetTable(name);
        heap.Rows.Clear();
        heap.LongValues?.Save(heap);
        foreach (var row in catalog)
            if (Short(row, 15) == 2 && Same(Name(row, 0), name)) ReleaseStatistics(row);
        foreach (var ix in heap.Indexes) ReleaseIndex(ix);
        foreach (var leaf in leaves) ReleasePage(Int(leaf, 4) & Mask);
        if (bitmap != null)
            foreach (var map in bitmap.Values) ReleasePage(Int(map, 4) & Mask);
        ReleasePage(rootId);
        catalog.RemoveAll(r => Same(Name(r, Short(r, 15) == 1 ? 1 : 0), name));
        SaveCatalog(Int(pages[0], 24));
    }

    void ValidateCatalog()
    {
        var index = pages[1028];
        if (Int(index, 4) >> 20 != 6 || (Int(index, 16) & 4095) is not (0 or 1027) ||
            catalog.Any(r => Short(r, 15) is not (1 or 2 or 4 or 8)))
            throw new NotSupportedException("Unsupported catalog index.");

        // Rebuilding an existing index is safe only when the current collation,
        // record positions and key encoding agree with our generated entries.
        ValidateCatalogIndex(index, CatalogEntries(catalogPointers));
    }

    void SaveCatalog(int objectId)
    {
        hasDefinitionTable = null;
        var index = pages[1028];
        WriteInt32LittleEndian(pages[0].AsSpan(24), checked(objectId + 1));
        Store(pages[0]);
        var pointers = new List<int>(catalog.Count);
        Save(new Heap([], catalog, pages[1027]), physicalSlots: pointers);
        // Repacking can move older records. Both the index and each table's
        // metadata backlink must use the final physical slot within its logical page.
        for (int i = 0; i < catalog.Count; i++)
        {
            if (Short(catalog[i], 15) != 1) continue;
            var tableRoot = pages[Int(catalog[i], 31)];
            WriteInt32LittleEndian(tableRoot.AsSpan(304), pointers[i]);
            Store(tableRoot);
        }
        catalogPointers.Clear();
        catalogPointers.AddRange(pointers);
        WriteEntries(index, CatalogEntries(pointers), null);
        Store(index);
    }

    byte[] CatalogRecord(string owner, string name)
    {
        CatalogSortKey(owner);
        CatalogSortKey(name);
        var record = new byte[93];
        record[4] = 38;
        AppendCatalogText(ref record, 0, owner);
        AppendCatalogText(ref record, 1, name);
        return record;
    }

    // Every variable field independently selects Latin-1 or UTF-16LE.
    // The directory stores byte offsets, including the terminating null.
    static void AppendCatalogText(ref byte[] record, int field, string value)
    {
        bool narrow = value.All(ch => ch <= 255);
        var encoding = narrow ? Encoding.Latin1 : Encoding.Unicode;
        int start = record.Length;
        int slot = 73 + 2 * field;
        int length = encoding.GetByteCount(value) + (narrow ? 1 : 2);
        Array.Resize(ref record, start + length);
        encoding.GetBytes(value, record.AsSpan(start));
        WriteUInt16LittleEndian(record.AsSpan(slot), checked((ushort)((start - 93) | (narrow ? 0x8000 : 0))));
        for (int i = slot + 2; i < 93; i += 2)
            WriteUInt16LittleEndian(record.AsSpan(i), checked((ushort)(record.Length - 93)));
    }

    static byte[] ReplaceCatalogText(byte[] record, int field, string value)
    {
        int slot = 73 + field * 2;
        int start = 93 + (Short(record, slot) & 32767);
        int end = field == 9 ? record.Length : 93 + (Short(record, slot + 2) & 32767);
        var updated = record[..start];
        AppendCatalogText(ref updated, field, value);
        int delta = updated.Length - end;
        for (int i = slot + 2; i <= 91; i += 2)
        {
            int old = Short(record, i);
            int offset = checked((old & 32767) + delta);
            if (offset is < 0 or > 32767) throw new InvalidDataException("Invalid catalog field offset.");
            WriteUInt16LittleEndian(updated.AsSpan(i), (ushort)(offset | (old & 32768)));
        }
        return [.. updated, .. record.AsSpan(end)];
    }

    internal void RenameTable(string table, string replacement)
    {
        ValidateCatalog();
        if (!HasTable(table)) throw new InvalidOperationException("Table does not exist.");
        if (table.StartsWith("__", StringComparison.Ordinal) || Same(table, ObjectTable) || Tracking(table) != null)
            throw TrackedDdl(table);
        if (replacement.Length is 0 or > 128 || replacement.StartsWith("__", StringComparison.Ordinal) ||
            Same(replacement, ObjectTable) || !Same(table, replacement) && HasTable(replacement))
            throw new ArgumentException("Invalid or duplicate table name.");
        foreach (var definition in Definitions())
            if (Same(definition.Name, replacement) || Same(definition.Target, table) ||
                Statement.ReferencesName(definition.Sql, table))
                throw new InvalidOperationException("Resolve dependent views or triggers before renaming this table.");
        CatalogSortKey(replacement);
        // Preserve object IDs, physical pages, key ordinals and constraint names.
        // A self-referencing foreign key needs both its owner and parent changed.
        for (int i = 0; i < catalog.Count; i++)
        {
            var record = catalog[i];
            int kind = Short(record, 15);
            int field = kind == 1 ? 1 : 0;
            if (Same(Name(record, field), table)) record = ReplaceCatalogText(record, field, replacement);
            if (kind == 8 && Int(record, 61) == 2 && Same(Name(record, 7), table))
                record = ReplaceCatalogText(record, 7, replacement);
            catalog[i] = record;
        }
        ForgetTable(table);
        ForgetTable(replacement);
        SaveCatalog(Int(pages[0], 24));
    }

    internal void RenameColumn(string table, string column, string replacement)
    {
        var (heap, ordinal) = ColumnForAlter(table, column);
        if (replacement.Length is 0 or > 128 || replacement.StartsWith("__", StringComparison.Ordinal) ||
            heap.Columns.Where((_, i) => i != ordinal).Any(c => Same(c.Name, replacement)))
            throw new ArgumentException("Invalid or duplicate column name.");
        CatalogSortKey(replacement);
        // Index and foreign key components refer to ordinals. Only the column
        // descriptor and its default constraint contain the actual name.
        for (int i = 0; i < catalog.Count; i++)
        {
            var record = catalog[i];
            if (!Same(Name(record, 0), table)) continue;
            if (Short(record, 15) == 4 && Short(record, 25) == ordinal)
                catalog[i] = ReplaceCatalogText(record, 1, replacement);
            else if (Short(record, 15) == 8 && Int(record, 61) == 3 && Same(Name(record, 9), column))
                catalog[i] = ReplaceCatalogText(record, 9, replacement);
        }
        SaveCatalog(Int(pages[0], 24));
    }

    byte[] CatalogSortKey(string name) =>
        TextKey(name, CatalogCollation) ?? throw new NotSupportedException("Unsupported catalog sort weight.");

    List<(int Pointer, byte[] Key)> CatalogEntries(List<int> pointers)
    {
        var entries = new List<(int Pointer, byte[] Key)>();
        for (int i = 0; i < catalog.Count; i++)
        {
            var row = catalog[i];
            byte[] key = [0x45, 0, row[15], .. CatalogSortKey(Name(row, 0)), .. CatalogSortKey(Name(row, 1))];
            entries.Add((pointers[i], StoredKey(key)));
        }
        return entries;
    }
}
