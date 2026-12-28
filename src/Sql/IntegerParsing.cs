using System.Globalization;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    static object TextInteger(string input, CeType type, bool altering)
    {
        if (type == CeType.Bit)
        {
            if (Same(input, "TRUE")) return true;
            if (Same(input, "FALSE")) return false;
            var digits = input.AsSpan().TrimEnd(' ');
            if (digits.ContainsAnyExceptInRange('0', '9'))
                throw altering ? InvalidColumnValue(-2147217913) : ConversionError();
            return digits.ContainsAnyExcept('0');
        }

        var text = input.AsSpan().Trim();
        if (type == CeType.BigInt)
        {
            bool negative = !text.IsEmpty && text[0] == '-';
            if (!text.IsEmpty && text[0] is '-' or '+') text = text[1..].TrimStart();
            long result = 0;
            foreach (char c in text)
            {
                if (!char.IsDigit(c)) throw new FormatException();
                // CE checks Unicode digits but computes their offsets from ASCII zero.
                int digit = c - '0';
                result = checked(result * 10 + (negative ? -digit : digit));
            }
            return result;
        }

        // Narrow integer conversions accept currency, grouping and exponents,
        // but reject a decimal point even when the fractional part is zero.
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int simple))
            return NarrowInteger(simple, type);
        if (text.IsEmpty) return NarrowInteger(0, type);
        if (text.Contains('.') || text.Contains("NaN", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Infinity", StringComparison.OrdinalIgnoreCase)) throw new FormatException();
        if (text[0] is '+' or '-' or '(' && text.Length > 1 && char.IsWhiteSpace(text[1]))
            text = string.Concat(text[..1], text[1..].TrimStart());
        int exponent = 0;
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
        const NumberStyles styles = NumberStyles.Currency | NumberStyles.AllowExponent;
        if (!double.TryParse(text, styles, CultureInfo.GetCultureInfo("en-US"), out var parsed))
            throw new FormatException();
        double rounded = Math.Round(parsed, MidpointRounding.ToEven);
        // CE checks the exponent even for a zero significand.
        bool overflow = exponent >= (type == CeType.Int ? 10 : 20);
        if (type == CeType.TinyInt)
        {
            if ((overflow || rounded < 0 || rounded > byte.MaxValue) && text.Contains('-'))
                throw ConversionError(25953);
            if (rounded < 0) throw new OverflowException();
        }
        if (overflow) throw new OverflowException();
        return NarrowInteger(checked((int)rounded), type);
    }

    static object NarrowInteger(int value, CeType type)
    {
        if (type == CeType.SmallInt) return checked((short)value);
        if (type == CeType.TinyInt)
        {
            if (value < 0) throw ConversionError(25953);
            return checked((byte)value);
        }
        return value;
    }
}
