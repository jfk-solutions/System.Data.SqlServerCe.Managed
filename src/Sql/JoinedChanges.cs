namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    sealed record ChangeSource(int Start, int Body, string Table, string Alias);

    ChangeSource? FindChangeSource(string target)
    {
        int depth = 0;
        for (int i = position; i < tokens.Count; i++)
        {
            if (tokens[i] == "(") depth++;
            else if (tokens[i] == ")") depth--;
            else if (depth == 0 && Same(tokens[i], "WHERE")) break;
            else if (depth == 0 && Same(tokens[i], "FROM"))
            {
                int saved = position;
                position = i + 1;
                string table = Identifier();
                string alias = Alias() ?? table;
                if (!Same(alias, target) && !Same(table, target))
                    throw new NotSupportedException("The first FROM table must be the modification target.");
                var result = new ChangeSource(i, position, table, alias);
                position = saved;
                return result;
            }
        }
        return null;
    }

    // Bind the FROM fields before resolving SET, while retaining the SQL
    // parameter order. Seed joins with the writable heap's own row ordinals.
    (Source Source, int End, int Parameters) ChangeJoin(Sdf db, Heap heap, ChangeSource change)
    {
        var saved = (position, parameterIndex);
        for (int i = position; i < change.Start; i++)
            if (tokens[i] == "?") parameterIndex++;
        position = change.Body;
        IEnumerable<Row> Targets()
        {
            for (int i = 0; i < heap.Rows.Count; i++) yield return new(heap.Decode(heap.Rows[i]), i);
        }
        var target = BindComputed(db, change.Table, change.Alias, heap.Columns)?.Project(Targets()) ??
            new Source(Fields(change.Alias, heap.Columns, db, change.Table), Targets(), heap);
        var source = From(db, 0, schemaOnly, false, false, false, null, target: target);
        var result = (source, position, parameterIndex);
        (position, parameterIndex) = saved;
        return result;
    }

    static Dictionary<int, object[]> ChangeMatches(Source source, Func<object[], bool> matches, bool update)
    {
        var selected = new Dictionary<int, object[]>();
        foreach (var row in source.Rows)
        {
            if (row.Index < 0 || !matches(row.Values)) continue;
            if (!selected.TryAdd(row.Index, row.Values) && update)
                throw new InvalidOperationException("Multiple source rows matched one UPDATE target.");
        }
        return selected;
    }
}
