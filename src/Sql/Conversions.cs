using System.Data.SqlTypes;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    static readonly bool ExtendedCurrencyPrecision = OperatingSystem.IsWindows()
        && RuntimeInformation.ProcessArchitecture == Architecture.X86
        && RuntimeInformation.OSArchitecture != Architecture.Arm64;

    static double MoneyNumber(decimal amount, bool single)
    {
        long units = decimal.ToOACurrency(amount);
        if (ExtendedCurrencyPrecision) return ExtendedMoney(units, single);
        double value = units / 10000d;
        return single ? (float)value : value;
    }

    // Model x87 division with a 64-bit significand before rounding to the column width.
    // The full range of scaled money values is normal in both destination formats.
    static double ExtendedMoney(long units, bool single)
    {
        if (units == 0) return 0;
        ulong magnitude = units < 0 ? unchecked((ulong)-units) : (ulong)units;
        // 2^13 < 10000 < 2^14. Normalize the quotient to [2^63, 2^64).
        int shift = 63 + 13 - BitOperations.Log2(magnitude);
        UInt128 numerator = (UInt128)magnitude << shift;
        if (numerator < ((UInt128)10000 << 63))
        {
            numerator <<= 1;
            shift++;
        }
        var (significand, remainder) = UInt128.DivRem(numerator, 10000);
        if (remainder > 5000 || (remainder == 5000 && (significand & 1) != 0))
            significand++;

        int drop = single ? 64 - 24 : 64 - 53;
        UInt128 rounded = significand >> drop;
        ulong tail = (ulong)(significand - (rounded << drop));
        ulong halfway = 1UL << (drop - 1);
        if (tail > halfway || (tail == halfway && (rounded & 1) != 0))
            rounded++;
        double result = Math.ScaleB((double)(ulong)rounded, drop - shift);
        return units < 0 ? -result : result;
    }

    static SqlCeException ConversionError(int code = 26306) => new(new SqlCeError(code, -2147467259, code switch
    {
        25922 => "The specified argument value for the function is not valid. [ Argument # = 0,Name of function(if known) =  ]",
        25930 => "The operation cannot be performed because the precision of the numeric data types do not match. [ Precision of right data type (if known) = 0, Precision of left data type (if known) = 0 ]",
        25931 => "The operation cannot be performed because the scale of the numeric data types do not match. [ Scale of right data type (if known) = 0, Scale of left data type (if known) = 0 ]",
        25953 => "Expression evaluation caused a sign mismatch.",
        25906 => "There was a syntax error while converting from one data type to another. [ Expression =  ]",
        _ => "Data conversion failed. [ OLE DB status value (if known) = 0 ]"
    }, ["", "", ""]));

    Column ReadSqlType(bool conversion)
    {
        string spelling = Next();
        string type = spelling.ToUpperInvariant() switch
        {
            "TIMESTAMP" => "RowVersion", "INTEGER" => "INT", "DECIMAL" or "DEC" => "NUMERIC", _ => spelling
        };
        if (!char.IsLetter(type[0]) || !Enum.TryParse<CeType>(type, true, out var code))
        {
            if (!conversion) throw Syntax();
            throw new SqlCeException(new SqlCeError(26302, -2147217900,
                $"The specified data type is not valid. [ Data type (if known) = {spelling} ]", [spelling, "", ""]));
        }
        byte precision = 0, scale = 0;
        int size;
        bool specified = Take("(");
        if (code is CeType.NChar or CeType.NVarChar or CeType.Binary or CeType.VarBinary)
        {
            int width = code is CeType.NChar or CeType.NVarChar ? 2 : 1;
            int length = specified ? Number(int.MaxValue) : conversion ? 8000 / width : 1;
            if (length == 0 || length > 8000 / width) throw conversion ? ConversionError(25922) : Syntax();
            size = length * width;
        }
        else if (code == CeType.Numeric)
        {
            int p = specified ? Number(int.MaxValue) : 18;
            if (p > 38) throw conversion ? ConversionError(25930) : Syntax();
            if (p == 0) throw conversion ? ArithmeticError() : Syntax();
            int s = specified && Take(",") ? Number(int.MaxValue) : 0;
            if (s > p) throw conversion ? ConversionError(25931) : Syntax();
            precision = (byte)p;
            scale = (byte)s;
            size = 19;
        }
        else
        {
            if (specified) throw conversion ? ConversionError(25922) : Syntax();
            size = code switch
            {
                CeType.TinyInt => 1,
                CeType.SmallInt or CeType.Bit => 2,
                CeType.Int or CeType.Real => 4,
                CeType.Float or CeType.Money or CeType.BigInt or CeType.DateTime or CeType.RowVersion => 8,
                CeType.UniqueIdentifier => 16,
                CeType.Image or CeType.NText => 8000,
                _ => throw Syntax()
            };
        }
        if (specified) Require(")");
        return new("", code, size, 0, true, precision, scale);
    }

    static BoundScalar BindConversion(Column target, BoundScalar[] operands, bool altering = false, bool tryConvert = false)
    {
        if (operands.Length > 1 && !operands[1].Parameter && !operands[1].NullLiteral &&
            operands[1].Column.Code is CeType.DateTime or CeType.UniqueIdentifier or CeType.Image or CeType.NText)
            throw InvalidArgument("convert", 4);
        var input = operands[0];
        var source = input.Column;
        bool text = source.Code is CeType.NChar or CeType.NVarChar;
        bool binary = source.Code is CeType.Binary or CeType.VarBinary;
        bool allowed = target.Code switch
        {
            _ when altering && source.Code == CeType.DateTime =>
                target.Code is CeType.DateTime or CeType.NChar or CeType.NVarChar,
            CeType.NText => text || source.Code == CeType.NText,
            CeType.Image => binary || source.Code == CeType.Image,
            CeType.NChar or CeType.NVarChar => source.Code != CeType.Image,
            CeType.Binary or CeType.VarBinary => source.Code != CeType.NText && (!altering || !text),
            CeType.UniqueIdentifier => text || binary || source.Code == CeType.UniqueIdentifier,
            CeType.Real or CeType.Float when binary => false,
            _ => !source.Long && source.Code != CeType.UniqueIdentifier
        };
        if (!allowed && !input.Parameter && !input.NullLiteral)
        {
            string from = source.Code.ToString().ToLowerInvariant(), to = target.Code.ToString().ToLowerInvariant();
            throw new SqlCeException(new SqlCeError(25947, altering ? -2147467259 : -2147217900,
                $"The conversion is not supported. [ Type to convert from (if known) = {from}, Type to convert to (if known) = {to} ]",
                [from, to, ""]));
        }

        // Direct parameters take their type from the enclosing conversion.
        if (!tryConvert && input.Parameter && target.Type != typeof(byte[]) && target.Type != typeof(Guid))
        {
            object parameter = input.Read([]);
            if (parameter is not (DBNull or SqlDecimal))
                parameter = Convert.ChangeType(parameter, target.Type, CultureInfo.CurrentCulture);
            source = target;
            input = new(target, _ => parameter);
        }
        object Evaluate(object[] row)
        {
            object value = input.Read(row);
            if (value is DBNull) return value;
            object style = operands.Length > 1 ? operands[1].Read(row) : 0;
            if (tryConvert && style is DBNull) return DBNull.Value;
            try
            {
                if (altering) return AlterValue(value, source, target);
                int format;
                try
                {
                    format = style switch
                    {
                        DBNull => 0,
                        int n => n,
                        byte[] bytes => (int)FromBytes(bytes, new("", CeType.Int, 4, 0, true)),
                        decimal when operands[1].Column.Code == CeType.Money => Convert.ToInt32(style, CultureInfo.InvariantCulture),
                        SqlDecimal or decimal => IntegerArgument(style),
                        float f => checked((int)f),
                        double d => checked((int)d),
                        _ => Convert.ToInt32(style, CultureInfo.InvariantCulture)
                    };
                }
                // Failed style coercion produces an empty text result in CE.
                // Keep failures in the source expression or its conversion separate.
                catch (Exception e) when (!tryConvert && target.Code is CeType.NVarChar or CeType.NChar &&
                    e is FormatException or ArithmeticException or SqlTypeException)
                {
                    return "";
                }
                return CastValue(value, source, target, format, altering);
            }
            // Only recover from bad data in this conversion. Binding errors and
            // exceptions from evaluating either operand must still propagate.
            catch (Exception e) when (tryConvert && e is ArithmeticException or SqlTypeException or
                ArgumentOutOfRangeException or InvalidCastException or FormatException or
                SqlCeException { NativeError: 25901 or 25903 or 25905 or 25906 or 25925 or 25926 or 25933 or 25939 or 25940 or 25941 or 25943 or 25953 or 26306 })
            {
                return DBNull.Value;
            }
            catch (Exception e) when (e is ArithmeticException or SqlTypeException or ArgumentOutOfRangeException)
            {
                throw ArithmeticError(altering ? -2147217900 : -2147467259);
            }
            catch (FormatException) when (altering) { throw InvalidColumnValue(); }
            catch (FormatException) { throw ConversionError(target.Code == CeType.Money ? 25906 : 26306); }
        }
        return new(tryConvert ? target with { Nullable = true } : target, Evaluate);
    }

    static object TextAssignment(string text, Column target, Column? source)
    {
        try
        {
            return target.Code switch
            {
                CeType.Numeric => TextNumeric(text, target, storage: false),
                CeType.Money => TextMoney(text, source),
                CeType.DateTime => ParseDateValue(text, 0).Value,
                CeType.Float or CeType.Real => TextFloating(text, target.Code),
                _ => TextInteger(text, target.Code, altering: true)
            };
        }
        catch (FormatException) { throw InvalidColumnValue(); }
        catch (OverflowException) { throw ArithmeticError(-2147217900); }
        catch (SqlCeException e) when (e.NativeError == 25953)
        {
            throw new SqlCeException(new SqlCeError(25953, -2147217900, e.Message, ["", "", ""]));
        }
    }

    static object CastValue(object value, Column source, Column target, int style, bool altering = false)
    {
        var culture = CultureInfo.InvariantCulture;
        if (target.Type == typeof(byte[])) return CastBytes(value, source, target, altering);
        if (value is byte[] bytes) value = FromBytes(bytes, target);
        if (target.Code == CeType.Money && value is float or double)
            return FloatingMoney(AsDouble(value));
        if (target.Code == CeType.Money && value is decimal && source.Code == CeType.Numeric)
            return NumericMoney(value);
        // CE checks the integral magnitude before reporting a sign mismatch.
        if (target.Code == CeType.TinyInt && value is SqlDecimal { IsPositive: false } negative)
            _ = SqlDecimal.AdjustScale(negative, -negative.Scale, false).Value;
        if (target.Code == CeType.TinyInt && value switch
        {
            SqlDecimal sql => !sql.IsPositive,
            decimal d => d < 0, double d => d < 0, float f => f < 0,
            long n => n < 0, int n => n < 0, short n => n < 0,
            _ => false
        }) throw ConversionError(25953);
        if (value is SqlDecimal number)
        {
            if (target.Code == CeType.Numeric)
                return NumericValue(number, target, altering);
            if (target.Code == CeType.Money)
                return NumericMoney(number);
            if (target.Code == CeType.DateTime) return DateValue(number).Value;
            if (target.Code == CeType.Float) return AsDouble(number);
            if (target.Code == CeType.Real) return (float)AsDouble(number);
            if (target.Code == CeType.Bit) return (number != new SqlDecimal(0)).Value;
            if (target.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt)
                number = SqlDecimal.AdjustScale(number, -number.Scale, false);
            value = target.Type == typeof(string) ? number.ToString() : (object)number.Value;
        }
        if (target.Type == typeof(string))
        {
            string output = value switch
            {
                DateTime date => FormatDate(date, style),
                Guid id => !altering && target.Size < 72 ? "" : id.ToString("D").ToUpperInvariant(),
                bool bit => bit ? "1" : "0",
                decimal n when source.Code == CeType.Money && style != 2 && n is < 0 and > -0.005m => "-0.00",
                decimal n when source.Code == CeType.Money =>
                    n.ToString(style switch { 0 => "F2", 2 => "F4", _ => "N2" }, culture),
                decimal n => n.ToString("F" + source.Scale, culture),
                double or float => FormatFloat(Convert.ToDouble(value, culture), style),
                _ => Convert.ToString(value, culture)!
            };
            // CE omits the leading zero for scaled numerics below one.
            if (source.Code == CeType.Numeric && source.Scale > 0)
            {
                if (output.StartsWith("0.", StringComparison.Ordinal)) output = output[1..];
                else if (output.StartsWith("-0.", StringComparison.Ordinal)) output = "-" + output[2..];
            }
            if (target.Long) return output;
            int length = target.Size / 2;
            if (altering && output.Length > length && output.AsSpan(length).ContainsAnyExcept(' '))
                throw TruncatedColumn();
            if (source.Code == CeType.Money)
            {
                if (output.Length > length) return "";
                return target.Code == CeType.NChar ? output.PadLeft(length) : output;
            }
            if (output.Length > length) return output[..length];
            return target.Code == CeType.NChar ? output.PadRight(length) : output;
        }
        if (target.Code == CeType.UniqueIdentifier) return value is Guid ? value : Guid.Parse((string)value);
        if (target.Code == CeType.DateTime && source.Code == CeType.Money && value is decimal days &&
            (days < SqlDateTime.MinValue.DayTicks || days >= SqlDateTime.MaxValue.DayTicks + 1))
            throw InvalidDate(25926);
        if (target.Code == CeType.DateTime)
            return value is string dateText ? ParseDateValue(dateText, style).Value : DateValue(value).Value;
        if (value is DateTime stamp)
        {
            var date = new SqlDateTime(stamp);
            value = date.DayTicks + stamp.TimeOfDay.TotalDays;
        }
        if (target.Code == CeType.Money && value is string amount) return TextMoney(amount, source);
        if (value is string text)
        {
            if (target.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt or CeType.Bit)
                return TextInteger(text, target.Code, altering);
            if (target.Code is CeType.Float or CeType.Real) return TextFloating(text, target.Code);
            if (target.Code == CeType.Numeric) return TextNumeric(text, target, altering);
            if (string.IsNullOrWhiteSpace(text)) value = 0;
        }
        if (target.Code == CeType.Bit) return Convert.ToBoolean(value, culture);
        if (target.Code == CeType.Money)
        {
            decimal sum = Convert.ToDecimal(value, culture);
            return decimal.FromOACurrency(decimal.ToOACurrency(Math.Round(sum, 4, MidpointRounding.AwayFromZero)));
        }
        if (target.Code == CeType.Numeric)
        {
            if (value is double or float)
                return NumericValue(new SqlDecimal(AsDouble(value)), target, altering);
            decimal n = Convert.ToDecimal(value, culture);
            if (source.Code == CeType.Money && target.Scale < 4)
                n = Math.Round(n, target.Scale, MidpointRounding.ToZero);
            var converted = SqlDecimal.ConvertToPrecScale(new SqlDecimal(n), target.Precision, target.Scale);
            return altering || target.WideNumeric ? converted : (object)converted.Value;
        }
        if (target.Code is CeType.Float or CeType.Real)
        {
            // CE converts the stored integer before dividing by the currency
            // scale. A decimal with trailing zeros can otherwise lose one ulp.
            if (source.Code == CeType.Money && value is decimal amountValue)
            {
                double d = MoneyNumber(amountValue, target.Code == CeType.Real);
                return target.Code == CeType.Real ? (object)(float)d : d;
            }
            object result = Convert.ChangeType(value, target.Type, culture);
            if (!double.IsFinite(Convert.ToDouble(result, culture))) throw ArithmeticError();
            return result;
        }
        value = value switch
        {
            decimal n when source.Code == CeType.Money => Math.Round(n,
                target.Code == CeType.BigInt ? MidpointRounding.AwayFromZero : MidpointRounding.ToEven),
            decimal n => decimal.Truncate(n), double n => Math.Truncate(n), float n => MathF.Truncate(n),
            _ => value
        };
        return Convert.ChangeType(value, target.Type, culture);
    }

    static string FormatFloat(double value, int style)
    {
        string text = value.ToString(style switch { 1 => "e7", 2 => "e15", _ => "g6" }, CultureInfo.InvariantCulture);
        int e = text.IndexOf('e');
        return e >= 0 && text.Length == e + 4 ? text.Insert(e + 2, "0") : text;
    }
}
