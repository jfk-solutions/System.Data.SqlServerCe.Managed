using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record KeyDefinition(string? Name, bool Primary, List<string> Columns);

internal sealed partial class Sdf
{
    internal void CreateTable(string name, List<Column> columns, List<KeyDefinition> keys,
        List<ForeignKeyDefinition> references)
    {
        if (name.StartsWith("__", StringComparison.Ordinal) || name.Length is 0 or > 128 ||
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

        ValidateCatalog();
        var root = AllocatePage(3, 0);
        int objectId = Int(pages[0], 24);
        var table = CatalogRecord("__SysObjects", name);
        table[9] = 0xe0;
        table[10] = table[11] = table[12] = 0xff;
        table[15] = 1;
        table[25] = table[26] = 0xff;
        WriteInt32LittleEndian(table.AsSpan(31), Int(root, 4) & Mask);
        catalog.Add(table);

        AddColumns(name, columns, 0, ref objectId);
        for (int i = 0; i < keys.Count; i++)
            AddKey(name, columns, keys[i], i, ref objectId);
        WriteInt32LittleEndian(root.AsSpan(308), keys.Count);
        foreach (var reference in references)
            AddForeignKey(name, columns, reference, ref objectId);

        WriteInt64BigEndian(table.AsSpan(17), objectId);
        SaveCatalog(objectId);
    }

    internal void AppendColumns(string name, List<Column> additions)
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
            if (column.Name.Length is 0 or > 128 || columns.Any(c => Same(c.Name, column.Name)))
                throw new ArgumentException("Invalid or duplicate column name.");
            if (!column.Nullable && original.Rows.Count != 0)
                throw new NoNullAllowedException(column.Name);
            int position = column.Bit ? bits : column.Variable ? variables : bytes;
            columns.Add(column with { Position = position + column.Position });
        }
        if (columns.Count > 1024 || columns.Sum(c => c.Long ? 256 : c.Size) > 8000)
            throw new NotSupportedException("Table exceeds supported row size.");

        var expanded = new Heap(columns.ToArray(), [], original.Root)
        {
            Name = name,
            Indexes = original.Indexes,
            LongValues = original.LongValues
        };
        foreach (var row in original.Rows) expanded.Rows.Add(expanded.Expand(original, row));

        int objectId = Int(pages[0], 24);
        AddColumns(name, columns, original.Columns.Length, ref objectId);
        Save(expanded);
        SaveCatalog(objectId);
    }

    void AddColumns(string name, List<Column> columns, int start, ref int objectId)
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
            WriteUInt16LittleEndian(r.AsSpan(51), 1000);
            WriteUInt16LittleEndian(r.AsSpan(53), checked((ushort)c.Position));
            catalog.Add(r);
        }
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
        // Primary weights observed in CE 4 catalog keys for Latin identifiers.
        ReadOnlySpan<byte> letters = [2, 9, 10, 26, 33, 35, 37, 44, 50, 53, 54, 72, 81,
            112, 124, 126, 137, 138, 145, 153, 159, 162, 164, 166, 167, 169];
        var key = new List<byte> { 0x45, 0x71 };
        foreach (char ch in name.TrimEnd(' '))
        {
            if (char.IsAsciiLetter(ch))
            {
                key.Add(14);
                key.Add(letters[char.ToLowerInvariant(ch) - 'a']);
            }
            else if (char.IsAsciiDigit(ch))
            {
                key.Add(13);
                key.Add(ch == '0' ? (byte)3 : (byte)(24 + (ch - '0') * 2));
            }
            else if (ch is '_' or ' ')
            {
                key.Add(7);
                key.Add(ch == '_' ? (byte)68 : (byte)2);
            }
            else throw new NotSupportedException($"Unsupported catalog sort weight for '{ch}'.");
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
