using System.Globalization;
using System.Numerics;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    sealed record Literal(Column Type, object Value);
    readonly record struct Projection(Reference Ref, string? Alias, string? Function, Literal? Constant, Scalar? Compute = null);

    Literal? AggregateLiteral(bool unsigned = false)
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
        if (!char.IsDigit(token[0]) && token[0] is not ('+' or '-')) return null;
        Next();
        if (!token.Contains('.') && int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out int integer) && integer != int.MinValue)
            return new(new("", CeType.Int, 4, 0, false), integer);
        string digits = token.TrimStart('+', '-', '0');
        int point = digits.IndexOf('.');
        int scale = point < 0 ? 0 : digits.Length - point - 1;
        int precision = digits.Length - (point < 0 ? 0 : 1);
        if (precision > 38) throw Syntax();
        return new(new("", CeType.Numeric, 19, 0, false, (byte)precision, (byte)scale),
            decimal.Parse(token, CultureInfo.InvariantCulture));
    }

    bool IsAggregate => position + 1 < tokens.Count && tokens[position + 1] == "(" &&
        tokens[position].ToUpperInvariant() is "COUNT" or "MIN" or "MAX" or "SUM" or "AVG";

    Projection ReadProjection(bool allowAlias)
    {
        if (IsScalar)
        {
            var expression = ReadScalar();
            return new(default, allowAlias ? Alias() : null, null, null, expression);
        }
        string? function = IsAggregate ? Next().ToUpperInvariant() : null;
        if (function != null) Require("(");
        var constant = function == null ? null : AggregateLiteral();
        var item = constant == null ? ReadReference() : new Reference(null, "");
        if (function != null)
        {
            if (item.Name == "*" && (item.Source != null || function != "COUNT")) throw Syntax();
            Require(")");
        }
        return new(item, allowAlias && (function != null || item.Name != "*") ? Alias() : null, function, constant);
    }

    sealed record Aggregate(string Function, int Index, Column Result, Column? Input, object? Constant)
    {
        internal static Column Type(string function, Column? input)
        {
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

        internal object Evaluate(IEnumerable<Row> rows)
        {
            if (Function == "COUNT")
                return Constant is DBNull ? 0 : Index < 0 ? rows.Count() : rows.Count(r => r.Values[Index] is not DBNull);
            var values = rows.Select(r => Constant ?? r.Values[Index]).Where(v => v is not DBNull);
            if (Function is "MIN" or "MAX")
            {
                object best = DBNull.Value;
                foreach (var value in values)
                    if (best is DBNull || (Function == "MAX" ? Compare(value, best, Result.LatinSort) > 0 : Compare(value, best, Result.LatinSort) < 0))
                        best = value;
                return best;
            }
            try
            {
                int count = 0, scale = 0;
                long integer = 0;
                double floating = 0;
                BigInteger numeric = 0;
                foreach (object value in values)
                {
                    count++;
                    switch (Result.Code)
                    {
                        case CeType.Int: integer = checked((int)integer + Convert.ToInt32(value)); break;
                        case CeType.BigInt: integer = checked(integer + (long)value); break;
                        case CeType.Money: integer = checked(integer + (long)((decimal)value * 10000m)); break;
                        case CeType.Float: floating += Convert.ToDouble(value); break;
                        case CeType.Numeric:
                            var bits = decimal.GetBits((decimal)value);
                            int digits = (bits[3] >> 16) & 255;
                            BigInteger n = ((BigInteger)(uint)bits[2] << 64) |
                                ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
                            if (digits > scale)
                            {
                                numeric *= BigInteger.Pow(10, digits - scale);
                                scale = digits;
                            }
                            numeric += (bits[3] < 0 ? -n : n) * BigInteger.Pow(10, scale - digits);
                            break;
                    }
                }
                if (count == 0) return DBNull.Value;
                int divisor = Function == "AVG" ? count : 1;
                switch (Result.Code)
                {
                    case CeType.Int: return (int)(integer / divisor);
                    case CeType.BigInt: return integer / divisor;
                    case CeType.Money: return (integer / divisor) / 10000m;
                    case CeType.Float: return floating / divisor;
                    default: return DecimalResult(numeric, scale, divisor);
                }
            }
            catch (OverflowException)
            {
                throw new SqlCeException(new SqlCeError(25901, -2147467259,
                    "Expression evaluation caused an overflow. [ Name of function (if known) =  ]", ["", "", ""]));
            }
        }

        // Divide at the CE result scale before converting to the CLR decimal.
        decimal DecimalResult(BigInteger value, int scale, int count)
        {
            BigInteger divisor = count;
            int digits = Result.Scale;
            bool round = false;
            if (Function == "AVG")
            {
                // CE truncates the quotient at an intermediate scale. Only
                // narrowing it to the declared scale introduces rounding.
                int precision = Input!.Precision;
                int quotientScale = Math.Max(6, Input.Scale + Math.Min(precision + 4, Math.Max(0, 35 - precision)));
                round = quotientScale > digits;
                digits = Math.Min(digits, quotientScale);
            }
            if (digits >= scale) value *= BigInteger.Pow(10, digits - scale);
            else divisor *= BigInteger.Pow(10, scale - digits);
            var n = BigInteger.DivRem(BigInteger.Abs(value), divisor, out var remainder);
            if (round && remainder * 2 >= divisor) n++;
            if (n >= BigInteger.Pow(10, Result.Precision)) throw new OverflowException();
            while ((digits > 28 || n >> 96 != 0) && digits > 0 && n % 10 == 0)
            {
                n /= 10;
                digits--;
            }
            if (digits > 28 || n >> 96 != 0) throw new OverflowException();
            return new decimal((int)(uint)(n & uint.MaxValue), (int)(uint)((n >> 32) & uint.MaxValue),
                (int)(uint)(n >> 64), value.Sign < 0, (byte)digits);
        }
    }

    sealed class GroupPlan(Field[] input, int[] keys, bool latin)
    {
        readonly List<Aggregate> aggregates = [];
        internal readonly Field[] Keys = keys.Select(i => input[i]).ToArray();

        internal (int Index, Column Column) Bind(Projection item)
        {
            if (item.Function == null)
            {
                if (item.Ref.Name == "*") throw Syntax();
                int key = Array.IndexOf(keys, Resolve(input, item.Ref));
                if (key < 0)
                    throw new SqlCeException(new SqlCeError(25515, -2147217900,
                        "In aggregate and grouping expressions, the SELECT clause can contain only aggregates " +
                        $"and grouping expressions. [ Select clause = {item.Ref.Source},{item.Ref.Name} ]",
                        [item.Ref.Source ?? "", item.Ref.Name, ""]));
                return (key, Keys[key].Column);
            }
            int index = item.Constant != null || item.Ref.Name == "*" ? -1 : Resolve(input, item.Ref);
            var column = index < 0 ? item.Constant?.Type : input[index].Column;
            var result = Aggregate.Type(item.Function, column);
            var aggregate = new Aggregate(item.Function, index, result, column, item.Constant?.Value);
            int slot = aggregates.IndexOf(aggregate);
            if (slot < 0)
            {
                slot = aggregates.Count;
                aggregates.Add(aggregate);
            }
            return (keys.Length + slot, result);
        }

        internal IEnumerable<Row> Evaluate(IEnumerable<Row> source)
        {
            Row Project(object[] key, IEnumerable<Row> rows) =>
                new([.. key, .. aggregates.Select(a => a.Evaluate(rows))], -1);
            if (keys.Length == 0)
            {
                // A scalar aggregate produces one row even for an empty input.
                yield return Project([], aggregates.Count == 1 ? source : source.ToArray());
                yield break;
            }
            foreach (var group in source.GroupBy(row => keys.Select(i => row.Values[i]).ToArray(), new ValueComparer(latin)))
                yield return Project(group.Key, group);
        }
    }
}
