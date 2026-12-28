using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    enum CountClause { Top, Offset, Fetch, Limit }

    // Keep the actual sort keys with the row. Re-evaluating an ORDER BY
    // expression at the boundary can change its value (e.g. NEWID()).
    sealed class TieOrder : IComparer<object>
    {
        readonly List<(Func<Row, object> Read, IComparer<object> Comparer)> terms = [];

        internal void Add(Func<Row, object> read, IComparer<object> comparer) => terms.Add((read, comparer));

        public int Compare(object? left, object? right)
        {
            if (terms.Count == 1) return terms[0].Comparer.Compare(left, right);
            var a = (object[])left!;
            var b = (object[])right!;
            for (int i = 0; i < terms.Count; i++)
            {
                int order = terms[i].Comparer.Compare(a[i], b[i]);
                if (order != 0) return order;
            }
            return 0;
        }

        (Row Row, object Key) Keyed(Row row)
        {
            if (terms.Count == 1) return (row, terms[0].Read(row));
            var key = new object[terms.Count];
            for (int i = 0; i < key.Length; i++) key[i] = terms[i].Read(row);
            return (row, key);
        }

        internal IEnumerable<Row> Take(IEnumerable<Row> source, int count,
            Func<object[], object>[]? projection, WorkTable? work, TextSort collation)
        {
            if (count == 0) yield break;
            var seen = projection == null ? null : new HashSet<object[]>(new ValueComparer(collation));
            object? boundary = null;
            foreach (var (row, key) in source.Select(Keyed).OrderBy(item => item.Key, this))
            {
                if (boundary != null && Compare(boundary, key) != 0) yield break;
                var result = row;
                if (projection != null)
                {
                    var values = new object[projection.Length];
                    for (int i = 0; i < values.Length; i++) values[i] = projection[i](row.Values);
                    work?.Track(values);
                    if (!seen!.Add(values)) continue;
                    result = row with { Values = values };
                }
                if (boundary == null && --count == 0) boundary = key;
                yield return result;
            }
        }
    }

    static SqlCeException PageError(int code, string message) =>
        new(new SqlCeError(code, -2147467259, message, ["", "", ""]));

    (int Offset, int Limit) ReadPaging(bool ordered, bool top, int limit, bool subquery, bool emptyDistinctExists)
    {
        int offset = 0;
        if (Take("LIMIT"))
        {
            if (top) throw Syntax();
            limit = RowCount(CountClause.Limit);
            if (Take("OFFSET")) offset = RowCount(CountClause.Offset);
            else if (Take(",")) (offset, limit) = (limit, RowCount(CountClause.Limit));
            return (offset, limit);
        }
        bool paging = Take("OFFSET");
        if (subquery && ordered && !top && !paging)
            throw PageError(25628, "The ORDER BY clause is invalid in subqueries unless TOP or OFFSET is also specified.");
        if (emptyDistinctExists && ordered)
            throw PageError(25571, "ORDER BY items must appear in the select list if SELECT DISTINCT is specified.");
        if (paging)
        {
            if (!ordered) throw PageError(25649, "OFFSET clause is invalid unless ORDER BY clause is specified.");
            if (top) throw PageError(25651, "TOP and OFFSET clause cannot be used together in the same query.");
            offset = RowCount(CountClause.Offset);
            if (!Take("ROW")) Require("ROWS");
        }
        if (Take("FETCH"))
        {
            if (!paging) throw PageError(25650, "FETCH clause is invalid unless OFFSET clause is specified.");
            if (!Take("FIRST")) Require("NEXT");
            limit = RowCount(CountClause.Fetch);
            if (!Take("ROW")) Require("ROWS");
            Require("ONLY");
        }
        return (offset, limit);
    }

    int RowCount(CountClause clause)
    {
        bool offset = clause == CountClause.Offset;
        string name = offset ? "OFFSET" : "TOP/FETCH";
        SqlCeException Invalid() => PageError(offset ? 25653 : 25630,
            $"Invalid expression in the {name} clause. Provide an integer constant, expression on constants or parameter.");

        bool parameter = false, arithmetic = false;
        long Expression(int depth, int precedence = 0)
        {
            if (depth > 64 || position == tokens.Count) throw Syntax();
            long result;
            if (Take("("))
            {
                result = Expression(depth + 1);
                Require(")");
            }
            else if (tokens[position][0] is '@' or '?')
            {
                if (arithmetic) throw Invalid();
                parameter = true;
                var value = Value(new Column("", CeType.BigInt, 8, 0, true));
                result = value is DBNull ? 0 : (long)value;
            }
            else if (tokens[position] is "+" or "-")
            {
                bool negative = Next() == "-";
                arithmetic = true;
                result = Expression(depth + 1, 2);
                if (negative) result = checked(-result);
            }
            else if (!long.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
                throw Invalid();

            while (position < tokens.Count)
            {
                int priority = tokens[position] switch { "+" or "-" => 1, "*" or "/" or "%" => 2, _ => 0 };
                if (priority <= precedence) break;
                if (parameter) throw Invalid();
                arithmetic = true;
                string op = Next();
                long right = Expression(depth + 1, priority);
                bool narrow = result is >= int.MinValue and <= int.MaxValue && right is >= int.MinValue and <= int.MaxValue;
                result = checked(op switch
                {
                    "+" => result + right,
                    "-" => result - right,
                    "*" => result * right,
                    "/" => result / right,
                    _ => result % right
                });
                if (narrow) result = checked((int)result);
            }
            return result;
        }

        long count;
        try
        {
            if (clause == CountClause.Top)
            {
                if (!Take("(")) return Number(int.MaxValue);
                count = Expression(0);
                Require(")");
            }
            else count = Expression(0);
        }
        catch (ArithmeticException)
        {
            throw PageError(25901, "Expression evaluation caused an overflow. [ Name of function (if known) =  ]");
        }
        if (clause == CountClause.Limit && count < 0) return int.MaxValue;
        if (count < 0) throw PageError(offset ? 25652 : 25629,
            $"The number of rows in the {name} clause must be a positive integer.");
        if (count == 0 && clause == CountClause.Fetch)
            throw PageError(25654, "The number of rows in the FETCH clause must be an integer greater than 0.");
        // The result table and source row indices are both limited to Int32.
        return (int)Math.Min(int.MaxValue, count);
    }
}
