using System.Data.SqlTypes;
using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    static (int, int)? MathArity(string op) => op switch
    {
        "PI" => (0, 0),
        "RAND" => (0, 1),
        "ABS" or "SIGN" or "CEILING" or "FLOOR" or "DEGREES" or "RADIANS" or
        "SQRT" or "LOG" or "LOG10" or "EXP" or "SIN" or "COS" or "TAN" or
        "ASIN" or "ACOS" or "ATAN" or "COT" => (1, 1),
        "POWER" or "ATN2" => (2, 2),
        "ROUND" => (2, 3),
        _ => null
    };

    static SqlCeException InvalidArgument(string spelling, int index)
    {
        var error = new SqlCeError(25922, -2147217900,
            $"The specified argument value for the function is not valid. [ Argument # = {index},Name of function(if known) = {spelling} ]",
            [spelling, "", ""]);
        error.NumericErrorParameters[0] = index;
        return new(error);
    }

    static Column MathType(string op, BoundScalar[] args)
    {
        var floating = new Column("", CeType.Float, 8, 0, true);
        if (op is not ("ABS" or "SIGN" or "CEILING" or "FLOOR" or "DEGREES" or "RADIANS" or "POWER" or "ROUND")
            || args[0].Parameter) return floating;
        var input = args[0].Column;
        bool whole = op is "CEILING" or "FLOOR";
        return input.Code switch
        {
            CeType.TinyInt or CeType.SmallInt when whole => new("", input.Code, input.Size, 0, true),
            CeType.Int or CeType.SmallInt or CeType.TinyInt => new("", CeType.Int, 4, 0, true),
            CeType.BigInt => new("", CeType.BigInt, 8, 0, true),
            CeType.Money => new("", CeType.Money, 8, 0, true, 19, 4),
            CeType.Numeric when whole => new("", CeType.Numeric, 19, 0, true,
                (byte)Math.Min(38, input.Precision - input.Scale + 1), 0),
            CeType.Numeric => new("", CeType.Numeric, 19, 0, true, 38, input.Scale),
            _ => floating
        };
    }

    // Combined multiplicative generator. Seeded calls reset both streams.
    long randomA, randomB;

    double NextRandom(int? seed)
    {
        if (seed.HasValue || randomA == 0)
        {
            randomA = Math.Abs((long)(seed ?? Random.Shared.Next(1, 2147483563)));
            if (randomA is 0 or >= 2147483563) randomA = 12345;
            randomB = 67890;
        }
        randomA = randomA * 40014 % 2147483563;
        randomB = randomB * 40692 % 2147483399;
        long diff = randomA - randomB;
        if (diff < 1) diff += 2147483562;
        return diff * 4.656613e-10;
    }

    static decimal RoundDecimal(decimal value, int places, MidpointRounding mode)
    {
        if (places >= 0) return Math.Round(value, Math.Min(28, places), mode);
        if (places < -28) return 0;
        decimal factor = 1;
        for (int i = 0; i > places; i--) factor *= 10;
        return Math.Round(value / factor, 0, mode) * factor;
    }

    static double RoundFloat(double value, int places, MidpointRounding mode)
    {
        if (places >= 0) return places > 15 ? value : Math.Round(value, places, mode);
        if (places < -308) return 0;
        double factor = Math.Pow(10, -places);
        return Math.Round(value / factor, mode) * factor;
    }

    static double FloatingMath(string op, double x, double y)
    {
        if (op == "COT" && x == 0 || op == "ATN2" && x == 0 && y == 0 || op == "POWER" && x == 0 && y < 0)
            throw new SqlCeException(new SqlCeError(25935, -2147467259,
                "Dividing by zero is not allowed. [ Name of function (if known) =  ]", ["", "", ""]));
        if (op == "SQRT" && x < 0 || (op is "LOG" or "LOG10") && x <= 0 ||
            (op is "ASIN" or "ACOS") && Math.Abs(x) > 1)
            throw new SqlCeException(new SqlCeError(25948, -2147467259,
                "The specified argument value for the function is not valid. [ Name of function(if known) =  ]", ["", "", ""]));
        return op switch
        {
            "ABS" => Math.Abs(x), "SIGN" => Math.Sign(x),
            "FLOOR" => Math.Floor(x), "CEILING" => Math.Ceiling(x),
            "DEGREES" => x * (180 / Math.PI), "RADIANS" => x * (Math.PI / 180),
            "SIN" => Math.Sin(x), "COS" => Math.Cos(x), "TAN" => Math.Tan(x),
            "ASIN" => Math.Asin(x), "ACOS" => Math.Acos(x), "ATAN" => Math.Atan(x),
            "ATN2" => Math.Atan2(x, y), "COT" => 1 / Math.Tan(x),
            "EXP" => Math.Exp(x), "LOG" => Math.Log(x), "LOG10" => Math.Log10(x),
            "SQRT" => Math.Sqrt(x), "POWER" => Math.Pow(x, y),
            _ => throw Syntax()
        };
    }

    BoundScalar BindMath(string op, string spelling, BoundScalar[] args)
    {
        static int IntegerArgument(object value) => value is SqlDecimal number
            ? checked((int)SqlDecimal.AdjustScale(number, -number.Scale, false).Value)
            : checked((int)Convert.ToDecimal(value, CultureInfo.InvariantCulture));

        // SqlDecimal.ToDouble can lose one ulp even for integers with a large
        // declared scale (for example 3.000... at scale 30).
        static double MathArgument(object value) => value is SqlDecimal number
            ? double.Parse(number.ToString(), CultureInfo.InvariantCulture)
            : AsDouble(value);

        for (int i = 0; i < args.Length; i++)
        {
            var c = args[i].Column;
            if (args[i].Parameter || c.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt
                or CeType.Numeric or CeType.Money or CeType.Real or CeType.Float or CeType.Bit) continue;
            if ((op != "ROUND" || i == 0) && c.Code is CeType.NChar or CeType.NVarChar) continue;
            if (op == "RAND" && args[i].NullLiteral) continue;
            throw InvalidArgument(spelling, i + 1);
        }

        Column result = MathType(op, args);
        if (op == "PI") return new(result, _ => Math.PI);
        // Each unseeded expression advances the stream once per statement.
        double? random = null;
        if (args.Length == 0) return new(result, _ => random ??= NextRandom(null));

        object Evaluate(object[] row)
        {
            object a = args[0].Read(row);
            object b = args.Length > 1 ? args[1].Read(row) : 0;
            object c = args.Length > 2 ? args[2].Read(row) : 0;
            if (a is DBNull || b is DBNull || c is DBNull) return DBNull.Value;
            var culture = CultureInfo.InvariantCulture;
            try
            {
                if (op == "RAND") return NextRandom(IntegerArgument(a));
                int places = op == "ROUND" ? IntegerArgument(b) : 0;
                var mode = IntegerArgument(c) == 0 ? MidpointRounding.AwayFromZero : MidpointRounding.ToZero;
                // Keep bigints and fixed point operands exact for non-transcendental functions.
                if (result.Code != CeType.Float && op is "ABS" or "SIGN" or "CEILING" or "FLOOR" or "ROUND")
                {
                    if (a is SqlDecimal wide)
                    {
                        var exact = op switch
                        {
                            "ABS" => SqlDecimal.Abs(wide),
                            "SIGN" => new SqlDecimal(SqlDecimal.Sign(wide).Value),
                            "CEILING" => SqlDecimal.Ceiling(wide),
                            "FLOOR" => SqlDecimal.Floor(wide),
                            _ => mode == MidpointRounding.ToZero
                                ? SqlDecimal.Truncate(wide, places) : SqlDecimal.Round(wide, places)
                        };
                        return NumericValue(exact, result);
                    }
                    decimal n = Convert.ToDecimal(a, culture);
                    decimal value = op switch
                    {
                        "ABS" => Math.Abs(n), "SIGN" => Math.Sign(n),
                        "CEILING" => Math.Ceiling(n), "FLOOR" => Math.Floor(n),
                        _ => RoundDecimal(n, places, mode)
                    };
                    if (result.Code == CeType.Money) return decimal.FromOACurrency(decimal.ToOACurrency(value));
                    return Convert.ChangeType(value, result.Type, culture);
                }
                double x = MathArgument(a);
                double number = op == "ROUND" ? RoundFloat(x, places, mode)
                    : FloatingMath(op, x, MathArgument(b));
                if (!double.IsFinite(number)) throw ArithmeticError();
                if (result.Code == CeType.Float) return number;
                if (result.Code == CeType.Money) return decimal.FromOACurrency(checked((long)(number * 10000)));
                if (result.Code == CeType.Numeric)
                    return NumericValue(new SqlDecimal(number), result);
                return Convert.ChangeType(Math.Truncate(number), result.Type, culture);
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
