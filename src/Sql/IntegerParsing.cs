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
        if (text.Contains('.')) throw new FormatException();
        double parsed = ParseNumber(text, false, out int exponent);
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
