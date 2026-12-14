using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // Projections precede FROM. Capture literals and positional parameters in SQL order,
    // then resolve column references against the completed source.
    delegate BoundScalar Scalar(Field[] fields, GroupPlan? plan = null);
    sealed record BoundScalar(Column Column, Func<object[], object> Read, bool Parameter = false);

    bool IsScalar => position < tokens.Count && (tokens[position].EndsWith('\'') ||
        char.IsDigit(tokens[position][0]) || tokens[position][0] is '+' or '-' or '@' or '?' ||
        tokens[position] == "(" || HasArithmetic || Same(tokens[position], "NULL") ||
        position + 1 < tokens.Count && tokens[position + 1] == "(");

    static int Priority(string token) => token switch
    {
        "*" or "/" or "%" => 2,
        _ when token[0] is '+' or '-' => 1,
        _ => 0
    };

    bool HasArithmetic
    {
        get
        {
            int after = position + 1;
            if (after < tokens.Count && tokens[after] == ".") after += 2;
            return after < tokens.Count && Priority(tokens[after]) > 0;
        }
    }

    Scalar ReadScalar(int depth = 0, int precedence = 0, bool unsigned = false)
    {
        if (depth > 64 || position == tokens.Count) throw Syntax();
        Scalar expression;
        if (Take("("))
        {
            expression = ReadScalar(depth + 1);
            Require(")");
        }
        else if (tokens[position] is "+" or "-")
        {
            string sign = Next();
            var argument = ReadScalar(depth + 1, 2);
            expression = (fields, plan) => Unary(sign, argument(fields, plan));
        }
        else expression = ScalarAtom(depth, unsigned);
        int operations = 0;
        while (position < tokens.Count && Priority(tokens[position]) > precedence)
        {
            if (++operations > 128) throw Syntax();
            // The lexer retains a sign on numeric literals after identifiers.
            string op = tokens[position][..1];
            bool attached = tokens[position].Length > 1;
            if (!attached) position++;
            var left = expression;
            var right = ReadScalar(depth + 1, Priority(op), attached);
            expression = (fields, plan) => Arithmetic(op, left(fields, plan), right(fields, plan));
        }
        return expression;
    }

    Scalar ScalarAtom(int depth, bool unsigned)
    {
        if (depth > 64 || position == tokens.Count) throw Syntax();
        if (tokens[position][0] is '@' or '?')
        {
            if (depth == 0 && !HasArithmetic) throw new SqlCeException(new SqlCeError(25951, -2147217900,
                "A parameter is not allowed in this location. Ensure that the '@' sign is in a valid location or that parameters are valid at all in this SQL statement.",
                ["", "", ""]));
            object value = ParameterValue(Next());
            var type = value switch
            {
                string s => (CeType.NVarChar, 2 * s.Length),
                byte[] bytes => (CeType.VarBinary, bytes.Length),
                int => (CeType.Int, 4), long => (CeType.BigInt, 8), short => (CeType.SmallInt, 2),
                byte => (CeType.TinyInt, 1), bool => (CeType.Bit, 2), DateTime => (CeType.DateTime, 8),
                Guid => (CeType.UniqueIdentifier, 16), decimal => (CeType.Numeric, 19),
                double => (CeType.Float, 8), float => (CeType.Real, 4), DBNull => (CeType.VarBinary, 0),
                _ => throw Syntax()
            };
            return (_, _) => new(new("", type.Item1, type.Item2, 0, true), _ => value, true);
        }
        if (ScalarLiteral(unsigned) is { } literal)
            return (_, _) => new(literal.Type with { Nullable = true }, _ => literal.Value);
        if (position + 1 >= tokens.Count || tokens[position + 1] != "(")
        {
            var reference = ReadReference();
            return (fields, plan) =>
            {
                int index = plan?.Key(reference) ?? Resolve(fields, reference);
                return new(fields[index].Column, row => row[index]);
            };
        }

        bool aggregate = IsAggregate;
        string name = Next().ToUpperInvariant();
        Require("(");
        if (aggregate)
        {
            int current = ++aggregateCount;
            bool all = Take("ALL");
            Scalar? argument = Take("*") ? null : ReadScalar(depth + 1);
            if (argument == null && (name != "COUNT" || all)) throw Syntax();
            Require(")");
            if (aggregateCount != current)
                throw new SqlCeException(new SqlCeError(25516, -2147217900,
                    "Nested aggregate expressions are not allowed.", ["", "", ""]));
            return (_, plan) => (plan ?? throw new SqlCeException(new SqlCeError(25525, -2147217900,
                "The WHERE clause cannot refer to aggregate expressions.", ["", "", ""]))).Bind(name, argument);
        }
        var arguments = new List<Scalar>();
        if (!Take(")"))
        {
            do arguments.Add(ReadScalar(depth + 1)); while (Take(","));
            Require(")");
        }
        var (min, max) = name switch
        {
            "GETDATE" or "NEWID" => (0, 0),
            "LEN" or "DATALENGTH" or "UPPER" or "LOWER" or "LTRIM" or "RTRIM" or "ISNULL" => (1, 1),
            "REPLICATE" => (2, 2),
            "SUBSTRING" or "REPLACE" => (3, 3),
            "CHARINDEX" => (2, 3),
            "COALESCE" => (2, int.MaxValue),
            _ => throw Syntax()
        };
        if (arguments.Count < min || arguments.Count > max)
        {
            var error = new SqlCeError(25946, -2147217900,
                $"The number of arguments specified for the function is not correct. [ Minimum argument count = {min}, Maximum argument count = {max},Name of function(if known) = {name} ]",
                [name, "", ""]);
            error.NumericErrorParameters[0] = min;
            error.NumericErrorParameters[1] = max;
            throw new SqlCeException(error);
        }
        return (fields, plan) => BindFunction(name, arguments.Select(a => a(fields, plan)).ToArray());
    }

    BoundScalar BindFunction(string name, BoundScalar[] operands)
    {
        if (name == "COALESCE")
        {
            var types = operands.Select(o => o.Column).Where(c => c.Code != CeType.VarBinary || c.Size != 0).ToArray();
            if (types.Length == 0) return new(new("", CeType.Int, 4, 0, true), _ => DBNull.Value);
            if (types.Any(c => c.Type != types[0].Type)) throw Syntax();
            var result = new Column("", types[0].Code, types.Max(c => c.Size), 0, true, types[0].Precision, types[0].Scale);
            return new(result, row =>
            {
                foreach (var operand in operands)
                    if (operand.Read(row) is not DBNull and var value) return value;
                return DBNull.Value;
            });
        }
        Column column = name switch
        {
            "ISNULL" => new("", CeType.Bit, 2, 0, true),
            "LEN" or "DATALENGTH" or "CHARINDEX" => new("", CeType.Int, 4, 0, true),
            "NEWID" => new("", CeType.UniqueIdentifier, 16, 0, true),
            "GETDATE" => new("", CeType.DateTime, 8, 0, true),
            _ => new("", CeType.NVarChar, 8000, 0, true)
        };
        object Evaluate(object[] row)
        {
            if (name == "NEWID") return Guid.NewGuid();
            if (name == "GETDATE") return timestamp ??= new SqlTypes.SqlDateTime(DateTime.Now).Value;
            object first = operands[0].Read(row);
            if (name == "ISNULL") return first is DBNull;
            if (first is DBNull) return DBNull.Value;
            if (name == "DATALENGTH") return first switch
            {
                string s => s.Length * 2, byte[] bytes => bytes.Length, _ => operands[0].Column.Size
            };
            string text = Convert.ToString(first, CultureInfo.InvariantCulture)!;
            switch (name)
            {
                case "LEN": return text.TrimEnd(' ').Length;
                case "UPPER": return text.ToUpperInvariant();
                case "LOWER": return text.ToLowerInvariant();
                case "LTRIM": return text.TrimStart(' ');
                case "RTRIM": return text.TrimEnd(' ');
            }
            object second = operands[1].Read(row);
            object third = operands.Length > 2 ? operands[2].Read(row) : 1;
            if (second is DBNull || third is DBNull) return DBNull.Value;
            if (name == "REPLICATE")
            {
                int count = Convert.ToInt32(second, CultureInfo.InvariantCulture);
                if (count < 0) return DBNull.Value;
                if (text.Length == 0) return "";
                return string.Concat(Enumerable.Repeat(text, Math.Min(count, 4000 / text.Length)));
            }
            if (name == "SUBSTRING")
            {
                long start = (long)Convert.ToInt32(second, CultureInfo.InvariantCulture) - 1;
                int length = Convert.ToInt32(third, CultureInfo.InvariantCulture);
                if (length < 0) throw new SqlCeException(new SqlCeError(25922, -2147467259,
                    "The specified argument value for the function is not valid. [ Argument # = 0,Name of function(if known) =  ]",
                    ["", "", ""]));
                int begin = (int)Math.Clamp(start, 0, text.Length);
                return text[begin..(int)Math.Clamp(start + length, begin, text.Length)];
            }
            string other = Convert.ToString(second, CultureInfo.InvariantCulture)!;
            if (name == "CHARINDEX")
            {
                int start = Math.Max(1, Convert.ToInt32(third, CultureInfo.InvariantCulture)) - 1;
                return text.Length == 0 || start > other.Length ? 0 : other.IndexOf(text, start, StringComparison.OrdinalIgnoreCase) + 1;
            }
            if (other.Length == 0) return text;
            string replacement = Convert.ToString(third, CultureInfo.InvariantCulture)!;
            var output = new System.Text.StringBuilder();
            int from = 0, match;
            while ((match = text.IndexOf(other, from, StringComparison.Ordinal)) >= 0)
            {
                if ((long)output.Length + match - from + replacement.Length > 4000) return DBNull.Value;
                output.Append(text, from, match - from).Append(replacement);
                from = match + other.Length;
            }
            if ((long)output.Length + text.Length - from > 4000) return DBNull.Value;
            return output.Append(text, from, text.Length - from).ToString();
        }
        return new(column, Evaluate);
    }
}
