using System.Globalization;

namespace System.Data.SqlServerCe;

internal readonly record struct PointLock(string Column, long Key, string? Assignment = null);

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
        return point with { Assignment = target };
    }
}

internal sealed partial class Sdf
{
    internal bool HasPrimaryIndex(string table) =>
        catalog.Any(r => Short(r, 15) == 2 && Short(r, 59) == 1 && Same(Name(r, 0), table));

    internal long? LockKey(string name, PointLock? point, out bool found, out Heap? target, bool checkExistence = true)
    {
        target = null;
        found = true;
        if (point == null || !HasTable(name)) return null;
        var heap = Table(name, false, indexOnly: true);
        var columns = heap.Columns;
        int i = 0;
        while (i < columns.Length && !Same(columns[i].Name, point.Value.Column)) i++;
        if (i == columns.Length || columns[i].Code is not (CeType.Int or CeType.BigInt)) return null;
        foreach (var descriptor in catalog)
        {
            if (Short(descriptor, 15) != 2 || !Same(Name(descriptor, 0), name)) continue;
            var index = ReadIndex(descriptor, columns);
            if (!index.Primary || index.Parts.Length != 1 || index.Parts[0].Ordinal != i) continue;
            target = heap;
            long value = point.Value.Key;
            if (!checkExistence || heap.IndexOwner == null) return value;
            // A missed seek can conflict with a pending delete, but it does
            // not acquire a retained row lock or count towards escalation.
            found = false;
            if (columns[i].Code == CeType.Int && value is < int.MinValue or > int.MaxValue) return value;
            object bound = columns[i].Code == CeType.Int ? (object)(int)value : value;
            found = ContainsKey(index, columns, bound);
            return value;
        }
        return null;
    }

    bool ContainsKey(TableIndex index, Column[] columns, object bound)
    {
        var cursor = new IndexCursor(index.Name, index.Parts, columns,
            new KeyRange(DbRangeOptions.Match, [bound], null)) { SingleLookup = true };
        foreach (var leaf in IndexLeaves(pages[index.Page], range: cursor))
        {
            var (lower, upper) = PointBounds(leaf, cursor, branch: false);
            if (upper > lower) return true;
        }
        return false;
    }
}
