using System.Collections;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    sealed record Field(string Source, Column Column, int Scope = 0);
    readonly record struct Reference(string? Source, string Name);
    readonly record struct Row(object[] Values, int Index);
    sealed record Source(Field[] Fields, IEnumerable<Row> Rows, Heap? Heap);

    static Field[] Fields(string source, Column[] columns) =>
        columns.Select(c => new Field(source, c)).ToArray();

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    Reference ReadReference()
    {
        if (Take("*")) return new(null, "*");
        string first = Identifier();
        return Take(".") ? new(first, Take("*") ? "*" : Identifier()) : new(null, first);
    }

    static int Resolve(Field[] fields, Reference reference)
    {
        int found = -1;
        for (int i = 0; i < fields.Length; i++)
        {
            if (reference.Source != null && !Same(reference.Source, fields[i].Source)) continue;
            if (!Same(reference.Name, fields[i].Column.Name)) continue;
            if (found >= 0 && fields[i].Scope > fields[found].Scope) break;
            if (found >= 0) throw new InvalidOperationException($"Ambiguous column {reference.Name}.");
            found = i;
        }
        return found >= 0 ? found : throw new InvalidOperationException($"Unknown column {reference.Name}.");
    }

    string? Alias()
    {
        if (Take("AS")) return Identifier();
        if (position == tokens.Count) return null;
        string token = tokens[position];
        if (token.ToUpperInvariant() is "WHERE" or "FROM" or "INNER" or "JOIN" or "ON" or "ORDER"
            or "LEFT" or "RIGHT" or "FULL" or "CROSS" or "GROUP" or "UNION") return null;
        return char.IsLetter(token[0]) || token[0] is '[' or '"' or '_' ? Identifier() : null;
    }

    sealed class RefreshQueryException : Exception { }

    Source ReadSource(Sdf db)
    {
        string table = Identifier();
        if (Same(table, "INFORMATION_SCHEMA") && Take("."))
        {
            string view = Identifier();
            var (columns, rows) = db.SchemaView(view);
            return new(Fields(Alias() ?? view, columns), rows.Select(r => new Row(r, -1)), null);
        }
        if (!command.Connection!.ProtectRead(table)) throw new RefreshQueryException();
        var heap = db.Table(table, false);
        return new(Fields(Alias() ?? table, heap.Columns),
            heap.Rows.Select((bytes, i) => new Row(heap.Decode(bytes), i)), heap);
    }

    static IEnumerable<Row> Join(IEnumerable<Row> left, IEnumerable<Row> right, Func<object[], bool> on, int? pad)
    {
        var inner = right.ToArray();
        foreach (var a in left)
        {
            bool matched = false;
            foreach (var b in inner)
            {
                object[] values = [.. a.Values, .. b.Values];
                if (!on(values)) continue;
                matched = true;
                yield return new(values, -1);
            }
            if (!matched && pad.HasValue)
                yield return new([.. a.Values, .. Enumerable.Repeat<object>(DBNull.Value, pad.Value)], -1);
        }
    }

    static int Compare(object a, object b)
    {
        if (a is DBNull) return b is DBNull ? 0 : -1;
        if (b is DBNull) return 1;
        if (a is string x && b is string y)
            return StringComparer.OrdinalIgnoreCase.Compare(x.TrimEnd(' '), y.TrimEnd(' '));
        if (a is byte[] bytes && b is byte[] other) return bytes.AsSpan().SequenceCompareTo(other);
        return ((IComparable)a).CompareTo(b);
    }

    Func<object[], bool> Predicate(Sdf db, Field[] fields, int depth = 0)
    {
        if (depth > 64) throw Syntax();
        var alternatives = new List<List<Func<object[], bool>>>();
        do
        {
            var terms = new List<Func<object[], bool>>();
            do
            {
                if (Take("("))
                {
                    terms.Add(Predicate(db, fields, depth + 1));
                    Require(")");
                }
                else terms.Add(Condition(db, fields, depth));
            } while (Take("AND"));
            alternatives.Add(terms);
        } while (Take("OR"));
        return row => alternatives.Any(group => group.All(term => term(row)));
    }

    Source From(Sdf db, int depth)
    {
        var source = ReadSource(db);
        while (true)
        {
            bool comma = Take(",");
            bool left = Take("LEFT");
            if (left)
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
            var right = ReadSource(db);
            Field[] fields = [.. source.Fields, .. right.Fields];
            Func<object[], bool> on = _ => true;
            if (!comma) { Require("ON"); on = Predicate(db, fields, depth); }
            source = new(fields, Join(source.Rows, right.Rows, on, left ? right.Fields.Length : null), null);
        }
        return source;
    }

    Func<object[], bool> Exists(Sdf db, Field[] outer, int depth, bool negate)
    {
        if (depth > 64) throw Syntax();
        Require("(");
        Require("SELECT");
        Take("DISTINCT");
        var projection = new List<Reference>();
        do
        {
            if (!Take("1")) projection.Add(ReadReference());
        } while (Take(","));
        Require("FROM");
        var source = From(db, depth);
        // Bind the inner scope first. Snapshot candidates before UPDATE or DELETE
        // changes any rows that this subquery also reads.
        var outerFields = outer.Where(f => !source.Fields.Any(local => Same(f.Source, local.Source)));
        var positions = outerFields.Select(f => Array.IndexOf(outer, f)).ToArray();
        Field[] fields = [.. source.Fields, .. outerFields.Select(f => f with { Scope = f.Scope + 1 })];
        foreach (var item in projection)
            if (item.Name != "*") Resolve(fields, item);
            else if (item.Source != null && !fields.Any(f => Same(f.Source, item.Source))) throw Syntax();
        Func<object[], bool> predicate = Take("WHERE") ? Predicate(db, fields, depth) : _ => true;
        Require(")");
        var candidates = source.Rows.ToArray();
        return row =>
        {
            var values = new object[fields.Length];
            for (int i = 0; i < positions.Length; i++) values[source.Fields.Length + i] = row[positions[i]];
            foreach (var candidate in candidates)
            {
                candidate.Values.CopyTo(values, 0);
                if (predicate(values)) return !negate;
            }
            return negate;
        };
    }

    Func<object[], bool> Condition(Sdf db, Field[] fields, int depth)
    {
        bool not = Take("NOT");
        if (Take("EXISTS")) return Exists(db, fields, depth + 1, not);
        if (not) throw Syntax();
        // DbCommandBuilder uses a separate integer parameter to test the
        // original null state of each nullable concurrency column.
        if (position < tokens.Count && tokens[position].StartsWith('@'))
        {
            var integer = new Column("", CeType.Int, 4, 0, false);
            var left = Value(integer);
            Require("=");
            var right = Value(integer);
            return _ => left is not DBNull && Equals(left, right);
        }
        int i = Resolve(fields, ReadReference());
        var column = fields[i].Column;
        if (Take("IS"))
        {
            bool invert = Take("NOT");
            Require("NULL");
            return row => (row[i] is DBNull) != invert;
        }
        bool negate = Take("NOT");
        if (Take("IN"))
        {
            Require("(");
            var choices = new List<object>();
            if (Take("SELECT"))
            {
                var result = Select(db, CommandBehavior.Default, false, depth + 1);
                if (result.Columns.Count != 1) throw Syntax();
                foreach (DataRow item in result.Rows) choices.Add(item[0]);
            }
            else do choices.Add(Value(column)); while (Take(","));
            Require(")");
            bool hasNull = choices.RemoveAll(v => v is DBNull) > 0;
            return row => row[i] is not DBNull && !(negate && hasNull) &&
                choices.Any(v => Compare(row[i], v) == 0) != negate;
        }
        if (negate) throw Syntax();
        string op = Next();
        if (op is not ("=" or "<>" or "!=" or "<" or ">" or "<=" or ">=") || position == tokens.Count)
            throw Syntax();
        string token = tokens[position];
        int j = -1;
        object literal = DBNull.Value;
        if (token[0] is '[' or '"' or '_' || char.IsLetter(token[0]) && !token.EndsWith('\'') && !Same(token, "NULL") && !Same(token, "GETDATE"))
            j = Resolve(fields, ReadReference());
        else literal = Value(column);
        return row =>
        {
            object right = j < 0 ? literal : row[j];
            if (row[i] is DBNull || right is DBNull) return false;
            int cmp = Compare(row[i], right);
            return op switch
            {
                "=" => cmp == 0, "!=" or "<>" => cmp != 0, "<" => cmp < 0,
                ">" => cmp > 0, "<=" => cmp <= 0, _ => cmp >= 0
            };
        };
    }

    DataTable Select(Sdf db, CommandBehavior behavior, bool forResultSet, int depth = 0)
    {
        if (depth > 64) throw Syntax();
        bool distinct = Take("DISTINCT");
        int limit = int.MaxValue;
        if (Take("TOP"))
        {
            bool parens = Take("(");
            limit = Number(int.MaxValue);
            if (parens) Require(")");
        }
        var projection = new List<(Reference Ref, string? Alias)>();
        string? aggregate = position + 1 < tokens.Count && tokens[position + 1] == "(" &&
            tokens[position].ToUpperInvariant() is "COUNT" or "MIN" or "MAX" ? Next().ToUpperInvariant() : null;
        Reference argument = default;
        string? label = null;
        if (aggregate != null)
        {
            Require("(");
            argument = ReadReference();
            if (argument.Name == "*" && (argument.Source != null || aggregate != "COUNT")) throw Syntax();
            Require(")");
            label = Alias();
        }
        else do
        {
            var item = ReadReference();
            projection.Add((item, item.Name == "*" ? null : Alias()));
        } while (Take(","));
        Require("FROM");
        var source = From(db, depth);
        var rows = source.Rows;
        if (Take("WHERE"))
        {
            var predicate = Predicate(db, source.Fields, depth);
            rows = rows.Where(row => predicate(row.Values));
        }
        var result = new DataTable();
        if (command.CommandType == CommandType.TableDirect && !string.IsNullOrEmpty(command.IndexName))
        {
            var cursor = db.OpenIndex(source.Heap!, command.IndexName, command.Range);
            result.ExtendedProperties["Index"] = cursor;
            rows = rows.Select(row => (Row: row, Key: cursor.Key(row.Values)))
                .Where(pair => cursor.Includes(pair.Key, pair.Row.Values))
                .OrderBy(pair => pair.Key, Comparer<byte[]>.Create((x, y) => x.AsSpan().SequenceCompareTo(y)))
                .Select(pair => pair.Row);
        }
        else if (command.Range != null) throw IndexCursor.MissingIndex();
        bool schemaOnly = behavior.HasFlag(CommandBehavior.SchemaOnly);
        if (aggregate != null)
        {
            int index = argument.Name == "*" ? -1 : Resolve(source.Fields, argument);
            var column = aggregate == "COUNT" ? new Column(label ?? "", CeType.Int, 4, 0, false)
                : source.Fields[index].Column with { Name = label ?? "", Nullable = true };
            result.Columns.Add(label ?? "", column.Type).ExtendedProperties["Column"] = column;
            if (schemaOnly || limit == 0) return result;
            if (aggregate == "COUNT")
                result.Rows.Add(index < 0 ? rows.Count() : rows.Count(r => r.Values[index] is not DBNull));
            else
            {
                object best = DBNull.Value;
                foreach (var row in rows)
                {
                    object value = row.Values[index];
                    if (value is DBNull) continue;
                    if (best is DBNull || (aggregate == "MAX" ? Compare(value, best) > 0 : Compare(value, best) < 0))
                        best = value;
                }
                result.Rows.Add(best);
            }
            return result;
        }
        var indices = new List<int>();
        void Add(int index, string? alias)
        {
            var c = source.Fields[index].Column;
            result.Columns.Add(alias ?? c.Name, c.Type).ExtendedProperties["Column"] = c;
            indices.Add(index);
        }
        foreach (var (item, alias) in projection)
        {
            if (item.Name != "*") Add(Resolve(source.Fields, item), alias);
            else
            {
                int before = indices.Count;
                for (int i = 0; i < source.Fields.Length; i++)
                    if (item.Source == null || Same(item.Source, source.Fields[i].Source)) Add(i, null);
                if (before == indices.Count) throw Syntax();
            }
        }
        if (Take("ORDER"))
        {
            Require("BY");
            IOrderedEnumerable<Row>? sorted = null;
            do
            {
                var item = ReadReference();
                int alias = item.Source == null ? result.Columns.IndexOf(item.Name) : -1;
                int index = alias < 0 ? Resolve(source.Fields, item) : indices[alias];
                bool desc = Take("DESC");
                if (!desc) Take("ASC");
                var comparer = Comparer<object>.Create(desc ? (a, b) => Compare(b, a) : Compare);
                sorted = sorted == null ? rows.OrderBy(r => r.Values[index], comparer)
                    : sorted.ThenBy(r => r.Values[index], comparer);
            } while (Take(","));
            rows = sorted;
        }
        if (source.Heap != null)
        {
            result.TableName = source.Heap.Name;
            if (behavior.HasFlag(CommandBehavior.KeyInfo) && !distinct)
                db.DescribeKeys(source.Heap, result, indices);
        }
        if (schemaOnly) return result;
        RowBinding? binding = null;
        if (forResultSet && source.Heap != null && !distinct)
        {
            binding = new(indices.ToArray(), source.Heap.Columns);
            result.ExtendedProperties["Binding"] = binding;
        }
        if (behavior.HasFlag(CommandBehavior.SingleRow)) limit = Math.Min(1, limit);
        var seen = distinct ? new HashSet<object[]>(new ValueComparer()) : null;
        if (limit == 0) return result;
        foreach (var row in rows)
        {
            var values = indices.Select(i => row.Values[i]).ToArray();
            if (seen != null && !seen.Add(values)) continue;
            binding?.Rows.Add(new SourceRow(row.Index, source.Heap!.Rows[row.Index]));
            result.Rows.Add(values);
            if (result.Rows.Count == limit) break;
        }
        return result;
    }

    sealed class ValueComparer : IEqualityComparer<object[]>
    {
        public bool Equals(object[]? a, object[]? b) => a != null && b != null &&
            a.Length == b.Length && a.Zip(b).All(pair => Compare(pair.First, pair.Second) == 0);

        public int GetHashCode(object[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
                if (value is string text) hash.Add(text.TrimEnd(' '), StringComparer.OrdinalIgnoreCase);
                else hash.Add(StructuralComparisons.StructuralEqualityComparer.GetHashCode(value));
            return hash.ToHashCode();
        }
    }
}
