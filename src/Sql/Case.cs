namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // WHEN predicates are read before FROM. Keep their token ranges and the
    // starting positional parameter so they can bind against the same fields.
    readonly record struct When(int Start, int End, int Parameter);
    Sdf? scalarDatabase;
    int caseDepth;

    When ReadCondition(string delimiter)
    {
        int begin = position, first = parameterIndex, nested = 0, subquery = -1;
        while (position < tokens.Count)
        {
            if (nested == 0 && Same(tokens[position], delimiter)) break;
            // The outer SELECT must group even if its only aggregate occurs
            // in the deferred condition. Nested SELECTs own their aggregates.
            if (subquery == -1)
            {
                if (Same(tokens[position], "SELECT")) subquery = nested;
                else if (IsAggregate) aggregateCount++;
            }
            string token = Next();
            if (token == "?") parameterIndex++;
            else if (token == "(" || Same(token, "CASE")) nested++;
            else if ((token == ")" || Same(token, "END")) && --nested < 0) throw Syntax();
            if (nested < subquery) subquery = -1;
        }
        if (position == begin) throw Syntax();
        var condition = new When(begin, position, first);
        Require(delimiter);
        return condition;
    }

    Scalar ReadCase(int depth)
    {
        List<When> tests = [];
        List<Scalar> results = [];
        while (Take("WHEN"))
        {
            tests.Add(ReadCondition("THEN"));
            results.Add(ReadScalar(depth + 1));
        }
        if (tests.Count == 0) throw Syntax();
        if (Take("ELSE")) results.Add(ReadScalar(depth + 1));
        Require("END");
        return new("CASE", results.ToArray(), Conditions: tests.ToArray());
    }

    BoundScalar BindCase(Scalar expression, Field[] fields, GroupPlan? plan)
    {
        var conditions = expression.Conditions!;
        var tests = new Test[conditions.Length];
        var saved = (position, parameterIndex, aggregateCount);
        if (caseDepth >= 64 || scalarDatabase == null) throw Syntax();
        caseDepth++;
        try
        {
            for (int i = 0; i < tests.Length; i++)
            {
                position = conditions[i].Start;
                parameterIndex = conditions[i].Parameter;
                tests[i] = Expression(scalarDatabase, fields, caseDepth, plan);
                if (position != conditions[i].End) throw Syntax();
            }
        }
        finally
        {
            caseDepth--;
            (position, parameterIndex, aggregateCount) = saved;
        }
        var values = expression.Arguments.Select(a => BindScalar(a, fields, plan, false)).ToArray();
        var result = values.Select(v => v.Column).Aggregate(UnionColumn) with
        {
            Name = "", Nullable = true, Identity = null, Default = null
        };
        object Evaluate(object[] row)
        {
            int i = 0;
            while (i < tests.Length && tests[i](row) != true) i++;
            if (i == values.Length) return DBNull.Value;
            var selected = values[i];
            object value = selected.Read(row);
            return value is DBNull || selected.Column.Type == result.Type
                ? value : CastValue(value, selected.Column, result, 0);
        }
        return new(result, Evaluate);
    }
}
