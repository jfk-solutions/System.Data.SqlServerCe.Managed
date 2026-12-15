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

    sealed record Branch(DataTable Schema, Column[] Types, IEnumerable<object[]> Rows);

    DataTable Select(Sdf db, CommandBehavior behavior, bool forResultSet, int depth = 0, Subquery? query = null,
        bool insertSource = false, string? derivedAlias = null)
    {
        if (depth > 64 || position >= tokens.Count) throw Syntax();
        if (tokens[position] != "(" && !HasSetOperator())
            return SelectCore(db, behavior, forResultSet, depth, query, insertSource, derivedAlias);

        // Each pair of parentheses has its own duplicate elimination boundary.
        // ORDER BY and paging are parsed once, after the complete expression.
        int count = 0;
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
                left = Combine(left, right, "INTERSECT", db.Collation);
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
                left = Combine(left, right, operation, db.Collation);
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
        if (forResultSet) result.ExtendedProperties["CursorShape"] = CursorShape.Union;
        bool ordered = Take("ORDER");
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
        foreach (var row in rows) result.Rows.Add(row);
        return result;
    }

    static Branch Combine(Branch left, Branch right, string operation, TextSort collation)
    {
        var types = left.Types;
        var other = right.Types;
        if (types.Length != other.Length)
        {
            var error = new SqlCeError(25557, -2147217900,
                "Expressions combined by a UNION operator must have the same number of columns. " +
                $"[ Number of columns in first UNION expression = {types.Length}, Number of columns in other UNION expression = {other.Length} ]",
                ["", "", ""]);
            error.NumericErrorParameters[0] = types.Length;
            error.NumericErrorParameters[1] = other.Length;
            throw new SqlCeException(error);
        }
        var merged = types.Zip(other, UnionColumn).ToArray();
        // Avoid nesting one converting iterator per SELECT in a bulk insert.
        var prefix = types.SequenceEqual(merged) ? left.Rows : ConvertUnion(left.Rows, types, merged);
        var suffix = ConvertUnion(right.Rows, other, merged);
        var rows = operation switch
        {
            "INTERSECT" => prefix.Intersect(suffix, new ValueComparer(collation)),
            "EXCEPT" => prefix.Except(suffix, new ValueComparer(collation)),
            "UNION" => prefix.Concat(suffix).Distinct(new ValueComparer(collation)),
            _ => prefix.Concat(suffix)
        };
        if (operation != "ALL")
            rows = rows.OrderBy(row => row, Comparer<object[]>.Create((a, b) => CompareUnion(a, b, collation)));
        return new(left.Schema, merged, rows);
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
            bool desc = Take("DESC");
            if (!desc) Take("ASC");
            var comparer = Comparer<object>.Create((a, b) => desc ? Compare(b, a, collation) : Compare(a, b, collation));
            sorted = sorted == null ? rows.OrderBy(r => r[index], comparer) : sorted.ThenBy(r => r[index], comparer);
        } while (Take(","));
        return sorted;
    }

    static Column UnionColumn(Column first, Column second)
    {
        static int Rank(CeType code) => code switch
        {
            CeType.DateTime => 15, CeType.Float => 14, CeType.Real => 13, CeType.Numeric => 12,
            CeType.Money => 11, CeType.BigInt => 10, CeType.Int => 9, CeType.SmallInt => 8,
            CeType.TinyInt => 7, CeType.Bit => 6, CeType.UniqueIdentifier => 5, CeType.NText => 4,
            CeType.NVarChar => 3, CeType.NChar => 2, CeType.Image => 1, CeType.VarBinary => 0, _ => -1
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

    static IEnumerable<object[]> ConvertUnion(IEnumerable<object[]> rows, Column[] input, Column[] target)
    {
        foreach (var row in rows)
        {
            for (int i = 0; i < row.Length; i++)
            {
                if (row[i] is DBNull || input[i].Code == target[i].Code && input[i].Size == target[i].Size &&
                    input[i].Scale == target[i].Scale && input[i].Precision == target[i].Precision) continue;
                try { row[i] = CastValue(row[i], input[i], target[i], 0); }
                catch (Exception e) when (e is ArithmeticException or SqlTypes.SqlTypeException)
                {
                    throw ArithmeticError(-2147217900);
                }
                catch (Exception e) when (e is FormatException or InvalidCastException)
                {
                    var error = new SqlCeError(26306, -2147217900,
                        "Data conversion failed. [ OLE DB status value (if known) = 2 ]", ["", "", ""]);
                    error.NumericErrorParameters[0] = 2;
                    throw new SqlCeException(error);
                }
            }
            yield return row;
        }
    }
}
