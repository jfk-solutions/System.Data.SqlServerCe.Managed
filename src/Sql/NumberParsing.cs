using System.Data.SqlTypes;
using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    static object TextNumeric(ReadOnlySpan<char> text, Column target, bool storage)
    {
        text = text.Trim(' ');
        if (text.IsEmpty) throw ConversionError(25906);
        bool negative = text[0] == '-';
        if (text[0] is '-' or '+') text = text[1..];

        // CE checks the input width before validating individual characters.
        // Leave room for the decimal point and ignore leading integer zeroes.
        if (text.Length > 39 && text.TrimStart('0').Length > 39) throw ArithmeticError();

        // Count every fractional digit but ignore leading integer zeroes.
        // Validate the source precision before rounding to the target scale.
        UInt128 magnitude = 0;
        int precision = 0, scale = 0;
        bool point = false, anyDigit = false;
        foreach (char c in text)
        {
            if (c == '.' && !point)
            {
                point = true;
                continue;
            }
            if (!char.IsAsciiDigit(c)) throw ConversionError();
            anyDigit = true;
            if (point) scale++;
            else if (precision == 0 && c == '0') continue;
            if (++precision > 38) throw ArithmeticError();
            magnitude = magnitude * 10 + (uint)(c - '0');
        }
        if (!anyDigit) throw ArithmeticError();

        var number = new SqlDecimal((byte)Math.Max(1, precision), (byte)scale, !negative,
            (int)magnitude, (int)(magnitude >> 32), (int)(magnitude >> 64), (int)(magnitude >> 96));
        try { return NumericValue(number, target, storage); }
        catch (Exception e) when (e is ArithmeticException or SqlTypeException) { throw ArithmeticError(); }
    }

    static object TextFloating(string input, CeType type)
    {
        var text = input.AsSpan().Trim();
        if (text.IsEmpty) text = "0";
        double parsed = ParseNumber(text, true, out _);
        if (!double.IsFinite(parsed)) throw new OverflowException();
        // CE converts the text to double before narrowing to single precision.
        if (type == CeType.Float) return parsed;
        float single = (float)parsed;
        if (!float.IsFinite(single)) throw new OverflowException();
        return single;
    }

    static double ParseNumber(ReadOnlySpan<char> text, bool floating, out int exponent)
    {
        if (text.Contains("NaN", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Infinity", StringComparison.OrdinalIgnoreCase)) throw new FormatException();
        if (text[0] is '+' or '-' or '(' && text.Length > 1 && char.IsWhiteSpace(text[1]))
            text = string.Concat(text[..1], text[1..].TrimStart());
        exponent = 0;
        int marker = text.IndexOfAny("eEdD");
        if (marker >= 0)
        {
            var power = text[(marker + 1)..];
            int end = !power.IsEmpty && power[0] is '+' or '-' ? 1 : 0;
            while (end < power.Length && char.IsAsciiDigit(power[end])) end++;
            // CE accepts magnitudes through 1,073,741,819. Larger exponents
            // fail syntax validation before the destination range check.
            const int maxExponent = 1_073_741_819;
            if (!int.TryParse(power[..end], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
                || exponent is > maxExponent or < -maxExponent) throw new FormatException();
            if (text[marker] is 'd' or 'D') text = string.Concat(text[..marker], "E", power);
        }
        if (ParseLocalizedNumber(text, CultureInfo.GetCultureInfo("en-US"), floating, out var parsed))
            return parsed;
        if (floating && ParseLocalizedNumber(text, CultureInfo.CurrentCulture, true, out parsed))
            return parsed;
        throw new FormatException();
    }

    static bool ParseLocalizedNumber(ReadOnlySpan<char> text, CultureInfo culture, bool floating, out double value)
    {
        const NumberStyles styles = NumberStyles.Currency | NumberStyles.AllowExponent;
        if (double.TryParse(text, styles, culture, out value)) return true;
        if (!floating) return false;

        // CE also permits grouping after the decimal separator. Only remove
        // group marks between the first digit and the exponent.
        var format = culture.NumberFormat;
        string group = format.NumberGroupSeparator;
        if (group.Length != 1 || !text.Contains(group[0])) return false;
        int first = text.IndexOfAnyInRange('0', '9');
        if (first < 0) return false;
        int end = text.IndexOfAny('e', 'E');
        if (end < 0) end = text.Length;
        if (end <= first || !text[first..end].Contains(group[0])) return false;
        var digits = text[first..end].ToString().Replace(group, "");
        return double.TryParse(string.Concat(text[..first], digits, text[end..]), styles, culture, out value);
    }
}
