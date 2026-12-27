namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // A UNION inside a predicate belongs to that subquery. Quoted names
    // and literals are already single tokens, including their delimiters.
    bool HasSetOperator()
    {
        int nesting = 0;
        for (int i = position; i < tokens.Count; i++)
        {
            string token = tokens[i];
            if (token == "(") nesting++;
            else if (token == ";" || token == ")" && --nesting < 0) break;
            else if (nesting == 0 && token.ToUpperInvariant() is "UNION" or "INTERSECT" or "EXCEPT") return true;
        }
        return false;
    }

    bool StartsQuery()
    {
        int i = position;
        while (i < tokens.Count && tokens[i] == "(") i++;
        return i < tokens.Count && Same(tokens[i], "SELECT");
    }

    sealed record Branch(DataTable Schema, Column[] Types, IEnumerable<object[]> Rows, UnionReaderPlan? Plan = null);

    // Consecutive UNION ALL branches share a conversion boundary. A distinct
    // operator consumes its inputs but must not force later branches to convert.
    sealed class UnionReaderPlan
    {
        UnionReaderPlan? parent;
        bool materialized;
        internal bool FieldAccess => !materialized && (parent?.FieldAccess ?? true);
        internal void Materialize() => materialized = true;

        internal static UnionReaderPlan Join(UnionReaderPlan? left, UnionReaderPlan? right)
        {
            if (left == null) return right ?? new();
            // Only independent parenthesized chains can have two plans.
            if (right != null) right.parent = left;
            return left;
        }
    }

    internal abstract class DeferredField
    {
        internal abstract object Read(bool materialize = false);
    }

    sealed class UnionField(object value, Column input, Column target) : DeferredField
    {
        internal override object Read(bool materialize = false)
        {
            if (value is DeferredField previous) value = previous.Read(materialize);
            try { return CastValue(value, input, target, 0); }
            catch (Exception e) when (e is ArithmeticException or SqlTypes.SqlTypeException)
            {
                throw materialize ? ArithmeticError(-2147217900) : ArithmeticError();
            }
            catch (Exception e) when (e is FormatException or InvalidCastException ||
                materialize && e is SqlCeException { NativeError: 26306 })
            {
                throw materialize ? UnionConversionError() : ConversionError();
            }
        }
    }

    DataTable Select(Sdf db, CommandBehavior behavior, bool forResultSet, int depth = 0, Subquery? query = null,
        bool insertSource = false, string? derivedAlias = null, bool bufferDerived = false)
    {
        if (depth > 64 || position >= tokens.Count) throw Syntax();
        if (tokens[position] != "(" && !HasSetOperator())
            return SelectCore(db, behavior, forResultSet, depth, query, insertSource, derivedAlias, bufferDerived: bufferDerived);

        // Each pair of parentheses has its own duplicate elimination boundary.
        // ORDER BY and paging are parsed once, after the complete expression.
        bool reader = query == null && !insertSource && (bufferDerived || (forwardReader || forResultSet) && depth == 0);
        int count = 0;
        bool constantBranch = false, tableBranch = false;
        Branch Part(int level)
        {
            if (level > 64) throw Syntax();
            if (Take("("))
            {
                var nested = Chain(level + 1);
                if (!Take(")")) throw TokenError(position);
                return nested;
            }
            if (++count > 1024) throw Syntax();
            IEnumerable<object[]> rows = [];
            var schema = SelectCore(db, behavior & ~CommandBehavior.KeyInfo, false, level, query,
                insertSource, derivedAlias, values => rows = values);
            constantBranch |= schema.TableName.Length == 0;
            tableBranch |= schema.TableName.Length != 0;
            return new(schema, UnionColumns(schema), rows);
        }

        // INTERSECT binds more tightly than UNION and EXCEPT.
        Branch Intersection(int level)
        {
            var left = Part(level);
            while (Take("INTERSECT"))
            {
                Take("DISTINCT");
                var right = Part(level);
                using var unused = right.Schema;
                left = Combine(left, right, "INTERSECT", db.Collation, reader);
            }
            return left;
        }

        Branch Chain(int level)
        {
            var left = Intersection(level);
            while (position < tokens.Count && tokens[position].ToUpperInvariant() is "UNION" or "EXCEPT")
            {
                string operation = Next().ToUpperInvariant();
                if (operation == "UNION" && Take("ALL")) operation = "ALL";
                else Take("DISTINCT");
                var right = Intersection(level);
                using var unused = right.Schema;
                left = Combine(left, right, operation, db.Collation, reader);
            }
            return left;
        }

        var combined = Chain(depth);
        using var first = combined.Schema;
        var rows = combined.Rows;
        var types = combined.Types;
        var result = new DataTable(first.TableName);
        for (int i = 0; i < types.Length; i++)
        {
            var column = result.Columns.Add(first.Columns[i].ColumnName, types[i].ResultType);
            column.Caption = first.Columns[i].Caption;
            column.ExtendedProperties["Column"] = types[i];
            if (first.Columns[i].ExtendedProperties["Origin"] is ColumnOrigin origin)
                column.ExtendedProperties["Origin"] = origin;
            if (first.Columns[i].ExtendedProperties["Expression"] is true)
                column.ExtendedProperties["Expression"] = true;
        }
        if (behavior.HasFlag(CommandBehavior.KeyInfo)) db.DescribeKeys(result);
        bool ordered = Take("ORDER");
        if (forResultSet)
        {
            result.ExtendedProperties["CursorShape"] = !constantBranch ? CursorShape.Union :
                combined.Plan == null ? CursorShape.Distinct :
                ordered ? CursorShape.SortedUnion : CursorShape.ConstantUnion;
            if (constantBranch && tableBranch)
                result.ExtendedProperties["UnionTableFirst"] = first.TableName.Length != 0;
        }
        if (ordered) combined.Plan?.Materialize();
        if (ordered) rows = OrderUnion(rows, first, types, db.Collation);
        var (offset, limit) = ReadPaging(ordered, false, int.MaxValue, query != null || derivedAlias != null, false);
        if (behavior.HasFlag(CommandBehavior.SchemaOnly)) return result;
        if (behavior.HasFlag(CommandBehavior.SingleRow)) limit = Math.Min(1, limit);
        rows = rows.Skip(offset).Take(limit);
        if (query != null)
        {
            query.Choices = query.Existence || query.IsApply ? rows : rows.Select(row => row[0]);
            return result;
        }
        try
        {
            // A nested distinct branch can fail while the outer UNION ALL
            // collects rows, before any of the deferred fields are accessed.
            if (combined.Plan is { FieldAccess: true })
                result.ExtendedProperties[RowBufferKey(derivedAlias, forResultSet)] = rows.ToList();
            else
                foreach (var row in rows) result.Rows.Add(row);
        }
        catch (SqlCeException e) when (reader && derivedAlias == null && e.NativeError is 26306 or 25901)
        {
            result.Rows.Clear();
            result.ExtendedProperties["ReadError"] = e;
        }
        return result;
    }

    internal static SqlCeException UnionWidthError(int first, int other)
    {
        var error = new SqlCeError(25557, -2147217900,
            "Expressions combined by a UNION operator must have the same number of columns. " +
            $"[ Number of columns in first UNION expression = {first}, Number of columns in other UNION expression = {other} ]",
            ["", "", ""]);
        error.NumericErrorParameters[0] = first;
        error.NumericErrorParameters[1] = other;
        return new SqlCeException(error);
    }

    static Branch Combine(Branch left, Branch right, string operation, TextSort collation, bool reader)
    {
        UnionReaderPlan? plan = null;
        if (reader && operation == "ALL")
            plan = UnionReaderPlan.Join(left.Plan, right.Plan);
        else
        {
            left.Plan?.Materialize();
            right.Plan?.Materialize();
        }
        var types = left.Types;
        var other = right.Types;
        if (types.Length != other.Length) throw UnionWidthError(types.Length, other.Length);
        var merged = new Column[types.Length];
        for (int i = 0; i < merged.Length; i++)
        {
            merged[i] = UnionColumn(types[i], other[i]);
            if (operation is "ALL" or "UNION")
                CheckUnionTypes(types[i], other[i], merged[i], i, operation == "UNION");
        }
        // Avoid nesting one converting iterator per SELECT in a bulk insert.
        var prefix = types.SequenceEqual(merged) ? left.Rows : ConvertUnion(left.Rows, types, merged, operation == "ALL", plan);
        var suffix = ConvertUnion(right.Rows, other, merged, operation == "ALL", plan);
        var rows = operation switch
        {
            "INTERSECT" => prefix.Intersect(suffix, new ValueComparer(collation)),
            "EXCEPT" => prefix.Except(suffix, new ValueComparer(collation)),
            "UNION" => prefix.Concat(suffix).Distinct(new ValueComparer(collation)),
            _ => prefix.Concat(suffix)
        };
        if (operation != "ALL")
            rows = rows.OrderBy(row => row, Comparer<object[]>.Create((a, b) => CompareUnion(a, b, collation)));
        return new(left.Schema, merged, rows, plan);
    }

    static Column[] UnionColumns(DataTable table) => table.Columns.Cast<DataColumn>()
        .Select(c => (Column)c.ExtendedProperties["Column"]!).ToArray();

    static int CompareUnion(object[] a, object[] b, TextSort collation)
    {
        for (int i = 0; i < a.Length; i++)
        {
            int order = Compare(a[i], b[i], collation);
            if (order != 0) return order;
        }
        return 0;
    }

    IEnumerable<object[]> OrderUnion(IEnumerable<object[]> rows, DataTable table, Column[] types, TextSort collation)
    {
        Require("BY");
        IOrderedEnumerable<object[]>? sorted = null;
        do
        {
            if (position < tokens.Count && tokens[position].All(char.IsDigit) && !HasArithmetic)
                throw PageError(25547, "ORDER BY <column number> not supported.");
            if (IsScalar) throw PageError(25638,
                "ORDER BY items must appear in the select list if the statement contains a UNION.");
            var item = ReadReference();
            int index = item.Source == null ? table.Columns.IndexOf(item.Name) : -1;
            if (index < 0 || table.Columns[index].ExtendedProperties["Unnamed"] is true)
                index = Resolve(Fields(table.TableName, types), item);
            CheckSortType(types[index]);
            bool desc = Take("DESC");
            if (!desc) Take("ASC");
            var comparer = Comparer<object>.Create((a, b) => desc ? Compare(b, a, collation) : Compare(a, b, collation));
            sorted = sorted == null ? rows.OrderBy(r => r[index], comparer) : sorted.ThenBy(r => r[index], comparer);
        } while (Take(","));
        return sorted;
    }

    static void CheckUnionTypes(Column left, Column right, Column target, int ordinal, bool distinct)
    {
        if (distinct && left.Long)
            throw new SqlCeException(new SqlCeError(25957, -2147467259,
                "The ntext and image data types can be used in select list of UNION only when ALL option is specified.",
                ["", "", ""]));
        if (left.Code == right.Code) return;
        var source = target.Code == left.Code ? right : left;
        bool untyped = source is { Code: CeType.VarBinary, Size: 0 };
        bool compatible = target.Code switch
        {
            CeType.NText => source.Code is CeType.NChar or CeType.NVarChar,
            CeType.Image => source.Type == typeof(byte[]),
            CeType.UniqueIdentifier => source.Code is CeType.Binary or CeType.VarBinary or CeType.RowVersion
                or CeType.NChar or CeType.NVarChar,
            CeType.Real or CeType.Float when source.Type == typeof(byte[]) => false,
            _ => !source.Long && source.Code != CeType.UniqueIdentifier
        };
        if (!compatible && !untyped)
        {
            string a = left.Code.ToString().ToLowerInvariant(), b = right.Code.ToString().ToLowerInvariant();
            var error = new SqlCeError(25949, -2147217900,
                $"The expressions in UNION are not compatible. [ Expression ordinal = {ordinal}, Type of left expression = {a}, Type of right expression = {b} ]",
                [a, b, ""]);
            error.NumericErrorParameters[0] = ordinal;
            throw new SqlCeException(error);
        }
        if (distinct && target.Long)
            throw new SqlCeException(new SqlCeError(25548, -2147467259,
                "DISTINCT cannot be used with ntext and image data.", ["", "", ""]));
        if (!compatible || source.Code == CeType.RowVersion && target.Code == CeType.UniqueIdentifier)
        {
            string from = source.Code.ToString().ToLowerInvariant(), to = target.Code.ToString().ToLowerInvariant();
            throw new SqlCeException(new SqlCeError(25947, -2147217891,
                $"The conversion is not supported. [ Type to convert from (if known) = {from}, Type to convert to (if known) = {to} ]",
                [from, to, ""]));
        }
    }

    static Column UnionColumn(Column first, Column second)
    {
        static int Rank(CeType code) => code switch
        {
            CeType.DateTime => 15, CeType.Float => 14, CeType.Real => 13, CeType.Numeric => 12,
            CeType.Money => 11, CeType.BigInt => 10, CeType.Int => 9, CeType.SmallInt => 8,
            CeType.TinyInt => 7, CeType.Bit => 6, CeType.UniqueIdentifier => 5, CeType.NText => 4,
            CeType.NVarChar => 3, CeType.NChar => 2, CeType.Image => 1, CeType.Binary => 0,
            CeType.VarBinary => -1, _ => -2
        };
        var target = Rank(first.Code) >= Rank(second.Code) ? first : second;
        if (first.Code == CeType.VarBinary && first.Size == 0) target = second;
        else if (second.Code == CeType.VarBinary && second.Size == 0) target = first;
        else if (first.Code == CeType.Numeric && second.Code == CeType.Numeric &&
            (first.Precision != second.Precision || first.Scale != second.Scale))
        {
            int digits = Math.Max(first.Precision - first.Scale, second.Precision - second.Scale);
            byte scale = Math.Max(first.Scale, second.Scale);
            target = target with { Precision = (byte)Math.Min(38, digits + scale + 1), Scale = scale };
        }
        else if (first.Type == second.Type && first.Code != CeType.Numeric && second.Code != CeType.Numeric)
            target = target with { Size = Math.Max(first.Size, second.Size) };
        return target with { Name = first.Name, Nullable = first.Nullable, Identity = null, Default = null };
    }

    static SqlCeException UnionConversionError()
    {
        var error = new SqlCeError(26306, -2147217900,
            "Data conversion failed. [ OLE DB status value (if known) = 2 ]", ["", "", ""]);
        error.NumericErrorParameters[0] = 2;
        return new SqlCeException(error);
    }

    static IEnumerable<object[]> ConvertUnion(IEnumerable<object[]> rows, Column[] input, Column[] target,
        bool all = false, UnionReaderPlan? plan = null)
    {
        bool fieldAccess = plan is { FieldAccess: true };
        foreach (var row in rows)
        {
            for (int i = 0; i < row.Length; i++)
            {
                // UNION ALL streams fixed binary fields at their original width.
                // A distinct UNION compares them at the merged column width.
                if (all && input[i].Code == CeType.Binary && target[i].Code == CeType.Binary) continue;
                if (row[i] is DBNull || input[i].Code == target[i].Code && input[i].Size == target[i].Size &&
                    input[i].Scale == target[i].Scale && input[i].Precision == target[i].Precision) continue;
                if (fieldAccess)
                {
                    row[i] = new UnionField(row[i], input[i], target[i]);
                    continue;
                }
                try { row[i] = CastValue(row[i], input[i], target[i], 0); }
                catch (Exception e) when (e is ArithmeticException or SqlTypes.SqlTypeException)
                {
                    throw ArithmeticError(-2147217900);
                }
                catch (Exception e) when (e is FormatException or InvalidCastException ||
                    (!all || plan != null) && e is SqlCeException { NativeError: 26306 })
                {
                    throw UnionConversionError();
                }
            }
            yield return row;
        }
    }
}
