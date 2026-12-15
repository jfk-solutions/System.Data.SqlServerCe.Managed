namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // A window is a projection over the filtered (and possibly grouped) rows.
    // Its order determines peers, never the final order of the SELECT.
    sealed record WindowSpec(string Name, Scalar? Argument, int Offset, Scalar? Fallback,
        Scalar[] Partition, (Scalar Key, bool Descending)[] Order, int Preceding, bool Peers, bool Whole);

    bool StartsWindow()
    {
        if (position + 1 >= tokens.Count || tokens[position + 1] != "(") return false;
        if (Same(tokens[position], "GROUP_CONCAT")) return false;
        if (!IsAggregate && tokens[position].ToUpperInvariant() is not
            ("ROW_NUMBER" or "RANK" or "DENSE_RANK" or "NTILE" or "LAG" or "LEAD" or "FIRST_VALUE" or "LAST_VALUE"))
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
            case "ROW_NUMBER": case "RANK": case "DENSE_RANK": break;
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
        Require("(");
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
        bool whole = order.Count == 0, peers = true;
        int preceding = int.MaxValue;
        bool rows = Take("ROWS");
        if (rows || Take("RANGE"))
        {
            peers = !rows;
            bool between = Take("BETWEEN");
            if (Take("UNBOUNDED")) Require("PRECEDING");
            else if (rows)
            {
                preceding = Number(int.MaxValue);
                Require("PRECEDING");
            }
            else throw TokenError(position);
            whole = false;
            if (between)
            {
                Require("AND");
                if (preceding == int.MaxValue && Take("UNBOUNDED")) { Require("FOLLOWING"); whole = true; }
                else { Require("CURRENT"); Require("ROW"); }
            }
        }
        Require(")");
        return new(name, argument, offset, fallback, partition.ToArray(), order.ToArray(), preceding, peers, whole);
    }

    sealed record WindowPlan(WindowSpec Spec, Column Type, BoundScalar? Argument, BoundScalar? Fallback,
        BoundScalar[] Partition, BoundScalar[] Order);

    WindowPlan BindWindow(WindowSpec spec, Field[] fields, GroupPlan? plan)
    {
        BoundScalar Bind(Scalar s) => BindScalar(s, fields, plan);
        var argument = spec.Argument == null ? null : Bind(spec.Argument);
        var fallback = spec.Fallback == null ? null : Bind(spec.Fallback);
        Column type = spec.Name switch
        {
            "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "NTILE" => new("", CeType.BigInt, 8, 0, false),
            "LAG" or "LEAD" or "FIRST_VALUE" or "LAST_VALUE" =>
                argument!.Column with { Name = "", Nullable = true, Identity = null, Default = null },
            _ => Aggregate.Type(spec.Name, argument?.Column)
        };
        return new(spec, type, argument, fallback, spec.Partition.Select(Bind).ToArray(),
            spec.Order.Select(key => Bind(key.Key)).ToArray());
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
        // Compute each order key once. Use the original ordinal to stabilize ties.
        var keys = plan.Order.Select(k => rows.Select(r => k.Read(r.Values)).ToArray()).ToArray();
        int CompareKeys(int x, int y)
        {
            for (int k = 0; k < keys.Length; k++)
            {
                int cmp = spec.Order[k].Descending ? Compare(keys[k][y], keys[k][x], collation)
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
        var input = indices.Select(i => plan.Argument?.Read(rows[i].Values) ?? 1).ToArray();
        var state = new WindowAggregate(plan, collation);
        int rank = 0, dense = 0, end = 0, start = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            var values = rows[indices[i]].Values;
            if (i == 0 || CompareKeys(indices[i - 1], indices[i]) != 0) { rank = i; dense++; }
            object result;
            switch (spec.Name)
            {
                case "ROW_NUMBER": result = i + 1L; break;
                case "RANK": result = rank + 1L; break;
                case "DENSE_RANK": result = (long)dense; break;
                case "NTILE":
                    long width = rows.Length / spec.Offset, extra = rows.Length % spec.Offset;
                    long boundary = extra * (width + 1);
                    result = i < boundary ? 1 + i / (width + 1) : 1 + extra + (i - boundary) / width;
                    break;
                case "LAG": case "LEAD":
                    long target = spec.Name == "LAG" ? i - (long)spec.Offset : i + (long)spec.Offset;
                    result = target >= 0 && target < input.Length ? input[target]
                        : plan.Fallback == null ? DBNull.Value : AssignmentValue(plan.Fallback.Read(values), plan.Type);
                    break;
                default:
                    int first = Math.Max(0, i - spec.Preceding);
                    int limit = spec.Whole ? input.Length : i + 1;
                    if (spec.Peers && !spec.Whole)
                    {
                        limit = Math.Max(limit, end);
                        while (limit < input.Length && CompareKeys(indices[i], indices[limit]) == 0) limit++;
                    }
                    if (spec.Name is "FIRST_VALUE" or "LAST_VALUE")
                    {
                        end = limit;
                        result = input[spec.Name == "FIRST_VALUE" ? first : limit - 1];
                        break;
                    }
                    while (start < first) state.Change(input[start++], -1);
                    while (end < limit) state.Change(input[end++], 1);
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

        internal void Change(object value, int direction)
        {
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
