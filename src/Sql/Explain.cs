namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    List<string>? explanation;

    DataTable Explain(SqlCeConnection connection)
    {
        Require("QUERY");
        Require("PLAN");
        if (position == tokens.Count || !Same(tokens[position], "SELECT") ||
            tokens.Skip(position + 1).Any(t => t.ToUpperInvariant() is
                "SELECT" or "INTO" or "INTERSECT" or "UNION" or "EXCEPT" or "FOR"))
            throw new NotSupportedException("EXPLAIN QUERY PLAN requires one read-only SELECT.");
        var db = connection.Snapshot(command.EffectiveTransaction, false);
        explanation = [];
        bool describe = schemaOnly;
        schemaOnly = true;
        readStatement = true;
        // Bind the actual SELECT. Do not iterate its row source or reserve locks.
        using var query = Select(db, CommandBehavior.SchemaOnly, false);
        Take(";");
        if (position != tokens.Count) throw Syntax();
        var result = new DataTable();
        foreach (var column in new Column[] {
            new("id", CeType.Int, 4, 0, false), new("parent", CeType.Int, 4, 0, false),
            new("notused", CeType.Int, 4, 0, false), new("detail", CeType.NVarChar, 8000, 0, false) })
            result.Columns.Add(column.Name, column.Type).ExtendedProperties["Column"] = column;
        if (!describe)
        {
            int id = 0;
            foreach (string step in explanation) result.Rows.Add(++id, 0, 0, step);
        }
        return result;
    }
}
