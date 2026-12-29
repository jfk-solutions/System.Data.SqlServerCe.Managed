using System.Globalization;

namespace System.Data.SqlServerCe;

// Single-column updates need no collection. Keep every additional target
// so parent and child checks see the same set of assignments.
internal readonly record struct WriteTargets(string First, List<string>? Others)
{
    internal bool Contains(string column) =>
        column.Equals(First, StringComparison.OrdinalIgnoreCase) ||
        (Others != null && Others.Contains(column, StringComparer.OrdinalIgnoreCase));
}

internal readonly record struct PointLock(string Column, long Key, WriteTargets? Targets = null,
    EncodedPoint? Encoded = null)
{
    internal bool MovesKey
    {
        get
        {
            if (Targets is not { } targets) return false;
            if (Encoded == null) return targets.Contains(Column);
            foreach (var term in Encoded.Terms)
                if (targets.Contains(term.Name)) return true;
            return false;
        }
    }
}

internal sealed class EncodedPoint((string Name, object Value)[] terms)
{
    internal readonly (string Name, object Value)[] Terms = terms;
    internal IndexCursor? Cursor;
}

internal sealed partial class Statement
{
    // Only a complete, simple equality is eligible. Narrowing a lock based
    // on one predicate in an OR expression could expose an unprotected row.
    PointLock? PointPredicate(int where, string? alias = null)
    {
        int end = tokens.Count;
        if (end > 0 && tokens[end - 1] == ";") end--;
        if (where < 0 || where + 4 > end || !Same(tokens[where], "WHERE")) return null;
        int start = where + 1;
        if (alias != null && where + 4 != end)
        {
            int close = 0;
            while (start < end && tokens[start] == "(") { close++; start++; }
            if (start + 4 < end && tokens[start + 1] == "." &&
                DecodeIdentifier(tokens[start]) is { } qualifier && Same(qualifier, alias)) start += 2;
            int after = start + 3;
            while (close > 0 && after < end && tokens[after] == ")") { close--; after++; }
            if (close != 0 || after > end) return null;
            if (after != end && !(after + 2 < end && Same(tokens[after], "ORDER") && Same(tokens[after + 1], "BY")))
                return EncodedPredicate(where, end);
        }
        else if (where + 4 != end) return EncodedPredicate(where, end);
        if (tokens[start + 1] != "=") return null;
        if (DecodeIdentifier(tokens[start]) is not { } column) return null;
        string token = tokens[start + 2];
        if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long key))
            return new(column, key);
        return PointValue(start + 2) switch
        {
            int value => new(column, value),
            long value => new(column, value),
            string text => new(column, 0, Encoded: new EncodedPoint([(column, text)])),
            Guid guid => new(column, 0, Encoded: new EncodedPoint([(column, guid)])),
            _ => null
        };
    }

    object? PointValue(int index)
    {
        string token = tokens[index];
        if (token == "?")
        {
            // Look ahead without consuming parameters needed by the SQL binder.
            int ordinal = parameterIndex;
            for (int i = position; i < index; i++)
                if (tokens[i] == "?") ordinal++;
            return ordinal < command.Parameters.Count ? QueryParameter(command.BindParameter(token, ordinal)) : null;
        }
        if (token[0] == '@' && command.Parameters.Contains(token)) return QueryParameter(command.BindParameter(token));
        if (token.EndsWith('\'') && token.Length >= 2)
            return token[(token.IndexOf('\'') + 1)..^1].Replace("''", "'");
        return null;
    }

    PointLock? EncodedPredicate(int where, int end)
    {
        if ((end - where) % 4 != 0) return null;
        var terms = new (string, object)[(end - where) / 4];
        for (int i = 0; i < terms.Length; i++)
        {
            int offset = where + 4 * i;
            if ((i != 0 && !Same(tokens[offset], "AND")) || tokens[offset + 2] != "=" ||
                DecodeIdentifier(tokens[offset + 1]) is not { } name) return null;
            string token = tokens[offset + 3];
            object? value = long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number)
                ? number : PointValue(offset + 3);
            if (value is not (int or long or string or Guid)) return null;
            terms[i] = (name, value);
        }
        return new("", 0, Encoded: new EncodedPoint(terms));
    }

    PointLock? WritePoint(bool delete)
    {
        int where = tokens.Count - (tokens[^1] == ";" ? 5 : 4);
        if (where < position) return null;
        while (where >= position + 4 && Same(tokens[where], "AND")) where -= 4;
        if (PointPredicate(where) is not { } point) return null;
        if (delete) return where == position ? point : null;
        // A primary key assignment requires a separate cascade plan
        // that protects the parent index and both ends of the change.
        if (where < position + 4 || !Same(tokens[position], "SET") || tokens[position + 2] != "=" ||
            DecodeIdentifier(tokens[position + 1]) is not { } target) return null;
        List<string>? others = null;
        int value = position + 3, depth = 0;
        for (int i = value; i < where; i++)
        {
            // Only top-level commas start another assignment. Subqueries
            // can read other tables and still need the general writer.
            string token = tokens[i];
            if (token == "(") { depth++; continue; }
            if (token == ")")
            {
                if (--depth < 0) return null;
                continue;
            }
            if (Same(token, "SELECT") || Same(token, "WHERE")) return null;
            if (depth != 0 || token != ",") continue;
            if (i == value || i + 3 >= where || tokens[i + 2] != "=" ||
                DecodeIdentifier(tokens[i + 1]) is not { } next) return null;
            (others ??= []).Add(next);
            value = i + 3;
            i += 2;
        }
        if (depth != 0) return null;
        return point with { Targets = new WriteTargets(target, others) };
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
        if (point.Value.Encoded is { } encoded)
        {
            encoded.Cursor = null;
            var descriptor = catalog.FirstOrDefault(r => Short(r, 15) == 2 && Short(r, 59) == 1 && Same(Name(r, 0), name));
            if (descriptor == null || heap.IndexOwner == null) return null;
            var index = ReadIndex(descriptor, columns);
            if (index.Parts.Length != encoded.Terms.Length) return null;
            object[] values = new object[index.Parts.Length];
            for (int part = 0; part < values.Length; part++)
            {
                var column = columns[index.Parts[part].Ordinal];
                int term = Array.FindIndex(encoded.Terms, t => Same(column.Name, t.Name));
                if (term < 0) return null;
                object value = encoded.Terms[term].Value;
                if (column.Code is CeType.Int or CeType.BigInt && value is int or long)
                {
                    if (column.Code == CeType.Int && Convert.ToInt64(value) is < int.MinValue or > int.MaxValue) return null;
                }
                else if (!(column.Code == CeType.NVarChar && value is string ||
                           column.Code == CeType.UniqueIdentifier && value is Guid)) return null;
                values[part] = value;
            }
            IndexCursor cursor;
            try { cursor = new(index.Name, index.Parts, columns, new(DbRangeOptions.Match, values, null)) { SingleLookup = true }; }
            catch (NotSupportedException) { return null; }
            encoded.Cursor = cursor;
            target = heap;
            if (checkExistence) found = ContainsKey(index, cursor);
            return EncodedLockId(cursor.MatchKey);
        }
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
        return ContainsKey(index, cursor);
    }

    // Both sides use the stored index bytes, including text collation. A hash
    // collision only serializes unrelated rows. Replay seeks the complete key.
    static long EncodedLockId(ReadOnlySpan<byte> key)
    {
        var hash = new HashCode();
        hash.AddBytes(key);
        return hash.ToHashCode();
    }

    bool ContainsKey(TableIndex index, IndexCursor cursor)
    {
        foreach (var leaf in IndexLeaves(pages[index.Page], range: cursor))
        {
            var (lower, upper) = PointBounds(leaf, cursor, branch: false);
            if (upper > lower) return true;
        }
        return false;
    }
}
