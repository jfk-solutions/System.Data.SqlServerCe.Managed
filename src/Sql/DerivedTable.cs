namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    SqlCeException TokenError(int index)
    {
        // Locate the original spelling only on a parse failure. The cached
        // tokens omit whitespace, including line breaks.
        string sql = command.CommandText;
        int offset = 0;
        for (int i = 0; i < index; i++)
            offset = sql.IndexOf(tokens[i], offset, StringComparison.Ordinal) + tokens[i].Length;
        string token = index < tokens.Count ? tokens[index] : tokens[^1];
        offset = index < tokens.Count ? sql.IndexOf(token, offset, StringComparison.Ordinal) : sql.Length;
        int line = 1, start = 0;
        for (int i = 0; i < offset; i++)
            if (sql[i] == '\n') { line++; start = i + 1; }
        int column = offset - start + 1;
        var error = new SqlCeError(25501, -2147217900,
            $"There was an error parsing the query. [ Token line number = {line},Token line offset = {column},Token in error = {token} ]",
            [token, "", ""]);
        error.NumericErrorParameters[0] = line;
        error.NumericErrorParameters[1] = column;
        return new SqlCeException(error);
    }

    Source DerivedTable(Sdf db, int depth, bool schemaOnly, bool forResultSet, Subquery? lateral = null)
    {
        // Read the alias ahead of binding so duplicate column diagnostics
        // can name the subquery. The inner SELECT has its own field scope.
        int begin = position, nesting = 1;
        while (position < tokens.Count && nesting > 0)
        {
            string token = Next();
            if (token == "(") nesting++;
            else if (token == ")") nesting--;
        }
        if (nesting != 0) throw TokenError(position);
        int end = position;
        string alias = Alias() ?? throw TokenError(position);
        if (position < tokens.Count && tokens[position] == "(") throw TokenError(position);
        int after = position;
        position = begin;
        var table = Select(db, schemaOnly ? CommandBehavior.SchemaOnly : CommandBehavior.Default, forResultSet,
            depth, lateral, derivedAlias: alias);
        if (position != end - 1) throw TokenError(position);
        position = after;
        var fields = table.Columns.Cast<DataColumn>().Select(c =>
            new Field(alias, ((Column)c.ExtendedProperties["Column"]!) with { Name = c.ColumnName },
                Origin: c.ExtendedProperties["Origin"] as ColumnOrigin)).ToArray();
        // Capture the inner projection before the enclosing SELECT binds its own.
        var rows = lateral == null ? table.Rows.Cast<DataRow>().Select(r => r.ItemArray!)
            : lateral.Choices.Cast<object[]>();
        return new(fields, rows.Select((values, i) => new Row(values!, i)), null, Derived: table);
    }
}
