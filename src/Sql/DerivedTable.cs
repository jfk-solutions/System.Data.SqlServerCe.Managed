namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    static string RowBufferKey(string? alias, bool resultSet) =>
        alias != null ? "DerivedRows" : resultSet ? "UnionRows" : "RangeRows";

    static Func<object[], object> FieldReader(Field[] fields, int index) =>
        fields[index].Deferred ? row => Materialize(row[index]) : row => row[index];

    static object Materialize(object value) => value is DeferredField field ? field.Read(true) : value;

    // Equality, range and inequality each have a direct and a converted
    // form. CE evaluates ties from right to left on derived sources.
    static List<Test> OrderTerms(List<Test> terms, ReadOnlySpan<byte> priorities)
    {
        var ordered = new List<Test>(terms.Count);
        for (int priority = 0; ordered.Count < terms.Count; priority++)
            for (int i = terms.Count - 1; i >= 0; i--)
                if (priorities[i] == priority) ordered.Add(terms[i]);
        return ordered;
    }

    // A computed projection can depend on a converted field. Capture only
    // the failure, never an expression delegate tied to the active snapshot.
    sealed class FailedProjection(SqlCeException error) : DeferredField
    {
        internal override object Read(bool materialize = false) =>
            throw (materialize || error.NativeError == 25922 ? error :
                error.NativeError == 25901 ? ArithmeticError() : ConversionError());
    }

    static bool MatchesDerived(Func<object[], bool> predicate, object[] values, out SqlCeException? failure)
    {
        failure = null;
        try { return predicate(values); }
        catch (SqlCeException e) when (e.NativeError is 26306 or 25901 or 25920)
        {
            failure = e;
            return false;
        }
    }

    // A predicate failure belongs to the fetch, even if the caller never
    // requests that column. Preserve its place between successful rows.
    static IEnumerable<Row> FilterDerived(IEnumerable<Row> source, Func<object[], bool> predicate)
    {
        foreach (var row in source)
        {
            if (row.Values is [SqlCeException]) { yield return row; continue; }
            if (MatchesDerived(predicate, row.Values, out var failure)) yield return row;
            else if (failure != null) yield return new([failure], -1);
        }
    }

    static Row RequireRow(Row row) => row.Values is [SqlCeException failure] ? throw failure : row;

    static bool[] TrackColumns(Field[] fields, int count, bool[]? nullChecks = null, bool[]? slices = null)
    {
        var used = new bool[count];
        for (int i = 0; i < count; i++)
        {
            int ordinal = i;
            var previous = fields[i].OnResolve;
            fields[i] = fields[i] with { OnResolve = () => { used[ordinal] = true; previous?.Invoke(); } };
            if (nullChecks != null)
                fields[i] = fields[i] with { OnNullTest = () => { nullChecks[ordinal] = true; previous?.Invoke(); } };
            if (slices != null && fields[i].Column.Long)
                fields[i] = fields[i] with { OnSlice = () => { slices[ordinal] = true; previous?.Invoke(); } };
        }
        return used;
    }

    static Row SpoolDerived(Row row, bool[] used)
    {
        if (row.Values is [SqlCeException]) return row;
        try
        {
            for (int i = 0; i < used.Length; i++)
                if (used[i]) row.Values[i] = Materialize(row.Values[i]);
            return row;
        }
        catch (SqlCeException e) when (e.NativeError is 26306 or 25901) { return new([e], -1); }
    }

    internal sealed record RepeatedReadError(SqlCeException Error);

    static void ProjectDerived(DataTable result, IEnumerable<Row> rows, Func<object[], object>[] readers,
        bool buffer, string? alias, bool resultSet, bool deferErrors, bool groupOrder, HashSet<object[]>? seen, WorkTable? work, int offset, int limit)
    {
        var batch = buffer ? new List<object[]>() : null;
        if (batch != null) result.ExtendedProperties[RowBufferKey(alias, resultSet)] = batch;
        try
        {
            foreach (var row in rows)
            {
                if (row.Values is [SqlCeException failure])
                {
                    if (batch == null) throw failure;
                    batch.Add(row.Values);
                    continue;
                }
                var values = new object[readers.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    try
                    {
                        var value = readers[i](row.Values);
                        values[i] = buffer ? value : Materialize(value);
                    }
                    catch (SqlCeException e) when (buffer && e.NativeError is 26306 or 25901)
                    {
                        values[i] = new FailedProjection(e);
                    }
                }
                work?.Track(values);
                if (seen != null && !seen.Add(values)) continue;
                if (offset > 0) { offset--; continue; }
                if (batch != null) batch.Add(values);
                else result.Rows.Add(values);
                if (--limit == 0) break;
            }
        }
        catch (SqlCeException e) when ((!buffer || groupOrder) && deferErrors && e.NativeError is 26306 or 25901)
        {
            if (batch is { Count: > 0 })
            {
                batch.Add([new RepeatedReadError(e)]);
                return;
            }
            result.Rows.Clear();
            result.ExtendedProperties["ReadError"] = e;
        }
    }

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
            depth, lateral, derivedAlias: alias, bufferDerived: true);
        if (position != end - 1) throw TokenError(position);
        position = after;
        var buffered = table.ExtendedProperties["DerivedRows"] as List<object[]>;
        var fields = table.Columns.Cast<DataColumn>().Select(c =>
            new Field(alias, ((Column)c.ExtendedProperties["Column"]!) with { Name = c.ColumnName },
                Origin: c.ExtendedProperties["Origin"] as ColumnOrigin, Deferred: buffered != null)).ToArray();
        // Capture the inner projection before the enclosing SELECT binds its own.
        var rows = buffered ?? (lateral == null ? table.Rows.Cast<DataRow>().Select(r => r.ItemArray!)
            : lateral.Choices.Cast<object[]>());
        return new(fields, rows.Select((values, i) => new Row(values!, i)), null, Derived: table);
    }
}
