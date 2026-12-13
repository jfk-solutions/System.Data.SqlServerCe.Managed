namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Preserve the CE field order for SELECT * and expose typed nulls even on empty views.
    static Column SchemaColumn(string name)
    {
        var (type, size) = name switch
        {
            "COLUMN_GUID" or "TYPE_GUID" or "TABLE_GUID" => (CeType.UniqueIdentifier, 16),
            "DATE_CREATED" or "DATE_MODIFIED" => (CeType.DateTime, 8),
            "TYPE" or "COLLATION" or "NUMERIC_PRECISION" or "NUMERIC_SCALE" => (CeType.SmallInt, 2),
            "AUTOINC_MIN" or "AUTOINC_MAX" or "AUTOINC_NEXT" or "AUTOINC_SEED" or
            "AUTOINC_INCREMENT" or "CARDINALITY" => (CeType.BigInt, 8),
            "ORDINAL_POSITION" or "TABLE_PROPID" or "COLUMN_PROPID" or "COLUMN_FLAGS" or
            "CHARACTER_MAXIMUM_LENGTH" or "CHARACTER_OCTET_LENGTH" or "DATETIME_PRECISION" or
            "FILL_FACTOR" or "INITIAL_SIZE" or "NULLS" or "NULL_COLLATION" or "PAGES" => (CeType.Int, 4),
            "COLUMN_HASDEFAULT" or "IS_DEFERRABLE" or "INITIALLY_DEFERRED" or "PRIMARY_KEY" or
            "UNIQUE" or "CLUSTERED" or "SORT_BOOKMARKS" or "AUTO_UPDATE" or "INTEGRATED" => (CeType.Bit, 2),
            _ => (CeType.NVarChar, 256)
        };
        return new(name, type, size, 0, true);
    }

    internal (Column[] Columns, List<object[]> Rows) SchemaView(string view)
    {
        const string table = "TABLE_CATALOG TABLE_SCHEMA TABLE_NAME ";
        const string constraint = "CONSTRAINT_CATALOG CONSTRAINT_SCHEMA CONSTRAINT_NAME ";
        view = view.ToUpperInvariant();
        string fields = view switch
        {
            "TABLES" => table + "TABLE_TYPE TABLE_GUID DESCRIPTION TABLE_PROPID DATE_CREATED DATE_MODIFIED",
            "COLUMNS" => table + "COLUMN_NAME COLUMN_GUID COLUMN_PROPID ORDINAL_POSITION COLUMN_HASDEFAULT " +
                "COLUMN_DEFAULT COLUMN_FLAGS IS_NULLABLE DATA_TYPE TYPE_GUID CHARACTER_MAXIMUM_LENGTH " +
                "CHARACTER_OCTET_LENGTH NUMERIC_PRECISION NUMERIC_SCALE DATETIME_PRECISION CHARACTER_SET_CATALOG " +
                "CHARACTER_SET_SCHEMA CHARACTER_SET_NAME COLLATION_CATALOG COLLATION_SCHEMA COLLATION_NAME " +
                "DOMAIN_CATALOG DOMAIN_SCHEMA DOMAIN_NAME DESCRIPTION AUTOINC_MIN AUTOINC_MAX AUTOINC_NEXT " +
                "AUTOINC_SEED AUTOINC_INCREMENT",
            "TABLE_CONSTRAINTS" => constraint + table + "CONSTRAINT_TYPE IS_DEFERRABLE INITIALLY_DEFERRED DESCRIPTION",
            "KEY_COLUMN_USAGE" => constraint + table + "COLUMN_NAME COLUMN_GUID COLUMN_PROPID ORDINAL_POSITION",
            "REFERENTIAL_CONSTRAINTS" => "CONSTRAINT_CATALOG CONSTRAINT_SCHEMA CONSTRAINT_TABLE_NAME CONSTRAINT_NAME " +
                "UNIQUE_CONSTRAINT_CATALOG UNIQUE_CONSTRAINT_SCHEMA UNIQUE_CONSTRAINT_TABLE_NAME UNIQUE_CONSTRAINT_NAME " +
                "MATCH_OPTION UPDATE_RULE DELETE_RULE DESCRIPTION",
            "INDEXES" => table + "INDEX_CATALOG INDEX_SCHEMA INDEX_NAME PRIMARY_KEY UNIQUE CLUSTERED TYPE FILL_FACTOR " +
                "INITIAL_SIZE NULLS SORT_BOOKMARKS AUTO_UPDATE NULL_COLLATION ORDINAL_POSITION COLUMN_NAME COLUMN_GUID " +
                "COLUMN_PROPID COLLATION CARDINALITY PAGES FILTER_CONDITION INTEGRATED",
            _ => throw new NotSupportedException($"Unsupported INFORMATION_SCHEMA view {view}.")
        };
        var columns = fields.Split(' ').Select(SchemaColumn).ToArray();
        var rows = new List<object[]>();
        var n = DBNull.Value;
        foreach (var t in catalog.Where(r => Short(r, 15) == 1).OrderBy(r => Name(r, 1), StringComparer.OrdinalIgnoreCase))
        {
            string name = Name(t, 1);
            if (view == "TABLES")
            {
                rows.Add([n, n, name, (t[13] & 1) != 0 ? "SYSTEM TABLE" : "TABLE", n, n, n, n, n]);
                continue;
            }
            var objects = catalog.Where(r => Short(r, 15) != 1 && Same(Name(r, 0), name)).ToArray();
            var fieldsById = objects.Where(r => Short(r, 15) == 4).OrderBy(r => Short(r, 29)).ToArray();
            if (view == "COLUMNS")
            {
                foreach (var field in fieldsById) rows.Add(ColumnMetadata(name, field, pages[Int(t, 31)]));
                continue;
            }
            foreach (var r in objects.Where(r => Short(r, 15) == (view == "INDEXES" ? 2 : 8))
                         .OrderBy(r => Name(r, 1), StringComparer.OrdinalIgnoreCase))
            {
                string key = Name(r, 1);
                int kind = Int(r, 61);
                if (view != "INDEXES" && kind == 3) continue;
                if (view == "TABLE_CONSTRAINTS")
                {
                    string type = kind switch { 0 => "PRIMARY KEY", 1 => "UNIQUE", 2 => "FOREIGN KEY",
                        _ => throw new NotSupportedException("Unsupported constraint.") };
                    rows.Add([n, n, key, n, n, name, type, false, false, n]);
                    continue;
                }
                if (view == "REFERENTIAL_CONSTRAINTS")
                {
                    static string Rule(int value) => value switch { 0 => "NO ACTION", 1 => "CASCADE",
                        2 => "SET NULL", 3 => "SET DEFAULT",
                        _ => throw new NotSupportedException("Unsupported referential action.") };
                    if (kind == 2) rows.Add([n, n, name, key, n, n, Name(r, 7), Name(r, 6), n,
                        Rule(Int(r, 69)), Rule(Int(r, 65)), n]);
                    continue;
                }
                bool foreign = view == "KEY_COLUMN_USAGE" && kind == 2;
                var descriptor = view == "INDEXES" || foreign ? r :
                    objects.Single(ix => Short(ix, 15) == 2 && Same(Name(ix, 1), Name(r, 5)));
                int offset = foreign ? 89 : 79;
                int start = 93 + (Short(descriptor, offset) & 32767);
                int end = 93 + (Short(descriptor, offset + 2) & 32767);
                if (start >= end || end > descriptor.Length || (end - start) % 20 != 0)
                    throw new InvalidDataException("Invalid key metadata.");
                for (int i = start; i < end; i += 20)
                {
                    int part = Int(descriptor, i);
                    string column = Name(fieldsById[part & 4095], 1);
                    int ordinal = 1 + (i - start) / 20;
                    if (view == "KEY_COLUMN_USAGE")
                        rows.Add([n, n, key, n, n, name, column, n, n, ordinal]);
                    else
                    {
                        int nulls = Short(r, 59);
                        long count = batches.TryGetValue(name, out var batch) ? batch.Heap.Rows.Count : Int(pages[Int(t, 31)], 0x184);
                        rows.Add([n, n, name, n, n, key, nulls == 1, (r[13] & 128) != 0, false,
                            (short)1, 100, 4096, nulls, true, true, 4, ordinal, column, n, n,
                            (short)((part & 4096) == 0 ? 1 : 2), count, n, n, true]);
                    }
                }
            }
        }
        return (columns, rows);
    }

    static object[] ColumnMetadata(string table, byte[] r, byte[] root)
    {
        var type = (CeType)Short(r, 45);
        var n = DBNull.Value;
        bool nullable = (r[13] & 16) != 0;
        int flags = 10 | (nullable ? 96 : 0) | ((r[13] & 8) != 0 ? 16 : 0);
        object length = n, bytes = n, precision = n, scale = n, date = n;
        switch (type)
        {
            case CeType.NText: case CeType.Image:
                flags |= 128;
                length = type == CeType.Image ? 1073741823 : 536870911;
                bytes = type == CeType.Image ? 1073741823 : 1073741822;
                break;
            case CeType.NChar: case CeType.NVarChar: case CeType.Binary: case CeType.VarBinary:
                int size = Short(r, 47);
                bytes = size;
                length = type is CeType.NChar or CeType.NVarChar ? size / 2 : size;
                break;
            case CeType.Numeric: precision = (short)r[49]; scale = (short)r[50]; break;
            case CeType.DateTime: precision = (short)23; scale = (short)3; date = 3; break;
            case CeType.Bit: precision = (short)1; scale = (short)0; break;
            case CeType.Money: precision = (short)19; scale = (short)4; break;
            case CeType.TinyInt: precision = (short)3; break;
            case CeType.SmallInt: precision = (short)5; break;
            case CeType.Int: precision = (short)10; break;
            case CeType.BigInt: precision = (short)19; break;
            case CeType.Real: precision = (short)24; break;
            case CeType.Float: precision = (short)53; break;
        }
        var identity = Identity.Read(r, root);
        if (identity != null) flags = 18;
        if (IsRowGuid(r)) flags |= 256;
        string? expression = ReadDefault(r);
        return [n, n, table, Name(r, 1), n, n, (int)Short(r, 29), expression != null, (object?)expression ?? n, flags, nullable ? "YES" : "NO",
            type.ToString().ToLowerInvariant(), n, length, bytes, precision, scale, date,
            n, n, n, n, n, n, n, n, n, n,
            identity == null ? n : type == CeType.Int ? int.MinValue : long.MinValue,
            identity == null ? n : type == CeType.Int ? int.MaxValue : long.MaxValue,
            identity == null ? n : Identity.Next(root), identity == null ? n : identity.Seed,
            identity == null ? n : identity.Increment];
    }
}
