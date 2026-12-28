namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    int intoPosition = -1;

    // Locate the destination before choosing the snapshot. Only the first
    // top-level SELECT can create a table, never a nested query or CTE.
    string? FindInto()
    {
        int depth = 0;
        bool projection = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];
            if (token == "(") depth++;
            else if (token == ")") depth--;
            else if (depth == 0)
            {
                if (Same(token, "SELECT")) projection = true;
                else if (projection && (Same(token, "FROM") || Same(token, "UNION") || token == ";")) break;
                else if (projection && Same(token, "INTO") && i + 1 < tokens.Count)
                {
                    intoPosition = i;
                    temporaryTarget = tokens[i + 1][0] == '#';
                    return DecodeIdentifier(tokens[i + 1]) ?? throw Syntax();
                }
            }
        }
        return null;
    }

    (DataTable? Result, int Affected) SelectInto(SqlCeConnection connection, string name, bool forResultSet)
    {
        if (forResultSet || rowRequest != null) throw Syntax();
        using var write = schemaOnly ? null : SchemaWrite(connection, name);
        var db = schemaOnly ? connection.Snapshot(command.EffectiveTransaction, false) : TargetSnapshot(connection);
        position = 0;
        if (Take("WITH")) ReadCommonTables(db, schemaOnly);
        using var source = Select(db, schemaOnly ? CommandBehavior.SchemaOnly : CommandBehavior.Default,
            false, insertSource: true);
        Take(";");
        if (intoPosition >= 0 || position != tokens.Count) throw Syntax();
        if (schemaOnly) return (null, -1);
        if (db.Definitions().Any(d => Same(d.Name, name))) throw new InvalidOperationException("Object already exists.");
        var columns = UnionColumns(source).Select((c, i) => StoredProjection(c, source.Columns[i], source)).ToArray();
        Heap.Layout(columns);
        db.CreateTable(name, columns.ToList(), [], []);
        if (source.Rows.Count != 0)
        {
            var heap = db.InsertTable(name);
            foreach (DataRow row in source.Rows)
            {
                var values = new object[columns.Length];
                for (int i = 0; i < values.Length; i++) values[i] = AssignmentValue(row[i], columns[i]);
                db.StageInsert(heap, heap.Encode(values));
            }
            db.FlushInserts();
        }
        // Publish the catalog and all records together, including in autocommit.
        ApplyTarget(connection, db);
        return (null, source.Rows.Count);
    }

    static Column StoredProjection(Column c, DataColumn field, DataTable data)
    {
        string name = field.ColumnName;
        if (name.StartsWith('\0')) throw new ArgumentException("Duplicate destination column.");
        // Store values only. A rowversion copy must not become a generator.
        var code = c.Code == CeType.RowVersion ? CeType.Binary : c.Code;
        int size = c.Long ? 8000 : c.Size;
        byte precision = c.Precision, scale = c.Scale;
        if (code == CeType.Numeric && precision == 0)
        {
            precision = 38;
            foreach (DataRow row in data.Rows)
                if (row[field] is decimal value) scale = Math.Max(scale, new SqlTypes.SqlDecimal(value).Scale);
        }
        if (code is CeType.NVarChar or CeType.VarBinary)
        {
            size = Math.Max(code == CeType.NVarChar ? 2 : 1, size);
            if (size > 8000)
            {
                code = code == CeType.NVarChar ? CeType.NText : CeType.Image;
                size = 8000;
            }
        }
        return new(name, code, size, 0, c.Nullable, precision, scale);
    }
}
