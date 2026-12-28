namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    bool StartsSplit => position + 1 < tokens.Count && Same(tokens[position], "STRING_SPLIT") && tokens[position + 1] == "(";

    Source SplitSource(int depth, bool schemaOnly, Source? input = null, Field[]? local = null, bool outer = false)
    {
        Require("STRING_SPLIT");
        Require("(");
        var text = BindScalar(ReadScalar(depth + 1), input?.Fields ?? []);
        Require(",");
        var separator = BindScalar(ReadScalar(depth + 1), input?.Fields ?? []);
        bool ordinal = false;
        if (Take(",") && !Take("0"))
        {
            Require("1");
            ordinal = true;
        }
        Require(")");
        string alias = Alias() ?? "STRING_SPLIT";
        string valueName = "value", ordinalName = "ordinal";
        if (Take("("))
        {
            valueName = Identifier();
            if (ordinal)
            {
                Require(",");
                ordinalName = Identifier();
                if (Same(valueName, ordinalName)) throw Syntax();
            }
            Require(")");
        }
        local ??= [];
        var value = new Column(valueName, text.Column.Long ? CeType.NText : CeType.NVarChar,
            text.Column.Long ? 0 : text.Column.Type == typeof(string) ? text.Column.Size : 8000, 0, true);
        Field[] fields = ordinal
            ? [.. local, new(alias, value), new(alias, new(ordinalName, CeType.BigInt, 8, 0, outer))]
            : [.. local, new(alias, value)];

        IEnumerable<Row> Tokens(object[] row)
        {
            // Correlated APPLY can expose ancestor fields for binding. Return
            // only the local columns before appending each split value.
            object[] prefix = row.Length == local.Length ? row : row[..local.Length];
            object delimiter = separator.Read(row);
            if (delimiter is not string { Length: 1 } symbol || symbol[0] == '\0')
                throw InvalidArgument("STRING_SPLIT", 2);
            object source = text.Read(row);
            string content = source is DBNull ? "" : ScalarText(source, text.Column);
            if (content.Length == 0)
            {
                if (outer) yield return new(ordinal ? [.. prefix, DBNull.Value, DBNull.Value] : [.. prefix, DBNull.Value], -1);
                yield break;
            }
            int start = 0;
            long number = 1;
            while (true)
            {
                int end = content.IndexOf(symbol[0], start);
                string piece = end < 0 ? content[start..] : content[start..end];
                yield return new(ordinal ? [.. prefix, piece, number++] : [.. prefix, piece], -1);
                if (end < 0) break;
                start = end + 1;
            }
        }
        return new(fields, schemaOnly ? [] : input == null ? Tokens([]) : input.Rows.SelectMany(row => Tokens(row.Values)), null);
    }
}
