using System.Data.SqlTypes;
using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    static int DateDigits(ReadOnlySpan<char> digits)
    {
        if (digits.Length is 0 or > 4) throw InvalidDate();
        int n = 0;
        foreach (char c in digits)
        {
            if (!char.IsAsciiDigit(c)) throw InvalidDate(25905);
            n = n * 10 + c - '0';
        }
        return n;
    }

    // CE uses a fixed 1950–2049 window, independent of OS calendar settings.
    static int DateYear(ReadOnlySpan<char> text)
    {
        int year = DateDigits(text);
        if (text.Length < 4 && year < 100) year += year < 50 ? 2000 : 1900;
        if (year < 1753) throw InvalidDate();
        return year;
    }

    static DateTime CalendarDate(ReadOnlySpan<char> text, int style, bool iso)
    {
        if (text.IsEmpty) return new DateTime(1900, 1, 1);
        if (!text.ContainsAnyExceptInRange('0', '9'))
        {
            if (iso) throw InvalidDate();
            if (text.Length == 4) return new DateTime(DateYear(text), 1, 1);
            if (text.Length is 6 or 8)
                return new DateTime(DateYear(text[..^4]), DateDigits(text[^4..^2]), DateDigits(text[^2..]));
            throw InvalidDate(text.Length > 4 ? 25905 : 25903);
        }
        if (text[0] == '+') throw InvalidDate(25905);
        Span<Range> parts = stackalloc Range[4];
        if (text.ContainsAnyInRange('A', 'Z') || text.ContainsAnyInRange('a', 'z'))
        {
            return NamedMonthDate(text);
        }

        // Output styles and accepted input styles differ. The numeric style
        // controls field order and year width, independently of the separator.
        if (text.SplitAny(parts, "-/.", StringSplitOptions.None) != 3) throw InvalidDate();
        var a = text[parts[0]];
        var b = text[parts[1]];
        var c = text[parts[2]];
        if (iso && (text.Length != 10 || text[4] != '-' || text[7] != '-')) throw InvalidDate(25943);
        if (iso && style == 126) style = 0;
        if (style is not (0 or 1 or 2 or 3 or 4 or 5 or 10 or 11 or 20 or 21 or
            101 or 102 or 103 or 104 or 105 or 110 or 111 or 120 or 121)) throw InvalidDate(25943);
        if (iso && style != 0) throw InvalidDate();
        bool yearFirst = a.Length == 4 || style is 2 or 11;
        bool dayFirst = style is 3 or 4 or 5 or 103 or 104 or 105;
        var year = yearFirst ? a : c;
        if (style != 0 && (year.Length == 4) != (style >= 20)) throw InvalidDate();
        int left = DateDigits(yearFirst ? b : a), right = DateDigits(yearFirst ? c : b);
        return new DateTime(DateYear(year), dayFirst ? right : left, dayFirst ? left : right);
    }

    static DateTime NamedMonthDate(ReadOnlySpan<char> text)
    {
        // A month name separates adjacent numbers even without whitespace.
        Span<Range> numbers = stackalloc Range[2];
        int count = 0, month = 0, position = -1;
        for (int i = 0; i < text.Length;)
        {
            int start = i;
            if (char.IsAsciiDigit(text[i]))
            {
                while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
                if (count == 2) throw InvalidDate(month == 0 ? 25905 : 25903);
                numbers[count++] = start..i;
            }
            else if (char.IsAsciiLetter(text[i]))
            {
                while (i < text.Length && char.IsAsciiLetter(text[i])) i++;
                var name = text[start..i];
                if (month != 0 || !DateTime.TryParseExact(name, name.Length == 3 ? "MMM" : "MMMM",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) throw InvalidDate(25905);
                month = parsed.Month;
                position = count;
                if (i < text.Length && text[i] is '-' or '.' or '/' &&
                    (count != 1 || text[start - 1] != text[i])) throw InvalidDate();
            }
            else if (text[i++] is not (' ' or ',' or '-' or '/' or '.')) throw InvalidDate(25905);
        }
        if (count == 0 || month == 0) throw InvalidDate();
        var first = text[numbers[0]];
        if (count == 1)
        {
            if (first.Length != 4) throw InvalidDate();
            return new DateTime(DateYear(first), month, 1);
        }
        var second = text[numbers[1]];
        if (first.Length == 4)
        {
            if (position == 2 || text[numbers[0].End.Value] == ',') throw InvalidDate();
            return new DateTime(DateYear(first), month, DateDigits(second));
        }
        return new DateTime(DateYear(second), month, DateDigits(first));
    }

    static SqlDateTime ParseDateValue(ReadOnlySpan<char> text, int style)
    {
        text = text.Trim();
        bool pm = text.EndsWith("PM", StringComparison.OrdinalIgnoreCase);
        bool meridiem = pm || text.EndsWith("AM", StringComparison.OrdinalIgnoreCase);
        if (meridiem) text = text[..^2].TrimEnd();
        int colon = text.IndexOf(':');
        try
        {
            if (colon < 0 && !meridiem)
            {
                int space = text.IndexOf(' ');
                if (space is not (1 or 2) || !(text[(space + 1)..].StartsWith("AM ", StringComparison.OrdinalIgnoreCase) ||
                    text[(space + 1)..].StartsWith("PM ", StringComparison.OrdinalIgnoreCase)))
                    return new SqlDateTime(CalendarDate(text, style, false));
                colon = space;
            }
            int start = colon < 0 ? text.Length : colon;
            while (start > 0 && char.IsAsciiDigit(text[start - 1])) start--;
            bool iso = start > 0 && text[start - 1] == 'T';
            if (!iso && start > 0 && !char.IsWhiteSpace(text[start - 1])) throw InvalidDate(25905);
            var calendar = text[..(iso ? start - 1 : start)].TrimEnd();
            var clock = text[start..];
            int split = start == 0 ? clock.IndexOf(' ') : -1;
            if (split > 0)
            {
                if (meridiem) throw InvalidDate();
                calendar = clock[(split + 1)..].TrimStart();
                clock = clock[..split];
                if (calendar.StartsWith("AM ", StringComparison.OrdinalIgnoreCase) ||
                    calendar.StartsWith("PM ", StringComparison.OrdinalIgnoreCase))
                {
                    meridiem = true;
                    pm = calendar[0] is 'p' or 'P';
                    calendar = calendar[3..].TrimStart();
                }
                else if (clock.EndsWith("PM", StringComparison.OrdinalIgnoreCase) ||
                    clock.EndsWith("AM", StringComparison.OrdinalIgnoreCase))
                {
                    meridiem = true;
                    pm = clock[^2] is 'p' or 'P';
                    clock = clock[..^2];
                }
            }
            var day = CalendarDate(calendar, style, iso);
            if (clock.ContainsAnyInRange('A', 'Z') || clock.ContainsAnyInRange('a', 'z') || clock.ContainsAny('+', '-'))
                throw InvalidDate(25905);
            Span<Range> parts = stackalloc Range[5];
            int count = clock.SplitAny(parts, ":.");
            if (iso && (meridiem || clock.Length < 8 || clock[2] != ':' || clock[5] != ':' ||
                clock.Length > 8 && clock[8] != '.')) throw InvalidDate(25943);
            if (count > 4) throw InvalidDate();
            if (count is 2 or 3 && clock[^1] == ':') throw InvalidDate(count == 2 ? 25939 : 25940);
            int hour = DateDigits(clock[parts[0]]);
            int minute = count >= 2 ? DateDigits(clock[parts[1]]) : 0;
            bool hasSeconds = count >= 3 && clock[parts[2].Start.Value - 1] == ':';
            int second = hasSeconds ? DateDigits(clock[parts[2]]) : 0;
            int millis = 0;
            if (count == 4 || count == 3 && !hasSeconds)
            {
                if (count == 4 && !hasSeconds) throw InvalidDate();
                var fraction = clock[parts[count - 1]];
                // Numeric tokens of length 5, 7 or over 8 fail before the millisecond check.
                if (fraction.Length is 5 or 7 or > 8) throw InvalidDate(25905);
                if (fraction.Length is < 1 or > 3) throw InvalidDate(25941);
                millis = DateDigits(fraction);
                // A period denotes fractions of a second, a colon denotes whole milliseconds.
                if (clock[parts[count - 1].Start.Value - 1] == '.')
                    millis *= fraction.Length == 1 ? 100 : fraction.Length == 2 ? 10 : 1;
            }
            if (hour > 23 || minute > 59 || second > 59) throw InvalidDate();
            if (meridiem)
            {
                if (pm ? hour == 0 : hour > 12) throw InvalidDate(25933);
                if (pm && hour < 12) hour += 12;
                if (!pm && hour == 12) hour = 0;
            }
            return new SqlDateTime(day.Add(new TimeSpan(0, hour, minute, second, millis)));
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or SqlTypeException or OverflowException)
        {
            throw InvalidDate();
        }
    }
}
