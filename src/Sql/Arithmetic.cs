using System.Data.SqlTypes;
using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    internal static SqlCeException ArithmeticError(int hresult = -2147467259) => new(new SqlCeError(25901, hresult,
        "Expression evaluation caused an overflow. [ Name of function (if known) =  ]", ["", "", ""]));

    static SqlDecimal AsNumeric(object value) => value is SqlDecimal number
        ? number : new SqlDecimal(Convert.ToDecimal(value, CultureInfo.InvariantCulture));

    static double AsDouble(object value) => value is SqlDecimal number
        ? number.ToDouble() : Convert.ToDouble(value, CultureInfo.InvariantCulture);

    static object NumericValue(SqlDecimal number, Column target, bool storage = false)
    {
        if (target.Precision == 0) return number;
        var converted = SqlDecimal.ConvertToPrecScale(number, target.Precision, target.Scale);
        return storage || target.WideNumeric ? converted : (object)converted.Value;
    }

    static object AssignmentValue(object value, Column column, bool parameter = false)
    {
        // Text parameters bind through CLR decimal. Literal text goes
        // through CE numeric conversion and retains the full 38 digits.
        if (column.WideNumeric && parameter && value is string text)
            value = SqlDecimal.Parse(text).Value;
        if (value is byte[] bytes)
        {
            if (column.Type != typeof(byte[])) return BinaryValue(bytes, column);
            if (!column.Long && bytes.Length > column.Size)
                throw new SqlCeException(new SqlCeError(25920, -2147467259,
                    "The data was truncated while converting from one data type to another. [ Name of function(if known) =  ]",
                    ["", "", ""]));
        }
        // CE truncates integral assignments toward zero. Convert.ChangeType rounds.
        if (column.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt)
        {
            value = value switch
            {
                decimal n => decimal.Truncate(n),
                double n => Math.Truncate(n),
                float n => MathF.Truncate(n),
                _ => value
            };
        }
        try
        {
            if (column.WideNumeric && value is not (DBNull or byte[]))
                return NumericValue(value is string literal ? SqlDecimal.Parse(literal) : AsNumeric(value), column);
            return ConvertValue(value, column);
        }
        catch (Exception e) when (e is OverflowException or SqlTypeException) { throw ArithmeticError(-2147217900); }
    }

    static SqlCeException InvalidArithmeticType(CeType code)
    {
        string name = code.ToString().ToLowerInvariant();
        return new(new SqlCeError(25918, -2147467259,
            $"The data type is not valid for the arithmetic operation. [ Data type (if known) = {name} ]",
            [name, "", ""]));
    }

    static BoundScalar Complement(BoundScalar input)
    {
        var type = input.NullLiteral ? new Column("", CeType.Int, 4, 0, true) : input.Column with { Name = "" };
        if (input.Parameter && !input.NullLiteral)
            return new(new("", CeType.BigInt, 8, 0, true), row => ~Convert.ToInt64(input.Read(row), CultureInfo.InvariantCulture));
        if (type.Code is not (CeType.Bit or CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt))
            throw InvalidArithmeticType(type.Code);
        return new(type, row => input.Read(row) switch
        {
            DBNull => DBNull.Value,
            bool b => !b,
            byte n => unchecked((byte)~n),
            short n => unchecked((short)~n),
            int n => ~n,
            long n => ~n,
            _ => throw Syntax()
        });
    }

    static BoundScalar Unary(string op, BoundScalar input)
    {
        if (op == "+") return input;
        if (input.Column.Type == typeof(byte[]) && !input.NullLiteral)
            throw new SqlCeException(new SqlCeError(25929, -2147467259,
                "A unary minus can be performed only on tinyint, smallint, int, bigint, money, and numeric data types.",
                ["", "", ""]));
        var type = input.Column.Code == CeType.TinyInt
            ? new Column("", CeType.SmallInt, 2, 0, true)
            : input.Column;
        return Arithmetic("-", new(type, _ => 0), input);
    }

    static Column ArithmeticType(string op, Column left, Column right)
    {
        if (left.Type == typeof(byte[]) || right.Type == typeof(byte[]))
        {
            if (op == "+" && left.Type == right.Type && !left.Long && !right.Long)
                return new("", CeType.VarBinary, checked(left.Size + right.Size), 0, true);
            var (binary, other) = left.Type == typeof(byte[]) ? (left, right) : (right, left);
            if (!binary.Long && other.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt
                or CeType.Money or CeType.Numeric)
                return new("", other.Code, other.Size, 0, true, other.Precision, other.Scale);
            throw InvalidArithmeticType(binary.Code);
        }
        if (op == "+" && left.Type == typeof(string) && right.Type == typeof(string))
            return new("", CeType.NVarChar, checked(left.Size + right.Size), 0, true);

        static int Rank(CeType code) => code switch
        {
            CeType.NVarChar or CeType.NChar => 0,
            CeType.Bit or CeType.TinyInt => 1, CeType.SmallInt => 2, CeType.Int => 3, CeType.BigInt => 4,
            CeType.Money => 5, CeType.Numeric => 6, CeType.Real => 7, CeType.Float => 8,
            _ => throw Syntax()
        };
        Column type = Rank(left.Code) >= Rank(right.Code) ? left : right;
        if (op is "&" or "|" or "^")
        {
            if (type.Code == CeType.Bit && right.Code == CeType.TinyInt) type = right;
            if (Rank(type.Code) >= 5)
            {
                string name = type.Code.ToString().ToLowerInvariant();
                throw new SqlCeException(new SqlCeError(25917, -2147467259,
                    $"Bit operators (&,|,^,~) are not supported on real, float, money, and numeric data types. [ Data type = {name} ]",
                    [name, "", ""]));
            }
        }
        if (op == "%" && Rank(type.Code) >= 5)
        {
            string name = type.Code.ToString().ToLowerInvariant();
            throw new SqlCeException(new SqlCeError(25914, -2147467259,
                $"Modulo is not supported on real, float, money, and numeric data types. [ Data type = {name} ]",
                [name, "", ""]));
        }
        if (Rank(type.Code) == 0) throw Syntax();
        if (type.Code != CeType.Numeric) return new("", type.Code, type.Size, 0, true);

        static (int Precision, int Scale) Shape(Column c) => c.Code switch
        {
            CeType.TinyInt => (3, 0), CeType.SmallInt => (5, 0), CeType.Int => (10, 0),
            CeType.BigInt => (19, 0), CeType.Money => (19, 4),
            CeType.Numeric => (c.Precision, c.Scale), _ => throw Syntax()
        };
        var (p, s) = Shape(left);
        var (q, t) = Shape(right);
        int scale = op switch { "*" => s + t, "/" => Math.Max(6, p + s + 1), _ => Math.Max(s, t) };
        int precision = op switch
        {
            "*" => p + q + 1,
            "/" => p - s + t + scale,
            _ => Math.Max(p - s, q - t) + scale + 1
        };
        if (op is "+" or "-" && precision > 38) precision--;
        scale = Math.Max(0, scale - Math.Max(0, precision - 38));
        return new("", CeType.Numeric, 19, 0, true, (byte)Math.Min(38, precision), (byte)scale);
    }

    static BoundScalar Arithmetic(string op, BoundScalar left, BoundScalar right)
    {
        // CE infers floating point parameters in arithmetic, even for an Int32 value.
        bool concatenate = op == "+" && left.Column.Type == typeof(string) && right.Column.Type == typeof(string);
        var inferred = op is "&" or "|" or "^" ? CeType.BigInt : CeType.Float;
        Column TypeOf(BoundScalar value) => value.Parameter && !concatenate ? new("", inferred, 8, 0, true) : value.Column;
        var result = left.NullLiteral || right.NullLiteral ? new Column("", CeType.Int, 4, 0, true)
            : ArithmeticType(op, TypeOf(left), TypeOf(right));
        object Evaluate(object[] row)
        {
            object a = left.Read(row), b = right.Read(row);
            if (a is DBNull || b is DBNull) return DBNull.Value;
            var culture = CultureInfo.InvariantCulture;
            try
            {
                if (result.Code == CeType.VarBinary) return (byte[])[.. (byte[])a, .. (byte[])b];
                if (a is byte[] xBytes) a = BinaryValue(xBytes, result);
                if (b is byte[] yBytes) b = BinaryValue(yBytes, result);
                if (result.Code == CeType.NVarChar) return (string)a + (string)b;
                if (result.Code is CeType.Real or CeType.Float)
                {
                    double x = AsDouble(a), y = AsDouble(b);
                    double n = op switch { "+" => x + y, "-" => x - y, "*" => x * y, _ => x / y };
                    if (!double.IsFinite(n) || result.Code == CeType.Real && !float.IsFinite((float)n))
                        throw ArithmeticError();
                    if (result.Code == CeType.Real) return (float)n;
                    return n;
                }
                if (result.Code is CeType.Numeric or CeType.Money)
                {
                    if (result.Code == CeType.Numeric && (result.WideNumeric || a is SqlDecimal || b is SqlDecimal))
                    {
                        var firstNumber = AsNumeric(a);
                        var secondNumber = AsNumeric(b);
                        var calculated = op switch
                        {
                            "+" => firstNumber + secondNumber, "-" => firstNumber - secondNumber,
                            "*" => firstNumber * secondNumber, _ => firstNumber / secondNumber
                        };
                        return NumericValue(calculated, result);
                    }
                    decimal x = Convert.ToDecimal(a, culture), y = Convert.ToDecimal(b, culture);
                    decimal n = op switch { "+" => x + y, "-" => x - y, "*" => x * y, _ => x / y };
                    if (result.Code == CeType.Money)
                        return checked((long)(n * 10000m)) / 10000m;
                    return Math.Round(n, Math.Min(28, (int)result.Scale),
                        op == "/" ? MidpointRounding.ToZero : MidpointRounding.AwayFromZero);
                }
                long first = Convert.ToInt64(a, culture), second = Convert.ToInt64(b, culture);
                long value = checked(op switch
                {
                    "+" => first + second, "-" => first - second, "*" => first * second,
                    "&" => first & second, "|" => first | second, "^" => first ^ second,
                    "/" => first / second, _ => first % second
                });
                return Convert.ChangeType(value, result.Type, culture);
            }
            catch (Exception e) when (e is ArithmeticException or SqlTypeException) { throw ArithmeticError(); }
            catch (FormatException)
            {
                throw new SqlCeException(new SqlCeError(26306, -2147467259,
                    "Data conversion failed. [ OLE DB status value (if known) = 0 ]", ["", "", ""]));
            }
        }
        return new(result, Evaluate);
    }
}
