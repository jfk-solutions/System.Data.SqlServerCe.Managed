using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record KeyDefinition(string? Name, bool Primary, List<string> Columns,
    bool Unique = true, List<bool>? Descending = null, bool Constraint = true);

internal sealed partial class Sdf
{
    internal void CreateTable(string name, List<Column> columns, List<KeyDefinition> keys,
        List<ForeignKeyDefinition> references, bool system = false)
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

        if (columns.Count(c => c.Identity != null) > 1)
            throw new ArgumentException("Only one identity column is allowed.");
        if (columns.Find(c => c.Identity != null) is { } generated)
            generated.Identity!.Initialize(root, generated.Code);
        AddColumns(name, columns, 0, ref objectId, system);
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

    internal void AppendColumns(string name, List<Column> additions, bool system = false)
    {
        ValidateCatalog();
        var table = catalog.Single(r => Short(r, 15) == 1 && Same(Name(r, 1), name));
        name = Name(table, 1);
        var original = Table(name, true);
        var columns = original.Columns.ToList();
        int bits = columns.Count(c => c.Bit);
        int variables = columns.Count(c => c.Variable);
        int bytes = columns.Where(c => !c.Bit && !c.Variable).Sum(c => c.Size);
        foreach (var column in additions)
        {
            if (column.Identity != null) throw new NotSupportedException("Cannot append an identity column.");
            if (column.Name.Length is 0 or > 128 || columns.Any(c => Same(c.Name, column.Name)))
                throw new ArgumentException("Invalid or duplicate column name.");
            if (!column.Nullable && column.Default == null && !column.RowGuid && original.Rows.Count != 0)
                throw new NoNullAllowedException(column.Name);
            int position = column.Bit ? bits : column.Variable ? variables : bytes;
            columns.Add(column with { Position = position + column.Position });
        }
        Heap.ValidateLayout(columns);

        var expanded = new Heap(columns.ToArray(), [], original.Root)
        {
            Name = name,
            Indexes = original.Indexes,
            LongValues = original.LongValues
        };
        bool fill = additions.Any(c => c.Default != null || c.RowGuid);
        foreach (var row in original.Rows)
        {
            if (fill)
            {
                object[] values = [.. original.Decode(row), .. additions.Select(Statement.DefaultValue)];
                expanded.Rows.Add(expanded.Encode(values));
            }
            else expanded.Rows.Add(expanded.Expand(original, row));
        }

        int objectId = Int(pages[0], 24);
        AddColumns(name, columns, original.Columns.Length, ref objectId, system);
        Save(expanded);
        SaveCatalog(objectId);
    }

    void AddColumns(string name, List<Column> columns, int start, ref int objectId, bool system)
    {
        for (int i = start; i < columns.Count; i++)
        {
            var c = columns[i];
            var r = CatalogRecord(name, c.Name);
            r[8] = 0x80;
            r[9] = 0x1f;
            r[10] = 0x40;
            r[11] = r[12] = 0xff;
            r[13] = (byte)(0x20 | (c.Nullable ? 16 : 0) | (c.Variable ? 0 : 8));
            if (system || c.SystemColumn) r[13] |= 1;
            r[15] = 4;
            WriteInt64BigEndian(r.AsSpan(17), checked(objectId + 1));
            objectId = checked(objectId + 2);
            WriteUInt16LittleEndian(r.AsSpan(25), (ushort)i);
            r[27] = c.Code switch
            {
                CeType.SmallInt or CeType.TinyInt => 2,
                CeType.Int or CeType.Money => 3,
                CeType.Real or CeType.Float or CeType.Numeric => 5,
                CeType.Bit => 11,
                CeType.NChar or CeType.NVarChar => 31,
                CeType.DateTime => 64,
                CeType.Binary or CeType.VarBinary => 65,
                CeType.Image or CeType.NText => 100,
                CeType.UniqueIdentifier => 101,
                CeType.BigInt => 104,
                _ => throw new NotSupportedException()
            };
            WriteUInt16LittleEndian(r.AsSpan(29), (ushort)(i + 1));
            r[45] = (byte)c.Code;
            WriteUInt16LittleEndian(r.AsSpan(47), (ushort)c.Size);
            r[49] = c.Precision;
            r[50] = c.Scale;
            if (c.Identity == null) WriteUInt16LittleEndian(r.AsSpan(51), c.RowGuid ? (ushort)1 : (ushort)1000);
            else r[13] = 8;
            WriteUInt16LittleEndian(r.AsSpan(53), checked((ushort)c.Position));
            if (c.Default != null) AddDefault(name, c, ref r, ref objectId);
            catalog.Add(r);
        }
    }

    internal void DropTable(string name)
    {
        ValidateCatalog();
        if (catalog.Any(r => Short(r, 15) == 8 && Int(r, 61) == 2 &&
            Same(Name(r, 7), name) && !Same(Name(r, 0), name)))
            throw new InvalidOperationException("The table is referenced by a foreign key.");

        var heap = Table(name, true);
        int rootId = Int(heap.Root!, 4) & Mask;
        var leaves = Leaves(rootId).ToList();
        var bitmap = DirectoryBitmap(heap.Root!, leaves);
        // Release long-value pages through the same ownership checks used by DELETE.
        if (Tracking(name) != null) ClearTracking(name);
        ForgetTable(name);
        heap.Rows.Clear();
        heap.LongValues?.Save(heap);
        foreach (var ix in heap.Indexes) ReleaseIndex(ix);
        foreach (var leaf in leaves) ReleasePage(Int(leaf, 4) & Mask);
        if (bitmap != null) ReleasePage(Int(bitmap, 4) & Mask);
        ReleasePage(rootId);
        catalog.RemoveAll(r => Same(Name(r, Short(r, 15) == 1 ? 1 : 0), name));
        SaveCatalog(Int(pages[0], 24));
    }

    void ValidateCatalog()
    {
        var index = pages[1028];
        if (Int(index, 4) >> 20 != 6 || (Int(index, 16) & 4095) != 1027 ||
            catalog.Any(r => Short(r, 15) is not (1 or 2 or 4 or 8)))
            throw new NotSupportedException("Unsupported catalog index.");

        // Rebuilding an existing index is safe only when the current collation,
        // record positions and key encoding agree with our generated entries.
        ValidateCatalogIndex(index, CatalogEntries(catalogPointers));
    }

    void SaveCatalog(int objectId)
    {
        var index = pages[1028];
        WriteInt32LittleEndian(pages[0].AsSpan(24), checked(objectId + 1));
        Store(pages[0]);
        var pointers = Save(new Heap([], catalog, pages[1027]));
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

    static byte[] CatalogRecord(string owner, string name)
    {
        CatalogSortKey(owner);
        CatalogSortKey(name);
        byte[] record = new byte[93 + owner.Length + name.Length + 2];
        record[4] = 38;
        WriteUInt16LittleEndian(record.AsSpan(73), 0x8000);
        WriteUInt16LittleEndian(record.AsSpan(75), (ushort)(0x8000 + owner.Length + 1));
        for (int i = 77; i < 93; i += 2)
            WriteUInt16LittleEndian(record.AsSpan(i), (ushort)(record.Length - 93));
        Encoding.ASCII.GetBytes(owner, record.AsSpan(93));
        Encoding.ASCII.GetBytes(name, record.AsSpan(94 + owner.Length));
        return record;
    }

    static byte[] CatalogSortKey(string name)
    {
        // CE 4 primary weights in printable ASCII order, with lowercase folded to uppercase.
        ReadOnlySpan<ushort> weights = [
            0x0702, 0x071c, 0x071d, 0x071f, 0x0721, 0x0723, 0x0725, 0x0680,
            0x0727, 0x072a, 0x072d, 0x0803, 0x072f, 0x0682, 0x0733, 0x0735,
            0x0d03, 0x0d1a, 0x0d1c, 0x0d1e, 0x0d20, 0x0d22, 0x0d24, 0x0d26,
            0x0d28, 0x0d2a, 0x0737, 0x073a, 0x080e, 0x0812, 0x0814, 0x073c,
            0x073e, 0x0e02, 0x0e09, 0x0e0a, 0x0e1a, 0x0e21, 0x0e23, 0x0e25,
            0x0e2c, 0x0e32, 0x0e35, 0x0e36, 0x0e48, 0x0e51, 0x0e70, 0x0e7c,
            0x0e7e, 0x0e89, 0x0e8a, 0x0e91, 0x0e99, 0x0e9f, 0x0ea2, 0x0ea4,
            0x0ea6, 0x0ea7, 0x0ea9, 0x073f, 0x0741, 0x0742, 0x0743, 0x0744,
            0x0748, 0x074a, 0x074c, 0x074e, 0x0750
        ];
        var key = new List<byte> { 0x45, 0x71 };
        foreach (char ch in name.TrimEnd(' '))
        {
            if (ch is < ' ' or > '~') throw new NotSupportedException("Unsupported index sort weight.");
            int offset = ch >= '{' ? ch - '{' + 65 : char.ToUpperInvariant(ch) - ' ';
            ushort weight = weights[offset];
            key.Add((byte)(weight >> 8));
            key.Add((byte)weight);
        }
        key.AddRange([1, 1, 1, 1, 0]);
        return key.ToArray();
    }

    List<(int Pointer, byte[] Key)> CatalogEntries(List<int> pointers)
    {
        var entries = new List<(int Pointer, byte[] Key)>();
        for (int i = 0; i < catalog.Count; i++)
        {
            var row = catalog[i];
            byte[] key = [0x45, 0, row[15], .. CatalogSortKey(Name(row, 0)), .. CatalogSortKey(Name(row, 1))];
            entries.Add((pointers[i], key));
        }
        return entries;
    }
}
