using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // Only parse literal values and known zero-argument functions. Catalog
    // expressions must never be executed as arbitrary SQL statements.
    string DefaultExpression()
    {
        int start = position;
        while (Take("(")) { }
        int depth = position - start;
        if (Take("GETDATE") || Take("NEWID"))
        {
            Require("(");
            Require(")");
        }
        else if (!Take("NULL"))
        {
            string token = Next();
            if (!token.EndsWith('\'') && !IsNumericToken(token))
                throw Syntax();
        }
        while (depth-- > 0) Require(")");
        return string.Concat(tokens.Skip(start).Take(position - start));
    }

    internal static object DefaultValue(Column column)
    {
        if (column.Default == null) return column.RowGuid ? Guid.NewGuid() : DBNull.Value;
        using var command = new SqlCeCommand(column.Default);
        var expression = new Statement(command);
        while (expression.Take("(")) { }
        int depth = expression.position;
        object value;
        try { value = expression.Value(column); }
        catch (FormatException) { throw InvalidColumnValue(); }
        catch (OverflowException) { throw ArithmeticError(-2147217900); }
        while (depth-- > 0) expression.Require(")");
        if (expression.position != expression.tokens.Count) throw Syntax();
        return value;
    }

    string? ColumnDefault()
    {
        if (position + 2 < tokens.Count && tokens[position + 2].Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)
            && Take("CONSTRAINT"))
            Identifier(); // CE generates the internal DF name even for named defaults.
        return Take("DEFAULT") ? DefaultExpression() : null;
    }
}

internal sealed partial class Sdf
{
    static string? ReadDefault(byte[] column) => (column[10] & 64) == 0 ? Name(column, 2) : null;

    void AddDefault(string table, Column column, ref byte[] descriptor, ref int objectId, bool validate = true,
        string? constraintName = null)
    {
        string expression = column.Default!;
        if (column.Identity != null || expression.Contains('\0') || expression.Length > 4000)
            throw new ArgumentException("Invalid default expression.");
        if (validate && Statement.DefaultValue(column) is string text && !column.Long && text.Length > column.Size / 2)
            throw new ArgumentException("Default value exceeds column size.");

        AppendCatalogText(ref descriptor, 2, expression);
        descriptor[10] = 0;

        // A separate kind-3 constraint points back to the column by name.
        string suffix = $"__{++objectId:X16}";
        string name = constraintName ?? ("DF__" + table[..Math.Min(table.Length, 124 - suffix.Length)] + suffix);
        var constraint = CatalogRecord(table, name);
        constraint[8] = 128;
        constraint[9] = constraint[10] = 255;
        constraint[11] = 191;
        constraint[12] = 211;
        constraint[15] = 8;
        WriteInt64BigEndian(constraint.AsSpan(17), objectId + 2);
        constraint[25] = constraint[26] = 255;
        constraint[61] = 3;
        constraint.AsSpan(65, 8).Fill(255);
        AppendCatalogText(ref constraint, 9, column.Name);
        catalog.Add(constraint);
        objectId += 3;
    }
}
