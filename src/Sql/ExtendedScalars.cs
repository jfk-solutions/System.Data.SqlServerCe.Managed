namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    DateTime? utcTimestamp;

    BoundScalar BindNullIf(BoundScalar left, BoundScalar right)
    {
        var result = left.Column with { Name = "", Nullable = true, Identity = null, Default = null };
        var common = UnionColumn(left.Column, right.Column);
        var collation = scalarDatabase?.Collation ?? result.Collation;
        object Evaluate(object[] row)
        {
            object first = left.Read(row);
            if (first is DBNull) return first;
            object second = right.Read(row);
            if (second is DBNull) return first;
            object a = first, b = second;
            // Convert only for comparison. Compare mixed numeric values
            // directly so they retain their original precision.
            if (left.Column.Type != right.Column.Type &&
                (first is string or bool or DateTime or byte[] or Guid || second is string or bool or DateTime or byte[] or Guid))
            {
                try
                {
                    if (left.Column.Type != common.Type) a = CastValue(a, left.Column, common, 0);
                    if (right.Column.Type != common.Type) b = CastValue(b, right.Column, common, 0);
                }
                catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
                {
                    throw ConversionError();
                }
            }
            return ComparePredicate(a, b, collation, false) == 0 ? DBNull.Value : first;
        }
        return new(result, Evaluate);
    }

    static readonly Column ScalarTextType = new("", CeType.NText, 8000, 0, true);

    static string ScalarText(object value, Column source) => value as string ??
        (string)CastValue(value, source, ScalarTextType, 0);

    static BoundScalar BindConcat(BoundScalar[] operands)
    {
        bool large = operands.Any(o => o.Column.Long);
        var result = new Column("", large ? CeType.NText : CeType.NVarChar, large ? 0 : 8000, 0, false);
        static string Part(BoundScalar operand, object[] row) =>
            operand.Read(row) is not DBNull and var value ? ScalarText(value, operand.Column) : "";
        object Evaluate(object[] row)
        {
            string a = Part(operands[0], row);
            string b = Part(operands[1], row);
            if (operands.Length == 2) return string.Concat(a, b);
            string c = Part(operands[2], row);
            if (operands.Length == 3) return string.Concat(a, b, c);
            var builder = new System.Text.StringBuilder(a).Append(b).Append(c);
            for (int i = 3; i < operands.Length; i++) builder.Append(Part(operands[i], row));
            return builder.ToString();
        }
        return new(result, Evaluate);
    }

    Scalar ReadTrim(int depth)
    {
        string name = Take("LEADING") ? "TRIM_LEADING" : Take("TRAILING") ? "TRIM_TRAILING" : "TRIM";
        bool directional = name != "TRIM" || Take("BOTH");
        Scalar? characters = directional && position < tokens.Count && Same(tokens[position], "FROM")
            ? null : ReadScalar(depth + 1);
        bool from = Take("FROM");
        if (directional && !from) throw Syntax();
        var text = from ? ReadScalar(depth + 1) : characters!;
        Require(")");
        return new(name, from && characters != null ? [text, characters] : [text]);
    }

    static BoundScalar BindTrim(string name, BoundScalar[] operands)
    {
        var result = operands[0].Column.Long ? new Column("", CeType.NText, 0, 0, true)
            : new Column("", CeType.NVarChar, 8000, 0, true);
        object Evaluate(object[] row)
        {
            object value = operands[0].Read(row);
            if (value is DBNull) return value;
            string text = ScalarText(value, operands[0].Column);
            if (operands.Length == 1) return name switch
            {
                "TRIM_LEADING" => text.TrimStart(' '),
                "TRIM_TRAILING" => text.TrimEnd(' '),
                _ => text.Trim(' ')
            };
            object chars = operands[1].Read(row);
            if (chars is DBNull) return chars;
            string trim = ScalarText(chars, operands[1].Column);
            int begin = 0, end = text.Length;
            if (name != "TRIM_TRAILING") while (begin < end && trim.Contains(text[begin])) begin++;
            if (name != "TRIM_LEADING") while (end > begin && trim.Contains(text[end - 1])) end--;
            return text[begin..end];
        }
        return new(result, Evaluate);
    }
}
