using System.Collections;
using System.Globalization;

namespace System.Data.SqlServerCe;

// Keep catalog identity separate from aliases, widened UNION types and the
// nullable side of an outer join. Never retain a heap or row in the schema.
internal sealed record ColumnOrigin(string Table, Column Column, int Ordinal);

internal sealed partial class Statement
{
    sealed record Field(string Source, Column Column, int Scope = 0, Action? OnResolve = null, bool BinaryKey = false,
        Func<object>? OuterValue = null, ColumnOrigin? Origin = null, bool Deferred = false,
        Action? OnNullTest = null, Action? OnSlice = null, NumericAccess? NumericIndex = null);
    readonly record struct Reference(string? Source, string Name);
    readonly record struct Row(object[] Values, int Index, byte[]? IndexKey = null, byte[]? Record = null);
    sealed record Source(Field[] Fields, IEnumerable<Row> Rows, Heap? Heap, bool IsSchema = false, DataTable? Derived = null,
        Heap.SnapshotProjection? Snapshot = null);

    static Field[] Fields(string source, Column[] columns, Sdf? db = null, string? table = null) =>
        columns.Select((c, i) => new Field(source, c, BinaryKey: c.Code == CeType.VarBinary &&
            db != null && db.LeadingKey(table ?? source, columns, i),
            NumericIndex: c.Code == CeType.Numeric && db != null
                ? NumericIndexes(db, table ?? source, columns, i) : null,
            Origin: table == null ? null : new ColumnOrigin(table, c, i))).ToArray();

    static readonly StringComparer AliasComparer = CultureInfo.InvariantCulture.CompareInfo.GetStringComparer(
        CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType);

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    Reference ReadReference()
    {
        if (Take("*")) return new(null, "*");
        string first = Identifier();
        return Take(".") ? new(first, Take("*") ? "*" : Identifier()) : new(null, first);
    }

    static SqlCeException InvalidColumn(Reference reference, bool insert = false) =>
        new(new SqlCeError(25503, insert ? -2147467259 : -2147217900,
            $"The column name is not valid. [ Node name (if any) = {reference.Source},Column name = {reference.Name} ]",
            [reference.Source ?? "", reference.Name, ""]));

    static int Resolve(Field[] fields, Reference reference, bool allowMissing = false, bool nullTest = false, bool slice = false)
    {
        int found = -1;
        for (int i = 0; i < fields.Length; i++)
        {
            if (reference.Source != null && !Same(reference.Source, fields[i].Source)) continue;
            if (!Same(reference.Name, fields[i].Column.Name)) continue;
            if (found >= 0 && fields[i].Scope > fields[found].Scope) break;
            if (found >= 0)
                throw new SqlCeException(new SqlCeError(25531, -2147217900,
                    "The column name cannot be resolved to a table. Specify the table to which the column belongs. " +
                    $"[ Name of ambiguous column = {reference.Name} ]", [reference.Name, "", ""]));
            found = i;
        }
        if (found < 0)
        {
            if (allowMissing) return -1;
            throw InvalidColumn(reference);
        }
        var field = fields[found];
        var use = nullTest ? field.OnNullTest : slice ? field.OnSlice : null;
        (use ?? field.OnResolve)?.Invoke();
        return found;
    }

    string? Alias()
    {
        if (position == intoPosition) return null;
        if (Take("AS")) return Identifier();
        if (position == tokens.Count) return null;
        string token = tokens[position];
        if (Same(token, "WINDOW") && position + 3 < tokens.Count &&
            Same(tokens[position + 2], "AS") && tokens[position + 3] == "(") return null;
        if (token.ToUpperInvariant() is "WITH" or "WHERE" or "FROM" or "INNER" or "JOIN" or "ON" or "ORDER"
            or "LEFT" or "RIGHT" or "FULL" or "OUTER" or "CROSS" or "GROUP" or "HAVING" or "UNION" or "INTERSECT" or "EXCEPT" or "LIMIT" or "OFFSET" or "FETCH") return null;
        return char.IsLetter(token[0]) || token[0] is '[' or '"' or '_' ? Identifier() : null;
    }

    string? ReadHints(string table, string alias)
    {
        string? index = null;
        if (position == tokens.Count || !Same(tokens[position], "WITH"))
        {
            var point = command.EffectiveTransaction?.IsolationLevel == IsolationLevel.RepeatableRead
                ? PointPredicate(position, alias) : null;
            if (!command.ExecutionConnection.ProtectRead(table, point: point)) throw new RefreshQueryException();
            return null;
        }
        HashSet<string> hints = new(StringComparer.OrdinalIgnoreCase);
        if (Take("WITH"))
        {
            Require("(");
            do
            {
                if (Take("INDEX"))
                {
                    if (index != null) throw Syntax();
                    Require("(");
                    index = Identifier();
                    Require(")");
                    continue;
                }
                string hint = Next().ToUpperInvariant();
                if (hint is not ("HOLDLOCK" or "NOLOCK" or "PAGLOCK" or "ROWLOCK" or "TABLOCK" or "UPDLOCK" or "XLOCK" or "READPAST" or "NOWAIT"))
                    throw Syntax();
                hints.Add(hint);
            } while (Take(","));
            Require(")");
            if (hints.Contains("NOLOCK") && hints.Count > 1 ||
                hints.Contains("UPDLOCK") && hints.Contains("XLOCK") ||
                hints.Count(h => h is "PAGLOCK" or "ROWLOCK" or "TABLOCK") > 1)
                throw new SqlCeException(new SqlCeError(25578, -2147467259, "Conflicting locking hints specified.", ["", "", ""]));
        }
        if (hints.Contains("READPAST") || hints.Contains("NOWAIT"))
        {
            if (index != null || hints.Any(h => h is not ("READPAST" or "NOWAIT" or "UPDLOCK" or "ROWLOCK")))
                throw Syntax();
            SetRowRequest(hints.Contains("UPDLOCK"), hints.Contains("NOWAIT"), hints.Contains("READPAST"));
            return null;
        }
        var target = index == null && !hints.Contains("TABLOCK") && !hints.Contains("PAGLOCK") &&
            command.EffectiveTransaction != null ? PointPredicate(position, alias) : null;
        if (!command.ExecutionConnection.ProtectRead(table, hints.Contains("HOLDLOCK"), hints.Contains("UPDLOCK"),
            hints.Contains("XLOCK"), target))
            throw new RefreshQueryException();
        return index;
    }

    sealed class RefreshQueryException : Exception { }

    Source ReadSource(Sdf db, int depth, bool schemaOnly, bool forResultSet, bool deferFilter = false, bool deferScan = false, Subquery? scope = null)
    {
        if (StartsSplit)
        {
            explanation?.Add("SCAN STRING_SPLIT");
            return SplitSource(depth, schemaOnly);
        }
        if (position + 1 < tokens.Count && tokens[position] == "(" && Same(tokens[position + 1], "VALUES"))
        {
            explanation?.Add("SCAN VALUES");
            return ValuesSource(depth, schemaOnly);
        }
        if (Take("(")) return DerivedTable(db, depth + 1, schemaOnly, forResultSet, scope?.DerivedScope());
        string table = Identifier();
        if (commonTables != null && commonTables.TryGetValue(table, out var common))
            return new(Fields(Alias() ?? table, common.Columns), common.Rows.Select(r => new Row(r, -1)), null);
        bool temporarySource = tokens[position - 1][0] == '#';
        if (temporaryTarget || temporarySource)
        {
            explanation?.Add("SCAN " + table);
            return OtherStoreSource(table, temporarySource, forResultSet);
        }
        if (explanation != null)
        {
            if (!db.HasTable(table)) throw new NotSupportedException("EXPLAIN requires base tables.");
            explanation.Add("SCAN " + table);
        }
        if (!db.HasTable(table) && db.Definitions().FirstOrDefault(d => d.Kind == "VIEW" && Same(d.Name, table)) is { } viewDefinition)
            return ReadView(db, viewDefinition, schemaOnly, depth);
        if (Same(table, "INFORMATION_SCHEMA") && Take("."))
        {
            string view = Identifier();
            var (columns, rows) = db.SchemaView(view);
            return new(Fields(Alias() ?? view, columns), rows.Select(r => new Row(r, -1)), null, IsSchema: true);
        }
        bool indexed = command.CommandType == CommandType.TableDirect && !string.IsNullOrEmpty(command.IndexName);
        string alias = Alias() ?? table;
        if (explanation != null && position < tokens.Count && Same(tokens[position], "WITH")) throw Syntax();
        string? hint = explanation == null ? ReadHints(table, alias) : null;
        if (hint != null)
        {
            var target = db.Table(table, false, indexOnly: !forResultSet);
            var cursor = db.OpenIndex(target, hint, null);
            var rows = db.ScanIndex(target, cursor, forResultSet).Select(r => new Row(r.Values, r.Index, null, r.Record));
            if (!forResultSet && BindComputed(db, table, alias, target.Columns) is { } projected)
                return projected.Project(rows);
            return new(Fields(alias, target.Columns, db, table), rows, forResultSet ? target : null);
        }
        // Wait for binding before loading records. A point lookup or a scalar
        // aggregate may need only the table root and one path through an index.
        bool deferred = deferFilter && (deferScan || position < tokens.Count && Same(tokens[position], "WHERE"));
        var heap = db.Table(table, false, indexOnly: indexed || deferred || explanation != null);
        if (!forResultSet && !indexed && depth == 0 && command.CommandType == CommandType.Text &&
            ManagedSource(db, heap, alias) is { } managed) return managed;
        var snapshot = deferred && heap.IndexOwner != null
            ? new Heap.SnapshotProjection() : null;
        IEnumerable<Row> Scan()
        {
            if (deferred && heap.IndexOwner != null)
            {
                using var reader = new Sdf.HeapReader(db, heap, [], int.MaxValue);
                int index = 0;
                while (reader.ReadDecoded(snapshot) is { } values) yield return new Row(values, index++);
                yield break;
            }
            for (int i = 0; i < heap.Rows.Count; i++)
                yield return new Row(heap.Decode(heap.Rows[i]), i);
        }
        if (!forResultSet && !indexed && command.CommandType == CommandType.Text &&
            BindComputed(db, table, alias, heap.Columns) is { } virtuals)
        {
            if (rowRequest != null) throw Syntax();
            snapshot = null;
            return virtuals.Project(Scan());
        }
        return new(Fields(alias, heap.Columns, db, table), Scan(), heap, Snapshot: snapshot);
    }

    static IEnumerable<Row> Join(IEnumerable<Row> left, IEnumerable<Row> right, Func<object[], bool> on,
        int? pad, bool reverse, int? fullWidth, bool deferred, bool[]? spool, bool range, bool retainTarget = false)
    {
        // Preserve the projection order even when the right side drives the join.
        if (reverse) (left, right) = (right, left);
        var inner = right.ToArray();
        if (spool != null && inner.Length > 1)
        {
            // A repeated non-equality join materializes the referenced columns
            // of the UNION input before probing it with the other table.
            var ready = new List<Row>();
            foreach (var row in left)
            {
                var buffered = SpoolDerived(row, spool);
                if (buffered.Values is [SqlCeException]) yield return buffered;
                else ready.Add(buffered);
            }
            if (range)
            {
                left = inner;
                inner = ready.ToArray();
                reverse = true;
            }
            else left = ready;
        }
        var seen = fullWidth.HasValue ? new bool[inner.Length] : null;
        foreach (var a in left)
        {
            if (deferred && a.Values is [SqlCeException]) { yield return a; continue; }
            bool matched = false;
            for (int i = 0; i < inner.Length; i++)
            {
                var b = inner[i];
                if (deferred && b.Values is [SqlCeException]) { yield return b; continue; }
                object[] values = reverse ? [.. b.Values, .. a.Values] : [.. a.Values, .. b.Values];
                if (deferred)
                {
                    if (!MatchesDerived(on, values, out var failure))
                    {
                        if (failure != null) { yield return new([failure], -1); matched = true; break; }
                        continue;
                    }
                }
                else if (!on(values)) continue;
                if (seen != null) seen[i] = true;
                matched = true;
                yield return new(values, retainTarget ? (reverse ? b : a).Index : -1);
            }
            if (!matched && pad.HasValue)
            {
                var missing = Enumerable.Repeat<object>(DBNull.Value, pad.Value);
                yield return new(reverse ? [.. missing, .. a.Values] : [.. a.Values, .. missing],
                    retainTarget && !reverse ? a.Index : -1);
            }
        }
        if (seen != null)
        {
            var missing = Enumerable.Repeat<object>(DBNull.Value, fullWidth!.Value).ToArray();
            for (int i = 0; i < inner.Length; i++)
                if (!seen[i]) yield return new([.. missing, .. inner[i].Values], -1);
        }
    }

    // Scan predicates compare byte strings as though the shorter value
    // were zero-padded. A varbinary index distinguishes trailing zeroes.
    static int ComparePredicate(object a, object b, TextSort collation, bool binaryKey, CeType? leftType = null)
    {
        if (leftType == CeType.Money && a is decimal amount && b is float or double)
            return MoneyNumber(amount, b is float).CompareTo(AsDouble(b));
        if (!binaryKey && a is byte[] x && b is byte[] y)
            return x.AsSpan().TrimEnd((byte)0).SequenceCompareTo(y.AsSpan().TrimEnd((byte)0));
        if (a is DateTime && b is string) b = DateValue(b).Value;
        if (b is DateTime && a is string) a = DateValue(a).Value;
        if (a is Guid && b is string right) b = GuidOperand(right, false);
        if (b is Guid && a is string left) a = GuidOperand(left, true);
        return Compare(a, b, collation);
    }

    static SqlCeException InvalidComparison(string left, string right) =>
        new(new SqlCeError(25955, -2147467259,
            $"The data type is not valid for the boolean operation. [ Data type (if known) = {left},Data type (if known) = {right} ]",
            [left, right, ""]));

    static Guid GuidOperand(string text, bool first)
    {
        if (Guid.TryParse(text, out var guid)) return guid;
        string left = first ? "nvarchar" : "uniqueidentifier";
        string right = first ? "uniqueidentifier" : "nvarchar";
        throw InvalidComparison(left, right);
    }

    static int Compare(object a, object b, TextSort collation)
    {
        if (a is DBNull) return b is DBNull ? 0 : -1;
        if (b is DBNull) return 1;
        if (a is string x && b is string y) return Sdf.CompareText(x, y, collation);
        if (a is Guid left && b is Guid right) return new SqlTypes.SqlGuid(left).CompareTo(new SqlTypes.SqlGuid(right));
        if (a is byte[] bytes && b is byte[] other) return bytes.AsSpan().SequenceCompareTo(other);
        if (a is SqlTypes.SqlDecimal || b is SqlTypes.SqlDecimal)
        {
            if (a is float or double || b is float or double)
                return AsDouble(a).CompareTo(AsDouble(b));
            return AsNumeric(a).CompareTo(AsNumeric(b));
        }
        if (a.GetType() != b.GetType() && IsNumber(a) && IsNumber(b))
        {
            // REAL promotes integral operands to single precision, including
            // adjacent integers that become indistinguishable past 2^24.
            if (b is float single && a is int or long) return Convert.ToSingle(a).CompareTo(single);
            if (a is float first && b is int or long) return first.CompareTo(Convert.ToSingle(b));
            if (a is float or double || b is float or double)
                return Convert.ToDouble(a).CompareTo(Convert.ToDouble(b));
            return Convert.ToDecimal(a).CompareTo(Convert.ToDecimal(b));
        }
        return ((IComparable)a).CompareTo(b);

        static bool IsNumber(object value) => value is byte or short or int or long or float or double or decimal;
    }

    // Only TRUE qualifies a row. Preserve UNKNOWN through NOT and grouped expressions.
    delegate bool? Test(object[] row);

    Func<object[], bool> Predicate(Sdf db, Field[] fields, int depth = 0, Action<int, KeyRange>? lookup = null,
        bool considerLaterKeys = false)
    {
        var test = Expression(db, fields, depth, null, lookup, out _, out _, out _, out _, out _, out _, considerLaterKeys);
        return row => test(row) == true;
    }

    // A closing parenthesis followed by a comparison ends a scalar operand,
    // whereas a grouped predicate ends before AND, OR or the next clause.
    static bool IsComparison(string token) => token is "=" or "<>" or "!=" or "<" or ">" or "<=" or ">=";

    bool ScalarParentheses()
    {
        if (position == tokens.Count || tokens[position] != "(") return false;
        int nesting = 1, cases = 0;
        for (int i = position + 1; i + 1 < tokens.Count; i++)
        {
            if (tokens[i] == "(") nesting++;
            if (Same(tokens[i], "CASE")) cases++;
            if (Same(tokens[i], "END")) cases--;
            if (nesting == 1 && cases == 0 && (IsComparison(tokens[i]) || Same(tokens[i], "IS"))) return false;
            if (tokens[i] != ")" || --nesting != 0) continue;
            string next = tokens[i + 1].ToUpperInvariant();
            return Priority(next) > 0 || IsComparison(next) || next is "IS" or "BETWEEN" or "IN" or "LIKE" or "NOT";
        }
        return false;
    }

    readonly record struct NullFilter(int Ordinal, bool IsNotNull);
    sealed record KeySet(int Ordinal, List<object> Values, bool FromQuery = false);
    sealed record OuterKey(int Ordinal, Func<object> Read, bool Exact = true);
    // Equality, range and inequality each have a direct and converted form.
    const int ComparisonKinds = 3;
    const int ComparisonPriorities = ComparisonKinds * 2;

    Test Expression(Sdf db, Field[] fields, int depth, GroupPlan? plan = null, Action<int, KeyRange>? lookup = null) =>
        Expression(db, fields, depth, plan, lookup, out _, out _, out _, out _, out _, out _);

    Test Expression(Sdf db, Field[] fields, int depth, GroupPlan? plan, Action<int, KeyRange>? lookup,
        out NullFilter? nullFilter, out bool exactRange, out KeySet? keys, out OuterKey? outerKey,
        out bool simple, out (int Key, KeyRange Range)? companion, bool considerLaterKeys = false, int predicateStart = -1)
    {
        if (depth > 64) throw Syntax();
        if (predicateStart < 0) predicateStart = position;
        var alternatives = new List<List<Test>>();
        int initialSlices = boundSlices;
        KeySet? sliceKeys = null;
        bool deferred = Array.Exists(fields, f => f.Deferred);
        simple = !deferred;
        int key = -1;
        int covered = 0;
        bool residual = false;
        KeyRange? bound = null;
        List<(int Key, KeyRange Range)>? otherKeys = null;
        bool captured = false;
        static KeyRange? Combine(KeyRange a, KeyRange b)
        {
            if (a.Options == DbRangeOptions.Match || b.Options == DbRangeOptions.Match ||
                a.Start != null && b.Start != null || a.End != null && b.End != null) return null;
            return new(a.Options | b.Options, a.Start ?? b.Start, a.End ?? b.End);
        }
        void Capture(int ordinal, KeyRange value)
        {
            captured = true;
            if (bound == null)
            {
                key = ordinal;
                bound = value;
                covered++;
            }
            else if (key == ordinal && Combine(bound, value) is { } combined)
            {
                bound = combined;
                covered++;
            }
            else if (otherKeys != null && otherKeys[^1].Key == ordinal &&
                Combine(otherKeys[^1].Range, value) is { } pair)
                otherKeys[^1] = (ordinal, pair);
            else if (considerLaterKeys) (otherKeys ??= []).Add((ordinal, value));
        }
        Span<byte> priorities = stackalloc byte[8];
        keys = null;
        outerKey = null;
        bool more;
        do
        {
            KeySet? branch = null;
            var terms = new List<Test>();
            bool convertsText = false;
            int groupSlices = boundSlices;
            bool simpleFirst = false;
            do
            {
                bool invert = false;
                while (Take("NOT")) invert = !invert;
                // Most computed expressions prevent a later lookup. CE applies
                // index bounds before testing a slice, in either predicate order.
                bool adjacent = simpleFirst && terms.Count == 1 && bound != null && bound.Options != DbRangeOptions.Match &&
                    (bound.Start == null || bound.End == null);
                Action<int, KeyRange>? candidate = lookup != null && !invert && (alternatives.Count == 0 || keys != null) &&
                    (terms.Count == 0 || adjacent || considerLaterKeys) ? Capture : null;
                captured = false;
                int beforeText = textComparisons;
                int beforeSlices = boundSlices;
                Test term;
                OuterKey? correlated;
                int priority = 0;
                if (!ScalarParentheses() && Take("("))
                {
                    term = Expression(db, fields, depth + 1, plan, candidate, out nullFilter, out bool nestedRange,
                        out branch, out correlated, out bool nestedSimple, out _, candidate != null && considerLaterKeys, predicateStart);
                    simple &= nestedSimple;
                    residual |= !nestedRange;
                    if (!nestedRange && nullFilter == null && branch == null) considerLaterKeys = false;
                    Require(")");
                    if (position < tokens.Count && (IsComparison(tokens[position]) || Same(tokens[position], "IS")))
                        throw TokenError(position);
                }
                else
                {
                    if (terms.Count == 0) simpleFirst = true;
                    term = Condition(db, fields, depth, predicateStart, plan, candidate, out priority, out nullFilter, deferred, out branch, out correlated);
                    // Reordering rows in EXISTS is safe only when no computed
                    // expression or conversion can raise a row-dependent error.
                    simple &= captured || nullFilter != null || correlated != null;
                }
                outerKey ??= correlated;
                bool converts = beforeText != textComparisons;
                convertsText |= converts;
                if (!captured && nullFilter == null && correlated == null && !converts && branch == null &&
                    beforeSlices == boundSlices) considerLaterKeys = false;
                if (branch is { FromQuery: false }) sliceKeys ??= branch;
                if (invert && nullFilter is { } test) nullFilter = new(test.Ordinal, !test.IsNotNull);
                // Among otherwise equal filters CE tests a stored value
                // before converting another column to the literal's width.
                if (!deferred) priority = priority * 2 + (converts ? 1 : 0);
                // For slice filters CE evaluates simple comparisons ahead
                // of list membership, null tests and arithmetic bounds.
                if (!deferred && (branch != null || nullFilter != null)) priority += ComparisonPriorities;
                if (terms.Count == priorities.Length)
                {
                    var expanded = new byte[priorities.Length * 2];
                    priorities.CopyTo(expanded);
                    priorities = expanded;
                }
                priorities[terms.Count] = (byte)priority;
                terms.Add(invert ? row => !term(row) : term);
            } while (Take("AND"));
            if ((deferred || convertsText || groupSlices != boundSlices) && terms.Count > 1)
            {
                if (groupSlices == boundSlices && !deferred)
                    for (int i = 0; i < terms.Count; i++) priorities[i] %= ComparisonPriorities;
                terms = OrderTerms(terms, priorities);
            }
            alternatives.Add(terms);
            more = Take("OR");
            // Only combine complete alternatives. A missing branch would drop
            // qualifying rows, and a partial bound could hide a conversion error.
            if (considerLaterKeys && terms.Count == 1 && (alternatives.Count == 1 || keys != null))
            {
                if ((more || keys != null) && !residual && bound is { Options: DbRangeOptions.Match, Start: [var item] })
                    branch = new(key, [item]);
                if (keys == null) keys = branch;
                else if (branch == null || keys.Ordinal != branch.Ordinal || keys.FromQuery || branch.FromQuery) keys = null;
                else keys.Values.AddRange(branch.Values);
            }
            else keys = null;
            if (more) bound = null;
        } while (more);
        if (alternatives.Count != 1) outerKey = null;
        else if (outerKey != null && alternatives[0].Count > 1) outerKey = outerKey with { Exact = false };
        // A count from an index is exact only if this test is the entire predicate.
        if (alternatives.Count != 1 || alternatives[0].Count != 1) nullFilter = null;
        exactRange = !residual && alternatives.Count == 1 && covered == alternatives[0].Count;
        // A two-part index can answer the whole conjunction only when the
        // remaining term is one other bound or a single outer equality.
        companion = null;
        if (simple && !residual && alternatives.Count == 1 && bound != null && covered + 1 == alternatives[0].Count)
        {
            if (outerKey == null && otherKeys is [var secondBound]) companion = secondBound;
            if (outerKey != null && otherKeys == null) companion = (key, bound);
        }
        if (initialSlices != boundSlices && alternatives.Count == 1 && considerLaterKeys && bound == null)
            keys ??= sliceKeys;
        if (deferred || initialSlices != boundSlices) alternatives.Reverse();
        if (alternatives.Count > 1 && keys != null)
        {
            var field = fields[keys.Ordinal];
            if (MembershipSet(keys.Values, field.Column, FieldReader(fields, keys.Ordinal), false,
                db.Collation, field.BinaryKey) is { } membership) return membership;
        }
        if (alternatives.Count == 1)
        {
            if (bound != null) lookup!(key, bound);
            if (otherKeys != null)
                foreach (var other in otherKeys) lookup!(other.Key, other.Range);
            // A range still needs both comparisons after the index seek.
            // Avoid walking two lists per row for these common predicates.
            if (alternatives[0].Count == 1) return alternatives[0][0];
            if (alternatives[0] is [var first, var second])
                return row =>
                {
                    bool? match = first(row);
                    return match == false ? false : match & second(row);
                };
        }
        return row =>
        {
            bool? result = false;
            foreach (var group in alternatives)
            {
                bool? match = true;
                foreach (var term in group)
                {
                    match &= term(row);
                    if (match == false) break;
                }
                if (match == true) return true;
                result |= match;
            }
            return result;
        };
    }

    Source From(Sdf db, int depth, bool schemaOnly, bool forResultSet, bool deferFilter, bool deferScan, Subquery? scope,
        int nesting = 0, Source? target = null)
    {
        if (nesting > 64) throw Syntax();
        var source = target ?? ReadSource(db, depth, schemaOnly, forResultSet, deferFilter, deferScan, scope);
        while (true)
        {
            bool outer = Take("OUTER");
            bool cross = !outer && Take("CROSS");
            if (outer || cross && position < tokens.Count && Same(tokens[position], "APPLY"))
            {
                if (target != null) throw Syntax();
                Require("APPLY");
                var input = scope?.Bind(source) ?? source;
                if (StartsSplit)
                {
                    source = SplitSource(depth, schemaOnly, input, source.Fields, outer);
                    continue;
                }
                Require("(");
                var lateral = new Subquery(input.Fields, apply: true);
                var derived = DerivedTable(db, depth + 1, schemaOnly, false, lateral);
                var columns = outer ? derived.Fields.Select(f => f with { Column = f.Column with { Nullable = true } }) : derived.Fields;
                source = new([.. source.Fields, .. columns], lateral.Apply(input.Rows, source.Fields.Length, outer ? derived.Fields.Length : 0), null);
                continue;
            }
            if (cross) Require("JOIN");
            bool comma = cross || nesting == 0 && Take(",");
            bool left = Take("LEFT");
            bool reverse = !left && Take("RIGHT");
            bool full = !left && !reverse && Take("FULL");
            if (left || reverse || full)
            {
                if (comma) throw Syntax();
                Take("OUTER");
                Require("JOIN");
            }
            else if (!comma)
            {
                if (Take("INNER")) Require("JOIN");
                else if (!Take("JOIN")) break;
            }
            // An ON closes the most recent unfinished qualified join.
            var right = comma ? ReadSource(db, depth, schemaOnly, forResultSet, scope: scope)
                : From(db, depth, schemaOnly, forResultSet, false, false, scope, nesting + 1);
            static IEnumerable<Field> Side(Field[] fields, bool nullable) => nullable
                ? fields.Select(f => f with { Column = f.Column with { Nullable = true } }) : fields;
            Field[] fields = [.. Side(source.Fields, reverse || full), .. Side(right.Fields, left || full)];
            Func<object[], bool> on = _ => true;
            bool[]? spool = null;
            bool range = false;
            if (!comma)
            {
                Require("ON");
                if (scope == null && !left && !reverse && !full && right.Heap != null &&
                    source.Derived != null && source.Fields.Any(f => f.Deferred))
                {
                    int op = position + (position + 1 < tokens.Count && tokens[position + 1] == "." ? 3 : 1);
                    if (op < tokens.Count && tokens[op] != "=" && IsComparison(tokens[op]))
                    {
                        range = tokens[op] is not ("!=" or "<>");
                        spool = TrackColumns(fields, source.Fields.Length);
                    }
                }
                if (scope == null) on = Predicate(db, fields, depth);
                else
                {
                    var binding = scope.BindFields(fields);
                    var predicate = Predicate(db, binding.Fields, depth);
                    on = values => predicate(binding.Expand(values));
                }
            }
            int? pad = left || full ? right.Fields.Length : reverse ? source.Fields.Length : null;
            explanation?.Add("NESTED LOOP JOIN");
            source = new(fields, Join(source.Rows, right.Rows, on, pad, reverse, full ? source.Fields.Length : null,
                fields.Any(f => f.Deferred), spool, range, target != null), null);
        }
        return source;
    }

    // Each subquery owns its bindings. A reference to a grandparent also marks
    // the intervening scope as correlated, so its results cannot be cached.
    sealed class Subquery(Field[] outer, bool existence = false, bool apply = false, Subquery? parent = null)
    {
        bool correlated;
        object[] current = [];
        internal readonly bool Existence = existence;
        internal Func<bool>? IndexExists;
        internal readonly bool IsApply = apply;

        // A derived SELECT has its own projection but inherits the enclosing
        // subquery's outer row, including when it contains UNION branches.
        internal Subquery DerivedScope() => new(outer, apply: true, parent: this);
        object[] CurrentRow => parent?.CurrentRow ?? current;
        void Correlate()
        {
            correlated = true;
            parent?.Correlate();
        }

        internal IEnumerable<Row> Apply(IEnumerable<Row> left, int localCount, int pad)
        {
            foreach (var row in left)
            {
                current = row.Values;
                var local = current.Length == localCount ? current : current[..localCount];
                bool matched = false;
                foreach (object[] values in Choices)
                {
                    matched = true;
                    yield return new([.. local, .. values], -1);
                }
                if (!matched && pad != 0)
                    yield return new([.. local, .. Enumerable.Repeat(DBNull.Value, pad)], -1);
            }
        }

        internal IEnumerable<object> Choices = [];

        internal (Field[] Fields, Func<object[], object[]> Expand) BindFields(Field[] localFields)
        {
            var positions = Enumerable.Range(0, outer.Length)
                .Where(i => !localFields.Any(local => Same(outer[i].Source, local.Source))).ToArray();
            // Only referenced ancestors are guaranteed to have a current row.
            // A nested APPLY can reference its parent while the grandparent
            // remains uncorrelated and is evaluated before its first row.
            var used = new bool[positions.Length];
            var fields = positions.Select((i, slot) => outer[i] with
            {
                Scope = outer[i].Scope + 1,
                OuterValue = () => used[slot] ? CurrentRow[i] : DBNull.Value,
                // Outer references must also mark the subquery as correlated.
                OnNullTest = null,
                OnSlice = null,
                OnResolve = () =>
                {
                    used[slot] = true;
                    Correlate();
                    outer[i].OnResolve?.Invoke();
                }
            });
            object[] Expand(object[] row)
            {
                if (!correlated || positions.Length == 0) return row;
                var values = new object[row.Length + positions.Length];
                row.CopyTo(values, 0);
                for (int i = 0; i < positions.Length; i++)
                    values[row.Length + i] = used[i] ? CurrentRow[positions[i]] : DBNull.Value;
                return values;
            }
            return ([.. localFields, .. fields], Expand);
        }

        internal Source Bind(Source source)
        {
            var binding = BindFields(source.Fields);
            // APPLY must evaluate nested joins against the current outer row.
            // Freeze ordinary subqueries before an UPDATE or DELETE changes them.
            var rows = IsApply || correlated ? source.Rows : source.Rows.ToArray();
            return new(binding.Fields, rows.Select(row => new Row(binding.Expand(row.Values), row.Index)), null);
        }

        internal IEnumerable<Row> BindCandidates(IEnumerable<Row> input, Func<object[], object[]> expand)
        {
            // Projection and HAVING can still introduce outer references after
            // WHERE. Cache local candidates only if the query must run again.
            Row[]? local = null;
            return Enumerate();

            IEnumerable<Row> Enumerate()
            {
                var rows = correlated ? local ??= input.ToArray() : input;
                foreach (var row in rows) yield return new Row(expand(row.Values), row.Index);
            }
        }

        internal Func<object[], object> ScalarValue()
        {
            object? cached = null;
            return row =>
            {
                if (!correlated && cached != null) return cached;
                current = row;
                using var values = Choices.GetEnumerator();
                object value = values.MoveNext() ? values.Current : DBNull.Value;
                if (values.MoveNext()) throw new InvalidOperationException("Scalar subquery returned more than one row.");
                if (!correlated) cached = value;
                return value;
            };
        }

        internal Test Exists()
        {
            bool Any() => IndexExists?.Invoke() ?? Choices.Any();
            if (!correlated)
            {
                bool any = Any();
                return _ => any;
            }
            return row =>
            {
                current = row;
                return Any();
            };
        }

        internal Test Membership(Func<object[], object> read, bool negate, TextSort collation, bool binaryKey,
            Column? column, out List<object>? fixedChoices)
        {
            fixedChoices = null;
            if (!correlated)
            {
                var values = fixedChoices = Choices.ToList();
                if (column != null && MembershipSet(values, column, read, negate, collation, binaryKey) is { } membership)
                    return membership;
                Choices = values;
            }
            return row =>
            {
                current = row;
                object value = read(row);
                bool? result = negate;
                foreach (object choice in Choices)
                {
                    if (value is DBNull || choice is DBNull) result = null;
                    else if (ComparePredicate(value, choice, collation, binaryKey, column?.Code) == 0) return !negate;
                }
                return result;
            };
        }
    }

    Test Exists(Sdf db, Field[] outer, int depth)
    {
        if (depth > 64) throw Syntax();
        Require("(");
        var query = new Subquery(outer, existence: true);
        Select(db, CommandBehavior.Default, false, depth, query);
        Require(")");
        return query.Exists();
    }

    Func<object[], object> Operand(Field[] fields, Column column, GroupPlan? plan, Action<object>? constant = null, bool numericKey = false) =>
        Operand(fields, column, plan, out _, constant, numericKey);

    Func<object[], object> Operand(Field[] fields, Column column, GroupPlan? plan, out int reference, Action<object>? constant, bool numericKey)
    {
        reference = -1;
        if (position == tokens.Count) throw Syntax();
        string token = tokens[position];
        if (HasArithmetic || Same(token, "CASE") || token is "(" or "+" or "-" || position + 1 < tokens.Count && tokens[position + 1] == "(" && IsScalar)
        {
            var scalar = BindScalar(ReadScalar(), fields, plan);
            return PromoteMoney(scalar.Column, scalar.Read);
        }
        if (token[0] is '[' or '"' or '_' || char.IsLetter(token[0]) && !token.EndsWith('\'') &&
            !Same(token, "NULL") && !Same(token, "GETDATE") && !Same(token, "NEWID"))
        {
            int index = plan == null ? Resolve(fields, ReadReference()) : plan.Key(ReadReference());
            reference = index;
            return PromoteMoney(fields[index].Column, FieldReader(fields, index));
        }
        object value;
        bool seek;
        try { value = ComparisonOperand(column, token, numericKey, out seek); }
        catch (FormatException) when (token.EndsWith('\''))
        {
            throw InvalidComparison(column.Code.ToString().ToLowerInvariant(), "nvarchar");
        }
        if (seek) constant?.Invoke(value);
        return _ => value;

        Func<object[], object> PromoteMoney(Column source, Func<object[], object> read)
        {
            if (source.Code != CeType.Money || column.Code is not (CeType.Real or CeType.Float)) return read;
            return row =>
            {
                object result = read(row);
                return result is decimal amount ? MoneyNumber(amount, column.Code == CeType.Real) : result;
            };
        }
    }

    static bool CanSeekComparison(Column column, object value) =>
        column.Code is not (CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt) ||
        value is DBNull || column.Type.IsInstanceOfType(value);

    static object ComparisonParameter(SqlCeParameter parameter, Column column)
    {
        object value = QueryParameter(parameter);
        if (!parameter.HasDeclaredType || column.Code is not (CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt) ||
            column.Type.IsInstanceOfType(value) || value is not (byte or short or int or long or decimal or float or double or SqlTypes.SqlDecimal))
            return ConvertValue(value, column);

        // A declared numeric parameter participates in SQL type promotion.
        // Narrow it for an index only when one integer represents the exact
        // bound and its neighbours cannot compare equal after promotion.
        if (value is SqlTypes.SqlDecimal ||
            value is float f && MathF.Abs(f) >= 16777216f ||
            value is double d && Math.Abs(d) >= 9007199254740992d) return value;
        try
        {
            object key = ConvertValue(value, column);
            return Compare(key, value, column.Collation) == 0 ? key : value;
        }
        catch (OverflowException) { return value; }
    }

    object ComparisonOperand(Column column, string token, bool numericKey, out bool seek)
    {
        if (token == "?" || token[0] == '@' && !token.StartsWith("@@", StringComparison.Ordinal))
            return ParameterBound(ReadParameter(Next()), column, token, numericKey, out seek);
        seek = true;
        return ComparisonValue(ComparisonLiteral(column, token), column, token);
    }

    static object ParameterBound(SqlCeParameter parameter, Column column, string token, bool numericKey, out bool seek)
    {
        if (!parameter.HasDeclaredType || column.Code is not (CeType.Numeric or CeType.Money) ||
            parameter.SqlDbType is not (SqlDbType.Decimal or SqlDbType.Money or SqlDbType.TinyInt or SqlDbType.SmallInt or
                SqlDbType.Int or SqlDbType.BigInt or SqlDbType.Float or SqlDbType.Real))
        {
            object input = ComparisonParameter(parameter, column);
            seek = CanSeekComparison(column, input);
            return ComparisonValue(input, column, token);
        }

        object value = QueryParameter(parameter);
        seek = false;
        if (value is DBNull or float or double) return value;
        var number = AsNumeric(value);
        if (column.Code == CeType.Money)
        {
            if (number.Scale > 4 || number.Precision - number.Scale > 15 ||
                number.Value < SqlTypes.SqlMoney.MinValue.Value || number.Value > SqlTypes.SqlMoney.MaxValue.Value)
                return value;
            seek = true;
            return number.Value;
        }

        // CE encodes an explicit numeric index bound using the input's
        // unscaled digits. A decimal may gain trailing zeros to meet the key
        // scale. Currency always supplies four digits and integers supply zero.
        if (numericKey && (parameter.SqlDbType != SqlDbType.Decimal || number.Scale > column.Scale))
        {
            if (parameter.SqlDbType == SqlDbType.Money)
                number = SqlTypes.SqlDecimal.ConvertToPrecScale(number, 19, 4);
            number = new SqlTypes.SqlDecimal(38, column.Scale, number.IsPositive, number.Data);
        }
        else if (number.Scale > column.Scale) return value;

        try
        {
            object key = NumericValue(number, column);
            seek = true;
            return key;
        }
        catch (Exception ex) when (ex is OverflowException or SqlTypes.SqlTypeException)
        {
            // A bound beyond the column domain still has a valid ordering.
            return number;
        }
    }

    object ComparisonLiteral(Column column, string token)
    {
        if (!token.EndsWith('\'') || column.Type == typeof(string)) return Value(column);
        var text = token.AsSpan()[(token.IndexOf('\'') + 1)..^1].Trim();
        if (text.IsEmpty && column.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt or
            CeType.Bit or CeType.Float or CeType.Real or CeType.Money or CeType.DateTime)
        {
            Next();
            return column.Code == CeType.DateTime ? new DateTime(1900, 1, 1) : ConvertValue(0, column);
        }
        if (column.Bit && !text.ContainsAnyExceptInRange('0', '9'))
        {
            Next();
            return text.ContainsAnyExcept('0');
        }
        if (column.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int && text.ContainsAny('e', 'E') &&
            int.TryParse(text, Globalization.NumberStyles.Integer | Globalization.NumberStyles.AllowExponent,
                Globalization.CultureInfo.InvariantCulture, out int number))
        {
            Next();
            return ConvertValue(number, column);
        }
        if (column.Code == CeType.DateTime)
        {
            if (text.Count('.') == 1 && !text.ContainsAnyExcept("0123456789."))
                throw InvalidComparison("datetime", "nvarchar");
            if (DateTime.TryParseExact(text, "yyyyMMdd", Globalization.CultureInfo.InvariantCulture,
                Globalization.DateTimeStyles.None, out var date))
            {
                Next();
                return date;
            }
        }
        return Value(column);
    }

    // Bind once so index bounds and row comparisons use identical precision.
    static object ComparisonValue(object value, Column column, string token)
    {
        if (value is DBNull) return value;
        bool parameter = token[0] is '@' or '?';
        if (column.Code == CeType.DateTime && value is DateTime stamp)
            return DateValue(stamp).Value;
        if (column.Code == CeType.Numeric && column.Precision != 0)
        {
            var number = AsNumeric(value);
            try
            {
                if (parameter) return NumericValue(number, column);
                if (number.Scale > column.Scale)
                    return SqlTypes.SqlDecimal.AdjustScale(number, column.Scale - number.Scale, true);
            }
            catch (Exception ex) when (ex is OverflowException or SqlTypes.SqlTypeException)
            {
                throw ConversionError();
            }
        }
        if (column.Code == CeType.Money && value is decimal amount)
        {
            // CE binds currency parameters as a scaled integer. Numeric literals
            // round to even, while text rounds the fractional digits separately.
            if (parameter) return decimal.FromOACurrency((long)(amount * 10000m));
            if (token.EndsWith('\'') && amount < 0)
            {
                decimal truncated = Math.Round(amount, 4, MidpointRounding.ToZero);
                return truncated - amount >= 0.00005m ? truncated + 0.0001m : truncated;
            }
            return decimal.Round(amount, 4, token.EndsWith('\'') ? MidpointRounding.AwayFromZero : MidpointRounding.ToEven);
        }
        return value;
    }

    static bool? Like(object value, object pattern, object? escape, bool caseSensitive)
    {
        char? marker = null;
        if (escape != null)
        {
            string token = escape.ToString()!;
            if (token.Length != 1)
                throw new SqlCeException(new SqlCeError(25539, -2147217900,
                    $"The escape character for the LIKE predicate is not valid. [ Escape character = {token} ]",
                    [token, "", ""]));
            marker = token[0];
        }
        if (pattern is DBNull || value is DBNull) return null;
        string text = Convert.ToString(value, Globalization.CultureInfo.InvariantCulture)!;
        string mask = (string)pattern;
        // A trailing escape raises an error only when the literal prefix
        // matched up to that position. Inside a percent search it fails to match.
        static SqlCeException InvalidEscape() => new(new SqlCeError(25945, -2147467259,
            "The escape sequence used in the LIKE predicate is not valid.", ["", "", ""]));

        // Retry only from the most recent percent wildcard. Brackets are literal in CE.
        int next = 0, pos = 0, retry = -1, start = 0;
        while (pos < text.Length)
        {
            if (next < mask.Length)
            {
                char c = mask[next++];
                if (c == marker)
                {
                    if (next == mask.Length) return retry < 0 ? throw InvalidEscape() : false;
                    c = mask[next++];
                }
                else if (c == '%') { retry = next; start = pos; continue; }
                else if (c == '_') { pos++; continue; }
                if (c == text[pos] || !caseSensitive && char.ToUpperInvariant(c) == char.ToUpperInvariant(text[pos]))
                {
                    pos++;
                    continue;
                }
            }
            if (retry < 0) return false;
            pos = ++start;
            next = retry;
        }
        if (retry < 0 && next == mask.Length - 1 && mask[next] == marker) throw InvalidEscape();
        while (next < mask.Length && mask[next] == '%' && marker != '%') next++;
        return next == mask.Length;
    }

    int textComparisons;
    int boundSlices;

    static bool RequiresNumericText(string token, Column column)
    {
        var literal = token[(token.IndexOf('\'') + 1)..^1].Replace("''", "'");
        if (column.Code != CeType.Numeric)
        {
            var digits = literal.AsSpan().Trim();
            if (digits.IsEmpty) return false;
            if (digits[0] is '-' or '+') digits = digits[1..];
            if (digits.IsEmpty || digits.ContainsAnyExceptInRange('0', '9')) return false;
            if (!long.TryParse(literal, Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture,
                out long amount)) return true;
            return column.Code switch
            {
                CeType.TinyInt => amount is < byte.MinValue or > byte.MaxValue,
                CeType.SmallInt => amount is < short.MinValue or > short.MaxValue,
                CeType.Int => amount is < int.MinValue or > int.MaxValue,
                CeType.Money => amount is > 922337203685477L or < -922337203685477L,
                _ => false
            };
        }
        try
        {
            var number = SqlTypes.SqlDecimal.Parse(literal);
            return number.Precision - number.Scale > column.Precision - column.Scale && (number != 0).Value;
        }
        catch (FormatException) { throw InvalidComparison("numeric", "nvarchar"); }
    }

    Test Condition(Sdf db, Field[] fields, int depth, int predicateStart, GroupPlan? plan, Action<int, KeyRange>? lookup,
        out int priority, out NullFilter? nullFilter, bool deferred, out KeySet? keys, out OuterKey? outerKey)
    {
        outerKey = null;
        keys = null;
        nullFilter = null;
        priority = 0;
        if (Take("EXISTS")) return Exists(db, fields, depth + 1);
        // DbCommandBuilder uses a separate integer parameter to test the
        // original null state of each nullable concurrency column.
        if (position < tokens.Count && tokens[position].StartsWith('@') && !HasArithmetic)
        {
            if (position + 1 < tokens.Count && Same(tokens[position + 1], "IS"))
            {
                bool missing = ParameterValue(Next()) is DBNull;
                Require("IS");
                bool negated = Take("NOT");
                Require("NULL");
                return _ => missing != negated;
            }
            if (position + 2 < tokens.Count && tokens[position + 1] == "=" && IsNumericToken(tokens[position + 2]))
            {
                var integer = new Column("", CeType.Int, 4, 0, false);
                var left = Value(integer);
                Require("=");
                var right = Value(integer);
                return _ => left is DBNull || right is DBNull ? null : Equals(left, right);
            }
        }
        Func<object[], object> read;
        Column column;
        int ordinal = -1;
        bool nullLiteral = false;
        if (IsScalar && (tokens[position] != "?" || HasArithmetic))
        {
            var bound = BindScalar(ReadScalar(), fields, plan);
            read = bound.Read;
            nullLiteral = bound.NullLiteral;
            column = bound.Column with { Collation = db.Collation };
        }
        else
        {
            var reference = ReadReference();
            int i = plan == null ? Resolve(fields, reference, nullTest: position < tokens.Count && Same(tokens[position], "IS"))
                : plan.Key(reference);
            ordinal = i;
            column = fields[i].Column;
            read = FieldReader(fields, i);
        }
        bool binaryKey = ordinal >= 0 && fields[ordinal].BinaryKey;
        bool numericKey = ordinal >= 0 && fields[ordinal].NumericIndex is { } numericIndex && command.Parameters.Count != 0 &&
            UsesNumericKey(predicateStart, position, fields[ordinal], numericIndex);
        if (Take("IS"))
        {
            bool invert = Take("NOT");
            if (!Take("NULL")) throw TokenError(position);
            if (ordinal >= 0) nullFilter = new(ordinal, invert);
            return row => (read(row) is DBNull) != invert;
        }
        bool negate = Take("NOT");
        if (Take("BETWEEN"))
        {
            if (!deferred) priority = 1;
            object? start = null, end = null;
            var lower = Operand(fields, column, plan, value => start = value, numericKey && !negate);
            Require("AND");
            var upper = Operand(fields, column, plan, value => end = value, numericKey && !negate);
            if (!negate && ordinal >= 0 && start is not null and not DBNull && end is not null and not DBNull)
                lookup?.Invoke(ordinal, new(DbRangeOptions.Default, [start], [end]));
            return row =>
            {
                object value = read(row);
                if (value is DBNull) return null;
                object low = lower(row), high = upper(row);
                bool? above = low is DBNull ? null : ComparePredicate(value, low, column.Collation, binaryKey, column.Code) >= 0;
                bool? below = high is DBNull ? null : ComparePredicate(value, high, column.Collation, binaryKey, column.Code) <= 0;
                return (above & below) ^ negate;
            };
        }
        if (Take("LIKE"))
        {
            var text = new Column("", CeType.NVarChar, 4000, 0, true);
            var pattern = Operand(fields, text, plan);
            var escape = Take("ESCAPE") ? Operand(fields, text, plan) : null;
            bool caseSensitive = (db.Collation & TextSort.CaseSensitive) != 0;
            return row => Like(read(row), pattern(row), escape?.Invoke(row), caseSensitive) ^ negate;
        }
        if (Take("IN"))
        {
            Require("(");
            var query = new Subquery(fields);
            if (StartsQuery())
            {
                var result = Select(db, CommandBehavior.Default, false, depth + 1, query);
                if (result.Columns.Count != 1) throw Syntax();
            }
            else
            {
                var choices = new List<Func<object[], object>>();
                var constants = ordinal >= 0 ? new List<object>() : null;
                do choices.Add(nullLiteral ? BindScalar(ReadScalar(1), fields, plan).Read :
                    Operand(fields, column, plan, constants == null ? null : constants.Add, numericKey && !negate));
                while (Take(","));
                Require(")");
                if (constants != null && constants.Count == choices.Count)
                {
                    if (lookup != null && !negate) keys = new(ordinal, constants);
                    if (MembershipSet(constants, column, read, negate, db.Collation, binaryKey) is { } membership)
                        return membership;
                }
                return row =>
                {
                    object value = read(row);
                    if (value is DBNull) return null;
                    bool? result = negate;
                    foreach (var choice in choices)
                    {
                        object item = choice(row);
                        if (item is DBNull) result = null;
                        else if (ComparePredicate(value, item, db.Collation, binaryKey, column.Code) == 0) return !negate;
                    }
                    return result;
                };
            }
            Require(")");
            var test = query.Membership(read, negate, db.Collation, binaryKey, ordinal >= 0 ? column : null,
                out var fixedChoices);
            if (lookup != null && !negate && ordinal >= 0 && fixedChoices != null &&
                fixedChoices.TrueForAll(value => value is DBNull || column.Type.IsInstanceOfType(value)))
                keys = new(ordinal, fixedChoices, FromQuery: true);
            return test;
        }
        if (negate) throw Syntax();
        string op = Next();
        if (!IsComparison(op)) throw TokenError(position - 1);
        priority = op switch { "=" => 0, "!=" or "<>" => 2, _ => 1 };
        if (position == tokens.Count || IsComparison(tokens[position])) throw TokenError(position);
        if (nullLiteral)
        {
            // An untyped NULL provides no conversion target for the other operand.
            BindScalar(ReadScalar(1), fields, plan);
            return _ => null;
        }
        // When the integral digits of a quoted number exceed the column's
        // capacity, CE instead compares the row as text of the literal's width.
        string token = tokens[position];
        bool numericText = token.EndsWith('\'') && (column.Code == CeType.Numeric && column.Precision > 0 ||
            column.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt or CeType.Money) &&
            !HasArithmetic && RequiresNumericText(token, column);
        if (numericText)
        {
            var source = column;
            var original = read;
            column = new("", CeType.NVarChar, 2 * (token.Length - token.IndexOf('\'') - 2), 0, true, Collation: db.Collation);
            read = row => original(row) is { } value && value is not DBNull
                ? CastValue(value, source, column, 0, altering: true) : DBNull.Value;
            ordinal = -1;
            textComparisons++;
        }
        void Capture(object value)
        {
            if (value is DBNull) return;
            KeyRange range = op switch
            {
                "=" => new(DbRangeOptions.Match, [value], null),
                ">" => new(DbRangeOptions.ExclusiveStart, [value], null),
                ">=" => new(DbRangeOptions.Default, [value], null),
                "<" => new(DbRangeOptions.ExclusiveEnd, null, [value]),
                _ => new(DbRangeOptions.Default, null, [value])
            };
            lookup!(ordinal, range);
        }
        if (!deferred && ordinal >= 0 && (token[0] == '-' || HasArithmetic)) priority += ComparisonKinds;
        var operand = Operand(fields, column, plan, out int rhs, lookup != null && op is not ("!=" or "<>") && ordinal >= 0
            ? Capture : null, numericKey && op is not ("!=" or "<>"));
        if (op == "=" && lookup != null && !deferred && ordinal >= 0 && rhs >= 0 &&
            column.Code == fields[rhs].Column.Code && column.Scale == fields[rhs].Column.Scale &&
            column.Precision == fields[rhs].Column.Precision)
        {
            if (fields[ordinal].OuterValue is { } left && fields[rhs].OuterValue == null)
                outerKey = new(rhs, left);
            else if (fields[rhs].OuterValue is { } right && fields[ordinal].OuterValue == null)
                outerKey = new(ordinal, right);
        }
        return row =>
        {
            object value = read(row), right = operand(row);
            if (value is DBNull || right is DBNull) return null;
            // The sign consumes space during conversion but CE compares the
            // digits before the hyphen in these out-of-domain text bounds.
            int cmp = numericText
                ? ((string)value).AsSpan().TrimStart('-').SequenceCompareTo(((string)right).AsSpan().TrimStart('-'))
                : ComparePredicate(value, right, column.Collation, binaryKey && op is not ("!=" or "<>"), column.Code);
            if (numericText && cmp == 0) cmp = ((string)value).Length.CompareTo(((string)right).Length);
            return op switch
            {
                "=" => cmp == 0, "!=" or "<>" => cmp != 0, "<" => cmp < 0,
                ">" => cmp > 0, "<=" => cmp <= 0, _ => cmp >= 0
            };
        };
    }

    // Bind the index once, but read its search value on every enumeration.
    // Only the fallback scan can be shared across different outer rows.
    static IEnumerable<Row> ProbeOuterKey(Sdf db, Heap heap, IndexCursor index, Func<object> read,
        Func<object[], object[]> expand, IEnumerable<Row> fallback)
    {
        var value = read();
        if (value is DBNull) yield break;
        var cursor = index.Match(value);
        if (cursor.SingleLookup)
        {
            foreach (var entry in db.ScanIndex(heap, cursor, false))
                yield return new Row(expand(entry.Values), entry.Index);
        }
        else if (db.SelectRange(heap, cursor) is { } matches)
        {
            foreach (var values in matches.HeapOrder()) yield return new Row(expand(values), -1);
        }
        else foreach (var row in fallback) yield return row;
    }

    DataTable SelectCore(Sdf db, CommandBehavior behavior, bool forResultSet, int depth, Subquery? query,
        bool insertSource, string? derivedAlias, Action<IEnumerable<object[]>>? collect = null, bool bufferDerived = false)
    {
        if (depth > 64) throw Syntax();
        scalarDatabase = db;
        bool pointCandidate = forwardReader && depth == 0 && position == 0 && behavior == CommandBehavior.Default &&
            !forResultSet && query == null && !insertSource && derivedAlias == null && collect == null &&
            command.CommandType == CommandType.Text && command.Range == null && command.EffectiveTransaction == null &&
            (tokens.Count == 8 || tokens.Count == 9 && tokens[8] == ";") &&
            Same(tokens[2], "FROM") && Same(tokens[4], "WHERE") && tokens[6] == "=" && tokens[7][0] is '@' or '?';
        Require("SELECT");
        bool distinct = !Take("ALL") && Take("DISTINCT");
        bool top = Take("TOP");
        int limit = top ? RowCount(CountClause.Top) : int.MaxValue;
        bool withTies = top && Take("WITH");
        if (withTies) Require("TIES");
        var projection = new List<Projection>();
        int beforeProjection = aggregateCount;
        bool previousProjection = readingProjection;
        readingProjection = true;
        try { do projection.Add(ReadProjection()); while (Take(",")); }
        finally { readingProjection = previousProjection; }
        if (position == intoPosition)
        {
            if (!insertSource || depth != 0 || query != null) throw Syntax();
            position += 2;
            intoPosition = -1;
        }
        bool aggregated = aggregateCount != beforeProjection;
        // CE discards ordinary select-list expressions in EXISTS. Aggregate
        // projections still establish a group, including on an empty input.
        if (query?.Existence == true && !aggregated) projection.Clear();
        bool schemaOnly = behavior.HasFlag(CommandBehavior.SchemaOnly);
        bool standalone = !forResultSet && query == null && !insertSource;
        bool readSubquery = readStatement && query is { IsApply: false };
        bool stream = forwardReader && standalone && depth == 0 && !distinct && !aggregated && collect == null &&
            derivedAlias == null && command.EffectiveTransaction == null && projection.All(p => p.Window == null);
        bool slices = false;
        if (stream && projection.Any(p => p.Compute != null))
            stream = slices = projection.Any(p => p.Compute?.Op is "DATALENGTH" or "SUBSTRING" or "ISNULL") &&
                projection.All(p => p.Compute == null || SliceExpression(p.Compute));
        var source = Take("FROM")
            ? From(db, depth, schemaOnly, forResultSet, standalone || readSubquery, aggregated || stream || readSubquery, query)
            : new Source([], [new Row([], 0)], null);
        if (explanation is { Count: 0 }) explanation.Add("CONSTANT ROW");
        int localCount = source.Fields.Length;
        if (rowRequest != null) stream = false;
        bool[]? required = null;
        Func<object[], object[]>? expand = null;
        var lookupHeap = source.Heap;
        if (readSubquery && lookupHeap?.IndexOwner != null)
        {
            var scope = query!.BindFields(source.Fields);
            if (query.Existence)
            {
                var used = required = new bool[localCount];
                for (int i = 0; i < localCount; i++)
                {
                    int slot = i;
                    var field = scope.Fields[i];
                    scope.Fields[i] = field with { OnResolve = () => { used[slot] = true; field.OnResolve?.Invoke(); } };
                }
            }
            expand = scope.Expand;
            source = new(scope.Fields, source.Rows, null);
        }
        else if (query != null)
        {
            source = query.Bind(source);
            lookupHeap = null;
        }
        bool deferred = source.Heap == null && source.Fields.Any(f => f.Deferred);
        var rows = source.Rows;
        IndexCursor? point = null;
        IndexCursor? aggregateRange = null;
        int filterOrdinal = -1;
        KeyRange? filterRange = null;
        NullFilter? nullFilter = null;
        bool exactRange = false;
        int? rangeCount = null;
        Sdf.IndexReader? forwardRange = null;
        var snapshot = stream ? source.Snapshot : null;
        bool sliceFilter = false, sortingSlices = false, reverseSliceScan = false;
        Func<object[], bool>? predicate = null;
        if (Take("WHERE"))
        {
            IndexCursor? selected = null;
            KeyRange? selectedRange = null;
            List<(IndexCursor Cursor, KeyRange Range)>? alternatives = null;
            bool groupedCursor = forResultSet && !schemaOnly && lookupHeap?.Name != null &&
                tokens.Contains("GROUP", StringComparer.OrdinalIgnoreCase);
            List<(int Ordinal, KeyRange Range)>? cursorFilters = null;
            void Lookup(int ordinal, KeyRange range)
            {
                // Preserve the original bound for exact summaries. Competing
                // indexes can change the input order for grouped queries.
                if (filterRange == null)
                {
                    filterOrdinal = ordinal;
                    filterRange = range;
                }
                if (groupedCursor) (cursorFilters ??= []).Add((ordinal, range));
                if (!forResultSet) BindIndex(ordinal, range);
            }
            void BindIndex(int ordinal, KeyRange range)
            {
                if (ordinal >= localCount || lookupHeap is not { IndexOwner: not null } heap) return;
                bool refresh = depth == 0 && !schemaOnly && query == null && !insertSource && explanation == null &&
                    Sdf.FixedStatisticsType(heap.Columns[ordinal].Code);
                if (selected?.SingleLookup == true && (!refresh || !db.MayNeedStatistics(heap))) return;
                if (db.Lookup(heap, ordinal, range, allowRange: true) is not { } cursor)
                {
                    if (refresh && db.MayNeedStatistics(heap)) ScanStatistics(db, heap, ordinal);
                    return;
                }
                if (refresh && cursor.Parts.Length == 1 && db.MayNeedStatistics(heap, cursor))
                    AddStatistics(heap, cursor);
                if (selected?.SingleLookup == true) return;
                if (selected == null || cursor.SingleLookup)
                {
                    selected = cursor;
                    selectedRange = range;
                }
                else (alternatives ??= []).Add((cursor, range));
            }
            Sdf.IndexReader? Narrowest(Heap heap, IndexCursor first)
            {
                var best = db.SelectRange(heap, first);
                if (alternatives != null)
                    foreach (var other in alternatives)
                    {
                        if (best?.RangeCount <= 1) break;
                        var next = db.SelectRange(heap, other.Cursor);
                        if (next != null && (best == null || next.RangeCount < best.RangeCount)) best = next;
                    }
                return best;
            }
            int beforeText = textComparisons;
            var filterFields = source.Fields;
            bool[]? inputs = null, nullChecks = null, sliceInputs = null;
            if (snapshot != null)
            {
                filterFields = (Field[])source.Fields.Clone();
                nullChecks = new bool[localCount];
                sliceInputs = new bool[localCount];
                inputs = TrackColumns(filterFields, localCount, nullChecks, sliceInputs);
            }
            var test = Expression(db, filterFields, depth, null, (query == null || expand != null) && !insertSource ? Lookup : null,
                out nullFilter, out exactRange, out var keySet, out var outerKey, out bool simple, out var companion,
                considerLaterKeys: groupedCursor || !forResultSet && lookupHeap?.IndexOwner != null);
            bool grouping = position < tokens.Count && Same(tokens[position], "GROUP");
            if (grouping && cursorFilters is { Count: > 1 } && lookupHeap?.Name is { } cursorTable)
            {
                // Result sets retain the original rows for navigation. Use a
                // separate index-only view solely to choose the group order.
                lookupHeap = db.Table(cursorTable, false, indexOnly: true);
                foreach (var filter in cursorFilters) BindIndex(filter.Ordinal, filter.Range);
            }
            if (snapshot != null)
            {
                // A pair of constant integer bounds needs only one field read.
                // Preserve SQL NULL and avoid adjusting endpoints at type limits.
                if (exactRange && filterRange is { Start: [int low], End: [int high] } bounds &&
                    filterOrdinal < localCount && filterFields[filterOrdinal].Column.Code == CeType.Int)
                {
                    int ordinal = filterOrdinal;
                    bool openLow = (bounds.Options & DbRangeOptions.ExclusiveStart) != 0;
                    bool openHigh = (bounds.Options & DbRangeOptions.ExclusiveEnd) != 0;
                    test = row => row[ordinal] is int value
                        ? (openLow ? value > low : value >= low) && (openHigh ? value < high : value <= high)
                        : null;
                }
                snapshot.Inputs = Enumerable.Range(0, localCount).Where(i => inputs![i]).ToArray();
                snapshot.Slices = Enumerable.Range(0, localCount).Where(i => sliceInputs![i] && !inputs![i]).ToArray();
                sliceFilter = sliceInputs!.Contains(true);
                snapshot.NullChecks = Enumerable.Range(0, localCount)
                    .Where(i => nullChecks![i] && !inputs![i] && !sliceInputs![i]).ToArray();
            }
            // Only a complete WHERE ending the EXISTS can skip the heap.
            // Grouping, paging and residual tests must still consume rows.
            if (query is { Existence: true } && expand != null && lookupHeap is { } probeHeap &&
                !aggregated && !top && !deferred && position < tokens.Count && tokens[position] == ")")
            {
                Sdf.RecordTest Residual()
                {
                    var ordinals = Enumerable.Range(0, localCount).Where(i => required![i]).ToArray();
                    var local = new object[localCount];
                    object[] values = local;
                    return (record, first) =>
                    {
                        if (first) values = expand(local);
                        probeHeap.DecodePredicate(record, ordinals, values);
                        return test(values) == true;
                    };
                }
                var probe = outerKey != null && (outerKey.Exact || simple) && selected?.SingleLookup != true &&
                    outerKey.Ordinal < localCount
                    ? db.Lookup(probeHeap, outerKey.Ordinal, new(DbRangeOptions.Match, [DBNull.Value], null), allowRange: true)
                    : null;
                // Prefer a single record to a scan of a composite index. Two
                // equalities can still seek the complete key without a heap read.
                if (companion is { } extra && extra.Key < localCount && filterRange != null && filterOrdinal < localCount &&
                    (selected?.SingleLookup != true && probe?.SingleLookup != true ||
                     filterRange.Options == DbRangeOptions.Match && extra.Range.Options == DbRangeOptions.Match))
                {
                    if (outerKey != null && outerKey.Ordinal < localCount)
                        query.IndexExists = db.CompositeExists(probeHeap, extra.Key, extra.Range, outerKey.Ordinal, null, outerKey.Read);
                    else if (outerKey == null)
                        query.IndexExists = db.CompositeExists(probeHeap, filterOrdinal, filterRange, extra.Key, extra.Range, null);
                }
                if (query.IndexExists != null) return new DataTable();
                if (outerKey != null && probe != null)
                    query.IndexExists = db.ExistenceProbe(probeHeap, probe, outerKey.Read, outerKey.Exact ? null : Residual());
                else if (selected != null && (exactRange || simple && alternatives == null))
                    query.IndexExists = db.ExistenceProbe(probeHeap, selected, null, exactRange ? null : Residual());
                if (query.IndexExists != null) return new DataTable();
            }
            if (!forResultSet && keySet != null && keySet.Ordinal < localCount && lookupHeap is { } table &&
                db.SelectKeys(table, keySet.Ordinal, keySet.Values, keySet.FromQuery, snapshot) is { } hits)
            {
                if (explanation != null) explanation[^1] = "SEARCH " + table.Name + " USING INDEX KEY SET";
                rangeCount = hits.Count;
                rows = hits.Values.Select(values => new Row(values, -1));
            }
            else if (selected is { } cursor && lookupHeap is { } heap &&
                (!forResultSet || alternatives != null && !cursor.SingleLookup))
            {
                if (cursor.SingleLookup)
                {
                    if (explanation != null) explanation[^1] = $"SEARCH {heap.Name} USING INDEX {cursor.Name} (POINT)";
                    point = cursor;
                    if (snapshot != null) rangeCount = 1;
                    rows = db.ScanIndex(heap, cursor, false, snapshot).Select(entry => new Row(entry.Values, entry.Index));
                }
                else if (alternatives != null && (standalone || forResultSet) && !schemaOnly && grouping)
                {
                    // GROUP BY must bind its ordering before consuming rows.
                    // Even a wide bound can decide which index order CE uses.
                    var best = new Sdf.IndexReader(db, heap, cursor, false, null);
                    filterOrdinal = cursor.Parts[0].Ordinal;
                    filterRange = selectedRange;
                    foreach (var other in alternatives)
                    {
                        var next = new Sdf.IndexReader(db, heap, other.Cursor, false, null);
                        if (next.RangeCount < best.RangeCount)
                        {
                            best = next;
                            filterOrdinal = other.Cursor.Parts[0].Ordinal;
                            filterRange = other.Range;
                        }
                        else if (next.RangeCount == best.RangeCount)
                        {
                            // Equally selective bounds leave the grouping index in control.
                            filterOrdinal = -1;
                            filterRange = null;
                        }
                    }
                    if (!forResultSet && best.RangeCount <= Math.Max(1024, db.RowCount(heap) / 4))
                        rows = best.HeapOrder().Select(values => new Row(values, -1));
                }
                else if (aggregated)
                {
                    explanation?.Add("AGGREGATE RANGE CANDIDATE " + cursor.Name);
                    if (exactRange) aggregateRange = cursor;
                    // A scalar range summary can avoid building the row reader entirely.
                    rows = RangeRows(rows, heap, cursor);
                }
                else if (Narrowest(heap, cursor) is { } matches)
                {
                    if (explanation != null) explanation[^1] = $"SEARCH {heap.Name} USING INDEX {matches.IndexName} (RANGE)";
                    rangeCount = matches.RangeCount;
                    if (snapshot != null && exactRange && alternatives == null)
                        forwardRange = matches;
                    rows = matches.HeapOrder(projection: snapshot).Select(values => new Row(values, -1));
                }
            }
            IEnumerable<Row> RangeRows(IEnumerable<Row> scan, Heap heap, IndexCursor cursor)
            {
                if (Narrowest(heap, cursor) is { } matches)
                {
                    foreach (var values in matches.HeapOrder()) yield return new Row(values, -1);
                }
                else foreach (var row in scan) yield return row;
            }
            deferred |= beforeText != textComparisons;
            predicate = row => test(row) == true;
            if (expand != null)
            {
                rows = query!.BindCandidates(rows, expand);
                if (outerKey != null && outerKey.Ordinal < localCount && lookupHeap is { } inner &&
                    selected?.SingleLookup != true && keySet == null && !deferred &&
                    db.Lookup(inner, outerKey.Ordinal, new(DbRangeOptions.Match, [DBNull.Value], null), allowRange: true) is { } index)
                    rows = ProbeOuterKey(db, inner, index, outerKey.Read, expand, rows);
            }
            rows = deferred ? FilterDerived(rows, predicate) :
                rows.Where(row => snapshot?.Filter != null || predicate(row.Values));
        }
        else if (expand != null) rows = query!.BindCandidates(rows, expand);
        var result = new DataTable();
        if (command.CommandType == CommandType.TableDirect && !string.IsNullOrEmpty(command.IndexName))
        {
            var cursor = db.OpenIndex(source.Heap!, command.IndexName, command.Range);
            result.ExtendedProperties["Index"] = cursor;
            rows = db.ScanIndex(source.Heap!, cursor, forResultSet).Select(entry => new Row(entry.Values, entry.Index, entry.Key, entry.Record));
        }
        else if (command.Range != null) throw IndexCursor.MissingIndex();
        var indices = new List<int>();
        var computed = new Dictionary<int, Func<object[], object>>();
        Func<object[], object> Reader(int index) => index < 0 ? computed[index] : row => row[index];
        GroupPlan? plan = null;
        int unnamed = 0;
        var aliases = new HashSet<string>(AliasComparer);
        void Add(int index, Column c, string? alias)
        {
            string label = alias ?? c.Name;
            if (derivedAlias != null)
            {
                if (label.Length == 0)
                    throw new SqlCeException(new SqlCeError(25632, -2147467259,
                        "Column names must be specified for constants, expressions or aggregate functions when they occur in a FROM sub query.",
                        ["", "", ""]));
                if (result.Columns.Contains(label))
                {
                    if (alias != null)
                        throw new SqlCeException(new SqlCeError(25523, -2147217900,
                            $"The column aliases must be unique. [ Name of duplicate alias = {label} ]", [label, "", ""]));
                    throw new SqlCeException(new SqlCeError(25633, -2147217900,
                        $"Column name was specified multiple times for a sub query. [ Name of column = {label}, Alias of sub query = {derivedAlias} ]",
                        [label, derivedAlias, ""]));
                }
            }
            if (alias != null && !aliases.Add(alias.TrimEnd(' ')))
                throw new SqlCeException(new SqlCeError(25523, -2147217900,
                    $"The column aliases must be unique. [ Name of duplicate alias = {label} ]", [label, "", ""]));
            // DataTable requires unique keys. CE returns repeated field names
            // by ordinal and resolves a name to its first occurrence.
            string display = label.Length == 0 ? "Column" + (++unnamed).ToString(CultureInfo.InvariantCulture) : label;
            bool repeated = result.Columns.Contains(display);
            var column = result.Columns.Add(repeated ? $"\0{indices.Count}" : display, c.ResultType);
            if (repeated) column.Caption = display;
            if (source.Derived != null && plan == null && index >= 0 && index < localCount)
            {
                var origin = source.Derived.Columns[index].ExtendedProperties;
                column.ExtendedProperties["Column"] = origin["Column"];
                if (origin["Expression"] is true) column.ExtendedProperties["Expression"] = true;
            }
            else column.ExtendedProperties["Column"] = c;
            if (index >= 0 && (plan?.Keys ?? source.Fields)[index].Origin is { } originInfo)
                column.ExtendedProperties["Origin"] = originInfo;
            if (collect != null && label.Length == 0) column.ExtendedProperties["Unnamed"] = true;
            indices.Add(index);
        }
        var keys = new List<GroupKey>();
        if (Take("GROUP"))
        {
            Require("BY");
            do keys.Add(ReadGroupKey(source.Fields)); while (Take(","));
        }
        // Unfiltered plans can use every index covering the bound inputs.
        // COUNT(*) has no input column, so several indexes may qualify.
        var coverage = depth == 0 && standalone && !schemaOnly && explanation == null &&
            collect == null && command.CommandType == CommandType.Text &&
            predicate == null && keys.Count == 0 && source.Heap is { } baseHeap && db.MayNeedStatistics(baseHeap)
            ? TrackColumns(source.Fields, localCount) : null;
        var aggregateInputs = keys.Count > 0 && aggregated && source.Heap != null
            ? TrackColumns(source.Fields, localCount) : null;
        plan = keys.Count > 0 || aggregated ? new GroupPlan(source.Fields, keys.ToArray(), db.Collation) : null;
        var windows = new List<WindowPlan>();
        var scalarFields = source.Fields;
        bool[]? scalarInputs = null;
        if (slices && snapshot != null && plan == null)
        {
            scalarFields = (Field[])source.Fields.Clone();
            scalarInputs = TrackColumns(scalarFields, localCount);
        }
        foreach (var (item, alias, compute, window) in projection)
        {
            if (window != null)
            {
                var bound = BindWindow(window, plan?.Keys ?? source.Fields, plan);
                int offsetInWindow = windows.Count;
                windows.Add(bound);
                int slot = -1 - computed.Count;
                computed.Add(slot, row => row[row.Length - windows.Count + offsetInWindow]);
                Add(slot, bound.Type, alias);
                result.Columns[indices.Count - 1].ExtendedProperties["Expression"] = true;
            }
            else if (compute != null)
            {
                var bound = BindScalar(compute, plan?.Keys ?? scalarFields, plan);
                int slot = -1 - computed.Count;
                computed.Add(slot, bound.Read);
                Add(slot, bound.Column, alias);
                result.Columns[indices.Count - 1].ExtendedProperties["Expression"] = true;
            }
            else if (plan != null)
            {
                int index = plan.Key(item);
                Add(index, plan.Keys[index].Column, alias);
            }
            else if (item.Name != "*")
            {
                int index = Resolve(source.Fields, item);
                Add(index, source.Fields[index].Column, alias);
            }
            else
            {
                int before = indices.Count;
                for (int i = 0; i < localCount; i++)
                    if (item.Source == null || Same(item.Source, source.Fields[i].Source))
                    {
                        source.Fields[i].OnResolve?.Invoke();
                        Add(i, source.Fields[i].Column, null);
                    }
                if (before == indices.Count) throw InvalidColumn(item);
            }
        }
        // RepeatableRead retains the rows fetched from a plain forward
        // scan. An unfiltered COUNT consumes its input on the first fetch.
        if (forwardReader && standalone && depth == 0 && !schemaOnly && !distinct && predicate == null &&
            command.CommandType == CommandType.Text && command.EffectiveTransaction?.IsolationLevel == IsolationLevel.RepeatableRead &&
            source.Heap is { Name: { } lockedTable } locked && (plan == null || plan.CountsRows))
        {
            int threshold = command.ExecutionConnection.ScanThreshold;
            if (plan != null && db.HasPrimaryIndex(lockedTable)) threshold--;
            if (db.RowCount(locked) >= threshold)
                result.ExtendedProperties["ScanLock"] = (lockedTable, plan == null ? threshold : 1);
        }
        bool externalReader = (forwardReader || forResultSet) && depth == 0 && !insertSource && query == null && collect == null;
        bool recoverAggregate = externalReader && forwardReader &&
            plan is { CanResume: true, GroupSize: 0 } && !distinct && windows.Count == 0;
        bool groupedReader = externalReader && plan is { CanResume: true, GroupSize: > 0 } &&
            !distinct && windows.Count == 0;
        bool groupOrder = groupedReader && !withTies;
        if (deferred && !recoverAggregate && (plan != null || windows.Count != 0 || query != null || collect != null))
            rows = rows.Select(RequireRow);
        if (plan != null)
        {
            var wholeTable = (predicate == null || nullFilter != null && plan.GroupSize == 0) && command.CommandType == CommandType.Text &&
                query == null && !insertSource && !forResultSet ? source.Heap : null;
            if (!schemaOnly) plan.BindGroupIndex(db, source.Heap, aggregateInputs, filterOrdinal, filterRange, predicate != null);
            if (!schemaOnly && plan.GroupSize > 0 && standalone && command.CommandType == CommandType.Text &&
                source.Heap is { IndexOwner: not null } groupHeap && (predicate == null || aggregateRange != null))
                plan.GroupScan = (groupHeap, aggregateRange);
            if (exactRange && plan.GroupSize == 0 && !forResultSet && command.CommandType == CommandType.Text &&
                source.Heap is { IndexOwner: not null } indexedSource && filterRange != null)
                plan.Range = (indexedSource, filterOrdinal, filterRange);
            rows = plan.Evaluate(rows, db, wholeTable, command.ExecutionConnection.WorkSpace(db), recoverAggregate, nullFilter);
            if (Take("HAVING"))
            {
                plan.Clause = GroupClause.Having;
                var having = Expression(db, plan.Keys, depth, plan);
                rows = rows.Where(row => (recoverAggregate || groupedReader) && row.Values is [SqlCeException] || having(row.Values) == true);
            }
            plan.Clause = GroupClause.Order;
            source = new(plan.Keys, rows, null);
            if (forResultSet) result.ExtendedProperties["CursorShape"] = CursorShape.Aggregate;
        }
        else if (Take("HAVING"))
            throw new SqlCeException(new SqlCeError(25524, -2147217900,
                "A HAVING clause must have a GROUP BY clause (implicit or explicit).", ["", "", ""]));
        if (windows.Count != 0 || position < tokens.Count && Same(tokens[position], "WINDOW"))
            ResolveWindows(windows, source.Fields, plan);
        if (windows.Count != 0)
        {
            rows = EvaluateWindows(rows, windows, db.Collation);
            // Ranking is a property of the complete row set. It cannot be
            // recomputed from one bookmark after an updatable cursor edit.
            source = new(source.Fields, rows, null);
            if (forResultSet) result.ExtendedProperties["CursorShape"] = CursorShape.Aggregate;
        }
        bool ordered = collect == null && Take("ORDER");
        if (withTies && (!ordered || rowRequest != null)) throw Syntax();
        TieOrder? ties = withTies ? new() : null;
        int[] sortColumns = [];
        if (ordered)
        {
            if (deferred) rows = rows.Select(RequireRow);
            Require("BY");
            int orderPosition = 0;
            bool descending = false;
            var orderFields = new List<int>();
            var sortFields = source.Fields;
            bool[]? sortInputs = null, sortSlices = null;
            if (snapshot != null && plan == null)
            {
                sortFields = (Field[])source.Fields.Clone();
                sortSlices = new bool[localCount];
                sortInputs = TrackColumns(sortFields, localCount, slices: sortSlices);
            }
            WorkTable? work = null;
            int[] stored = [];
            IOrderedEnumerable<Row>? sorted = null;
            IEnumerable<Row>? numericOrder = null;
            do
            {
                orderPosition++;
                if (position < tokens.Count && tokens[position].All(char.IsDigit) && !HasArithmetic)
                    throw new SqlCeException(new SqlCeError(25547, -2147217900,
                        "ORDER BY <column number> not supported.", ["", "", ""]));
                Func<object[], object> read;
                int ordinal = -1;
                if (IsScalar)
                {
                    int before = aggregateCount;
                    var order = ReadScalar();
                    if (aggregateCount != before)
                        throw new SqlCeException(new SqlCeError(25520, -2147217900,
                            "Expressions in the ORDER BY list cannot contain aggregate functions.", ["", "", ""]));
                    if (order.IsConstant)
                    {
                        var error = new SqlCeError(25637, -2147217900,
                            $"A constant expression was encountered in the ORDER BY list. [ {orderPosition},Position =  ]",
                            ["", "", ""]);
                        error.NumericErrorParameters[0] = orderPosition;
                        throw new SqlCeException(error);
                    }
                    var bound = BindScalar(order, sortFields, plan);
                    CheckSortType(bound.Column);
                    read = bound.Read;
                }
                else
                {
                    var item = ReadReference();
                    int alias = item.Source == null ? result.Columns.IndexOf(item.Name) : -1;
                    ordinal = alias < 0 ? plan?.Key(item) ?? Resolve(source.Fields, item) : indices[alias];
                    CheckSortType(ordinal >= 0 ? source.Fields[ordinal].Column :
                        (Column)result.Columns[alias].ExtendedProperties["Column"]!);
                    read = deferred && ordinal >= 0 ? FieldReader(source.Fields, ordinal) : Reader(ordinal);
                }
                bool desc = Take("DESC");
                descending = desc;
                if (!desc) Take("ASC");
                if (groupOrder && !plan!.MatchesOrder(orderPosition - 1, ordinal, desc))
                    groupOrder = false;
                TextSort collation = db.Collation;
                var comparer = Comparer<object>.Create((a, b) => desc ? Compare(b, a, collation) : Compare(a, b, collation));
                orderFields.Add(ordinal);
                object FirstKey(Row row)
                {
                    var value = read(row.Values);
                    if (work != null)
                    {
                        long bytes = WorkTable.Width(value);
                        foreach (int i in stored) bytes += WorkTable.Width(row.Values[i]);
                        work.Add(bytes, 1 + stored.Length);
                    }
                    return value;
                }
                if (ties != null) ties.Add(orderPosition == 1 ? FirstKey : r => read(r.Values), comparer);
                else sorted = sorted == null ? rows.OrderBy(FirstKey, comparer)
                    : sorted.ThenBy(r => read(r.Values), comparer);
                if (orderPosition == 1 && ordinal >= 0 && snapshot != null && !deferred && plan == null &&
                    !top && !sliceFilter && source.Fields[ordinal].Column.Code is CeType.Int or CeType.BigInt &&
                    (position == tokens.Count || tokens[position] != ","))
                    numericOrder = OrderIntegers(rows, FirstKey, ordinal, desc);
            } while (Take(","));
            if (sortInputs != null)
            {
                // Materialize expression inputs only after filtering. Direct
                // sort keys and slices can use the regular projected slots.
                snapshot!.SortInputs = Enumerable.Range(0, localCount)
                    .Where(i => sortInputs[i]).Except(snapshot.Inputs).ToArray();
                sortColumns = orderFields.Where(i => i >= 0)
                    .Concat(Enumerable.Range(0, localCount).Where(i => sortSlices![i])).Except(snapshot.Slices).ToArray();
            }
            if (orderFields.Count == 1 && orderFields[0] >= 0 && source.Heap?.Name is { } name &&
                db.LeadingDirection(name, source.Heap.Columns, orderFields[0]) is bool indexDescending)
                reverseSliceScan = sliceFilter && descending != indexDescending;
            else
            {
                work = new WorkTable(command.ExecutionConnection.WorkSpace(db));
                stored = indices.Concat(orderFields).Where(i => i >= 0 && i != orderFields[0]).Distinct().ToArray();
                sortingSlices = sliceFilter || sortSlices?.Contains(true) == true;
            }
            if (!groupOrder && sorted != null)
                rows = stream && !deferred && plan == null && source.Heap != null && top && limit == 1 &&
                    orderPosition == 1 && orderFields[0] >= 0 ? FirstOrdered(sorted) : numericOrder ?? sorted;
        }
        if (groupOrder) plan!.RecoverGroups = true;
        int offset = 0;
        if (collect == null)
            (offset, limit) = ReadPaging(ordered, top, limit, query != null || derivedAlias != null,
                query?.Existence == true && distinct && projection.Count == 0);
        if (rowRequest != null)
        {
            if (!standalone || depth != 0 || !forwardReader || schemaOnly || distinct || plan != null ||
                offset != 0 || windows.Count != 0 || computed.Count != 0 || source.Heap?.Name == null ||
                position != tokens.Count && !(position == tokens.Count - 1 && tokens[position] == ";"))
                throw Syntax();
            if (behavior.HasFlag(CommandBehavior.SingleRow)) limit = Math.Min(1, limit);
            rows = ClaimRows(db, source.Heap, rows, limit);
        }
        if (source.Heap != null) result.TableName = source.Heap.Name;
        else if (source.Derived != null) result.TableName = source.Derived.TableName;
        if (behavior.HasFlag(CommandBehavior.KeyInfo)) db.DescribeKeys(result, source.Heap);
        if (explanation != null)
        {
            if (predicate != null) explanation.Add("FILTER");
            if (plan != null) explanation.Add(plan.GroupSize > 0 ? "GROUP BY" : "AGGREGATE");
            if (windows.Count > 0) explanation.Add("WINDOW");
            if (distinct) explanation.Add("DISTINCT");
            if (ordered) explanation.Add("ORDER BY");
            if (top || limit != int.MaxValue) explanation.Add(withTies ? "TOP WITH TIES" : "LIMIT");
            explanation.Add("PROJECT " + result.Columns.Count);
        }
        if (schemaOnly) return result;
        if (coverage != null && windows.Count == 0 && lookupHeap != null)
            foreach (var cursor in db.CoveringStatistics(lookupHeap, coverage))
                AddStatistics(lookupHeap, cursor);
        // A table-direct command always projects the complete base row.
        if (!forResultSet && source.Heap is { } indexed &&
            result.ExtendedProperties["Index"] is IndexCursor indexCursor)
        {
            if (indexed.IndexOwner == null)
            {
                // Build persisted keys on the private transaction image only.
                db.FlushInserts();
                indexed = db.Table(indexed.Name!, false, indexOnly: true);
            }
            result.ExtendedProperties["IndexReader"] = new Sdf.IndexReader(db, indexed, indexCursor,
                behavior.HasFlag(CommandBehavior.SingleRow), command.EffectiveTransaction);
            return result;
        }
        if (stream && !slices && offset == 0 && !ordered && predicate == null && source.Heap is { IndexOwner: not null } scan)
        {
            if (behavior.HasFlag(CommandBehavior.SingleRow)) limit = Math.Min(1, limit);
            result.ExtendedProperties["HeapReader"] = new Sdf.HeapReader(db, scan, indices.ToArray(), limit);
            return result;
        }
        if (forwardRange != null && !slices && !ordered && offset == 0 && plan == null &&
            command.CommandType == CommandType.Text && filterOrdinal >= 0 && filterOrdinal < localCount &&
            source.Fields[filterOrdinal].Column.Code is CeType.Int or CeType.BigInt &&
            filterRange is { Options: not DbRangeOptions.Match, Start: null or [int or long], End: null or [int or long] })
        {
            long low = filterRange.Start == null ? long.MinValue : Convert.ToInt64(filterRange.Start[0]);
            long high = filterRange.End == null ? long.MaxValue : Convert.ToInt64(filterRange.End[0]);
            int[] outputs = indices.ToArray();
            if (behavior == CommandBehavior.Default && !top && limit == int.MaxValue &&
                position == tokens.Count && source.Heap is { } rangeHeap)
                RememberRange(db, rangeHeap, filterOrdinal, outputs, result, filterRange.Options);
            snapshot!.Forward = new(filterOrdinal, low, high, filterRange.Options, outputs);
            if (behavior.HasFlag(CommandBehavior.SingleRow)) limit = Math.Min(1, limit);
            var matches = forwardRange.HeapOrder(projection: snapshot);
            result.ExtendedProperties["ForwardRange"] = (limit == int.MaxValue ? matches : matches.Take(limit)).GetEnumerator();
            return result;
        }
        var readers = indices.Select(Reader).ToArray();
        if (deferred && (collect != null || query != null || withTies && distinct))
            for (int i = 0; i < indices.Count; i++)
                if (indices[i] >= 0) readers[i] = FieldReader(source.Fields, indices[i]);
        var distinctWork = distinct && !(indices.Count == 1 && indices[0] >= 0 &&
            source.Heap?.Name is { } distinctTable && db.LeadingKey(distinctTable, source.Heap.Columns, indices[0]))
            ? new WorkTable(command.ExecutionConnection.WorkSpace(db)) : null;
        if (ties != null)
        {
            rows = ties.Take(rows, limit, distinct ? readers : null, distinctWork, db.Collation);
            limit = int.MaxValue;
            if (distinct)
            {
                // Ties are counted after duplicate removal. The iterator has
                // already projected each distinct row in select-list order.
                readers = Enumerable.Range(0, readers.Length).Select(i => (Func<object[], object>)(row => row[i])).ToArray();
                distinctWork = null;
            }
        }
        if (collect != null)
        {
            var projected = rows.Select(row => readers.Select(read => read(row.Values)).ToArray());
            if (distinctWork != null) projected = projected.Select(distinctWork.Track);
            if (distinct) projected = projected.Distinct(new ValueComparer(db.Collation));
            collect(projected.Take(limit));
            return result;
        }
        if (query?.Existence == true)
        {
            query.Choices = rows.Skip(offset).Take(limit).Select(row => (object)row.Values);
            return result;
        }
        if (query != null)
        {
            if (!query.IsApply && indices.Count != 1) throw Syntax();
            if (!query.IsApply && !distinct)
            {
                var read = readers[0];
                query.Choices = rows.Select(row => read(row.Values)).Skip(offset).Take(limit);
                return result;
            }
            var projected = rows.Select(row => readers.Select(read => read(row.Values)).ToArray());
            if (distinctWork != null) projected = projected.Select(distinctWork.Track);
            if (distinct && !withTies) projected = projected.Distinct(new ValueComparer(db.Collation));
            projected = projected.Skip(offset).Take(limit);
            query.Choices = query.IsApply ? projected : projected.Select(values => values[0]);
            return result;
        }
        RowBinding? binding = null;
        if (forResultSet && distinct && source.Heap != null)
            result.ExtendedProperties["CursorShape"] = CursorShape.Distinct;
        else if (forResultSet && plan == null && (source.IsSchema || computed.Count == indices.Count))
            result.ExtendedProperties["CursorShape"] = CursorShape.Schema;
        if (forResultSet && computed.Count < indices.Count && source.Heap != null &&
            (!distinct || computed.Count == 0 && db.ProjectsUniqueIndex(source.Heap, indices)))
        {
            binding = new(indices.ToArray(), source.Heap.Columns, db.Bookmarks(result.TableName).Generation);
            if (computed.Count != 0) binding.Readers = readers;
            binding.Revision = db.Revision;
            if (!ordered && !distinct && offset == 0 && limit == int.MaxValue)
                binding.Scan = predicate ?? (_ => true);
            result.ExtendedProperties["Binding"] = binding;
        }
        // Preserve the inner row bookmark through outer filtering and sorting.
        // The write ordinals address the base table, while computed columns
        // read the projected values of their immediate input.
        RowBinding? input = null;
        if (forResultSet && source.Derived is { } derived && plan == null)
        {
            if (distinct) result.ExtendedProperties["CursorShape"] = CursorShape.Distinct;
            else if (derived.ExtendedProperties["CursorShape"] is CursorShape shape)
                result.ExtendedProperties["CursorShape"] = shape;
            else if (derived.ExtendedProperties["Binding"] is RowBinding inner)
            {
                var ordinals = indices.Select(i => i < 0 ? -1 : inner.Ordinals[i]).ToArray();
                if (ordinals.All(i => i < 0)) result.ExtendedProperties["CursorShape"] = CursorShape.Schema;
                else
                {
                    input = inner;
                    binding = new(ordinals, inner.Columns, db.Bookmarks(result.TableName).Generation)
                        { Revision = db.Revision };
                    if (ordinals.Any(i => i < 0))
                    {
                        binding.Input = inner;
                        binding.Readers = readers;
                    }
                    if (!ordered && offset == 0 && limit == int.MaxValue && inner.Scan != null)
                        binding.Scan = row => inner.Scan(row) && (predicate == null || predicate(inner.Project(row)));
                    result.ExtendedProperties["Binding"] = binding;
                }
            }
        }
        if (behavior.HasFlag(CommandBehavior.SingleRow)) limit = Math.Min(1, limit);
        var seen = distinct && !withTies ? new HashSet<object[]>(new ValueComparer(db.Collation)) : null;
        if (limit == 0) return result;
        if (deferred || recoverAggregate || groupedReader)
        {
            bool buffer = groupOrder || (bufferDerived || externalReader) && !ordered && !distinct && (plan == null || recoverAggregate) && windows.Count == 0;
            ProjectDerived(result, rows, readers, buffer, derivedAlias, forResultSet, externalReader, groupOrder, seen,
                distinctWork, offset, limit);
            return result;
        }
        // Evaluate filters before parameters or the connection can change.
        // Even a wide scan can keep external values as page references.
        // Bound initial capacity since a predicate can reject most candidates.
        List<object[]>? batch = null;
        Dictionary<object[], SqlCeException>? failedRows = null;
        if (stream && (slices || snapshot != null || !ordered && rangeCount is <= 4096) && plan == null)
        {
            if (snapshot != null)
            {
                IEnumerable<int> outputs = indices;
                if (scalarInputs != null)
                    outputs = indices.Where(i => i >= 0).Concat(Enumerable.Range(0, localCount).Where(i => scalarInputs[i]));
                if (snapshot.Slices.Length != 0) outputs = outputs.Except(snapshot.Slices);
                snapshot.Outputs = ordered
                    ? outputs.Concat(sortColumns).Except(snapshot.Inputs).Except(snapshot.SortInputs).ToArray()
                    : outputs.Except(snapshot.Inputs).ToArray();
                snapshot.Filter = predicate;
                if (sortingSlices) rows = ReadSortedSlices(rows);
                else if (sliceFilter)
                {
                    // An index-ordered reader can advance past a bad record.
                    // Keep the sort key so the failure appears at its row.
                    snapshot.Filter = values =>
                    {
                        try { return predicate!(values); }
                        catch (SqlCeException error) when (SliceError(error))
                        {
                            (failedRows ??= []).Add(values, error);
                            return true;
                        }
                    };
                }
            }
            int capacity = Math.Min(4096, Math.Min(rangeCount ?? 0, limit));
            result.ExtendedProperties["RangeRows"] = batch = new List<object[]>(capacity);
        }
        bool identity = true;
        for (int i = 0; i < indices.Count; i++)
            if (indices[i] != i) { identity = false; break; }
        object[]? projectionBuffer = null;
        foreach (var row in rows)
        {
            var values = row.Values;
            if (batch != null && sortingSlices && values is [RepeatedReadError])
            {
                batch.Add(values);
                break;
            }
            if (failedRows != null && failedRows.TryGetValue(values, out var failure))
            {
                // A failed initial seek to the end of an index is retried
                // until a row has established the reverse cursor position.
                if (reverseSliceScan)
                {
                    batch!.Add([new RepeatedReadError(failure)]);
                    break;
                }
                batch!.Add([failure]);
                continue;
            }
            reverseSliceScan = false;
            if (!identity || values.Length != readers.Length || seen != null)
            {
                values = projectionBuffer ??= new object[readers.Length];
                for (int i = 0; i < readers.Length; i++)
                {
                    values[i] = slices && batch != null && indices[i] < 0
                        ? ReadSlice(readers[i], row.Values) : readers[i](row.Values);
                }
                // Only DataTable copies the projected fields on insertion.
                if (seen != null || batch != null) projectionBuffer = null;
            }
            distinctWork?.Track(values);
            if (seen != null && !seen.Add(values)) continue;
            if (offset > 0) { offset--; continue; }
            if (batch != null)
            {
                batch.Add(values);
                if (batch.Count == limit) break;
                continue;
            }
            binding?.Rows.Add(input != null ? input.Rows[row.Index] :
                new SourceRow(db.Bookmarks(result.TableName).Id(row.Index), row.Record ?? source.Heap!.Rows[row.Index]));
            var added = result.Rows.Add(values);
            if (row.IndexKey != null) ((IndexCursor)result.ExtendedProperties["Index"]!).Remember(added, row.IndexKey);
            if (result.Rows.Count == limit) break;
        }
        if (pointCandidate && point != null && indices.Count == 1 && indices[0] >= 0 &&
            source.Heap is { IndexOwner: not null } pointHeap &&
            result.Columns[0].ExtendedProperties["Origin"] is ColumnOrigin origin)
            PointSelects.AddOrUpdate(db, new(tokens, db.Revision, pointHeap, point.Name, point.Parts, origin.Ordinal));
        return result;
    }

    // Only these expressions can consume external field references directly.
    static bool SliceExpression(Scalar scalar) => scalar.Field != null || scalar.IsConstant ||
        scalar.Op is "DATALENGTH" or "SUBSTRING" or "ISNULL" && scalar.Arguments.All(SliceExpression);

    static bool SliceError(SqlCeException error) =>
        error.HResult == -2147217900 && error.NativeError is 25901 or 25922;

    // A work-table sort consumes the input before returning its first row.
    // Failure during that step is repeated on subsequent Read calls.
    static IEnumerable<Row> ReadSortedSlices(IEnumerable<Row> source)
    {
        using var rows = source.GetEnumerator();
        bool more;
        SqlCeException? failure = null;
        try { more = rows.MoveNext(); }
        catch (SqlCeException e) when (SliceError(e)) { failure = e; more = false; }
        if (failure != null) yield return new Row([new RepeatedReadError(failure)], -1);
        while (more)
        {
            yield return rows.Current;
            more = rows.MoveNext();
        }
    }

    static object ReadSlice(Func<object[], object> read, object[] row)
    {
        try { return read(row); }
        catch (SqlCeException e) when (e.NativeError is 25901 or 25922)
        {
            // CE allows callers to read siblings and advance past a failed field.
            return new FailedProjection(e);
        }
    }

    // Forward snapshots only need the values, not the bookmark and record.
    // Keep ties stable. Reverse only when the entire input is strictly ordered.
    static IEnumerable<Row> OrderIntegers(IEnumerable<Row> source, Func<Row, object> firstKey, int ordinal, bool desc)
    {
        static long? Key(object value) => value is DBNull ? null : value is int i ? i : (long)value;
        var buffer = new List<object[]>();
        bool ordered = true, reversed = true;
        long? previous = null;
        foreach (var row in source)
        {
            long? current = Key(firstKey(row));
            if (buffer.Count != 0 && (ordered || reversed))
            {
                int order = Nullable.Compare(previous, current);
                if (desc) order = -order;
                ordered &= order <= 0;
                reversed &= order > 0;
            }
            buffer.Add(row.Values);
            previous = current;
        }
        if (reversed) buffer.Reverse();
        IEnumerable<object[]> result = ordered || reversed ? buffer :
            desc ? buffer.OrderByDescending(row => Key(row[ordinal])) : buffer.OrderBy(row => Key(row[ordinal]));
        foreach (var values in result) yield return new Row(values, -1);
    }

    // On a single key, LINQ can find the stable first row in one pass.
    // Defer enumeration until the snapshot projection and filter are bound.
    static IEnumerable<Row> FirstOrdered(IOrderedEnumerable<Row> ordered)
    {
        var first = ordered.FirstOrDefault();
        if (first.Values != null) yield return first;
    }

    static void CheckSortType(Column column)
    {
        if (column.Long)
            throw new SqlCeException(new SqlCeError(25534, -2147467259,
                "Large objects (ntext and image) cannot be used in ORDER BY clauses.", ["", "", ""]));
    }

    sealed class ValueComparer(TextSort collation) : IEqualityComparer<object[]>
    {
        public bool Equals(object[]? a, object[]? b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (Compare(a[i], b[i], collation) != 0) return false;
            return true;
        }

        public int GetHashCode(object[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
                if (value is string text) AddTextHash(ref hash, text, collation);
                else hash.Add(StructuralComparisons.StructuralEqualityComparer.GetHashCode(value));
            return hash.ToHashCode();
        }
    }
}
