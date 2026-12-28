namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // A window is a projection over the filtered (and possibly grouped) rows.
    // Its order determines peers, never the final order of the SELECT.
    sealed record WindowSpec(string Name, Scalar? Argument, int Offset, Scalar? Fallback, WindowDefinition Definition);
    sealed record WindowDefinition(string? Parent, Scalar[] Partition, (Scalar Key, bool Descending)[] Order, WindowFrame? Frame);
    readonly record struct WindowFrame(bool Peers, long First, long Last);

    bool StartsWindow()
    {
        if (position + 1 >= tokens.Count || tokens[position + 1] != "(") return false;
        if (Same(tokens[position], "GROUP_CONCAT")) return false;
        if (!IsAggregate && tokens[position].ToUpperInvariant() is not
            ("ROW_NUMBER" or "RANK" or "DENSE_RANK" or "PERCENT_RANK" or "CUME_DIST" or "NTILE" or
                "LAG" or "LEAD" or "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE"))
            return false;
        int nesting = 0;
        for (int i = position + 1; i + 1 < tokens.Count; i++)
        {
            if (tokens[i] == "(") nesting++;
            if (tokens[i] == ")" && --nesting == 0) return Same(tokens[i + 1], "OVER");
        }
        return false;
    }

    WindowSpec ReadWindow()
    {
        string name = Next().ToUpperInvariant();
        Require("(");
        Scalar? argument = null, fallback = null;
        int offset = 1;
        switch (name)
        {
            case "ROW_NUMBER": case "RANK": case "DENSE_RANK": case "PERCENT_RANK": case "CUME_DIST": break;
            case "NTH_VALUE":
                argument = ReadScalar(1);
                Require(",");
                offset = WindowNumber();
                if (offset == 0) throw TokenError(position - 1);
                break;
            case "NTILE":
                offset = Number(int.MaxValue);
                if (offset == 0) throw TokenError(position - 1);
                break;
            case "LAG": case "LEAD":
                argument = ReadScalar(1);
                if (Take(","))
                {
                    offset = Number(int.MaxValue);
                    if (Take(",")) fallback = ReadScalar(1);
                }
                break;
            default:
                if (name is not ("COUNT" or "COUNT_BIG") || !Take("*")) argument = ReadScalar(1);
                break;
        }
        Require(")");
        Require("OVER");
        WindowDefinition definition = position < tokens.Count && tokens[position] == "("
            ? ReadWindowDefinition() : new(Identifier(), [], [], null);
        return new(name, argument, offset, fallback, definition);
    }

    int WindowNumber()
    {
        if (position == tokens.Count || tokens[position][0] is not ('?' or '@')) return Number(int.MaxValue);
        object value = ParameterValue(Next());
        return value switch
        {
            int n when n >= 0 => n,
            long n when n is >= 0 and <= int.MaxValue => (int)n,
            short n when n >= 0 => n,
            byte n => n,
            DBNull when schemaOnly => 1,
            _ => throw TokenError(position - 1)
        };
    }

    WindowDefinition ReadWindowDefinition()
    {
        Require("(");
        string? parent = position < tokens.Count &&
            tokens[position].ToUpperInvariant() is not (")" or "PARTITION" or "ORDER" or "ROWS" or "RANGE")
            ? Identifier() : null;
        var partition = new List<Scalar>();
        var order = new List<(Scalar, bool)>();
        if (Take("PARTITION"))
        {
            Require("BY");
            do partition.Add(ReadScalar(1)); while (Take(","));
        }
        if (Take("ORDER"))
        {
            Require("BY");
            do
            {
                var key = ReadScalar(1);
                bool desc = Take("DESC");
                if (!desc) Take("ASC");
                order.Add((key, desc));
            } while (Take(","));
        }
        WindowFrame? frame = null;
        bool rows = Take("ROWS");
        if (rows || Take("RANGE"))
        {
            long Bound(bool first)
            {
                if (Take("CURRENT")) { Require("ROW"); return 0; }
                if (Take("UNBOUNDED"))
                {
                    Require(first ? "PRECEDING" : "FOLLOWING");
                    return first ? long.MinValue : long.MaxValue;
                }
                if (!rows) throw TokenError(position);
                int n = WindowNumber();
                if (Take("PRECEDING")) return -n;
                Require("FOLLOWING");
                return n;
            }
            bool between = Take("BETWEEN");
            long first = Bound(true);
            if (between) Require("AND");
            long last = between ? Bound(false) : 0;
            if (Math.Sign(first) > Math.Sign(last)) throw Syntax();
            frame = new(!rows, first, last);
        }
        Require(")");
        return new(parent, partition.ToArray(), order.ToArray(), frame);
    }

    sealed record WindowPlan(WindowSpec Spec, Column Type, BoundScalar? Argument, BoundScalar? Fallback,
        BoundScalar[] Partition, BoundScalar[] Order);

    WindowPlan BindWindow(WindowSpec spec, Field[] fields, GroupPlan? plan)
    {
        var argument = spec.Argument == null ? null : BindScalar(spec.Argument, fields, plan);
        var fallback = spec.Fallback == null ? null : BindScalar(spec.Fallback, fields, plan);
        Column type = spec.Name switch
        {
            "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "NTILE" => new("", CeType.BigInt, 8, 0, false),
            "PERCENT_RANK" or "CUME_DIST" => new("", CeType.Float, 8, 0, false),
            "LAG" or "LEAD" or "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE" =>
                argument!.Column with { Name = "", Nullable = true, Identity = null, Default = null },
            _ => Aggregate.Type(spec.Name, argument?.Column)
        };
        var window = new WindowPlan(spec, type, argument, fallback, [], []);
        return spec.Definition.Parent == null ? BindKeys(window, fields, plan) : window;
    }

    WindowPlan BindKeys(WindowPlan window, Field[] fields, GroupPlan? plan)
    {
        var definition = window.Spec.Definition;
        BoundScalar Bind(Scalar s) => BindScalar(s, fields, plan);
        return window with
        {
            Partition = definition.Partition.Select(Bind).ToArray(),
            Order = definition.Order.Select(key => Bind(key.Key)).ToArray()
        };
    }

    // Definitions belong to one SELECT. Resolve references after HAVING so
    // positional parameters are consumed in the order written in the query.
    void ResolveWindows(List<WindowPlan> windows, Field[] fields, GroupPlan? plan)
    {
        Dictionary<string, WindowDefinition>? definitions = null;
        if (Take("WINDOW"))
        {
            definitions = new(StringComparer.OrdinalIgnoreCase);
            do
            {
                string name = Identifier();
                Require("AS");
                if (!definitions.TryAdd(name, ReadWindowDefinition())) throw Syntax();
            } while (Take(","));
            foreach (var name in definitions.Keys.ToArray()) definitions[name] = ResolveDefinition(definitions[name], 0);
        }
        WindowDefinition ResolveDefinition(WindowDefinition spec, int depth)
        {
            if (spec.Parent == null) return spec;
            if (depth >= 64 || definitions == null || !definitions.TryGetValue(spec.Parent, out var parent))
                throw Syntax();
            parent = ResolveDefinition(parent, depth + 1);
            if (spec.Partition.Length > 0 || parent.Order.Length > 0 && spec.Order.Length > 0 ||
                parent.Frame != null && (spec.Order.Length > 0 || spec.Frame != null)) throw Syntax();
            return new(null, parent.Partition, spec.Order.Length == 0 ? parent.Order : spec.Order, spec.Frame ?? parent.Frame);
        }
        for (int i = 0; i < windows.Count; i++)
        {
            var window = windows[i];
            if (window.Spec.Definition.Parent == null) continue;
            var spec = window.Spec with { Definition = ResolveDefinition(window.Spec.Definition, 0) };
            windows[i] = BindKeys(window with { Spec = spec }, fields, plan);
        }
    }

    static IEnumerable<Row> EvaluateWindows(IEnumerable<Row> source, List<WindowPlan> windows, TextSort collation)
    {
        var rows = source.Select(row =>
        {
            var values = new object[row.Values.Length + windows.Count];
            row.Values.CopyTo(values, 0);
            return new Row(values, row.Index);
        }).ToArray();
        for (int i = 0; i < windows.Count; i++)
        {
            var window = windows[i];
            if (window.Partition.Length == 0) FillWindow(rows, windows.Count - i, window, collation);
            else
                foreach (var group in rows.GroupBy(r => window.Partition.Select(p => p.Read(r.Values)).ToArray(),
                             new ValueComparer(collation)))
                    FillWindow(group.ToArray(), windows.Count - i, window, collation);
        }
        foreach (var row in rows) yield return row;
    }

    static void FillWindow(Row[] rows, int slot, WindowPlan plan, TextSort collation)
    {
        if (rows.Length == 0) return;
        var spec = plan.Spec;
        var definition = spec.Definition;
        var frame = definition.Frame ?? new WindowFrame(true, long.MinValue, plan.Order.Length == 0 ? long.MaxValue : 0);
        // Compute each order key once. Use the original ordinal to stabilize ties.
        var keys = plan.Order.Select(k => rows.Select(r => k.Read(r.Values)).ToArray()).ToArray();
        int CompareKeys(int x, int y)
        {
            for (int k = 0; k < keys.Length; k++)
            {
                int cmp = definition.Order[k].Descending ? Compare(keys[k][y], keys[k][x], collation)
                    : Compare(keys[k][x], keys[k][y], collation);
                if (cmp != 0) return cmp;
            }
            return 0;
        }
        var indices = Enumerable.Range(0, rows.Length).ToArray();
        if (keys.Length > 0) Array.Sort(indices, (x, y) =>
        {
            int order = CompareKeys(x, y);
            return order == 0 ? x.CompareTo(y) : order;
        });
        // Ranking functions and COUNT(*) need no per-row argument buffer.
        var input = plan.Argument is { } argument ? indices.Select(i => argument.Read(rows[i].Values)).ToArray() : null;
        var state = new WindowAggregate(plan, collation);
        int rank = 0, dense = 0, end = 0, start = 0, peerEnd = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            var values = rows[indices[i]].Values;
            if (i == peerEnd)
            {
                rank = i;
                dense++;
                do peerEnd++; while (peerEnd < rows.Length && CompareKeys(indices[i], indices[peerEnd]) == 0);
            }
            object result;
            switch (spec.Name)
            {
                case "ROW_NUMBER": result = i + 1L; break;
                case "RANK": result = rank + 1L; break;
                case "DENSE_RANK": result = (long)dense; break;
                case "PERCENT_RANK": result = rows.Length == 1 ? 0d : (double)rank / (rows.Length - 1); break;
                case "CUME_DIST": result = (double)peerEnd / rows.Length; break;
                case "NTILE":
                    long width = rows.Length / spec.Offset, extra = rows.Length % spec.Offset;
                    long boundary = extra * (width + 1);
                    result = i < boundary ? 1 + i / (width + 1) : 1 + extra + (i - boundary) / width;
                    break;
                case "LAG": case "LEAD":
                    long target = spec.Name == "LAG" ? i - (long)spec.Offset : i + (long)spec.Offset;
                    result = target >= 0 && target < rows.Length ? input![target]
                        : plan.Fallback == null ? DBNull.Value : AssignmentValue(plan.Fallback.Read(values), plan.Type);
                    break;
                default:
                    int first = frame.First == long.MinValue ? 0 : frame.Peers ? rank :
                        (int)Math.Clamp(i + frame.First, 0, rows.Length);
                    int limit = frame.Last == long.MaxValue ? rows.Length : frame.Peers ? peerEnd :
                        (int)Math.Clamp(i + frame.Last + 1, 0, rows.Length);
                    if (spec.Name is "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE")
                    {
                        long index = spec.Name == "LAST_VALUE" ? limit - 1 : first + (long)spec.Offset - 1;
                        result = index >= first && index < limit ? input![index] : DBNull.Value;
                        break;
                    }
                    // A frame starting after the current row can skip an
                    // entire prefix. Never subtract values not yet added.
                    while (start < first && start < end) state.Change(input, start++, -1);
                    start = first;
                    end = Math.Max(end, first);
                    while (end < limit) state.Change(input, end++, 1);
                    result = state.Value();
                    break;
            }
            values[^slot] = result;
        }
    }

    // Frames advance monotonically. Add and remove each value at most once.
    sealed class WindowAggregate(WindowPlan plan, TextSort collation)
    {
        readonly SortedDictionary<object, int>? extrema = plan.Spec.Name is "MIN" or "MAX"
            ? new(Comparer<object>.Create((a, b) => plan.Spec.Name == "MIN" ? Compare(a, b, collation) : Compare(b, a, collation)))
            : null;
        int count;
        NumericTotal numeric;
        decimal total;
        double floating;

        internal void Change(object[]? input, int index, int direction)
        {
            if (input == null) { count += direction; return; }
            object value = input[index];
            if (value is DBNull) return;
            count += direction;
            if (extrema != null)
            {
                int n = extrema.GetValueOrDefault(value) + direction;
                if (n == 0) extrema.Remove(value);
                else extrema[value] = n;
            }
            else if (plan.Spec.Name is not ("COUNT" or "COUNT_BIG"))
            {
                if (plan.Type.Code == CeType.Numeric) numeric.Change(value, direction);
                else if (plan.Type.Code == CeType.Float) floating += direction * AsDouble(value);
                else
                {
                    try { total += direction * Convert.ToDecimal(value); }
                    catch (OverflowException) { throw ArithmeticError(); }
                }
            }
        }

        internal object Value()
        {
            if (plan.Spec.Name == "COUNT_BIG") return (long)count;
            if (plan.Spec.Name == "COUNT") return count;
            if (count == 0) return DBNull.Value;
            if (extrema != null) return extrema.First().Key;
            int divisor = plan.Spec.Name == "AVG" ? count : 1;
            if (plan.Type.Code == CeType.Float) return floating / divisor;
            try
            {
                if (plan.Type.Code == CeType.Numeric)
                    return numeric.Result(plan.Type, plan.Argument!.Column, divisor, plan.Spec.Name == "AVG");
                decimal value = total / divisor;
                return plan.Type.Code switch
                {
                    CeType.Int => (object)(int)value,
                    CeType.BigInt => (long)value,
                    CeType.Money => decimal.Round(value, 4, MidpointRounding.ToZero),
                    _ => throw Syntax()
                };
            }
            catch (OverflowException) { throw ArithmeticError(); }
        }
    }
}
