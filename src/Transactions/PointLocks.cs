using System.Globalization;

namespace System.Data.SqlServerCe;

internal readonly record struct PointLock(string Column, long Key);

internal sealed partial class Statement
{
    // Only a complete, simple equality is eligible. Narrowing a lock based
    // on one predicate in an OR expression could expose an unprotected row.
    PointLock? PointPredicate(int where)
    {
        int end = tokens.Count;
        if (end > 0 && tokens[end - 1] == ";") end--;
        if (where < 0 || where + 4 != end || !Same(tokens[where], "WHERE") || tokens[where + 2] != "=")
            return null;
        if (DecodeIdentifier(tokens[where + 1]) is not { } column) return null;
        string token = tokens[where + 3];
        if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long key))
            return new(column, key);
        if (token[0] != '@' || !command.Parameters.Contains(token)) return null;
        return command.Parameters[token].Value switch
        {
            int value => new(column, value),
            long value => new(column, value),
            _ => null
        };
    }

    PointLock? WritePoint(bool delete)
    {
        int where = tokens.Count - (tokens[^1] == ";" ? 5 : 4);
        if (where < position || PointPredicate(where) is not { } point) return null;
        if (delete) return where == position ? point : null;
        // Allow one non-key assignment only. A change to the key itself
        // needs protection for both the original and destination keys.
        if (where < position + 4 || !Same(tokens[position], "SET") || tokens[position + 2] != "=" ||
            DecodeIdentifier(tokens[position + 1]) is not { } target || Same(target, point.Column)) return null;
        for (int i = position + 3; i < where; i++)
            if (tokens[i] is "," or "(" or ")" || Same(tokens[i], "WHERE")) return null;
        return point;
    }
}

internal sealed partial class Sdf
{
    internal long? LockKey(string name, PointLock? point)
    {
        if (point == null || !HasTable(name)) return null;
        var columns = Table(name, false, indexOnly: true).Columns;
        int i = Array.FindIndex(columns, c => Same(c.Name, point.Value.Column));
        if (i < 0 || columns[i].Code is not (CeType.Int or CeType.BigInt)) return null;
        foreach (var descriptor in catalog)
        {
            if (Short(descriptor, 15) != 2 || !Same(Name(descriptor, 0), name)) continue;
            var index = ReadIndex(descriptor, columns);
            if (index.Primary && index.Parts.Length == 1 && index.Parts[0].Ordinal == i)
                return point.Value.Key;
        }
        return null;
    }
}
