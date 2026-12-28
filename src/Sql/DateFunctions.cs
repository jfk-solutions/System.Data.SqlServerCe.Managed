using System.Data.SqlTypes;
using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    enum DateUnit { Year, Quarter, Month, DayOfYear, Day, Week, Weekday, Hour, Minute, Second, Millisecond, Microsecond, Nanosecond }

    static BoundScalar BindCalendar(string name, BoundScalar[] operands)
    {
        static int NumberPart(object value) => value is SqlDecimal number
            ? checked((int)SqlDecimal.AdjustScale(number, -number.Scale, false).Value)
            : checked((int)Convert.ToDecimal(value, CultureInfo.InvariantCulture));

        object Evaluate(object[] row)
        {
            object first = operands[0].Read(row);
            object second = operands.Length > 1 ? operands[1].Read(row) : 0;
            object third = operands.Length > 2 ? operands[2].Read(row) : 0;
            if (first is DBNull || second is DBNull || third is DBNull) return DBNull.Value;
            try
            {
                if (name == "DATEFROMPARTS")
                {
                    int year = NumberPart(first);
                    if (year < 1753) throw InvalidDate();
                    return new DateTime(year, NumberPart(second), NumberPart(third));
                }
                var date = DateValue(first).Value.AddMonths(NumberPart(second));
                if (date.Year < 1753) throw InvalidDate();
                return new DateTime(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));
            }
            catch (Exception e) when (e is ArgumentOutOfRangeException or SqlTypeException) { throw InvalidDate(); }
            catch (Exception e) when (e is FormatException or InvalidCastException) { throw ConversionError(); }
            catch (OverflowException) { throw ArithmeticError(); }
        }
        return new(new("", CeType.DateTime, 8, 0, true), Evaluate);
    }

    DateUnit ReadDateUnit(bool wide)
    {
        if (position == tokens.Count) throw Syntax();
        string token = tokens[position];
        string part = (char.IsLetter(token[0]) || token[0] is '[' or '"' or '_') && !token.EndsWith('\'')
            ? Identifier() : "";
        return part.ToUpperInvariant() switch
        {
            "YEAR" or "YY" or "YYYY" => DateUnit.Year,
            "QUARTER" or "QQ" or "Q" => DateUnit.Quarter,
            "MONTH" or "MM" or "M" => DateUnit.Month,
            "DAYOFYEAR" or "DY" or "Y" => DateUnit.DayOfYear,
            "DAY" or "DD" or "D" => DateUnit.Day,
            "WEEK" or "WK" or "WW" => DateUnit.Week,
            "WEEKDAY" or "DW" or "W" => DateUnit.Weekday,
            "HOUR" or "HH" => DateUnit.Hour,
            "MINUTE" or "MI" or "N" => DateUnit.Minute,
            "SECOND" or "SS" or "S" => DateUnit.Second,
            "MILLISECOND" or "MS" => DateUnit.Millisecond,
            "MICROSECOND" or "MCS" when wide => DateUnit.Microsecond,
            "NANOSECOND" or "NS" when wide => DateUnit.Nanosecond,
            _ => throw new SqlCeException(new SqlCeError(25540, -2147217900,
                $"The datepart is not valid. [ Portion of data in error = {part} ]", [part, "", ""]))
        };
    }

    static SqlCeException InvalidDate(int code = 25903)
    {
        string message = code switch
        {
            25905 => "There was a syntax error in the date format. [ Expression =  ]",
            25925 => "An overflow might have occurred while converting numeric to datetime.",
            25933 => "An overflow occurred while converting to datetime.",
            25941 => "The specified millisecond in the time datepart is not valid. [ String =  ]",
            _ => "There was an error in a part of the date format. [ Expression (if known) =  ]"
        };
        return new(new SqlCeError(code, -2147467259, message, ["", "", ""]));
    }

    static readonly string[] DateFormats =
        (from date in new[] { "yyyy-M-d", "yyyyMMdd", "M/d/yyyy", "yyyy/M/d", "M-d-yyyy", "" }
         from time in new[] { "", "H:mm", "H:mm:ss", "H:mm:ss.FFF" }
         where date != "" || time != ""
         select (date + " " + time).Trim()).Append("yyyy").ToArray();

    static SqlDateTime DateValue(object value)
    {
        if (value is DateTime date) return new SqlDateTime(date);
        if (value is string text)
        {
            text = text.Trim().Replace('T', ' ');
            if (text.Length == 0) return new SqlDateTime(0, 0);
            // Style 114 uses a colon and an integer millisecond count.
            int separator = text.LastIndexOf(':');
            if (separator > 0 && text.AsSpan(0, separator).Count(':') == 2)
            {
                var milliseconds = text[(separator + 1)..];
                if (milliseconds.Length is < 1 or > 3 || !milliseconds.All(char.IsAsciiDigit))
                    throw InvalidDate(25941);
                text = text[..separator] + "." + milliseconds.PadLeft(3, '0');
            }
            if (!DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.NoCurrentDateDefault, out date))
            {
                int point = text.LastIndexOf('.');
                if (point > text.LastIndexOf(':') && text.Contains(':') && text.Length - point > 4)
                    throw InvalidDate(25941);
                throw InvalidDate(text.Any(char.IsAsciiDigit) ? 25903 : 25905);
            }
            if (date.Year == 1 && text.IndexOf(' ') < 0 && text.Contains(':')) date = date.AddYears(1899);
            if (date.Year < 1753) throw InvalidDate();
            return new SqlDateTime(date);
        }
        double days = AsDouble(value);
        if (value is decimal or double or float or SqlDecimal)
        {
            if (!(days >= SqlDateTime.MinValue.DayTicks && days < SqlDateTime.MaxValue.DayTicks + 1))
                throw InvalidDate(25925);
            // CE scales the fraction to the last representable tick of the day.
            // Floor keeps the fraction positive for dates before the 1900 epoch.
            double whole = Math.Floor(days);
            int ticks = (int)Math.Round((days - whole) * SqlDateTime.MaxValue.TimeTicks, MidpointRounding.AwayFromZero);
            return new SqlDateTime((int)whole, ticks);
        }
        // Integer conversion distinguishes dates before year 100 from dates
        // inside the calendar range but below the datetime minimum.
        if (days < -657434 || days > SqlDateTime.MaxValue.DayTicks) throw ArithmeticError();
        // The minimum check uses the OLE Automation epoch, two days earlier.
        if (days < -53688) throw InvalidDate(25933);
        return new SqlDateTime((int)days, 0);
    }

    static int Part(DateUnit unit, DateTime date) => unit switch
    {
        DateUnit.Year => date.Year,
        DateUnit.Quarter => (date.Month - 1) / 3 + 1,
        DateUnit.Month => date.Month,
        DateUnit.DayOfYear => date.DayOfYear,
        DateUnit.Day => date.Day,
        DateUnit.Week => (date.DayOfYear - 1 + (int)new DateTime(date.Year, 1, 1).DayOfWeek) / 7 + 1,
        DateUnit.Weekday => (int)date.DayOfWeek + 1,
        DateUnit.Hour => date.Hour,
        DateUnit.Minute => date.Minute,
        DateUnit.Second => date.Second,
        _ => date.Millisecond
    };

    static long Difference(DateUnit unit, SqlDateTime first, SqlDateTime last)
    {
        long Boundary(DateTime d) => unit switch
        {
            DateUnit.Year => d.Year,
            DateUnit.Quarter => d.Year * 4 + (d.Month - 1) / 3,
            DateUnit.Month => d.Year * 12 + d.Month,
            DateUnit.Week => (d.Ticks / TimeSpan.TicksPerDay + 1) / 7,
            DateUnit.Hour => d.Ticks / TimeSpan.TicksPerHour,
            DateUnit.Minute => d.Ticks / TimeSpan.TicksPerMinute,
            DateUnit.Second => d.Ticks / TimeSpan.TicksPerSecond,
            _ => d.Ticks / TimeSpan.TicksPerDay
        };
        // CE converts the signed time-of-day difference from 300 Hz ticks
        // separately from the day count, truncating toward zero.
        if (unit is DateUnit.Microsecond or DateUnit.Nanosecond)
        {
            long ticks = last.Value.Ticks - first.Value.Ticks;
            return unit == DateUnit.Microsecond ? ticks / 10 : checked(ticks * 100);
        }
        return unit == DateUnit.Millisecond
            ? (last.DayTicks - first.DayTicks) * 86400000L + (last.TimeTicks - first.TimeTicks) * 10L / 3
            : Boundary(last.Value) - Boundary(first.Value);
    }

    static DateTime AddDate(DateUnit unit, int count, SqlDateTime input)
    {
        if (unit is DateUnit.Year or DateUnit.Quarter or DateUnit.Month)
        {
            long months = count * (unit == DateUnit.Year ? 12L : unit == DateUnit.Quarter ? 3L : 1L);
            long target = input.Value.Year * 12 + input.Value.Month - 1 + months;
            if (target is < 1753 * 12 or >= 10000 * 12) throw InvalidDate();
            return input.Value.AddMonths((int)months);
        }
        const int day = 86400 * 300;
        long change = unit switch
        {
            DateUnit.Week => count * 7L * day,
            DateUnit.Hour => count * 3600L * 300,
            DateUnit.Minute => count * 60L * 300,
            DateUnit.Second => count * 300L,
            DateUnit.Millisecond => (count * 3L + Math.Sign(count) * 5) / 10,
            _ => (long)count * day
        };
        long days = Math.DivRem(input.TimeTicks + change, day, out long ticks);
        if (ticks < 0) { days--; ticks += day; }
        return new SqlDateTime(checked((int)(input.DayTicks + days)), (int)ticks).Value;
    }

    static BoundScalar BindDate(string op, string spelling, DateUnit unit, BoundScalar[] operands)
    {
        for (int i = 0; i < operands.Length; i++)
        {
            var c = operands[i].Column;
            bool number = op == "DATEADD" && i == 0;
            if (operands[i].Parameter)
            {
                // A direct parameter is bound to the inferred argument type
                // before execution, even when the query returns no rows.
                object value = operands[i].Read([]);
                if (value is not DBNull)
                    value = number ? (object)Convert.ToInt32(value, CultureInfo.CurrentCulture)
                        : Convert.ToDateTime(value, CultureInfo.CurrentCulture);
                operands[i] = new(new("", number ? CeType.Int : CeType.DateTime, number ? 4 : 8, 0, true), _ => value);
                continue;
            }
            if (c.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt or CeType.Numeric
                or CeType.Real or CeType.Float or CeType.Money || !number && (c.Code is CeType.DateTime or CeType.NVarChar
                or CeType.NChar || operands[i].NullLiteral)) continue;
            throw InvalidArgument(spelling, i + 2);
        }
        Column result = op switch
        {
            "DATEDIFF_BIG" => new("", CeType.BigInt, 8, 0, true),
            "DATEADD" => new("", CeType.DateTime, 8, 0, true),
            "DATENAME" => new("", CeType.NVarChar, 8000, 0, true),
            _ => new("", CeType.Int, 4, 0, true)
        };
        object Evaluate(object[] row)
        {
            object first = operands[0].Read(row);
            object last = operands.Length == 1 ? first : operands[1].Read(row);
            if (first is DBNull || last is DBNull) return DBNull.Value;
            try
            {
                var date = DateValue(last);
                if (op == "DATEADD") return AddDate(unit, checked((int)Convert.ToDecimal(first, CultureInfo.InvariantCulture)), date);
                if (op == "DATEDIFF_BIG") return Difference(unit, DateValue(first), date);
                if (op == "DATEDIFF") return checked((int)Difference(unit, DateValue(first), date));
                if (op == "DATEPART") return Part(unit, date.Value);
                return unit switch
                {
                    DateUnit.Month => CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(date.Value.Month),
                    DateUnit.Weekday => date.Value.DayOfWeek.ToString(),
                    _ => Part(unit, date.Value).ToString(CultureInfo.InvariantCulture)
                };
            }
            catch (Exception e) when (e is OverflowException or SqlTypeException or ArgumentOutOfRangeException)
            {
                throw ArithmeticError();
            }
        }
        return new(result, Evaluate);
    }
}
