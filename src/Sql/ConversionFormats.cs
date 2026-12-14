using static System.Buffers.Binary.BinaryPrimitives;
using System.Data.SqlTypes;
using System.Globalization;
using System.Text;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    static byte[] CastBytes(object value, Column source, Column target, bool altering)
    {
        byte[] data;
        bool leftAligned = value is string or byte[];
        if (value is byte[] bytes) data = bytes;
        else if (value is string text) data = Encoding.Unicode.GetBytes(text);
        else if (value is bool flag) data = [flag ? (byte)1 : (byte)0];
        else
        {
            data = new byte[source.Size];
            source.Encode(data, value);
            // CE binary scalar casts use network byte order except for GUIDs
            // and the little-endian magnitude of a numeric.
            if (source.Code == CeType.Numeric)
            {
                data.AsSpan(2, 16).CopyTo(data.AsSpan(3));
                data[2] = 0;
            }
            else if (source.Code != CeType.UniqueIdentifier) Array.Reverse(data);
        }
        if (target.Long) return data;
        if (data.Length > target.Size)
        {
            // Narrowing binary columns may remove trailing zero bytes.
            // Nonbinary values follow the same byte selection as CAST.
            if (altering && value is byte[] && data.AsSpan(target.Size).ContainsAnyExcept((byte)0))
                throw TruncatedColumn();
            if (value is string) return data[..(target.Size & ~1)];
            return leftAligned || source.Code == CeType.Numeric ? data[..target.Size] : data[^target.Size..];
        }
        if (target.Code == CeType.VarBinary || target.Size == data.Length) return data;
        byte[] padded = new byte[target.Size];
        data.CopyTo(padded, leftAligned || value is Guid ? 0 : padded.Length - data.Length);
        return padded;
    }

    static object BinaryValue(byte[] bytes, Column target)
    {
        if (target.Code is CeType.Real or CeType.Float or CeType.NText)
        {
            string to = target.Code.ToString().ToLowerInvariant();
            throw new SqlCeException(new SqlCeError(25947, -2147217900,
                $"The conversion is not supported. [ Type to convert from (if known) = varbinary, Type to convert to (if known) = {to} ]",
                ["varbinary", to, ""]));
        }
        try { return CastValue(bytes, new("", CeType.VarBinary, bytes.Length, 0, false), target, 0); }
        catch (Exception e) when (e is ArithmeticException or SqlTypeException) { throw ArithmeticError(); }
    }

    static object FromBytes(byte[] data, Column target)
    {
        if (target.Type == typeof(string))
        {
            if (data.Length % 2 != 0) Array.Resize(ref data, data.Length + 1);
            string text = Encoding.Unicode.GetString(data);
            int end = text.IndexOf('\0');
            return end < 0 ? text : text[..end];
        }
        if (target.Code == CeType.Bit) return data.Length != 0 && data[^1] != 0;
        byte[] buffer = new byte[target.Size];
        int count = Math.Min(data.Length, buffer.Length);
        if (target.Code == CeType.UniqueIdentifier)
            data.AsSpan(0, count).CopyTo(buffer);
        else if (target.Code == CeType.Numeric)
        {
            if (data.Length < 5 || data[0] is 0 or > 38 || data[1] > data[0])
                throw ConversionError();
            data.AsSpan(0, 2).CopyTo(buffer);
            data.AsSpan(3, count - 3).CopyTo(buffer.AsSpan(2));
            return Column.ReadNumeric(buffer);
        }
        else
        {
            data.AsSpan(data.Length - count).CopyTo(buffer.AsSpan(buffer.Length - count));
            Array.Reverse(buffer);
        }
        if (target.Code == CeType.DateTime)
        {
            int days = ReadInt32LittleEndian(buffer.AsSpan(4)), ticks = ReadInt32LittleEndian(buffer);
            if (days < SqlDateTime.MinValue.DayTicks || days > SqlDateTime.MaxValue.DayTicks ||
                ticks < 0 || ticks > SqlDateTime.MaxValue.TimeTicks)
                throw new SqlCeException(new SqlCeError(25924, -2147467259,
                    "An overflow might have occurred while converting binary to datetime.", ["", "", ""]));
        }
        return target.Decode(buffer, false);
    }

    static string? DatePattern(int style) => style switch
    {
        0 or 100 => "MMM d yyyy h:mmtt",
        1 => "MM/dd/yy", 101 => "MM/dd/yyyy",
        2 => "yy.MM.dd", 102 => "yyyy.MM.dd",
        3 => "dd/MM/yy", 103 => "dd/MM/yyyy",
        4 => "dd.MM.yy", 104 => "dd.MM.yyyy",
        5 => "dd-MM-yy", 105 => "dd-MM-yyyy",
        6 => "dd MMM yy", 106 => "dd MMM yyyy",
        7 => "MMM dd, yy", 107 => "MMM dd, yyyy",
        8 or 24 or 108 => "HH:mm:ss",
        9 or 109 => "MMM d yyyy h:mm:ss:ffftt",
        10 => "MM-dd-yy", 110 => "MM-dd-yyyy",
        11 => "yy/MM/dd", 111 => "yyyy/MM/dd",
        12 => "yyMMdd", 112 => "yyyyMMdd",
        13 or 113 => "dd MMM yyyy HH:mm:ss:fff",
        14 or 114 => "HH:mm:ss:fff",
        20 or 120 => "yyyy-MM-dd HH:mm:ss",
        21 or 25 or 121 => "yyyy-MM-dd HH:mm:ss.fff",
        22 => "MM/dd/yy h:mm:ss tt",
        23 => "yyyy-MM-dd",
        126 => "yyyy-MM-dd'T'HH:mm:ss.FFF",
        _ => null
    };

    static string FormatDate(DateTime date, int style)
    {
        var culture = CultureInfo.InvariantCulture;
        string? pattern = DatePattern(style);
        if (pattern == null) return "";
        if (style is 0 or 100 or 9 or 109 or 22)
        {
            string prefix = style == 22 ? date.ToString("MM/dd/yy", culture)
                : date.ToString("MMM ", culture) + date.Day.ToString(culture).PadLeft(2) + date.ToString(" yyyy", culture);
            return prefix + " " + date.ToString("%h", culture).PadLeft(2) +
                date.ToString(pattern[pattern.IndexOf(':')..], culture);
        }
        if (style == 126 && date.Millisecond != 0) pattern = "yyyy-MM-dd'T'HH:mm:ss.fff";
        return date.ToString(pattern, culture);
    }

    static DateTime ParseDate(string text, int style)
    {
        if (DatePattern(style) is { } pattern)
        {
            const DateTimeStyles flags = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault;
            if (DateTime.TryParseExact(text, pattern, CultureInfo.InvariantCulture, flags, out var date))
            {
                if (style is 8 or 14 or 24 or 108 or 114) date = date.AddYears(1899);
                if (date.Year < 1753) throw InvalidDate();
                return new SqlDateTime(date).Value;
            }
        }
        return DateValue(text).Value;
    }
}
