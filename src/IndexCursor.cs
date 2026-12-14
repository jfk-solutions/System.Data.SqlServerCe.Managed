using System.Globalization;

namespace System.Data.SqlServerCe;

[Flags]
public enum DbRangeOptions
{
    Default = 0, InclusiveStart = 0, InclusiveEnd = 0, ExclusiveStart = 1, ExclusiveEnd = 2,
    ExcludeNulls = 4, Prefix = 8, Match = 16
}

public enum DbSeekOptions
{
    FirstEqual = 1, LastEqual = 2, AfterEqual = 4, After = 8, BeforeEqual = 16, Before = 32
}

internal sealed record KeyRange(DbRangeOptions Options, object[]? Start, object[]? End);

internal readonly record struct IndexKeys(int Count, Func<int, byte[]> At);

internal sealed class IndexCursor
{
    internal string Name { get; }
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<DataRow, byte[]> keys = new();
    internal void Remember(DataRow row, byte[] key) => keys.AddOrUpdate(row, key);
    internal byte[] Stored(DataRow row) => keys.GetValue(row, r => Key(r.ItemArray!));
    readonly IndexPart[] parts;
    readonly Column[] columns;
    readonly DbRangeOptions options;
    readonly byte[]? start, end;
    readonly int excludePart = -1;

    internal static InvalidOperationException MissingIndex() =>
        new("Seek and SetRange require a table-direct command with an index.");

    static SqlCeException Invalid(int code, string message) =>
        new(new SqlCeError(code, -2147024809, message, ["", "", ""]));

    internal IndexCursor(string name, IndexPart[] parts, Column[] columns, KeyRange? range)
    {
        Name = name;
        this.parts = parts;
        this.columns = columns;
        if (range == null) return;
        options = range.Options;
        bool prefix = options.HasFlag(DbRangeOptions.Prefix);
        bool match = options.HasFlag(DbRangeOptions.Match);
        if (prefix && match || (int)options is < 0 or > 31)
            throw Invalid(27783, "Invalid combination of DbRangeOptions.");
        if (prefix || match)
        {
            if (range.Start == null && !ExcludesNulls) throw Invalid(27784, "The start key is required.");
            if (range.End != null) throw Invalid(27785, "The end key must be null.");
        }
        if (ExcludesNulls && !prefix)
        {
            // With Match, CE tests the component immediately after the fixed
            // prefix. Without a prefix only the leading component is tested.
            int fixedParts = match ? range.Start?.Length ?? 0 : 0;
            if (parts.Length > 1 && (fixedParts >= parts.Length ||
                !match && (range.Start != null || range.End != null)) ||
                !match && (range.Start?.FirstOrDefault() is DBNull || range.End?.FirstOrDefault() is DBNull))
                throw Invalid(0, "Invalid bounds for ExcludeNulls.");
            if (!match && (options & (DbRangeOptions.ExclusiveStart | DbRangeOptions.ExclusiveEnd)) != 0 &&
                range.Start == null && range.End == null)
                throw new SqlCeException(new SqlCeError(25053, -2147467259, "Could not create the index key.", ["", "", ""]));
            if (fixedParts < parts.Length) excludePart = fixedParts;
        }
        if (range.Start != null) start = Bound(range.Start, prefix);
        else if (prefix || match) start = [];
        if (range.End != null) end = Bound(range.End, false);
    }

    // Use the writer's byte ordering, including descending key components.
    void Append(List<byte> key, int index, object value, bool prefix)
    {
        var part = parts[index];
        var column = columns[part.Ordinal];
        byte[] bytes = prefix && value is string text
            ? Sdf.TextKey(text, column.LatinSort, prefix: true) ?? throw new NotSupportedException("Unsupported prefix.")
            : Sdf.KeyPart(value, column);
        if (part.Descending)
            for (int j = 0; j < bytes.Length; j++) bytes[j] ^= 255;
        key.AddRange(bytes);
    }

    byte[] Bound(object[] values, bool prefix)
    {
        if (values.Length > parts.Length) throw new InvalidOperationException("Too many parameters specified.");
        var key = new List<byte>();
        for (int i = 0; i < values.Length; i++)
        {
            var column = columns[parts[i].Ordinal];
            object value = RecordValues.Unwrap(values[i]) ?? DBNull.Value;
            if (value is not DBNull && !column.Type.IsInstanceOfType(value))
                value = column.Code == CeType.UniqueIdentifier ? Guid.Parse((string)value) :
                    Convert.ChangeType(value, column.Type, CultureInfo.InvariantCulture);
            Append(key, i, value, prefix && i + 1 == values.Length);
        }
        if (prefix && key.Count >= 512)
            throw new SqlCeException(new SqlCeError(25129, -2147467259, "The prefix exceeds the index key limit.", ["", "", ""]));
        return Sdf.StoredKey(key.ToArray(), prefix || values.Length < parts.Length);
    }

    internal byte[] Key(object[] values)
    {
        var key = new List<byte>();
        for (int i = 0; i < parts.Length; i++) Append(key, i, values[parts[i].Ordinal], false);
        return Sdf.StoredKey(key.ToArray());
    }

    static int Compare(byte[] key, byte[] bound) =>
        key.AsSpan(0, Math.Min(key.Length, bound.Length)).SequenceCompareTo(bound);

    internal bool HasBounds => start != null || end != null || excludePart >= 0;
    internal bool CanSeekBeforeStart => excludePart == 0 && start == null && !parts[0].Descending;
    internal bool ExcludesNulls => options.HasFlag(DbRangeOptions.ExcludeNulls);

    internal int RangePosition(byte[] key)
    {
        if ((options & (DbRangeOptions.Match | DbRangeOptions.Prefix)) != 0)
        {
            int side = Compare(key, start!);
            if (side != 0) return side;
        }
        if (excludePart >= 0)
        {
            int offset = excludePart == 0 ? 0 : start!.Length;
            bool descending = parts[excludePart].Descending;
            if (offset < key.Length && key[offset] == (descending ? 0xfa : 0x05))
                return descending ? 1 : -1;
        }
        if ((options & (DbRangeOptions.Match | DbRangeOptions.Prefix)) != 0) return 0;
        if (start != null && Compare(key, start) < (options.HasFlag(DbRangeOptions.ExclusiveStart) ? 1 : 0))
            return -1;
        if (end != null && Compare(key, end) > (options.HasFlag(DbRangeOptions.ExclusiveEnd) ? -1 : 0))
            return 1;
        return 0;
    }

    internal int InsertionPoint(DataTable table, object[] values)
    {
        byte[] key = Key(values);
        if (RangePosition(key) != 0) return -1;
        return Edge(Keys(table), key, true);
    }

    internal IndexKeys Keys(DataTable table) => new(table.Rows.Count, i => Stored(table.Rows[i]));

    static int Edge(IndexKeys keys, byte[] bound, bool upper)
    {
        int lo = 0, hi = keys.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            int cmp = Compare(keys.At(mid), bound);
            if (cmp < 0 || upper && cmp == 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    internal int Find(IndexKeys keys, DbSeekOptions mode, object[] values)
    {
        if (!Enum.IsDefined(mode)) throw Invalid(27787, "Invalid DbSeekOptions.");
        if (values == null || values.Length == 0) throw Invalid(27786, "No key values were specified.");
        byte[] bound = Bound(values, false);
        int first = Edge(keys, bound, false), after = Edge(keys, bound, true);
        bool equal = first < after;
        return mode switch
        {
            DbSeekOptions.FirstEqual => equal ? first : -1,
            DbSeekOptions.LastEqual => equal ? after - 1 : -1,
            DbSeekOptions.After => after,
            DbSeekOptions.AfterEqual => equal ? after - 1 : first,
            DbSeekOptions.Before => first - 1,
            DbSeekOptions.BeforeEqual => equal ? first : first - 1,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }
}
