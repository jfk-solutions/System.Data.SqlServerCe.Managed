namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A snapshot without managed definitions should pay for one catalog lookup,
    // independent of the number of SELECTs issued against it.
    bool? hasDefinitionTable;
    internal bool HasDefinitionTable => hasDefinitionTable ??= HasTable(ObjectTable);

    internal IEnumerable<Definition> ComputedColumns(string table) =>
        Definitions().Where(d => d.Kind == "COMPUTED" && Same(d.Target, table));

    internal void GuardComputedColumn(string table, string column, bool adding = false)
    {
        if (!HasTable(ObjectTable)) return;
        if (!adding && ManagedIndexes(table).Any(d => Statement.ReferencesName(d.Sql, column)))
            throw new InvalidOperationException("Drop dependent managed indexes before changing this column.");
        foreach (var item in ComputedColumns(table))
        {
            if (Same(Statement.ComputedName(item), column))
                throw new InvalidOperationException("A computed column already uses this name.");
            if (!adding && Statement.ReferencesName(item.Sql, column))
                throw new InvalidOperationException("Drop dependent computed columns before changing this column.");
        }
    }

    internal bool DropComputedColumn(string table, string column)
    {
        if (!HasTable(ObjectTable)) return false;
        var item = ComputedColumns(table).SingleOrDefault(d => Same(Statement.ComputedName(d), column));
        if (item == null) return false;
        DropDefinition(item.Name, item.Kind);
        return true;
    }
}

internal sealed partial class Statement
{
    string ParenthesizedSql()
    {
        Require("(");
        int body = position;
        for (int depth = 1; depth != 0;)
        {
            string token = Next();
            if (token == "(") depth++;
            if (token == ")") depth--;
        }
        if (position == body + 1) throw Syntax();
        return string.Join(" ", tokens.Skip(body).Take(position - body - 1));
    }

    static Statement RowExpression(Sdf db, string sql)
    {
        var statement = new Statement(new SqlCeCommand(sql)) { scalarDatabase = db };
        // Recheck stored text on every bind. Native clients can edit the catalog.
        foreach (var token in statement.tokens)
            if (token[0] is '@' or '?' || token.ToUpperInvariant() is
                "SELECT" or "EXISTS" or "GETDATE" or "GETUTCDATE" or "NEWID" or "RAND" or "CURRENT_TIMESTAMP")
                throw new NotSupportedException("A deterministic row expression is required.");
        return statement;
    }

    internal static string ComputedName(Sdf.Definition item) =>
        DecodeIdentifier(Tokenize(item.Sql, CommandType.Text).First()) ?? throw Syntax();

    static void AddComputed(Sdf db, string table, string name, string expression)
    {
        if (name.Length is 0 or > 128 || Same(table, Sdf.ObjectTable) || table.StartsWith("__", StringComparison.Ordinal))
            throw Syntax();
        var sql = "[" + name.Replace("]", "]]") + "] AS (" + expression + ")";
        db.Define(new("CC_" + Guid.NewGuid().ToString("N"), "COMPUTED", table, sql));
    }

    sealed record VirtualColumns(Field[] Fields, BoundScalar[] Expressions)
    {
        internal object[] Expand(object[] values)
        {
            var result = new object[Fields.Length];
            values.CopyTo(result, 0);
            for (int i = 0; i < Expressions.Length; i++)
                result[values.Length + i] = Expressions[i].Read(values);
            return result;
        }

        internal Source Project(IEnumerable<Row> rows) =>
            new(Fields, rows.Select(row => new Row(Expand(row.Values), row.Index)), null);
    }

    static VirtualColumns? BindComputed(Sdf db, string table, string alias, Column[] columns)
    {
        if (Same(table, Sdf.ObjectTable) || !db.HasDefinitionTable) return null;
        List<BoundScalar>? expressions = null;
        Field[]? input = null;
        foreach (var item in db.ComputedColumns(table))
        {
            var statement = RowExpression(db, item.Sql);
            string name = statement.Identifier();
            statement.Require("AS");
            input ??= Fields(table, columns);
            expressions ??= [];
            if (columns.Any(c => Same(c.Name, name)) || expressions.Any(e => Same(e.Column.Name, name)))
                throw new InvalidOperationException("Duplicate computed column name.");
            var value = statement.BindScalar(statement.ReadScalar(), input);
            if (statement.position != statement.tokens.Count) throw Syntax();
            expressions.Add(value with { Column = value.Column with
            {
                Name = name, Nullable = true, Identity = null, Default = null, SystemColumn = false, RowGuid = false
            } });
        }
        if (expressions == null) return null;
        return new([.. Fields(alias, columns, db, table), .. expressions.Select(v => new Field(alias, v.Column))],
            expressions.ToArray());
    }
}
