namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    bool ReadCheck(List<(string? Name, string Sql)> checks)
    {
        int start = position;
        string? name = Take("CONSTRAINT") ? Identifier() : null;
        if (!Take("CHECK")) { position = start; return false; }
        checks.Add((name, ParenthesizedSql()));
        return true;
    }

    internal static Action<object[]> BindCheck(Sdf db, Heap heap, Sdf.Definition rule)
    {
        var statement = RowExpression(db, rule.Sql);
        var test = statement.Expression(db, Fields(heap.Name!, heap.Columns), 0);
        if (statement.position != statement.tokens.Count) throw Syntax();
        return values =>
        {
            if (test(values) == false)
                throw new ConstraintException($"CHECK constraint '{rule.Name}' failed on table '{rule.Target}'.");
        };
    }
}

internal sealed partial class Sdf
{
    IEnumerable<Definition> Checks(string table) =>
        Definitions().Where(d => d.Kind == "CHECK" && Same(d.Target, table));

    internal void GuardCheckedColumns(string table, string column)
    {
        GuardComputedColumn(table, column);
        if (HasTable(ObjectTable) && Checks(table).Any(d => Statement.ReferencesName(d.Sql, column)))
            throw new InvalidOperationException("Drop dependent CHECK constraints before changing this column.");
    }

    internal void AddCheck(string table, string? name, string sql)
    {
        if (Same(table, ObjectTable) || table.StartsWith("__", StringComparison.Ordinal))
            throw new NotSupportedException("Cannot constrain a system table.");
        name ??= "CK_" + Guid.NewGuid().ToString("N");
        if (catalog.Any(r => Short(r, 15) == 8 && Same(Name(r, 0), table) && Same(Name(r, 1), name)))
            throw new InvalidOperationException("Duplicate constraint name.");
        var rule = new Definition(name, "CHECK", table, sql);
        ValidateCheck(rule);
        Define(rule);
    }

    internal void ValidateChecks(string table, string? name)
    {
        bool found = false;
        foreach (var rule in Checks(table))
            if (name == null || Same(rule.Name, name))
            {
                ValidateCheck(rule);
                found = true;
            }
        if (!found && name != null) throw new InvalidOperationException("Unknown CHECK constraint.");
        if (!HasTable(table)) throw new InvalidOperationException("Unknown table.");
    }

    void ValidateCheck(Definition rule)
    {
        var heap = Table(rule.Target, false);
        var validate = Statement.BindCheck(this, heap, rule);
        foreach (var row in heap.Rows) validate(heap.DecodeStorage(row));
    }
}
