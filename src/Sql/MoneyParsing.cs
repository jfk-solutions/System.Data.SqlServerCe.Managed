namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // CE accepts one leading sign and one currency symbol in either order.
    // These ranges differ from the CLR's Unicode currency category.
    static bool MoneySymbol(char c) => c is '$' or '\u00a3' or '\u00a4' or '\u00a5' or
        '\u09f2' or '\u09f3' or '\u0e3f' or >= '\u20a0' and <= '\u20a4' or >= '\u20a6' and <= '\u20cf';

    static decimal TextMoney(ReadOnlySpan<char> text, Column? source)
    {
        bool fullBuffer = source == null || text.Length * 2 == source.Size;
        // CE skips only ASCII spaces before a value. Its trailing whitespace
        // set includes U+180E and excludes U+0085, unlike char.IsWhiteSpace.
        while (!text.IsEmpty && (text[^1] == '\u180e' || text[^1] != '\u0085' && char.IsWhiteSpace(text[^1])))
            text = text[..^1];
        text = text.TrimStart(' ');
        bool signed = false, negative = false, currency = false;
        while (!text.IsEmpty)
        {
            if (!signed && text[0] is '+' or '-')
            {
                signed = true;
                negative = text[0] == '-';
            }
            else if (!currency && MoneySymbol(text[0])) currency = true;
            else break;
            text = text[1..].TrimStart(' ');
        }

        long units = 0;
        int places = -1, digits = 0;
        bool grouped = false, increment = false;
        try
        {
            foreach (char c in text)
            {
                if (c == '.' && places < 0)
                {
                    places = 0;
                    continue;
                }
                if (c == ',')
                {
                    // The decimal separator does not reset CE's group counter.
                    if (places > 4 || (grouped ? digits != 3 : digits > 3 && digits != 7))
                        throw ConversionError(25906);
                    digits = 0;
                    grouped = true;
                    continue;
                }
                if (!char.IsAsciiDigit(c)) throw ConversionError(25906);
                digits++;
                if (places >= 0 && ++places > 4)
                {
                    // CE increments signed units even for negative text.
                    if (places == 5) increment = c >= '5';
                    continue;
                }
                int digit = c - '0';
                units = checked(units * 10 + (negative ? -digit : digit));
            }
            // CE validates the declared buffer after reading the digits,
            // before adding the implied trailing zeroes.
            if (!fullBuffer) throw ConversionError(25906);
            for (int i = Math.Max(places, 0); i < 4; i++) units = checked(units * 10);
            return decimal.FromOACurrency(increment ? checked(units + 1) : units);
        }
        catch (OverflowException) { throw ArithmeticError(); }
    }
}
