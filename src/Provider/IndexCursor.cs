using System.Globalization;

namespace System.Data.SqlServerCe;

[Flags]
public enum DbRangeOptions
{
    Default = 0, InclusiveStart = 0, InclusiveEnd = 0, ExclusiveStart = 1, ExclusiveEnd = 2,
    ExcludeNulls = 4, Prefix = 8, Match = 16
}

[Flags]
public enum DbSeekOptions
{
    FirstEqual = 1, LastEqual = 2, AfterEqual = 4, After = 8, BeforeEqual = 16, Before = 32
}

internal sealed record KeyRange(DbRangeOptions Options, object[]? Start, object[]? End);

// Consume the span before requesting the next key. Compressed keys share scratch space.
internal delegate ReadOnlySpan<byte> KeyAt(int ordinal);
internal readonly record struct IndexKeys(int Count, KeyAt At);

internal sealed class IndexCursor
{
    internal bool SingleLookup { get; init; }
    internal string Name { get; }
    // Scalar lookups and index probes never create DataRows.
    System.Runtime.CompilerServices.ConditionalWeakTable<DataRow, byte[]>? keys;
    System.Runtime.CompilerServices.ConditionalWeakTable<DataRow, byte[]> RowKeys =>
        LazyInitializer.EnsureInitialized(ref keys, static () => new());
    internal void Remember(DataRow row, byte[] key) => RowKeys.AddOrUpdate(row, key);
    internal byte[] Stored(DataRow row) => RowKeys.GetValue(row, r => Key(r.ItemArray!));
    internal IndexPart[] Parts => parts;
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
    byte[] Component(int index, object value, bool prefix)
    {
        var part = parts[index];
        var column = columns[part.Ordinal];
        byte[] bytes = prefix && value is string text
            ? Sdf.TextKey(text, column.Collation, prefix: true) ?? throw new NotSupportedException("Unsupported prefix.")
            : Sdf.KeyPart(value, column);
        if (part.Descending)
            for (int j = 0; j < bytes.Length; j++) bytes[j] ^= 255;
        return bytes;
    }

    byte[] Bound(object[] values, bool prefix)
    {
        if (values.Length > parts.Length) throw new InvalidOperationException("Too many parameters specified.");
        var key = values.Length == 1 && !prefix ? null : new List<byte>();
        for (int i = 0; i < values.Length; i++)
        {
            var column = columns[parts[i].Ordinal];
            bool sqlNumeric = column.Code == CeType.Numeric && values[i] is SqlTypes.SqlDecimal { IsNull: false };
            object value = sqlNumeric ? values[i] : RecordValues.Unwrap(values[i]) ?? DBNull.Value;
            if (!sqlNumeric && value is not DBNull && !column.Type.IsInstanceOfType(value))
                value = column.Code == CeType.UniqueIdentifier ? Guid.Parse((string)value) :
                    Convert.ChangeType(value, column.Type, CultureInfo.InvariantCulture);
            var bytes = Component(i, value, prefix && i + 1 == values.Length);
            if (key == null) return Sdf.StoredKey(bytes, parts.Length > 1);
            key.AddRange(bytes);
        }
        if (prefix && key!.Count >= 512)
            throw new SqlCeException(new SqlCeError(25129, -2147467259, "The prefix exceeds the index key limit.", ["", "", ""]));
        return Sdf.StoredKey(key!.ToArray(), prefix || values.Length < parts.Length);
    }

    internal byte[] Key(object[] values)
    {
        var key = new List<byte>();
        for (int i = 0; i < parts.Length; i++) key.AddRange(Component(i, values[parts[i].Ordinal], false));
        return Sdf.StoredKey(key.ToArray());
    }

    internal static int Compare(ReadOnlySpan<byte> key, byte[] bound) =>
        key[..Math.Min(key.Length, bound.Length)].SequenceCompareTo(bound);

    internal bool HasBounds => start != null || end != null || excludePart >= 0;
    internal byte[] MatchKey => options == DbRangeOptions.Match ? start! : throw new InvalidOperationException();
    internal byte[] MatchKeyFor(object value) => Bound([value], false);
    // A correlated equality can fix the first component while a constant
    // range restricts the second. Both follow their own index direction.
    IndexCursor? Suffix { get; init; }
    internal int MatchWidth => MatchKey.Length + (Suffix == null ? 0 :
        Math.Max(Suffix.start?.Length ?? 0, Suffix.end?.Length ?? 0));
    // EqualityLeaf stores at most MatchWidth bytes per entry. A plain
    // equality can compare that prefix without processing range flags.
    internal int CompareMatch(ReadOnlySpan<byte> prefix) =>
        Suffix == null ? prefix.SequenceCompareTo(start!) : RangePosition(prefix);
    internal IndexCursor Match(object value, IndexCursor? suffix = null) =>
        new(Name, parts, columns, new(DbRangeOptions.Match, [value], null)) { SingleLookup = SingleLookup, Suffix = suffix };
    internal bool CanSeekBeforeStart => excludePart == 0 && start == null && !parts[0].Descending;
    internal bool ExcludesNulls => options.HasFlag(DbRangeOptions.ExcludeNulls);

    internal int RangePosition(ReadOnlySpan<byte> key)
    {
        if ((options & (DbRangeOptions.Match | DbRangeOptions.Prefix)) != 0)
        {
            int side = Compare(key, start!);
            if (side != 0) return side;
            if (Suffix != null) return Suffix.RangePosition(key[start!.Length..]);
        }
        if (excludePart >= 0)
        {
            int offset = excludePart == 0 ? 0 : start!.Length;
            bool descending = parts[excludePart].Descending;
            if (offset < key.Length && key[offset] == (descending ? 0xfa : 0x05))
                return descending ? 1 : -1;
        }
        if ((options & (DbRangeOptions.Match | DbRangeOptions.Prefix)) != 0) return 0;
        if (start != null && Compare(key, start) < ((options & DbRangeOptions.ExclusiveStart) != 0 ? 1 : 0))
            return -1;
        if (end != null && Compare(key, end) > ((options & DbRangeOptions.ExclusiveEnd) != 0 ? -1 : 0))
            return 1;
        return 0;
    }

    internal int InsertionPoint(DataTable table, object[] values)
    {
        byte[] key = Key(values);
        if (RangePosition(key) != 0) return -1;
        return Edge(Keys(table), key, true, out _);
    }

    internal IndexKeys Keys(DataTable table) => new(table.Rows.Count, i => Stored(table.Rows[i]));

    static int Edge(IndexKeys keys, byte[] bound, bool upper, out bool equal)
    {
        equal = false;
        int lo = 0, hi = keys.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            int cmp = Compare(keys.At(mid), bound);
            equal |= cmp == 0;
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
        bool upper = mode is DbSeekOptions.LastEqual or DbSeekOptions.After or DbSeekOptions.AfterEqual;
        int edge = Edge(keys, bound, upper, out bool equal);
        return mode switch
        {
            DbSeekOptions.FirstEqual => equal ? edge : -1,
            DbSeekOptions.LastEqual => equal ? edge - 1 : -1,
            DbSeekOptions.After => edge,
            DbSeekOptions.AfterEqual => equal ? edge - 1 : edge,
            DbSeekOptions.Before => edge - 1,
            DbSeekOptions.BeforeEqual => equal ? edge : edge - 1,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
    }
}
