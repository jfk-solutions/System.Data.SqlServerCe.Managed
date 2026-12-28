using System.Globalization;
using System.Numerics;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    sealed record Literal(Column Type, object Value);
    readonly record struct Projection(Reference Ref, string? Alias, Scalar? Compute, WindowSpec? Window = null);

    static bool IsNumericToken(string token) => char.IsDigit(token[0]) ||
        token.Length > 1 && token[0] is '+' or '-' or '.';

    static byte[] HexLiteral(string token)
    {
        // CE pads an odd number of hex digits at the most significant end.
        return (token.Length & 1) == 0 ? Convert.FromHexString(token.AsSpan(2))
            : Convert.FromHexString("0" + token[2..]);
    }

    static double FloatLiteral(string token)
    {
        // CE treats an empty exponent, including a trailing sign, as zero.
        string number = token[^1] is 'E' or 'e' or '+' or '-' ? token + "0" : token;
        if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && double.IsFinite(value)) return value;
        string magnitude = token.TrimStart('+', '-');
        throw new SqlCeException(new SqlCeError(25509, -2147217900,
            $"A conversion from string to float data failed. [ String = {magnitude} ]", [magnitude, "", ""]));
    }

    Literal? ScalarLiteral(bool unsigned = false)
    {
        if (position == tokens.Count) throw Syntax();
        if (Take("NULL")) return new(new("", CeType.VarBinary, 0, 0, true), DBNull.Value);
        string token = unsigned ? tokens[position][1..] : tokens[position];
        if (token.EndsWith('\''))
        {
            var text = new Column("", CeType.NVarChar, 0, 0, false);
            var value = (string)Value(text);
            return new(text with { Size = value.Length * 2 }, value);
        }
        if (!IsNumericToken(token)) return null;
        Next();
        if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = HexLiteral(token);
            return new(new("", CeType.VarBinary, bytes.Length, 0, false), bytes);
        }
        if (token.Contains('E', StringComparison.OrdinalIgnoreCase))
            return new(new("", CeType.Float, 8, 0, false), FloatLiteral(token));
        if (!token.Contains('.') && int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out int integer) && integer != int.MinValue)
            return new(new("", CeType.Int, 4, 0, false), integer);
        string digits = token.TrimStart('+', '-', '0');
        int point = digits.IndexOf('.');
        int scale = point < 0 ? 0 : digits.Length - point - 1;
        int precision = Math.Max(1, digits.Length - (point < 0 ? 0 : 1));
        if (precision > 38) throw Syntax();
        return new(new("", CeType.Numeric, 19, 0, false, (byte)precision, (byte)scale),
            precision > 28 ? (object)SqlTypes.SqlDecimal.Parse(token) : decimal.Parse(token, CultureInfo.InvariantCulture));
    }

    bool IsAggregate => position + 1 < tokens.Count && tokens[position + 1] == "(" &&
        tokens[position].ToUpperInvariant() is "COUNT" or "COUNT_BIG" or "GROUP_CONCAT" or "MIN" or "MAX" or "SUM" or "AVG";

    int aggregateCount;
    bool readingProjection;

    Projection ReadProjection()
    {
        if (StartsWindow())
        {
            var window = ReadWindow();
            return new(default, Alias(), null, window);
        }
        if (IsScalar)
        {
            var expression = ReadScalar();
            return new(default, Alias(), expression);
        }
        var item = ReadReference();
        return new(item, item.Name == "*" ? null : Alias(), null);
    }

    (Scalar Key, bool Descending)[] ReadAggregateOrder(int depth)
    {
        Require("GROUP");
        Require("(");
        Require("ORDER");
        Require("BY");
        var terms = new List<(Scalar, bool)>();
        do
        {
            var key = ReadScalar(depth + 1);
            bool desc = Take("DESC");
            if (!desc) Take("ASC");
            terms.Add((key, desc));
        } while (Take(","));
        Require(")");
        return terms.ToArray();
    }

    // Keep only the sort keys and rendered values, not the entire input row.
    sealed class OrderedText((BoundScalar Key, bool Descending)[] order, TextSort collation, string? separator)
        : IComparer<object[]>
    {
        readonly List<(object[] Keys, string? Text)> values = [];

        internal void Add(object[] row, string? text)
        {
            object[] keys = new object[order.Length];
            for (int i = 0; i < order.Length; i++) keys[i] = order[i].Key.Read(row);
            values.Add((keys, text));
        }

        public int Compare(object[]? left, object[]? right)
        {
            for (int i = 0; i < order.Length; i++)
            {
                int cmp = order[i].Descending ? Statement.Compare(right![i], left![i], collation)
                    : Statement.Compare(left![i], right![i], collation);
                if (cmp != 0) return cmp;
            }
            return 0;
        }

        public override string ToString() => string.Join(separator, values.OrderBy(v => v.Keys, this).Select(v => v.Text));
    }

    sealed record Aggregate(string Function, Column Result, BoundScalar? Argument, BoundScalar? Separator,
        bool Distinct, (BoundScalar Key, bool Descending)[]? Order, TextSort Collation)
    {
        Column? Input => Argument?.Column;
        internal bool? BinaryDescending;

        internal static Column Type(string function, Column? input)
        {
            if (function == "GROUP_CONCAT") return new("", CeType.NText, 0, 0, true);
            if (function == "COUNT_BIG") return new("", CeType.BigInt, 8, 0, true);
            if (function == "COUNT") return new("", CeType.Int, 4, 0, true);
            var c = input!;
            if (function is "MIN" or "MAX" && !c.Long && !c.Bit)
                return c with { Name = "", Nullable = true, Identity = null, Default = null };
            switch (c.Code)
            {
                case CeType.TinyInt:
                case CeType.SmallInt:
                case CeType.Int: return new("", CeType.Int, 4, 0, true);
                case CeType.BigInt: return new("", CeType.BigInt, 8, 0, true);
                case CeType.Real:
                case CeType.Float: return new("", CeType.Float, 8, 0, true);
                case CeType.Money: return new("", CeType.Money, 8, 0, true, 19, 4);
                case CeType.Numeric:
                    if (function == "SUM") return new("", CeType.Numeric, 19, 0, true, 38, c.Scale);
                    int precision = Math.Min(38, 2 * c.Precision + 23);
                    int scale = Math.Max(6, precision - c.Precision + c.Scale - 11);
                    return new("", CeType.Numeric, 19, 0, true, (byte)precision, (byte)scale);
                default:
                    var error = new SqlCeError(25922, -2147217900,
                        "The specified argument value for the function is not valid. " +
                        $"[ Argument # = 1,Name of function(if known) = {function} ]", [function, "", ""]);
                    error.NumericErrorParameters[0] = 1;
                    throw new SqlCeException(error);
            }
        }

        bool Prefer(object value, object best)
        {
            if (value is byte[] bytes && best is byte[] previous)
            {
                // CE compares zero-padded bytes, retaining the first physical
                // representation in scan order when two values compare equal.
                int order = ComparePredicate(bytes, previous, Result.Collation, binaryKey: false);
                if (order != 0) return Function == "MAX" ? order > 0 : order < 0;
                return BinaryDescending is bool desc &&
                    (desc ? bytes.Length > previous.Length : bytes.Length < previous.Length);
            }
            int cmp = Compare(value, best, Result.Collation);
            return Function == "MAX" ? cmp > 0 : cmp < 0;
        }

        internal void Add(ref AggregateState state, object[] row)
        {
            if (Argument == null) { state.Integer++; return; }
            object value = Argument.Read(row);
            if (value is DBNull) return;
            if (Distinct)
            {
                if (state.Best is not HashSet<object> seen)
                    state.Best = seen = new HashSet<object>(value is string or byte[]
                        ? new MembershipComparer(Collation, binaryKey: true) : null);
                if (!seen.Add(Argument.Column.WideNumeric ? AsNumeric(value) : value)) return;
            }
            switch (Function)
            {
                case "COUNT":
                case "COUNT_BIG":
                    state.Integer++;
                    return;
                case "MIN":
                case "MAX":
                    if (state.Best == null || Prefer(value, state.Best)) state.Best = value;
                    return;
                case "GROUP_CONCAT":
                    if (Order != null)
                    {
                        if (state.Best is not OrderedText sorted)
                            state.Best = sorted = new OrderedText(Order, Collation,
                                Convert.ToString(Separator!.Read(row), CultureInfo.InvariantCulture));
                        sorted.Add(row, Convert.ToString(value, CultureInfo.InvariantCulture));
                        return;
                    }
                    if (state.Best is not System.Text.StringBuilder text)
                        state.Best = text = new System.Text.StringBuilder();
                    else text.Append(Separator == null ? "," : Convert.ToString(Separator.Read(row), CultureInfo.InvariantCulture));
                    text.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                    return;
            }
            state.Count++;
            switch (Result.Code)
            {
                case CeType.Int: state.Integer = checked((int)state.Integer + Convert.ToInt32(value)); break;
                case CeType.BigInt: state.Integer = checked(state.Integer + (long)value); break;
                case CeType.Money: state.Integer = checked(state.Integer + (long)((decimal)value * 10000m)); break;
                case CeType.Float: state.Floating += Convert.ToDouble(value); break;
                case CeType.Numeric: state.Numeric.Change(value, 1); break;
            }
        }

        internal object Finish(in AggregateState state)
        {
            if (Function == "COUNT_BIG") return state.Integer;
            if (Function == "COUNT") return checked((int)state.Integer);
            if (Function == "GROUP_CONCAT") return state.Best == null ? DBNull.Value : state.Best.ToString()!;
            if (Function is "MIN" or "MAX") return state.Best ?? DBNull.Value;
            if (state.Count == 0) return DBNull.Value;
            int divisor = Function == "AVG" ? state.Count : 1;
            return Result.Code switch
            {
                CeType.Int => (int)(state.Integer / divisor),
                CeType.BigInt => state.Integer / divisor,
                CeType.Money => (state.Integer / divisor) / 10000m,
                CeType.Float => state.Floating / divisor,
                _ => state.Numeric.Result(Result, Input!, divisor, Function == "AVG")
            };
        }
    }

    struct AggregateState
    {
        internal long Integer;
        internal double Floating;
        internal int Count;
        internal NumericTotal Numeric;
        internal object? Best;
    }

    // The accumulator can temporarily exceed 38 digits. Only a returned
    // value is narrowed, so removing rows from a sliding frame stays exact.
    struct NumericTotal
    {
        BigInteger numeric;
        int scale;

        internal void Change(object value, int direction)
        {
            int digits;
            BigInteger n;
            if (value is SqlTypes.SqlDecimal wide)
            {
                digits = wide.Scale;
                n = Unscaled(wide);
            }
            else
            {
                Span<int> bits = stackalloc int[4];
                decimal.GetBits((decimal)value, bits);
                digits = (bits[3] >> 16) & 255;
                n = ((BigInteger)(uint)bits[2] << 64) |
                    ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
                if (bits[3] < 0) n = -n;
            }
            if (digits > scale)
            {
                numeric *= BigInteger.Pow(10, digits - scale);
                scale = digits;
            }
            numeric += direction * n * BigInteger.Pow(10, scale - digits);
        }

        // Divide before narrowing to the declared scale and precision.
        internal readonly object Result(Column result, Column input, int count, bool average)
        {
            BigInteger value = numeric, divisor = count;
            int digits = result.Scale;
            bool round = false;
            if (average)
            {
                // CE truncates the quotient at an intermediate scale. Only
                // narrowing it to the declared scale introduces rounding.
                int precision = input.Precision;
                int quotientScale = Math.Max(6, input.Scale + Math.Min(precision + 4, Math.Max(0, 35 - precision)));
                round = quotientScale > digits;
                digits = Math.Min(digits, quotientScale);
            }
            if (digits >= scale) value *= BigInteger.Pow(10, digits - scale);
            else divisor *= BigInteger.Pow(10, scale - digits);
            var n = BigInteger.DivRem(BigInteger.Abs(value), divisor, out var remainder);
            if (round && remainder * 2 >= divisor) n++;
            return ExactNumber(value.Sign < 0 ? -n : n, result.Precision, (byte)digits);
        }
    }

    sealed record GroupKey(Scalar Expression, BoundScalar Value, Field Field, int Ordinal);
    enum GroupClause { Select, Having, Order }

    GroupKey ReadGroupKey(Field[] input)
    {
        int before = aggregateCount;
        var expression = ReadScalar(1);
        if (aggregateCount != before)
            throw new SqlCeException(new SqlCeError(25519, -2147217900,
                "Expressions in the GROUP BY list cannot contain aggregate functions.", ["", "", ""]));
        if (expression.IsConstant)
            throw new SqlCeException(new SqlCeError(25552, -2147217900,
                "Elements in the GROUP BY clause must reference columns in the select list.", ["", "", ""]));
        if (!expression.HasColumn(input))
            throw new SqlCeException(new SqlCeError(25636, -2147217887,
                "Each GROUP BY expression must contain at least one column that is not an outer reference.", ["", "", ""]));
        var bound = BindScalar(expression, input);
        int ordinal = expression.Field is { } field ? Resolve(input, field) : -1;
        return new(expression, bound, ordinal < 0 ? new Field("", bound.Column) : input[ordinal], ordinal);
    }

    sealed class GroupPlan(Field[] input, GroupKey[] keys, TextSort collation)
    {
        readonly List<Aggregate> aggregates = [];
        // Outer fields are constant for an invocation of a correlated query.
        // Keep them available to HAVING without changing the grouping key.
        internal readonly Field[] Keys = [.. keys.Select(k => k.Field), .. input.Where(f => f.Scope > 0)];
        internal Field[] Input => input;
        internal bool CountsRows => keys.Length == 0 &&
            aggregates.Any(a => a.Function is "COUNT" or "COUNT_BIG" && a.Argument == null);
        internal GroupClause Clause;

        // CE accepts a complete grouping expression, or an expression over
        // individually grouped columns. It does not substitute partial matches.
        internal BoundScalar? Match(Scalar expression)
        {
            int index = Array.FindIndex(keys, k => k.Ordinal < 0 && k.Expression.Matches(expression, input));
            return index < 0 ? null : new(Keys[index].Column, row => row[index]);
        }

        internal int Key(Reference reference)
        {
            if (reference.Name == "*")
                throw InvalidColumn(new(reference.Source ?? input.FirstOrDefault()?.Source, "*"));
            int ordinal = Resolve(input, reference, allowMissing: Clause == GroupClause.Order);
            int key = ordinal < 0 ? -1 : Array.FindIndex(keys, k => k.Ordinal == ordinal);
            if (key >= 0) return key;
            if (ordinal >= 0 && input[ordinal].Scope > 0)
                return Array.IndexOf(Keys, input[ordinal], keys.Length);
            if (Clause == GroupClause.Order)
                throw new SqlCeException(new SqlCeError(25518, -2147217900,
                    "In aggregate and grouping expressions, the ORDER BY clause can contain only aggregate functions and grouping expressions.",
                    ["", "", ""]));
            bool having = Clause == GroupClause.Having;
            string message = having
                ? "the HAVING clause can contain only aggregate functions and grouping expressions. [ Having clause"
                : "the SELECT clause can contain only aggregates and grouping expressions. [ Select clause";
            throw new SqlCeException(new SqlCeError(having ? 25517 : 25515, -2147217900,
                $"In aggregate and grouping expressions, {message} = {reference.Source},{reference.Name} ]",
                [reference.Source ?? "", reference.Name, ""]));
        }

        internal BoundScalar Bind(string function, BoundScalar? bound, BoundScalar? separator,
            bool distinct, (BoundScalar Key, bool Descending)[]? order)
        {
            var result = Aggregate.Type(function, bound?.Column);
            int slot = Keys.Length + aggregates.Count;
            aggregates.Add(new(function, result, bound, separator, distinct, order, collation));
            return new(result, row => row[slot]);
        }

        internal (Heap Heap, int Ordinal, KeyRange Bounds)? Range;

        object[]? RangeValues(Sdf db)
        {
            if (Range is not { } range) return null;
            bool count = false, min = false, max = false;
            foreach (var a in aggregates)
            {
                if (a.Argument is { Ordinal: < 0 }) return null;
                bool same = a.Argument?.Ordinal == range.Ordinal;
                switch (a.Function)
                {
                    case "COUNT" or "COUNT_BIG" when same || a.Argument == null || !a.Argument.Column.Nullable:
                        count = true;
                        break;
                    case "MIN" when same: min = true; break;
                    case "MAX" when same: max = true; break;
                    default: return null;
                }
            }
            if (db.RangeSummary(range.Heap, range.Ordinal, range.Bounds, count, min, max) is not { } result)
                return null;
            var values = new object[aggregates.Count];
            for (int i = 0; i < aggregates.Count; i++)
                values[i] = aggregates[i].Function switch
                {
                    "COUNT" => (object)result.Count,
                    "COUNT_BIG" => (long)result.Count,
                    "MIN" => result.Min,
                    _ => result.Max
                };
            return values;
        }

        // Only direct base columns can use persisted statistics.
        // Fall back as a group so mixed aggregates share one scan.
        object[]? Summary(Sdf db, Heap heap, NullFilter? filter)
        {
            int total = db.RowCount(heap);
            if (filter is { } test)
            {
                if (heap.Columns[test.Ordinal].Nullable)
                {
                    if (db.IndexCount(heap, test.Ordinal) is not int present) return null;
                    total = test.IsNotNull ? present : total - present;
                }
                else if (!test.IsNotNull) total = 0;
            }
            var values = new object[aggregates.Count];
            for (int i = 0; i < aggregates.Count; ++i)
            {
                var a = aggregates[i];
                if (a.Function is "COUNT" or "COUNT_BIG")
                {
                    if (a.Argument is { Ordinal: < 0 }) return null;
                    int count = total;
                    if (a.Argument is { Column.Nullable: true } column)
                    {
                        if (filter is { } condition)
                        {
                            if (condition.Ordinal != column.Ordinal) return null;
                            if (!condition.IsNotNull) count = 0;
                        }
                        else if (db.IndexCount(heap, column.Ordinal) is int present) count = present;
                        else return null;
                    }
                    values[i] = a.Function == "COUNT_BIG" ? (object)(long)count : count;
                }
                else if (a.Function is "MIN" or "MAX" && a.Argument is { Ordinal: >= 0 } arg &&
                    (filter == null || filter.Value.Ordinal == arg.Ordinal && filter.Value.IsNotNull) &&
                    db.IndexExtreme(heap, arg.Ordinal, a.Function == "MAX") is { } value)
                    values[i] = value;
                else return null;
            }
            return values;
        }

        internal int GroupSize => keys.Length;
        IndexPart[]? groupOrder;
        IndexPart[]? inputOrder;
        internal bool MatchesOrder(int position, int ordinal, bool descending)
        {
            if (position >= keys.Length) return false;
            if (groupOrder == null) return position == ordinal && !descending;
            var part = groupOrder[position];
            return part.Ordinal == ordinal && part.Descending == descending;
        }

        internal void BindGroupIndex(Sdf db, Heap? heap, bool[]? used, int filterOrdinal, KeyRange? range, bool filteredQuery)
        {
            if (heap?.Name is not { } name) return;
            if (keys.Length == 0)
            {
                if (filteredQuery && filterOrdinal < 0 || !aggregates.Exists(a => a.Result.Code == CeType.VarBinary)) return;
                foreach (var (_, parts, _) in db.IndexDefinitions(name, heap.Columns))
                {
                    if (filterOrdinal >= 0 && !parts.Any(p => p.Ordinal == filterOrdinal)) continue;
                    if (!aggregates.All(a => a.Argument == null || parts.Any(p => p.Ordinal == a.Argument.Ordinal))) continue;
                    foreach (var a in aggregates)
                        if (a.Result.Code == CeType.VarBinary && a.Argument?.Ordinal == parts[0].Ordinal)
                            a.BinaryDescending = parts[0].Descending;
                    break;
                }
                return;
            }
            if (keys.Any(k => k.Ordinal < 0)) return;
            IndexPart[]? scan = null, filtered = null, covering = null;
            bool competingRanges = false;
            foreach (var (_, parts, _) in db.IndexDefinitions(name, heap.Columns))
            {
                if (parts[0].Ordinal == filterOrdinal)
                {
                    competingRanges = filtered != null;
                    filtered = parts;
                }
                if (parts.Length < keys.Length) continue;
                if (keys.All(k => Array.FindIndex(parts, 0, keys.Length, p => p.Ordinal == k.Ordinal) >= 0))
                {
                    scan ??= parts;
                    if (range == null) break;
                }
                else if (scan == null && covering == null && used != null &&
                    keys.All(k => parts.Any(p => p.Ordinal == k.Ordinal)))
                {
                    int column = 0;
                    for (; column < used.Length; column++)
                        if (used[column] && !parts.Any(p => p.Ordinal == column)) break;
                    if (column == used.Length) covering = parts;
                }
            }
            // CE favors the first matching grouping prefix for a full scan.
            // Competing range scans on the same column favor the later index.
            if (filtered != null && filtered != scan &&
                (scan == null || competingRanges || NarrowsScan(db, heap, filterOrdinal, range!)))
                scan = filtered;
            inputOrder = scan ?? covering;
            if (scan == null || scan.Length < keys.Length) return;
            // Map the physical index order back to the original projection slots.
            var order = new IndexPart[keys.Length];
            for (int i = 0; i < order.Length; i++)
            {
                var part = scan[i];
                int slot = Array.FindIndex(keys, k => k.Ordinal == part.Ordinal);
                if (slot < 0) return;
                order[i] = new(slot, part.Descending);
            }
            groupOrder = order;
            inputOrder = scan.Length > keys.Length ? scan[keys.Length..] : null;
        }

        static bool NarrowsScan(Sdf db, Heap heap, int ordinal, KeyRange range)
        {
            if (range.Options == DbRangeOptions.Match) return true;
            var root = heap.IndexOwner != null ? heap : db.Table(heap.Name!, false, indexOnly: true);
            var sort = heap.Columns[ordinal].Collation;
            // CE distinguishes > min from >= min when choosing a scan, but
            // both < max and <= max can retain the grouping index.
            if (range.Start is [var low] && db.IndexExtreme(root, ordinal, false, forRange: true) is { } min && min is not DBNull)
            {
                int comparison = Compare(low, min, sort);
                if (comparison > 0 || comparison == 0 && range.Options.HasFlag(DbRangeOptions.ExclusiveStart))
                    return true;
            }
            return range.End is [var high] && db.IndexExtreme(root, ordinal, true, forRange: true) is { } max &&
                max is not DBNull && Compare(high, max, sort) < 0;
        }
        internal bool RecoverGroups;
        // Text buffers and distinct sets cannot be rolled back by copying the state.
        internal bool CanResume => aggregates.All(a => a.Function != "GROUP_CONCAT" && !a.Distinct);

        internal (Heap Heap, IndexCursor? Range)? GroupScan;

        // Only direct columns qualify. Computed expressions, ordered ties and
        // overflow-sensitive sums must preserve the engine's input order.
        bool CanFoldIntegers() => keys is [{ Ordinal: >= 0, Field.Column.Code: CeType.Int or CeType.BigInt }] &&
            Keys.Length == 1 && aggregates.Count > 0 && aggregates.All(a =>
                a.Argument is not { Ordinal: < 0 } &&
                (a.Function is "COUNT" or "COUNT_BIG" ||
                 a.Function is "MIN" or "MAX" && a.Argument?.Column.Code is CeType.Int or CeType.BigInt));

        IEnumerable<Row> FoldIntegers(Sdf db, Heap heap, IndexCursor? range, WorkLimit limit)
        {
            var groups = new Dictionary<(bool Present, long Value), long?[]>();
            var work = groupOrder == null ? new WorkTable(limit) : null;
            int ordinal = keys[0].Ordinal;
            static bool Present(ReadOnlySpan<byte> row, int i) => (row[8 + i / 8] & (1 << (i % 8))) == 0;
            void Accumulate(ReadOnlySpan<byte> row)
            {
                heap.CheckLayout(row);
                bool present = Present(row, ordinal);
                var key = (present, present ? heap.IntegerKey(row, ordinal) : 0L);
                work?.Add(present ? heap.Columns[ordinal].Size : 0, 1);
                if (!groups.TryGetValue(key, out var totals))
                    groups.Add(key, totals = new long?[aggregates.Count]);
                for (int i = 0; i < aggregates.Count; i++)
                {
                    var a = aggregates[i];
                    int column = a.Argument?.Ordinal ?? -1;
                    if (column >= 0 && !Present(row, column)) continue;
                    if (a.Function is "COUNT" or "COUNT_BIG") totals[i] = totals[i].GetValueOrDefault() + 1;
                    else
                    {
                        long value = heap.IntegerKey(row, column);
                        if (totals[i] is not long best || (a.Function == "MIN" ? value < best : value > best))
                            totals[i] = value;
                    }
                }
            }
            if (range == null)
            {
                using var reader = new Sdf.HeapReader(db, heap, [], int.MaxValue);
                while (reader.ReadRecord() is { IsEmpty: false } row) Accumulate(row);
            }
            else new Sdf.IndexReader(db, heap, range, false, null).VisitRange(Accumulate);

            static object Box(long value, Column column) =>
                column.Code == CeType.Int ? (object)checked((int)value) : value;
            var ordered = groupOrder?[0].Descending == true
                ? groups.OrderByDescending(g => g.Key) : groups.OrderBy(g => g.Key);
            return ordered.Select(group =>
            {
                var values = new object[1 + aggregates.Count];
                values[0] = group.Key.Present ? Box(group.Key.Value, heap.Columns[ordinal]) : DBNull.Value;
                for (int i = 0; i < aggregates.Count; i++)
                {
                    var a = aggregates[i];
                    values[i + 1] = group.Value[i] is long value ? Box(value, a.Result) :
                        a.Function is "COUNT" or "COUNT_BIG" ? Box(0, a.Result) : DBNull.Value;
                }
                return new Row(values, -1);
            });
        }

        internal IEnumerable<Row> Evaluate(IEnumerable<Row> source, Sdf db, Heap? wholeTable, WorkLimit tempLimit,
            bool recover, NullFilter? filter)
        {
            bool distinct = aggregates.Exists(a => a.Distinct);
            if (!distinct && GroupScan is { } scan && CanFoldIntegers())
            {
                foreach (var row in FoldIntegers(db, scan.Heap, scan.Range, tempLimit)) yield return row;
                yield break;
            }
            if (!distinct && keys.Length == 0 && (wholeTable != null ? Summary(db, wholeTable, filter) : RangeValues(db)) is { } summary)
            {
                yield return new(summary, -1);
                yield break;
            }

            recover |= RecoverGroups;
            var states = new AggregateState[aggregates.Count];
            var first = recover ? new AggregateState[aggregates.Count] : null;
            List<Row>? failures = null;
            // After a group completes, CE retains the first input of the next
            // group as lookahead. A failure on that input repeats on each Read.
            bool lookahead = false;
            bool started = false;
            Row Project(object[] key, IEnumerable<Row> rows)
            {
                if (keys.Length != 0) Array.Clear(states);
                started = aggregates.Count == 0;
                void Reject(Row failure)
                {
                    if (started) first!.CopyTo(states, 0);
                    else Array.Clear(states);
                    (failures ??= []).Add(failure);
                }
                foreach (var row in aggregates.Count == 0 ? Array.Empty<Row>() : rows)
                {
                    if (recover && row.Values is [SqlCeException])
                    {
                        Reject(row);
                        continue;
                    }
                    // A resumed read starts from the first accepted input of the group.
                    // Save that state once, including counts and all running totals.
                    try
                    {
                        for (int i = 0; i < aggregates.Count; i++)
                            aggregates[i].Add(ref states[i], row.Values);
                        if (!started && recover) states.CopyTo(first!, 0);
                        started = true;
                    }
                    catch (OverflowException)
                    {
                        if (!recover || !started && lookahead) throw ArithmeticError();
                        Reject(new([ArithmeticError()], -1));
                    }
                    catch (SqlCeException e) when (recover && (started || !lookahead) && e.NativeError is 26306 or 25901)
                    {
                        Reject(new([e], -1));
                    }
                }
                var values = new object[Keys.Length + aggregates.Count];
                key.CopyTo(values, 0);
                for (int i = keys.Length; i < Keys.Length; i++) values[i] = Keys[i].OuterValue!();
                for (int i = 0; i < aggregates.Count; i++) values[Keys.Length + i] = aggregates[i].Finish(states[i]);
                return new(values, -1);
            }
            if (keys.Length == 0)
            {
                // A scalar aggregate produces one row even for an empty input.
                var result = Project([], source);
                if (failures != null) foreach (var failure in failures) yield return failure;
                yield return result;
                yield break;
            }
            var work = groupOrder != null ? null : new WorkTable(tempLimit);
            object[] GroupValues(Row row)
            {
                var values = new object[keys.Length];
                for (int i = 0; i < keys.Length; i++)
                    values[i] = keys[i].Value.Read(row.Values);
                return work?.Track(values) ?? values;
            }
            int CompareKeys(object[] a, object[] b, IndexPart[]? parts)
            {
                for (int i = 0; i < (parts?.Length ?? a.Length); i++)
                {
                    int slot = parts?[i].Ordinal ?? i;
                    int order = parts?[i].Descending == true
                        ? Compare(b[slot], a[slot], collation) : Compare(a[slot], b[slot], collation);
                    if (order != 0) return order;
                }
                return 0;
            }
            var groups = source.GroupBy(GroupValues, new ValueComparer(collation));
            var comparer = Comparer<object[]>.Create((a, b) => CompareKeys(a, b, groupOrder));
            var inputs = inputOrder == null || !aggregates.Any(a => a.Argument != null) ? null :
                Comparer<object[]>.Create((a, b) => CompareKeys(a, b, inputOrder));
            foreach (var group in groups.OrderBy(g => g.Key, comparer))
            {
                var result = Project(group.Key, inputs == null || group.Count() == 1
                    ? group : group.OrderBy(row => row.Values, inputs));
                if (failures != null)
                {
                    foreach (var failure in failures) yield return failure;
                    failures.Clear();
                }
                if (!started) continue;
                lookahead = true;
                yield return result;
            }
        }
    }
}
