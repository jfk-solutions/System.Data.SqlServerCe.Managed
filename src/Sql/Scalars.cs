using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // Projections precede FROM. Capture literals and positional parameters in SQL order,
    // then resolve column references against the completed source.
    sealed record Scalar(string Op, Scalar[] Arguments, Reference? Field = null,
        Literal? Constant = null, bool Parameter = false, DateUnit? Unit = null, string? Spelling = null, Column? Target = null, When[]? Conditions = null, When? QueryRange = null)
    {
        internal bool AggregateDistinct { get; init; }
        internal (Scalar Key, bool Descending)[]? AggregateOrder { get; init; }

        internal bool Matches(Scalar other, Field[] input)
        {
            if (Op != other.Op || Target != other.Target || Unit != other.Unit || Arguments.Length != other.Arguments.Length) return false;
            if (Field is { } reference)
                return other.Field is { } candidate && Resolve(input, reference) == Resolve(input, candidate);
            // Separate occurrences of the same named parameter are distinct in CE grouping expressions.
            if (Parameter || other.Parameter || Conditions != null || QueryRange != null) return false;
            if (Constant != other.Constant) return false;
            for (int i = 0; i < Arguments.Length; i++)
                if (!Arguments[i].Matches(other.Arguments[i], input)) return false;
            return true;
        }

        internal bool HasColumn(Field[] input) => Field is { } reference
            ? input[Resolve(input, reference)].Scope == 0 : Arguments.Any(a => a.HasColumn(input));

        internal bool IsConstant => QueryRange == null && Conditions == null && Field == null && Op is not ("GETDATE" or "GETUTCDATE" or "NEWID" or "RAND")
            && Arguments.All(a => a.IsConstant);
    }

    sealed record BoundScalar(Column Column, Func<object[], object> Read, bool Parameter = false, bool NullLiteral = false, int Ordinal = -1);

    bool readingAssignment;
    bool IsScalar => position < tokens.Count && (tokens[position].EndsWith('\'') ||
        IsNumericToken(tokens[position]) || tokens[position][0] is '+' or '-' or '~' or '@' or '?' ||
        tokens[position] == "(" || HasArithmetic || Same(tokens[position], "CASE") || Same(tokens[position], "NULL") ||
        position + 1 < tokens.Count && tokens[position + 1] == "(");

    static int Priority(string token) => token switch
    {
        "*" or "/" or "%" => 2,
        "&" or "|" or "^" => 1,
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
            if (position < tokens.Count && Same(tokens[position], "SELECT"))
            {
                if (!readingProjection && !readingAssignment) throw TokenError(position);
                int start = position, first = parameterIndex, nested = 0;
                while (position < tokens.Count && (nested != 0 || tokens[position] != ")"))
                {
                    string token = Next();
                    if (token == "(") nested++;
                    if (token == ")") nested--;
                    if (token == "?") parameterIndex++;
                }
                expression = new("SUBQUERY", [], QueryRange: new(start, position, first));
            }
            else expression = ReadScalar(depth + 1);
            Require(")");
        }
        else if (tokens[position] is "+" or "-" or "~")
        {
            string sign = Next();
            var argument = ReadScalar(depth + 1, 2);
            expression = new(sign, [argument]);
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
            expression = new(op, [left, right]);
        }
        return expression;
    }

    static Column DeclaredColumn(SqlCeParameter parameter, object value, Column? destination = null)
    {
        var code = parameter.SqlDbType switch
        {
            SqlDbType.Decimal => CeType.Numeric,
            SqlDbType.Timestamp => CeType.RowVersion,
            _ => Enum.Parse<CeType>(parameter.SqlDbType.ToString())
        };
        // Repeated inserts need no extra column object for matching types.
        // Decimal precision and scale still belong to the parameter.
        if (destination?.Code == code && code != CeType.Numeric) return destination;
        int size = code switch
        {
            CeType.TinyInt => 1,
            CeType.Bit or CeType.SmallInt => 2,
            CeType.Int or CeType.Real => 4,
            CeType.Float or CeType.Money or CeType.DateTime or CeType.BigInt or CeType.RowVersion => 8,
            CeType.UniqueIdentifier => 16,
            CeType.Numeric => 19,
            CeType.NChar => 2 * (parameter.Size is > 0 and < 4000 ? parameter.Size : 4000),
            CeType.Binary => parameter.Size is > 0 and < 8000 ? parameter.Size : 8000,
            CeType.NVarChar => 2 * (parameter.Size > 0 ? parameter.Size : (value as string)?.Length ?? 0),
            _ => parameter.Size > 0 ? parameter.Size : (value as byte[])?.Length ?? 0
        };
        byte precision = parameter.Precision, scale = parameter.Scale;
        // CE describes a decimal NULL as numeric(38,0), even when
        // the parameter itself still reports explicit precision and scale.
        if (code == CeType.Numeric && value is DBNull) (precision, scale) = (38, 0);
        return new Column("", code, size, 0, true, precision, scale);
    }

    static object QueryParameter(SqlCeParameter parameter)
    {
        if (!parameter.HasDeclaredType) return parameter.Bind();
        object input = parameter.Bind(preserveDecimal: true);
        return BindDeclared(parameter, input, DeclaredColumn(parameter, input));
    }

    static object BindDeclared(SqlCeParameter parameter, object input, Column declared)
    {
        if (input is DBNull) return input;
        if (declared.Code == CeType.Numeric && declared.Scale > declared.Precision)
            throw new ArgumentException($"Precision value '{declared.Precision}' is either less than 0 or greater than the maximum allowed precision of 38.");
        object value = AssignmentValue(input, declared, parameter: true);
        if (value is string text)
        {
            if (parameter.Size > 0 && text.Length > parameter.Size) text = text[..parameter.Size];
            return declared.Code == CeType.NChar ? text.PadRight(declared.Size / 2) : text;
        }
        if (declared.Code == CeType.Binary && value is byte[] bytes && bytes.Length < declared.Size)
        {
            Array.Resize(ref bytes, declared.Size);
            return bytes;
        }
        return value;
    }

    Scalar ScalarAtom(int depth, bool unsigned)
    {
        if (depth > 64 || position == tokens.Count) throw Syntax();
        if (tokens[position][0] is '@' or '?')
        {
            bool standalone = depth == 0 && !HasArithmetic;
            var parameter = ReadParameter(Next());
            if (standalone && !parameter.HasDeclaredType) throw new SqlCeException(new SqlCeError(25951, -2147217900,
                "A parameter is not allowed in this location. Ensure that the '@' sign is in a valid location or that parameters are valid at all in this SQL statement.",
                ["", "", ""]));
            object value = parameter.Bind(preserveDecimal: parameter.HasDeclaredType || readingAssignment && depth == 1 && !HasArithmetic);
            value = value switch
            {
                char c => c.ToString(), sbyte n => (short)n, ushort n => (int)n,
                uint n => (long)n, ulong n => (decimal)n, _ => value
            };
            if (parameter.HasDeclaredType)
            {
                var declared = DeclaredColumn(parameter, value);
                value = BindDeclared(parameter, value, declared);
                return new("value", [], Constant: new(declared, value), Parameter: true, Target: declared);
            }
            if (value is SqlTypes.SqlDecimal wide)
                return new("value", [], Constant: new(new("", CeType.Numeric, 19, 0, true, wide.Precision, wide.Scale), wide), Parameter: true);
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
            return new("value", [], Constant: new(new("", type.Item1, type.Item2, 0, true), value), Parameter: true);
        }
        if (Take("CASE")) return ReadCase(depth);
        if (ScalarLiteral(unsigned) is { } literal)
            return new("value", [], Constant: literal);
        if (position + 1 >= tokens.Count || tokens[position + 1] != "(")
            return new("field", [], Field: ReadReference());

        bool aggregate = IsAggregate || Same(tokens[position], "STRING_AGG");
        string spelling = Next();
        string name = spelling.ToUpperInvariant();
        if (name is "LEFT" or "RIGHT") throw TokenError(position - 1);
        Require("(");
        if (name == "IIF")
        {
            var condition = ReadCondition(",");
            var yes = ReadScalar(depth + 1);
            Require(",");
            var no = ReadScalar(depth + 1);
            Require(")");
            return new("CASE", [yes, no], Conditions: [condition]);
        }
        if (name == "TRIM") return ReadTrim(depth);
        if (name is "CAST" or "CONVERT" or "TRY_CAST" or "TRY_CONVERT")
        {
            Column target;
            Scalar input;
            Scalar? style = null;
            if (name is "CAST" or "TRY_CAST")
            {
                input = ReadScalar(depth + 1);
                Require("AS");
                target = ReadSqlType(conversion: true);
            }
            else
            {
                target = ReadSqlType(conversion: true);
                Require(",");
                input = ReadScalar(depth + 1);
                if (Take(",")) style = ReadScalar(depth + 1);
            }
            Require(")");
            return new(name.StartsWith("TRY_", StringComparison.Ordinal) ? "TRY_CONVERT" : "CONVERT",
                style == null ? [input] : [input, style], Target: target);
        }
        if (aggregate)
        {
            int current = ++aggregateCount;
            bool all = Take("ALL");
            bool distinct = !all && Take("DISTINCT");
            if (distinct && name is not ("COUNT" or "COUNT_BIG" or "SUM" or "AVG")) throw Syntax();
            Scalar? argument = Take("*") ? null : ReadScalar(depth + 1);
            Scalar? separator = name is "GROUP_CONCAT" or "STRING_AGG" && Take(",") ? ReadScalar(depth + 1) : null;
            if (argument == null && (name is not ("COUNT" or "COUNT_BIG") || all || distinct)) throw Syntax();
            if (name == "STRING_AGG" && (all || separator?.IsConstant != true)) throw Syntax();
            Require(")");
            var order = name == "STRING_AGG" && Take("WITHIN") ? ReadAggregateOrder(depth) : null;
            if (aggregateCount != current)
                throw new SqlCeException(new SqlCeError(25516, -2147217900,
                    "Nested aggregate expressions are not allowed.", ["", "", ""]));
            return new(name == "STRING_AGG" ? "GROUP_CONCAT" : name,
                argument == null ? [] : separator == null ? [argument] : [argument, separator])
                { AggregateDistinct = distinct, AggregateOrder = order };
        }
        var arguments = new List<Scalar>();
        bool dateFunction = name is "DATEPART" or "DATENAME" or "DATEADD" or "DATEDIFF" or "DATEDIFF_BIG";
        DateUnit? unit = null;
        if (!Take(")"))
        {
            if (dateFunction)
                unit = ReadDateUnit(name == "DATEDIFF_BIG");
            if (name == "ISJSON")
            {
                arguments.Add(ReadScalar(depth + 1));
                if (Take(","))
                {
                    string kind = Next().ToUpperInvariant();
                    if (kind is not ("OBJECT" or "ARRAY" or "SCALAR" or "VALUE")) throw Syntax();
                    arguments.Add(new("value", [], Constant: new(new("", CeType.NVarChar, 12, 0, false), kind)));
                }
            }
            else if (unit == null || Take(","))
                do arguments.Add(ReadScalar(depth + 1)); while (Take(","));
            Require(")");
        }
        if (dateFunction && arguments.Count == 0)
            throw new SqlCeException(new SqlCeError(25922, -2147467259,
                "The specified argument value for the function is not valid. [ Argument # = 0,Name of function(if known) =  ]",
                ["", "", ""]));
        var (min, max) = name switch
        {
            "GETDATE" or "GETUTCDATE" or "NEWID" => (0, 0),
            "CONCAT" => (2, 254),
            "NULLIF" => (2, 2),
            "DATEFROMPARTS" => (3, 3),
            "EOMONTH" => (1, 2),
            "ISJSON" or "JSON_QUERY" => (1, 2),
            "JSON_VALUE" => (2, 2),
            "JSON_MODIFY" => (3, 3),
            "SPACE" or "LEN" or "DATALENGTH" or "UPPER" or "LOWER" or "LTRIM" or "RTRIM" or "ISNULL" => (1, 1),
            "JSON_EXTRACT" or "REPLICATE" or "DATEPART" or "DATENAME" => (2, 2),
            "SUBSTRING" or "REPLACE" or "DATEADD" or "DATEDIFF" or "DATEDIFF_BIG" => (3, 3),
            "STUFF" => (4, 4),
            "CHARINDEX" => (2, 3),
            "COALESCE" => (2, int.MaxValue),
            _ => MathArity(name) ?? throw new SqlCeException(new SqlCeError(25921, -2147217900,
                $"The function is not recognized by SQL Server Compact. [ Name of function = {spelling},Data type (if known) =  ]",
                [spelling, "", ""]))
        };
        int count = arguments.Count + (unit == null ? 0 : 1);
        if (count < min || count > max)
        {
            var error = new SqlCeError(25946, -2147217900,
                $"The number of arguments specified for the function is not correct. [ Minimum argument count = {min}, Maximum argument count = {max},Name of function(if known) = {spelling} ]",
                [spelling, "", ""]);
            error.NumericErrorParameters[0] = min;
            error.NumericErrorParameters[1] = max;
            throw new SqlCeException(error);
        }
        return new(name, arguments.ToArray(), Unit: unit, Spelling: spelling);
    }

    BoundScalar BindScalar(Scalar expression, Field[] fields, GroupPlan? plan = null, bool root = true,
        string? consumer = null)
    {
        if (expression.QueryRange is { } range)
        {
            if (caseDepth >= 64 || scalarDatabase == null) throw Syntax();
            var saved = (position, parameterIndex, aggregateCount);
            caseDepth++;
            try
            {
                position = range.Start;
                parameterIndex = range.Parameter;
                var query = new Subquery(fields);
                using var result = Select(scalarDatabase, CommandBehavior.Default, false, caseDepth, query);
                if (position != range.End || result.Columns.Count != 1) throw Syntax();
                return new(UnionColumns(result)[0] with { Name = "", Nullable = true, Identity = null, Default = null },
                    query.ScalarValue());
            }
            finally
            {
                caseDepth--;
                (position, parameterIndex, aggregateCount) = saved;
            }
        }
        if (expression.Constant is { } literal)
            return new(literal.Type with { Nullable = true }, _ => literal.Value, expression.Parameter && expression.Target == null, literal.Value is DBNull && expression.Target == null);
        if (expression.Field is { } reference)
        {
            int index = plan?.Key(reference) ?? Resolve(fields, reference,
                nullTest: consumer == "ISNULL", slice: consumer is "DATALENGTH" or "SUBSTRING");
            return new(fields[index].Column, FieldReader(fields, index), Ordinal: index);
        }
        if (root && plan?.Match(expression) is { } key) return key;
        if (expression.Conditions != null) return BindCase(expression, fields, plan);
        string op = expression.Op;
        var args = expression.Arguments;
        if (op is "COUNT" or "COUNT_BIG" or "GROUP_CONCAT" or "MIN" or "MAX" or "SUM" or "AVG")
        {
            if (plan == null) throw new SqlCeException(new SqlCeError(25525, -2147217900,
                "The WHERE clause cannot refer to aggregate expressions.", ["", "", ""]));
            return plan.Bind(op, args.Length == 0 ? null : BindScalar(args[0], plan.Input),
                args.Length == 2 ? BindScalar(args[1], plan.Input) : null, expression.AggregateDistinct,
                expression.AggregateOrder?.Select(item => (BindScalar(item.Key, plan.Input), item.Descending)).ToArray());
        }
        BoundScalar Bind(Scalar argument) => BindScalar(argument, fields, plan, false,
            ReferenceEquals(args[0], argument) ? op : null);
        if (op == "~") return Complement(Bind(args[0]));
        if (Priority(op) != 0)
            return args.Length == 1 ? Unary(op, Bind(args[0])) : Arithmetic(op, Bind(args[0]), Bind(args[1]));
        var operands = args.Select(Bind).ToArray();
        if (op is "ISJSON" or "JSON_VALUE" or "JSON_QUERY" or "JSON_MODIFY" or "JSON_EXTRACT")
            return BindJson(op, operands, args.Length == 3 && args[2].Op is "JSON_QUERY" or "JSON_MODIFY");
        if (expression.Target is { } target)
            return BindConversion(target, operands, tryConvert: expression.Op == "TRY_CONVERT");
        if (expression.Unit is { } unit) return BindDate(op, expression.Spelling!, unit, operands);
        if (MathArity(op) != null) return BindMath(op, expression.Spelling!, operands);
        if (op == "LEN" && (operands[0].Column.Long || operands[0].Column.Code == CeType.Money))
            throw InvalidArgument(expression.Spelling!, 1);
        static bool Integer(CeType code) => code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt;
        if (op == "CHARINDEX")
        {
            if (!args[0].Parameter && operands[0].Column.Code is not
                (CeType.NChar or CeType.NVarChar or CeType.Binary or CeType.VarBinary))
                throw InvalidArgument(expression.Spelling!, 1);
            if (args.Length == 3 && !args[2].Parameter && !Integer(operands[2].Column.Code))
                throw InvalidArgument(expression.Spelling!, 3);
        }
        if (op is "SPACE" or "REPLICATE" or "STUFF")
        {
            for (int i = op == "SPACE" ? 0 : 1; i < (op == "STUFF" ? 3 : args.Length); i++)
                if (!args[i].Parameter && operands[i].Column.Code is CeType.DateTime or CeType.UniqueIdentifier or CeType.Image or CeType.NText)
                    throw InvalidArgument(expression.Spelling!, i + 1);
        }
        if (op == "SUBSTRING")
        {
            if (operands[0].Column.Type != typeof(string) && operands[0].Column.Type != typeof(byte[]))
                throw InvalidArgument(expression.Spelling!, 1);
            for (int i = 1; i < 3; i++)
                // SUBSTRING validates declared parameter types as well as expressions.
                if (!operands[i].Parameter && !Integer(operands[i].Column.Code))
                    throw InvalidArgument(expression.Spelling!, i + 1);
        }
        string? sliceName = op == "SUBSTRING" && operands[0].Ordinal is int slot && slot >= 0 &&
            fields[slot].OnSlice != null ? expression.Spelling : null;
        if (sliceName != null) boundSlices++;
        return BindFunction(op, operands, sliceName);
    }

    // CHARINDEX surfaces conversion errors. SPACE, REPLICATE and STUFF
    // return an empty string on conversion failure.
    static int? TextOffset(object value, BoundScalar operand, bool strict = false)
    {
        try
        {
            return value switch
            {
                int n => n,
                string text => (int)TextInteger(text, CeType.Int, false),
                byte[] bytes => (int)BinaryValue(bytes, new("", CeType.Int, 4, 0, true)),
                _ when operand.Parameter || operand.Column.Code == CeType.Money =>
                    Convert.ToInt32(value, CultureInfo.InvariantCulture),
                _ => IntegerArgument(value)
            };
        }
        catch (OverflowException) { return strict ? throw ArithmeticError() : null; }
        catch (Exception e) when (e is FormatException or InvalidCastException)
        {
            return strict ? throw ConversionError() : null;
        }
    }

    static object Slice(object value, object position, object requested, string? sliceName)
    {
        var field = value as Sdf.LargeValues.Field;
        bool text = value is string || field is { IsText: true };
        long start;
        int length;
        try
        {
            start = (long)Convert.ToInt32(position, CultureInfo.InvariantCulture) - 1;
            length = Convert.ToInt32(requested, CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            if (sliceName != null) throw ArithmeticError(-2147217900);
            return text ? "" : throw ArithmeticError();
        }
        if (length < 0)
        {
            if (sliceName != null) throw InvalidArgument(sliceName, 3);
            if (text) return "";
            throw new SqlCeException(new SqlCeError(25922, -2147467259,
                "The specified argument value for the function is not valid. [ Argument # = 0,Name of function(if known) =  ]",
                ["", "", ""]));
        }

        // CE bounds the actual result after clipping to the source, so a
        // request larger than the return type can still read a short tail.
        int size = field?.Length ?? (value is string s ? s.Length : ((byte[])value).Length);
        int begin = (int)Math.Clamp(start, 0, size);
        int end = (int)Math.Clamp(start + length, begin, size);
        int count = end - begin;
        if (sliceName != null && count > (text ? 4000 : 8000))
            throw new SqlCeException(new SqlCeError(25901, -2147217900,
                $"Expression evaluation caused an overflow. [ Name of function (if known) = {sliceName} ]",
                [sliceName, "", ""]));
        if (text)
        {
            if (count > 4000) return "";
            return field == null ? ((string)value)[begin..end] :
                string.Create(count, (field, begin), static (span, state) => state.field.CopyChars(state.begin, span));
        }
        if (count > 8000) throw ArithmeticError();
        if (field == null) return ((byte[])value)[begin..end];
        var bytes = new byte[count];
        field.CopyBytes(begin, bytes);
        return bytes;
    }

    BoundScalar BindFunction(string name, BoundScalar[] operands, string? sliceName)
    {
        if (name is "DATEFROMPARTS" or "EOMONTH") return BindCalendar(name, operands);
        if (name == "GETUTCDATE")
            return new(new("", CeType.DateTime, 8, 0, true), _ => utcTimestamp ??= new SqlTypes.SqlDateTime(DateTime.UtcNow).Value);
        if (name == "NULLIF") return BindNullIf(operands[0], operands[1]);
        if (name == "CONCAT") return BindConcat(operands);
        if (name is "TRIM" or "TRIM_LEADING" or "TRIM_TRAILING") return BindTrim(name, operands);
        if (name == "COALESCE")
        {
            var types = operands.Where(o => !o.NullLiteral).Select(o => o.Column).ToArray();
            if (types.Length == 0) return new(new("", CeType.Int, 4, 0, true), _ => DBNull.Value);
            var result = types.Aggregate(UnionColumn) with { Name = "", Nullable = true, Identity = null, Default = null };
            return new(result, row =>
            {
                foreach (var operand in operands)
                    if (operand.Read(row) is not DBNull and var value)
                        return operand.Column.Type == result.Type && result.Code != CeType.Numeric
                            ? value : CastValue(value, operand.Column, result, 0);
                return DBNull.Value;
            });
        }
        Column column = name switch
        {
            "SUBSTRING" when operands[0].Column.Type == typeof(byte[]) =>
                new("", CeType.VarBinary, 8000, 0, true),
            "ISNULL" => new("", CeType.Bit, 2, 0, true),
            "LEN" or "DATALENGTH" or "CHARINDEX" => new("", CeType.Int, 4, 0, true),
            "NEWID" => new("", CeType.UniqueIdentifier, 16, 0, true),
            "GETDATE" => new("", CeType.DateTime, 8, 0, true),
            _ => new("", CeType.NVarChar, 8000, 0, true)
        };
        // CHARINDEX follows the database's case setting. REPLACE always
        // matches exact characters, even in a case-insensitive database.
        var search = name == "CHARINDEX" && (scalarDatabase?.Collation & TextSort.CaseSensitive) == TextSort.CaseSensitive
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        object Evaluate(object[] row)
        {
            if (name == "NEWID") return Guid.NewGuid();
            if (name == "GETDATE") return timestamp ??= new SqlTypes.SqlDateTime(DateTime.Now).Value;
            object first = operands[0].Read(row);
            if (name == "ISNULL") return first is DBNull;
            if (first is DBNull) return DBNull.Value;
            if (name == "SPACE")
            {
                if (TextOffset(first, operands[0]) is not int count) return "";
                return count < 0 ? DBNull.Value : new string(' ', Math.Min(4000, count));
            }
            if (name == "DATALENGTH") return first switch
            {
                Sdf.LargeValues.Field field => field.ByteLength,
                string s => s.Length * 2, byte[] bytes => bytes.Length, _ => operands[0].Column.Size
            };
            if (first is byte[] data && name == "LEN") return data.Length;
            if (name == "SUBSTRING")
            {
                object offset = operands[1].Read(row), count = operands[2].Read(row);
                if (offset is DBNull || count is DBNull) return DBNull.Value;
                return Slice(first, offset, count, sliceName);
            }
            string Text(object value, int i) => value is byte[] || operands[i].Column.Code is CeType.Money or CeType.Bit ||
                operands[i].Column.Code == CeType.Numeric && !operands[i].Parameter
                ? (string)CastValue(value, operands[i].Column, new("", CeType.NVarChar, 8000, 0, true), 0)
                : Convert.ToString(value, CultureInfo.InvariantCulture)!;
            string text = Text(first, 0);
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
            if (name == "CHARINDEX" && third is DBNull) third = 1;
            if (second is DBNull || third is DBNull) return DBNull.Value;
            if (name == "STUFF")
            {
                if (TextOffset(second, operands[1]) is not int start || TextOffset(third, operands[2]) is not int length) return "";
                if (start < 1 || start > text.Length || length < 0) return DBNull.Value;
                object fourth = operands[3].Read(row);
                if (fourth is DBNull) return DBNull.Value;
                string insert = Text(fourth, 3);
                int index = start - 1;
                int end = index + Math.Min(length, text.Length - index);
                if (text.Length - (end - index) + insert.Length > 4000) return "";
                return string.Concat(text.AsSpan(0, index), insert, text.AsSpan(end));
            }
            if (name == "REPLICATE")
            {
                if (TextOffset(second, operands[1]) is not int count) return "";
                if (count < 0) return DBNull.Value;
                if (text.Length == 0) return "";
                return string.Concat(Enumerable.Repeat(text, Math.Min(count, 4000 / text.Length)));
            }
            string other = Text(second, 1);
            if (name == "CHARINDEX")
            {
                int offset = operands.Length == 2 ? 1 : TextOffset(third, operands[2], strict: true)!.Value;
                int start = Math.Max(1, offset) - 1;
                return text.Length == 0 || start > other.Length ? 0 : other.IndexOf(text, start, search) + 1;
            }
            if (other.Length == 0) return text;
            string replacement = Text(third, 2);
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
