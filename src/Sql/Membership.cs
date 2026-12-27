namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // Build once per execution. NULL can make a miss UNKNOWN but never
    // changes a hit. Empty subqueries and mixed types keep the scalar rules.
    static Test? MembershipSet(IReadOnlyCollection<object> choices, Column column,
        Func<object[], object> read, bool negate, TextSort collation, bool binaryKey)
    {
        if (choices.Count <= 8 || column.WideNumeric) return null;
        var type = column.Type;
        foreach (var item in choices)
            if (item is not DBNull && !type.IsInstanceOfType(item)) return null;

        var comparer = type == typeof(string) || type == typeof(byte[])
            ? new MembershipComparer(collation, binaryKey) : null;
        var set = new HashSet<object>(choices.Count, comparer);
        bool hasNull = false;
        foreach (var item in choices)
            if (item is DBNull) hasNull = true;
            else set.Add(item);

        return row =>
        {
            var value = read(row);
            if (value is DBNull) return null;
            if (type.IsInstanceOfType(value))
            {
                if (set.Contains(value)) return !negate;
            }
            else
            {
                // Derived rows may still carry a wider storage value.
                foreach (var item in choices)
                    if (item is not DBNull && ComparePredicate(value, item, collation, binaryKey) == 0) return !negate;
            }
            return hasNull ? null : negate;
        };
    }

    sealed class MembershipComparer(TextSort collation, bool binaryKey) : IEqualityComparer<object>
    {
        public new bool Equals(object? left, object? right) =>
            left != null && right != null && ComparePredicate(left, right, collation, binaryKey) == 0;

        public int GetHashCode(object value)
        {
            var hash = new HashCode();
            if (value is byte[] bytes)
                hash.AddBytes(binaryKey ? bytes : bytes.AsSpan().TrimEnd((byte)0));
            else
                AddTextHash(ref hash, (string)value, collation);
            return hash.ToHashCode();
        }
    }

    static void AddTextHash(ref HashCode hash, string text, TextSort collation)
    {
        if (collation != TextSort.Fallback && Sdf.TextKey(text, collation) is { } key) hash.AddBytes(key);
        else hash.Add(text.TrimEnd(' '), (collation & TextSort.CaseSensitive) != 0
            ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    }
}
