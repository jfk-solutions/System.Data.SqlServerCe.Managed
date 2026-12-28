using System.Runtime.CompilerServices;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal bool IsCommittedSnapshot => committed != null;
    internal bool HasPendingRows(string table) => batches.ContainsKey(table);
    internal IEnumerable<Definition> ManagedIndexes(string table) =>
        Definitions().Where(d => d.Kind == "INDEX" && Same(d.Target, table));

    internal bool DropManagedIndex(string table, string index)
    {
        if (!HasDefinitionTable || !ManagedIndexes(table).Any(d => Same(d.Name, index))) return false;
        DropDefinition(index, "INDEX");
        return true;
    }

    internal object[] ReadManagedEntry(Heap heap, int pointer) =>
        heap.Decode(heap.ExpandOlderRow(IndexedRecord(heap.IndexOwner!.Value, pointer)));

    internal void GuardIndexName(string table, string index)
    {
        if (catalog.Any(r => Short(r, 15) == 2 && Same(Name(r, 0), table) && Same(Name(r, 1), index)) ||
            HasDefinitionTable && ManagedIndexes(table).Any(d => Same(d.Name, index)))
            throw new ArgumentException("Duplicate index name.");
    }
}

internal sealed partial class Statement
{
    bool ExtendedIndex()
    {
        // Leave ordinary CE key lists on the native storage path.
        int i = position;
        while (i < tokens.Count && DecodeIdentifier(tokens[i]) != null)
        {
            i++;
            if (i < tokens.Count && (Same(tokens[i], "ASC") || Same(tokens[i], "DESC"))) i++;
            if (i >= tokens.Count) return false;
            if (tokens[i] == ")") return i + 1 < tokens.Count && Same(tokens[i + 1], "WHERE");
            if (tokens[i++] != ",") return true;
        }
        return true;
    }

    void CreateManagedIndex(SqlCeConnection connection, string table, string index, bool unique)
    {
        if (unique || Same(table, Sdf.ObjectTable) || table.StartsWith("__", StringComparison.Ordinal))
            throw new NotSupportedException("Managed indexes require a non-unique key on a user table.");
        int end = tokens.Count - (tokens[^1] == ";" ? 1 : 0);
        string sql = string.Join(" ", tokens.Skip(position - 1).Take(end - position + 1));
        if (schemaOnly) return;
        using var write = SchemaWrite(connection, table);
        var db = TargetSnapshot(connection);
        if (!temporaryTarget && !db.HasDefinitionTable &&
            !(AppContext.TryGetSwitch("System.Data.SqlServerCe.Managed.CreateIndexMetadata", out bool allow) && allow))
            throw new NotSupportedException("Set System.Data.SqlServerCe.Managed.CreateIndexMetadata to allow indexes to create SqlCeManagedDefinitions.");
        db.GuardIndexName(table, index);
        var item = new Sdf.Definition(index, "INDEX", table, sql);
        var heap = db.Table(table, false, indexOnly: true);
        var spec = BindManagedIndex(db, heap, item);
        // Reject invalid expressions on existing rows before publishing DDL.
        BuildEntries(db, heap, spec);
        db.Define(item);
        ApplyTarget(connection, db);
    }

    sealed record IndexSpec(string[] Key, string[] Filter, BoundScalar Bound, Test? Include, bool Descending, int[] Inputs);
    readonly record struct Entry(object Key, int Pointer);

    static IndexSpec BindManagedIndex(Sdf db, Heap heap, Sdf.Definition item)
    {
        var parser = RowExpression(db, item.Sql);
        var fields = Fields(heap.Name!, heap.Columns, db, heap.Name);
        var used = TrackColumns(fields, fields.Length);
        parser.Require("(");
        var scalar = parser.ReadScalar();
        var key = parser.tokens.Skip(1).Take(parser.position - 1).ToArray();
        var bound = parser.BindScalar(scalar, fields);
        if (!scalar.HasColumn(fields) || bound.Column.Long || bound.Column.Code is CeType.Binary or CeType.VarBinary)
            throw new NotSupportedException("Expected a sortable scalar key over base columns.");
        bool descending = !parser.Take("ASC") && parser.Take("DESC");
        parser.Require(")");
        string[] filter = [];
        Test? include = null;
        if (parser.Take("WHERE"))
        {
            filter = parser.tokens.Skip(parser.position).ToArray();
            include = parser.Expression(db, fields, 0);
        }
        if (parser.position != parser.tokens.Count) throw Syntax();
        return new(key, filter, bound, include, descending, Enumerable.Range(0, used.Length).Where(i => used[i]).ToArray());
    }

    static Entry[] BuildEntries(Sdf db, Heap heap, IndexSpec spec)
    {
        var entries = new List<Entry>();
        using var reader = new Sdf.HeapReader(db, heap, [], int.MaxValue);
        var row = new object[heap.Columns.Length];
        while (reader.ReadRecord() is { IsEmpty: false } record)
        {
            heap.DecodePredicate(record, spec.Inputs, row);
            if (spec.Include != null && spec.Include(row) != true) continue;
            entries.Add(new(spec.Bound.Read(row), reader.Pointer));
        }
        entries.Sort((x, y) => Compare(x.Key, y.Key, db.Collation));
        return entries.ToArray();
    }

    // Only immutable snapshots share sorted keys. A new publication gets a
    // fresh cache even when a native writer changed the same file in place.
    static readonly ConditionalWeakTable<Sdf, Dictionary<string, Entry[]>> ManagedEntries = new();

    static Entry[] Entries(Sdf db, Heap heap, Sdf.Definition item, IndexSpec spec)
    {
        if (!db.IsCommittedSnapshot) return BuildEntries(db, heap, spec);
        var cache = ManagedEntries.GetOrCreateValue(db);
        lock (cache)
        {
            if (!cache.TryGetValue(item.Name, out var entries))
                cache.Add(item.Name, entries = BuildEntries(db, heap, spec));
            return entries;
        }
    }

    // Match whole predicates only. A matching prefix before OR is insufficient
    // to prove that every qualifying row is present in a filtered index.
    bool IndexMatch(IndexSpec spec, out string op, out int operand)
    {
        op = "";
        operand = -1;
        int start = position + 1, end = start, depth = 0;
        while (end < tokens.Count)
        {
            string token = tokens[end];
            if (depth == 0 && (token is ")" or ";" || token.ToUpperInvariant() is
                "GROUP" or "ORDER" or "HAVING" or "OFFSET" or "LIMIT" or "UNION" or "EXCEPT" or "INTERSECT")) break;
            if (token == "(") depth++;
            if (token == ")") depth--;
            if (depth == 0 && Same(token, "OR")) return false;
            end++;
        }
        bool Matches(int at, string[] expected)
        {
            if (at < start || at + expected.Length > end) return false;
            for (int i = 0; i < expected.Length; i++)
            {
                string part = expected[i];
                if (part.EndsWith('\'') ? part != tokens[at + i] : !Same(part, tokens[at + i])) return false;
            }
            return true;
        }
        int count = spec.Filter.Length;
        if (count > 0)
        {
            if (Matches(start, spec.Filter))
            {
                start += count;
                if (start == end) return true;
                if (!Same(tokens[start++], "AND")) return false;
            }
            else if (Matches(end - count, spec.Filter) && end - count > start && Same(tokens[end - count - 1], "AND"))
                end -= count + 1;
            else return false;
        }
        if (end - start < 3) return false;
        if (end - start != spec.Key.Length + 2 || !Matches(start, spec.Key))
        {
            // The lexer keeps the sign attached in Id+1 and splits it in Id + 1.
            // Normalize only a binary operator immediately after a field name.
            static IEnumerable<string> Parts(IEnumerable<string> expression)
            {
                string? previous = null;
                foreach (string part in expression)
                {
                    if (part.Length > 1 && part[0] is '+' or '-' && previous != null &&
                        DecodeIdentifier(previous) != null && previous.ToUpperInvariant() is not ("THEN" or "ELSE" or "WHEN"))
                    {
                        yield return part[..1];
                        yield return part[1..];
                    }
                    else yield return part;
                    previous = part;
                }
            }
            if (!Parts(spec.Key).SequenceEqual(Parts(tokens.Skip(start).Take(end - start - 2)))) return false;
        }
        op = tokens[end - 2];
        operand = end - 1;
        string tokenValue = tokens[operand];
        return op is "=" or "<" or "<=" or ">" or ">=" &&
            (tokenValue[0] is '@' or '?' || IsNumericToken(tokenValue) ||
             tokenValue.EndsWith('\'') && spec.Bound.Column.Type == typeof(string));
    }

    Source? ManagedSource(Sdf db, Heap heap, string alias)
    {
        if (!db.HasDefinitionTable || heap.IndexOwner == null || rowRequest != null || db.HasPendingRows(heap.Name!) ||
            position >= tokens.Count || !Same(tokens[position], "WHERE")) return null;
        foreach (var item in db.ManagedIndexes(heap.Name!))
        {
            var spec = BindManagedIndex(db, heap, item);
            if (!IndexMatch(spec, out string op, out int operand)) continue;
            object? bound = null;
            if (operand >= 0 && !schemaOnly)
            {
                var saved = (position, parameterIndex);
                try
                {
                    position = operand;
                    var column = spec.Bound.Column;
                    bound = ComparisonValue(ComparisonOperand(column, tokens[operand]), column, tokens[operand]);
                }
                finally { (position, parameterIndex) = saved; }
            }
            if (explanation != null)
                explanation[^1] = (operand < 0 ? "SCAN " : "SEARCH ") + heap.Name + " USING MANAGED INDEX " + item.Name;
            IEnumerable<Row> Read()
            {
                if (bound is DBNull) yield break;
                var entries = Entries(db, heap, item, spec);
                int Boundary(bool upper)
                {
                    int lo = 0, hi = entries.Length;
                    while (lo < hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        int cmp = Compare(entries[mid].Key, bound!, db.Collation);
                        if (cmp < 0 || upper && cmp == 0) lo = mid + 1;
                        else hi = mid;
                    }
                    return lo;
                }
                int start = op is "=" or ">" or ">=" ? Boundary(op == ">") : 0;
                int end = op is "=" or "<" or "<=" ? Boundary(op != "<") : entries.Length;
                for (int i = start; i < end; i++)
                {
                    int index = spec.Descending ? end - 1 - (i - start) : i;
                    yield return new Row(db.ReadManagedEntry(heap, entries[index].Pointer), i);
                }
            }
            // The SQL predicate still runs over the selected candidates.
            return BindComputed(db, heap.Name!, alias, heap.Columns)?.Project(Read()) ??
                new Source(Fields(alias, heap.Columns, db, heap.Name), Read(), null);
        }
        return null;
    }
}
