namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    Source ValuesSource(int depth, bool schemaOnly)
    {
        Require("(");
        Require("VALUES");
        var tuples = new List<BoundScalar[]>();
        do
        {
            Require("(");
            var tuple = new List<BoundScalar>();
            do
            {
                var expression = ReadScalar(depth + 1);
                var cell = BindScalar(expression, []);
                // AddWithValue has no declared scale. Retain the decimal
                // parameter's actual fractional digits when widening rows.
                if (cell.Parameter && expression.Constant?.Value is decimal amount)
                {
                    var number = AsNumeric(amount);
                    cell = cell with { Column = cell.Column with { Precision = number.Precision, Scale = number.Scale } };
                }
                tuple.Add(cell);
            } while (Take(","));
            Require(")");
            if (tuples.Count != 0 && tuple.Count != tuples[0].Length) throw Syntax();
            tuples.Add(tuple.ToArray());
        } while (Take(","));
        Require(")");
        string alias = Alias() ?? throw TokenError(position);
        Require("(");
        var names = Names();
        Require(")");
        if (names.Count != tuples[0].Length ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) throw Syntax();

        // Resolve the complete column before converting any row. This keeps
        // NULL from fixing its type and allows later rows to widen the result.
        var columns = new Column[names.Count];
        for (int i = 0; i < columns.Length; i++)
        {
            Column? type = null;
            int digits = 0, scale = 0;
            foreach (var tuple in tuples)
            {
                var cell = tuple[i];
                if (cell.NullLiteral) continue;
                var next = cell.Column;
                if (type == null) type = next;
                else
                {
                    var merged = UnionColumn(type, next);
                    CheckUnionTypes(type, next, merged, i, false);
                    type = merged;
                }
                var (precision, fraction) = next.Code switch
                {
                    CeType.Bit => (1, 0), CeType.TinyInt => (3, 0), CeType.SmallInt => (5, 0),
                    CeType.Int => (10, 0), CeType.BigInt => (19, 0), CeType.Money => (19, 4),
                    CeType.Numeric => ((int)next.Precision, (int)next.Scale), _ => (0, 0)
                };
                digits = Math.Max(digits, precision - fraction);
                scale = Math.Max(scale, fraction);
            }
            type ??= new("", CeType.Int, 4, 0, true);
            if (type.Code == CeType.Numeric && digits + scale > 0)
                type = type with { Precision = (byte)Math.Min(38, digits + scale), Scale = (byte)Math.Min(38 - digits, scale) };
            columns[i] = type with { Name = names[i], Nullable = true };
        }

        var rows = new List<Row>(schemaOnly ? 0 : tuples.Count);
        if (!schemaOnly)
        {
            foreach (var tuple in tuples)
            {
                var values = new object[columns.Length];
                for (int i = 0; i < values.Length; i++)
                {
                    var value = tuple[i].Read([]);
                    var source = tuple[i].Column;
                    var target = columns[i];
                    values[i] = value is DBNull || source.Code == target.Code && source.Size == target.Size &&
                        source.Scale == target.Scale && source.Precision == target.Precision ? value :
                        new UnionField(value, source, target).Read(true);
                }
                rows.Add(new(values, rows.Count));
            }
        }
        return new(Fields(alias, columns), rows, null);
    }
}
