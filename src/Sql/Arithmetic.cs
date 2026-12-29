using System.Data.SqlTypes;
using System.Globalization;
using System.Numerics;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    internal static SqlCeException ArithmeticError(int hresult = -2147467259) => new(new SqlCeError(25901, hresult,
        "Expression evaluation caused an overflow. [ Name of function (if known) =  ]", ["", "", ""]));

    static SqlDecimal AsNumeric(object value) => value is SqlDecimal number
        ? number : value is string text ? SqlDecimal.Parse(text)
        : new SqlDecimal(Convert.ToDecimal(value, CultureInfo.InvariantCulture));

    static int IntegerArgument(object value) => value is SqlDecimal number
        ? checked((int)SqlDecimal.AdjustScale(number, -number.Scale, false).Value)
        : checked((int)Convert.ToDecimal(value, CultureInfo.InvariantCulture));

    // SqlDecimal.ToDouble can lose one ulp even for integers with a large
    // declared scale (for example 3.000... at scale 30).
    static double AsDouble(object value) => value is SqlDecimal number
        ? double.Parse(number.ToString(), CultureInfo.InvariantCulture) : Convert.ToDouble(value, CultureInfo.InvariantCulture);

    static double FloatingOperand(object value, Column source, bool single = false) =>
        source.Code == CeType.Money && value is decimal amount ? MoneyNumber(amount, single) : AsDouble(value);

    static decimal FloatingMoney(double value)
    {
        // Scale the binary significand exactly. Multiplying the double by
        // 10000 first can turn a value just above or below a tie into a tie.
        // 10000 = 625 * 2^4, and 53 significand bits times 625 fit in 63 bits.
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        int exponent = (int)(bits >> 52) & 2047;
        int shift = 1023 + 52 - 4 - exponent;
        if (shift >= 64) return 0m;
        if (shift < -1) throw new OverflowException();
        const ulong implicitBit = 1UL << 52;
        ulong scaled = ((bits & (implicitBit - 1)) | implicitBit) * 625;
        ulong units;
        if (shift <= 0) units = scaled << -shift;
        else
        {
            units = scaled >> shift;
            ulong remainder = scaled - (units << shift);
            ulong half = 1UL << (shift - 1);
            if (remainder > half || remainder == half && (units & 1) != 0) units++;
        }
        long magnitude = checked((long)units);
        return decimal.FromOACurrency(value < 0 ? -magnitude : magnitude);
    }

    static decimal NumericMoney(object value)
    {
        if (value is SqlDecimal number)
        {
            // CE first fits the magnitude into 96 bits at scale <= 28.
            // If necessary, discard a group of nine digits, then individual
            // digits until it fits. Only the final currency conversion rounds.
            int scale = number.Scale;
            var units = Unscaled(number);
            if (scale > 28 || BigInteger.Abs(units) >> 96 != 0)
            {
                int drop = Math.Min(9, scale);
                units /= BigInteger.Pow(10, drop);
                scale -= drop;
                while (scale > 28 || BigInteger.Abs(units) >> 96 != 0)
                {
                    if (scale == 0) throw new OverflowException();
                    units /= 10;
                    scale--;
                }
            }
            value = ExactNumber(units, 29, (byte)scale);
        }
        return decimal.FromOACurrency(decimal.ToOACurrency((decimal)value));
    }

    static object NumericValue(SqlDecimal number, Column target, bool storage = false)
    {
        if (target.Precision == 0) return number;
        var converted = SqlDecimal.ConvertToPrecScale(number, target.Precision, target.Scale);
        return storage || target.WideNumeric ? converted : (object)converted.Value;
    }

    static void ValidateMoneyAssignment(Column source, Column target, bool update)
    {
        if (source.Code != CeType.Money || target.Code is not (CeType.NText or CeType.Image or CeType.UniqueIdentifier)) return;
        string to = target.Code.ToString().ToLowerInvariant();
        throw new SqlCeException(new SqlCeError(25947, update ? -2147467259 : -2147217891,
            $"The conversion is not supported. [ Type to convert from (if known) = money, Type to convert to (if known) = {to} ]",
            ["money", to, ""]));
    }

    // Column and declared parameter writes share CE's storage conversion
    // rules, including rejection of an undersized string destination.
    static object MoneyAssignment(object value, Column source, Column target)
    {
        try { return AlterValue(value, source, target); }
        catch (Exception e) when (e is OverflowException or SqlTypeException) { throw ArithmeticError(-2147217900); }
    }

    static object ParameterAssignment(SqlCeParameter parameter, Column target, bool update = false)
    {
        object value = parameter.Bind(preserveDecimal: true);
        if (!parameter.HasDeclaredType)
        {
            if (!target.Long)
            {
                if (value is string textValue && target.Type == typeof(string) && textValue.Length > target.Size / 2)
                    throw new InvalidOperationException($"{parameter.ParameterName} : String truncation: max={target.Size / 2}, len={textValue.Length}");
                if (value is byte[] bytes && target.Type == typeof(byte[]) && bytes.Length > target.Size)
                    throw new InvalidOperationException($"{parameter.ParameterName} : Byte array truncation to a length of {target.Size}.");
            }
            return AssignmentValue(value, target, parameter: true);
        }

        // A declared parameter is first bound to its own type. The engine
        // then converts that SQL value to the destination column.
        var source = DeclaredColumn(parameter, value, target);
        ValidateMoneyAssignment(source, target, update);
        bool allowed = source.Code switch
        {
            CeType.DateTime => target.Code == CeType.DateTime || target.Type == typeof(string),
            CeType.UniqueIdentifier => target.Code == CeType.UniqueIdentifier ||
                target.Type == typeof(string) || target.Type == typeof(byte[]),
            _ when source.Type == typeof(string) => target.Type != typeof(byte[]),
            _ when source.Type == typeof(byte[]) => target.Code is not (CeType.Real or CeType.Float),
            _ => target.Code != CeType.UniqueIdentifier
        };
        if (!allowed)
        {
            string from = source.Code.ToString().ToLowerInvariant(), to = target.Code.ToString().ToLowerInvariant();
            throw new SqlCeException(new SqlCeError(25947, update ? -2147467259 : -2147217891,
                $"The conversion is not supported. [ Type to convert from (if known) = {from}, Type to convert to (if known) = {to} ]",
                [from, to, ""]));
        }
        if (value is DBNull) return value;
        if (source.Type == typeof(string) && target.Type == typeof(string))
        {
            var input = (string)AssignmentValue(value, source, parameter: true);
            int length = target.Long ? int.MaxValue : target.Size / 2;
            if (parameter.Size > 0 && input.Length > parameter.Size) input = input[..parameter.Size];
            if (input.Length > length)
            {
                if (input.AsSpan(length).ContainsAnyExcept(' ')) throw TruncatedColumn();
                return input[..length];
            }
            if (source.Code != CeType.NChar) return input;
            int width = Math.Min(length, parameter.Size is > 0 and < 4000 ? parameter.Size : 4000);
            return input.PadRight(width);
        }
        if (source.Type == typeof(byte[]) && target.Type == typeof(byte[]) && value is byte[] inputBytes)
        {
            int length = target.Long ? int.MaxValue : target.Size;
            if (inputBytes.Length > length)
            {
                if (inputBytes.AsSpan(length).ContainsAnyExcept((byte)0)) throw TruncatedColumn();
                return inputBytes[..length];
            }
            if (source.Code != CeType.Binary) return inputBytes;
            int width = Math.Min(length, parameter.Size is > 0 and < 8000 ? parameter.Size : 8000);
            if (width > inputBytes.Length) Array.Resize(ref inputBytes, width);
            return inputBytes;
        }
        if (source.Code == CeType.Numeric && source.Scale > source.Precision)
            throw new ArgumentException($"Precision value '{source.Precision}' is either less than 0 or greater than the maximum allowed precision of 38.");
        value = AssignmentValue(value, source, parameter: true);
        if (value is string text && parameter.Size > 0 && text.Length > parameter.Size)
            value = text[..parameter.Size];
        if (ReferenceEquals(source, target)) return value;
        if (target.Code == CeType.UniqueIdentifier && value is string guid)
        {
            // SQL text conversion consumes the fixed-width GUID prefix.
            bool braces = guid.StartsWith('{');
            int width = braces ? 38 : 36;
            if (guid.Length >= width && Guid.TryParseExact(guid.AsSpan(0, width), braces ? "B" : "D", out var id))
                return id;
            throw InvalidColumnValue();
        }
        if (source.Type == typeof(string) || source.Type == typeof(byte[]) || source.Code == target.Code)
        {
            try { return AssignmentValue(value, target, source: source); }
            catch (SqlCeException e) when (value is byte[] && e.NativeError == 26306) { throw InvalidColumnValue(); }
        }
        if (source.Code == CeType.Money) return MoneyAssignment(value, source, target);
        if (value is float real && target.Code == CeType.BigInt) value = (decimal)real;
        if (value is float or double && target.Code == CeType.TinyInt) value = Math.Truncate(AsDouble(value));
        try { return CastValue(value, source, target, 0); }
        catch (SqlCeException e) when (e.NativeError == 25953)
        {
            throw new SqlCeException(new SqlCeError(25953, -2147217900, e.Message, ["", "", ""]));
        }
        catch (Exception e) when (e is OverflowException or SqlTypeException)
        {
            if (target.Code == CeType.Numeric && source.Code is CeType.Float or CeType.Real)
                throw new OverflowException(e.Message, e);
            if (target.Code == CeType.Numeric && source.Code == CeType.BigInt) throw ArithmeticError();
            throw ArithmeticError(-2147217900);
        }
    }

    static object AssignmentValue(object value, Column column, bool parameter = false, Column? source = null)
    {
        if (parameter && value is not DBNull)
        {
            // A bound parameter is converted to the destination CLR type before
            // SQL assignment. In particular integral parameters round to even.
            if (column.Code == CeType.DateTime)
            {
                var date = Convert.ToDateTime(value, CultureInfo.CurrentCulture);
                // SqlDateTime special-cases DateTime.MaxValue by clamping it.
                // CE reports the same overflow as any tick rounding into year 10000.
                if (date == DateTime.MaxValue) throw InvalidDate(25933);
                try { return new SqlDateTime(date).Value; }
                catch (Exception e) when (e is SqlTypeException or OverflowException) { throw InvalidDate(25933); }
            }
            if (column.Code == CeType.Numeric)
            {
                var number = value is SqlDecimal sql ? sql : new SqlDecimal(Convert.ToDecimal(value, CultureInfo.CurrentCulture));
                try { return NumericValue(number, column); }
                catch (Exception e) when (e is SqlTypeException or OverflowException) { throw ConversionError(); }
            }
            if (column.Code == CeType.Money)
            {
                decimal amount = value is SqlDecimal sql ? sql.Value : Convert.ToDecimal(value, CultureInfo.CurrentCulture);
                return decimal.Round(amount, 4, MidpointRounding.ToZero);
            }
            if (column.Type == typeof(string) && value is SqlDecimal numeric) return numeric.ToString();
            if (column.Type == typeof(Guid) && value is string guid) return Guid.Parse(guid);
            if (!column.Type.IsInstanceOfType(value))
                return Convert.ChangeType(value, column.Type, CultureInfo.CurrentCulture);
        }
        if (value is string text && column.Code is CeType.Numeric or CeType.Money or CeType.DateTime or
            CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt or CeType.Bit or CeType.Float or CeType.Real)
            return TextAssignment(text, column, source);
        if (value is byte[] bytes)
        {
            if (column.Type != typeof(byte[])) return BinaryValue(bytes, column);
            if (!column.Long && bytes.Length > column.Size)
                throw new SqlCeException(new SqlCeError(25920, -2147467259,
                    "The data was truncated while converting from one data type to another. [ Name of function(if known) =  ]",
                    ["", "", ""]));
        }
        if (source?.Code == CeType.Money && value is decimal && column.Code != CeType.Money)
            return MoneyAssignment(value, source, column);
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
            if (column.Code == CeType.Money && value is double or float)
                return FloatingMoney(AsDouble(value));
            if (column.Code == CeType.Money && source?.Code == CeType.Numeric && value is decimal or SqlDecimal)
                return NumericMoney(value);
            if (value is SqlDecimal number && column.Code != CeType.Numeric)
                return CastValue(number, new("", CeType.Numeric, 19, 0, false, number.Precision, number.Scale), column, 0);
            if (column.WideNumeric && value is not (DBNull or byte[]))
                return NumericValue(AsNumeric(value), column);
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

        static (int Precision, int Scale) Shape(Column c, Column other) => c.Code switch
        {
            CeType.NVarChar or CeType.NChar => (Math.Min(38, c.Size / 2 + other.Scale), other.Scale),
            CeType.Bit => (1, 0), CeType.TinyInt => (3, 0), CeType.SmallInt => (5, 0), CeType.Int => (10, 0),
            CeType.BigInt => (20, 0), CeType.Money => (19, 4),
            CeType.Numeric => (c.Precision, c.Scale), _ => throw Syntax()
        };
        var (p, s) = Shape(left, right);
        var (q, t) = Shape(right, left);
        int scale = op switch { "*" => s + t, "/" => Math.Max(6, p + s + 1), _ => Math.Max(s, t) };
        int precision = op switch
        {
            "*" => p + q + 1,
            "/" => p - s + t + scale,
            _ => Math.Max(p - s, q - t) + scale + 1
        };
        if (op is "+" or "-" && precision > 38) precision--;
        // Products keep up to six fractional digits even when the declared
        // integral widths exceed 32 digits. Division always keeps at least six.
        int minimum = op switch { "*" => Math.Min(6, scale), "/" => 6, _ => 0 };
        scale = Math.Max(minimum, scale - Math.Max(0, precision - 38));
        return new("", CeType.Numeric, 19, 0, true, (byte)Math.Min(38, precision), (byte)scale);
    }

    static BigInteger Unscaled(SqlDecimal number)
    {
        var magnitude = new BigInteger(number.BinData, isUnsigned: true);
        return number.IsPositive ? magnitude : -magnitude;
    }

    // CE rounds a product once at the target scale, but truncates division.
    // SqlDecimal operators can discard digits at their own intermediate scale.
    static object ProductOrQuotient(SqlDecimal x, SqlDecimal y, Column result, bool divide, bool preserveShape)
    {
        var a = Unscaled(x);
        var b = Unscaled(y);
        int shift = result.Scale - x.Scale + (divide ? y.Scale : -y.Scale);
        BigInteger numerator = divide ? a : a * b;
        BigInteger denominator = divide ? b : BigInteger.One;
        if (shift > 0) numerator *= BigInteger.Pow(10, shift);
        if (shift < 0) denominator *= BigInteger.Pow(10, -shift);
        if (divide && BigInteger.Abs(numerator) >= BigInteger.Pow(10, 38)) throw ArithmeticError();
        var value = BigInteger.DivRem(numerator, denominator, out var remainder);
        if (!divide && BigInteger.Abs(remainder) * 2 >= denominator) value += numerator.Sign;
        return ExactNumber(value, result.Precision, result.Scale, preserveShape);
    }

    static object ExactNumber(BigInteger value, byte precision, byte scale, bool preserveShape = false)
    {
        var n = BigInteger.Abs(value);
        if (n >= BigInteger.Pow(10, precision)) throw new OverflowException();
        int low = (int)(uint)(n & uint.MaxValue), middle = (int)(uint)((n >> 32) & uint.MaxValue);
        int high = (int)(uint)((n >> 64) & uint.MaxValue);
        if (preserveShape || scale > 28 || n >> 96 != 0)
            return new SqlDecimal(precision, scale, value.Sign >= 0, low, middle, high, (int)(uint)(n >> 96));
        return new decimal(low, middle, high, value.Sign < 0, scale);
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
                    bool single = result.Code == CeType.Real;
                    double x = FloatingOperand(a, left.Column, single);
                    double y = FloatingOperand(b, right.Column, single);
                    double n = op switch { "+" => x + y, "-" => x - y, "*" => x * y, _ => x / y };
                    if (!double.IsFinite(n) || result.Code == CeType.Real && !float.IsFinite((float)n))
                        throw ArithmeticError();
                    if (result.Code == CeType.Real) return (float)n;
                    return n;
                }
                if (result.Code is CeType.Numeric or CeType.Money)
                {
                    if (result.Code == CeType.Numeric && (result.WideNumeric || op == "/" || a is SqlDecimal || b is SqlDecimal ||
                        a is long or string || b is long or string))
                    {
                        // Schema discovery budgets 20 digits for bigint. CE
                        // evaluates a bigint using its actual decimal width.
                        static Column RuntimeType(Column c, object value) => c.Code == CeType.BigInt
                            ? c with { Code = CeType.Numeric, Precision = AsNumeric(value).Precision }
                            : c;
                        var actual = a is long || b is long
                            ? ArithmeticType(op, RuntimeType(left.Column, a), RuntimeType(right.Column, b)) : result;
                        static SqlDecimal Operand(object value, Column source, Column other)
                        {
                            var number = AsNumeric(value);
                            if (source.Code == CeType.Money) return SqlDecimal.ConvertToPrecScale(number, 19, 4);
                            return value is string && other.Code == CeType.Numeric
                                ? SqlDecimal.ConvertToPrecScale(number, other.Precision, other.Scale) : number;
                        }
                        var firstNumber = Operand(a, left.Column, right.Column);
                        var secondNumber = Operand(b, right.Column, left.Column);
                        // A bigint can give each row a different precision and scale.
                        // Preserve that shape even when the value fits in CLR decimal.
                        bool variableShape = actual.Precision != result.Precision || actual.Scale != result.Scale;
                        if (op is "*" or "/")
                            return ProductOrQuotient(firstNumber, secondNumber, actual, op == "/", variableShape);
                        return NumericValue(op == "+" ? firstNumber + secondNumber : firstNumber - secondNumber,
                            actual, storage: variableShape);
                    }
                    decimal x = Convert.ToDecimal(a, culture), y = Convert.ToDecimal(b, culture);
                    decimal n = op switch { "+" => x + y, "-" => x - y, "*" => x * y, _ => x / y };
                    if (result.Code == CeType.Money)
                        return checked((long)(n * 10000m)) / 10000m;
                    return NumericValue(new SqlDecimal(n), result);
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
