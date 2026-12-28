namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    sealed record NumericAccess(bool Leading, List<string[]>? Prefixes, List<string>? Alternatives,
        bool? NumericFirst = null, bool EmptyIntegerStats = false);
    static readonly NumericAccess LeadingNumericKey = new(true, null, null);

    // A numeric segment can supply an index bound after equality bindings
    // for every preceding segment.
    static NumericAccess? NumericIndexes(Sdf db, string table, Column[] columns, int ordinal)
    {
        bool leading = false;
        List<string[]>? prefixes = null;
        List<string>? alternatives = null;
        int? numericOrder = null, integerOrder = null;
        int indexCount = 0;
        bool emptyIntegerStats = false;
        foreach (var (order, parts, emptyStats) in db.IndexDefinitions(table, columns))
        {
            indexCount++;
            if (parts.Length == 1)
            {
                if (parts[0].Ordinal == ordinal) numericOrder = order;
                else if (columns[parts[0].Ordinal].Code == CeType.Int)
                {
                    integerOrder = order;
                    emptyIntegerStats = emptyStats;
                }
            }
            int index = 0;
            while (index < parts.Length && parts[index].Ordinal != ordinal) index++;
            if (index == 0) leading = true;
            else if (index == parts.Length)
                (alternatives ??= []).Add(columns[parts[0].Ordinal].Name);
            else
            {
                var prefix = new string[index];
                for (int i = 0; i < index; i++) prefix[i] = columns[parts[i].Ordinal].Name;
                (prefixes ??= []).Add(prefix);
            }
        }
        if (!leading && prefixes == null) return null;
        if (prefixes == null && alternatives == null) return LeadingNumericKey;
        bool? numericFirst = indexCount == 2 && numericOrder.HasValue && integerOrder.HasValue
            ? numericOrder.Value < integerOrder.Value : null;
        return new(leading, prefixes, alternatives, numericFirst, emptyIntegerStats);
    }

    // Two single-column equality seeks can supply different numeric
    // comparison scales. CE uses the first index for an unordered read
    // and the last for a write. A matching sort key takes priority.
    bool PreferNumericEquality(Field field, string alternative, bool numericFirst, int end)
    {
        if (!readStatement) return !numericFirst;
        if (end + 2 >= tokens.Count || !Same(tokens[end], "ORDER") || !Same(tokens[end + 1], "BY"))
            return numericFirst;
        int key = end + 2;
        if (key + 2 < tokens.Count && tokens[key + 1] == ".")
        {
            if (DecodeIdentifier(tokens[key]) is not { } alias || !Same(alias, field.Source)) return numericFirst;
            key += 2;
        }
        if (DecodeIdentifier(tokens[key]) is not { } column) return numericFirst;
        if (Same(column, field.Column.Name)) return true;
        if (Same(column, alternative)) return false;
        return numericFirst;
    }

    // Decide before binding parameters, since a later AND/OR term can change
    // whether CE interprets the first numeric operand as an index key.
    bool UsesNumericKey(int start, int comparison, Field field, NumericAccess access)
    {
        if (comparison >= tokens.Count) return false;
        bool range = tokens[comparison] is "<" or "<=" or ">" or ">=" || Same(tokens[comparison], "BETWEEN");
        bool tie = tokens[comparison] == "=" && access.NumericFirst.HasValue;
        bool checkOtherKeys = (range || tie) && access.Alternatives != null;
        HashSet<string>? fixedColumns = null;
        bool integerLiteral = false;
        int end = start, depth = 0;
        for (; end < tokens.Count; end++)
        {
            string token = tokens[end];
            if (token == "(") depth++;
            else if (token == ")" && --depth < 0) break;
            else if (depth == 0 && (token == ";" || Same(token, "ORDER") || Same(token, "GROUP") ||
                Same(token, "HAVING") || Same(token, "UNION") || Same(token, "OFFSET"))) break;
        }
        if (!Eligible(start, end, 0)) return false;
        if (fixedColumns != null)
        {
            if (access.Prefixes?.Any(prefix => prefix.All(fixedColumns.Contains)) == true) return true;
            // A competing equality seek takes precedence over a range. CE
            // then evaluates the numeric term as an ordinary row comparison.
            if (checkOtherKeys && access.Alternatives!.Exists(fixedColumns.Contains))
            {
                // On reopen a literal equality on an integer index with no
                // samples takes precedence even over a matching ORDER BY.
                if (!tie || integerLiteral && access.EmptyIntegerStats) return false;
                return PreferNumericEquality(field, access.Alternatives[0], access.NumericFirst.GetValueOrDefault(), end);
            }
        }
        return access.Leading;

        bool Eligible(int from, int to, int nesting)
        {
            if (nesting > 64) return false;
            int split = Separator(from, to, "OR");
            if (split < to)
            {
                // A union of equalities or IN lists on one leading key can
                // use that key. Mixed branches instead compare row values.
                if (!access.Leading) return false;
                while (true)
                {
                    if (!SameKeySet(from, split)) return false;
                    if (split == to) return true;
                    from = split + 1;
                    split = Separator(from, to, "OR");
                }
            }

            for (int term = from; term < to;)
            {
                int i = Separator(term, to, "AND");
                bool target = term <= comparison && comparison < i;
                if (term < i && Same(tokens[term], "NOT"))
                {
                    if (target) return false;
                }
                else if (term + 1 < i && tokens[term] == "(" && tokens[i - 1] == ")")
                {
                    if (!Eligible(term + 1, i - 1, nesting + 1) && target) return false;
                }
                else if ((access.Prefixes != null || checkOtherKeys) && !target)
                {
                    if (FixedColumn(term, i, out bool literal) is { } name)
                    {
                        if (literal && tie && Same(name, access.Alternatives![0])) integerLiteral = true;
                        (fixedColumns ??= new(StringComparer.OrdinalIgnoreCase)).Add(name);
                    }
                }
                term = i + 1;
            }
            return true;
        }

        int Separator(int from, int to, string separator)
        {
            int depth = 0;
            for (int i = from; i < to; i++)
            {
                if (tokens[i] == "(") depth++;
                else if (tokens[i] == ")") depth--;
                else if (depth == 0 && Same(tokens[i], separator)) return i;
            }
            return to;
        }

        bool Constant(int i) => tokens[i][0] is '@' or '?' || IsNumericToken(tokens[i]) || tokens[i].EndsWith('\'');

        string? FixedColumn(int from, int to, out bool literal)
        {
            literal = false;
            if (from + 2 < to && Constant(from) && tokens[from + 1] == "=")
            {
                literal = IsNumericToken(tokens[from]);
                return ColumnToken(from + 2, to) == to - 1 ? DecodeIdentifier(tokens[to - 1]) : null;
            }
            int col = ColumnToken(from, to);
            if (col < 0) return null;
            if (col + 3 == to && tokens[col + 1] == "=" && Constant(col + 2))
            {
                literal = IsNumericToken(tokens[col + 2]);
                return DecodeIdentifier(tokens[col]);
            }
            if (col + 5 == to && Same(tokens[col + 1], "IN") && tokens[col + 2] == "(" &&
                Constant(col + 3) && tokens[col + 4] == ")") return DecodeIdentifier(tokens[col]);
            return null;
        }

        int ColumnToken(int from, int to)
        {
            if (from + 2 < to && tokens[from + 1] == ".")
            {
                if (DecodeIdentifier(tokens[from]) is not { } alias || !Same(alias, field.Source)) return -1;
                from += 2;
            }
            return from < to && DecodeIdentifier(tokens[from]) != null ? from : -1;
        }

        bool SameKeySet(int from, int to)
        {
            while (from + 1 < to && tokens[from] == "(" && tokens[to - 1] == ")") { from++; to--; }
            int col = ColumnToken(from, to);
            if (col < 0 || col + 2 >= to || !Same(DecodeIdentifier(tokens[col])!, field.Column.Name)) return false;
            if (Same(tokens[col + 1], "IN")) return tokens[col + 2] == "(" && tokens[to - 1] == ")";
            if (tokens[col + 1] != "=") return false;
            return col + 3 == to && Constant(col + 2) ||
                col + 4 == to && tokens[col + 2] is "+" or "-" && IsNumericToken(tokens[col + 3]);
        }
    }
}
