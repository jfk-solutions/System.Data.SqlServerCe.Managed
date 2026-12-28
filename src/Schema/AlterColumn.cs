using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    internal static Func<object[], object> ColumnConversion(Column source, Column target, int ordinal) =>
        BindConversion(target, [new(source, row => row[ordinal])], altering: true).Read;

    // ALTER COLUMN uses a different conversion contract from scalar CAST.
    static object AlterValue(object value, Column source, Column target)
    {
        if (value is string text)
        {
            if (target.Code == CeType.Bit)
            {
                if (Same(text, "TRUE")) return true;
                if (Same(text, "FALSE")) return false;
                var digits = text.AsSpan().TrimEnd(' ');
                if (digits.ContainsAnyExceptInRange('0', '9')) throw InvalidColumnValue(-2147217913);
                return digits.ContainsAnyExcept('0');
            }
            if (target.Code == CeType.TinyInt && long.TryParse(text, Globalization.NumberStyles.Integer,
                Globalization.CultureInfo.InvariantCulture, out long integer)) value = integer;
            if (target.Code == CeType.Money) return AlterTextMoney(text, source.Size);
            if (target.Code == CeType.Numeric && string.IsNullOrWhiteSpace(text)) throw ConversionError(25906);
        }
        if (source.Code == CeType.Numeric && target.Code == CeType.Money)
        {
            // ALTER rounds numeric midpoints to even. Preserve all 38 digits
            // until the final rounding step, including near the money limits.
            var number = value is SqlTypes.SqlDecimal sql ? sql : new SqlTypes.SqlDecimal((decimal)value);
            if (number.Scale <= 28 && number.Precision <= 28)
                return decimal.FromOACurrency(decimal.ToOACurrency(number.Value));
            var units = Unscaled(number);
            if (number.Scale > 4)
            {
                var divisor = BigInteger.Pow(10, number.Scale - 4);
                units = BigInteger.DivRem(units, divisor, out var remainder);
                int comparison = (BigInteger.Abs(remainder) * 2).CompareTo(divisor);
                if (comparison > 0 || comparison == 0 && !units.IsEven) units += remainder.Sign;
            }
            else units *= BigInteger.Pow(10, 4 - number.Scale);
            return decimal.FromOACurrency((long)units);
        }
        // The int path checks the OLE Automation range before applying the
        // two-day epoch adjustment. Bigint uses SQL datetime days directly.
        if (target.Code == CeType.DateTime && value is int dateDays &&
            (dateDays < -657434 || dateDays > SqlTypes.SqlDateTime.MaxValue.DayTicks + 2))
            throw ArithmeticError(-2147217900);
        if (target.Code == CeType.DateTime && value is long days)
        {
            if (days < SqlTypes.SqlDateTime.MinValue.DayTicks || days > SqlTypes.SqlDateTime.MaxValue.DayTicks)
                throw new SqlCeException(new SqlCeError(25927, -2147217900,
                    "An overflow might have occurred while converting bigint to datetime.", ["", "", ""]));
            return new SqlTypes.SqlDateTime((int)days, 0).Value;
        }
        try
        {
            return CastValue(value, source, target, 0, altering: source.Code != CeType.DateTime);
        }
        catch (SqlCeException e) when (e.NativeError == 25953)
        {
            throw new SqlCeException(new SqlCeError(e.NativeError, -2147217900, e.Message, ["", "", ""]));
        }
        catch (SqlCeException e) when (e.NativeError == 26306 && value is byte[] && target.Code == CeType.Numeric)
        {
            throw InvalidColumnValue();
        }
        catch (SqlCeException e) when (e.NativeError == 25920 && target.Type == typeof(string))
        {
            switch (source.Code)
            {
                case CeType.UniqueIdentifier: throw ArithmeticError();
                case CeType.Money: throw new SqlCeException(new SqlCeError(0, -2147467259, "Unknown error", ["", "", ""]));
                case CeType.Float:
                case CeType.Real: throw new SqlCeException(new SqlCeError(25613, -2147467259,
                    "A conversion from float to string data failed.", ["", "", ""]));
                default: throw;
            }
        }
        catch (FormatException) when (target.Code is CeType.Money or CeType.Numeric)
        {
            throw ConversionError(target.Code == CeType.Money ? 25906 : 26306);
        }
        catch (Exception e) when (target.Code == CeType.Numeric && value is long or string &&
            e is ArithmeticException or SqlTypes.SqlTypeException)
        {
            throw ArithmeticError();
        }
    }

    static decimal AlterTextMoney(ReadOnlySpan<char> text, int size)
    {
        bool full = text.Length * 2 == size;
        text = text.Trim();
        if (text.IsEmpty && full) return 0m;
        int dot = text.IndexOf('.');
        int places = dot < 0 ? 0 : text.Length - dot - 1;
        bool increment = false;
        if (places > 4)
        {
            var tail = text[(dot + 5)..];
            if (tail.ContainsAnyExceptInRange('0', '9')) throw ConversionError(25906);
            // CE increments the signed currency units even for negative text.
            increment = tail[0] >= '5';
            text = text[..(dot + 5)];
            places = 4;
        }
        const Globalization.NumberStyles styles = Globalization.NumberStyles.Currency &
            ~Globalization.NumberStyles.AllowParentheses;
        if (!decimal.TryParse(text, styles, Globalization.CultureInfo.GetCultureInfo("en-US"), out var amount))
            throw ConversionError(25906);
        try
        {
            // CE checks the digits already read before checking buffer length,
            // then appends any implicit zeroes to reach four decimal places.
            if (!full)
            {
                _ = (long)(amount * (places switch { 0 => 1, 1 => 10, 2 => 100, 3 => 1000, _ => 10000 }));
                throw ConversionError(25906);
            }
            long units = decimal.ToOACurrency(amount);
            return decimal.FromOACurrency(increment ? checked(units + 1) : units);
        }
        catch (OverflowException) { throw ArithmeticError(); }
    }

    static SqlCeException TruncatedColumn() => new(new SqlCeError(25920, -2147467259,
        "The data was truncated while converting from one data type to another. [ Name of function(if known) =  ]", ["", "", ""]));

    static SqlCeException InvalidColumnValue(int hresult = -2147217900)
    {
        var error = new SqlCeError(26306, hresult, "Data conversion failed. [ OLE DB status value (if known) = 2 ]", ["", "", ""]);
        error.NumericErrorParameters[0] = 2;
        return new(error);
    }
}

internal sealed partial class Sdf
{
    static SqlCeException AlterError(int code, string message, string first = "", string second = "") =>
        new(new SqlCeError(code, -2147467259, message, [first, second, ""]));

    internal void AlterColumn(string table, string name, Column? type, bool? nullable, string? expression,
        string? defaultName = null)
    {
        var (old, ordinal) = ColumnForAlter(table, name, allowTracked: true);
        var source = old.Columns[ordinal];
        if (source.SystemColumn && Tracking(table) != null) throw TrackedDdl(table);
        var fields = catalog.Where(r => Short(r, 15) == 4 && Same(Name(r, 0), table))
            .OrderBy(r => Short(r, 25)).ToArray();
        table = Name(fields[ordinal], 0);
        name = source.Name;
        if (type == null)
        {
            AlterDefault(table, source, fields[ordinal], expression, defaultName);
            return;
        }

        if (source.Long) throw AlterError(25594, "Cannot alter an NTEXT or IMAGE column.", name);
        if (source.Identity != null)
        {
            if (type.Code is not (CeType.Int or CeType.BigInt))
                throw AlterError(25551, "An identity column must use int or bigint.");
            if (nullable == true) throw AlterError(25075, "Nullable columns cannot be identity columns.");
        }
        var target = type with
        {
            Name = name, Nullable = nullable ?? (source.Identity == null),
            Identity = source.Identity, Default = source.Default, Collation = source.Collation,
            RowGuid = source.RowGuid && type.Code == CeType.UniqueIdentifier
        };
        bool change = source.Code != type.Code || source.Size != type.Size ||
            source.Precision != type.Precision || source.Scale != type.Scale;
        var index = old.Indexes.FirstOrDefault(ix => ix.Parts.Any(p => p.Ordinal == ordinal));
        if (change)
        {
            if (source.RowGuid && type.Code != CeType.UniqueIdentifier)
                throw AlterError(25584, "The column could not be modified because one or more objects access this column.", name);
            string? dependent = index?.Name ?? ReferencingKey(table, ordinal);
            if (dependent != null)
                throw AlterError(25119, "Cannot alter a column that is part of a key or an index.", dependent, name);
            if (source.Default != null && source.Code != type.Code &&
                !(source.Code is CeType.NVarChar or CeType.NChar && type.Code is CeType.NVarChar or CeType.NChar))
                throw AlterError(25954, "Cannot alter column because it has a default value.", name);
        }
        if (target.Nullable && old.Indexes.FirstOrDefault(ix => ix.Primary && ix.Parts.Any(p => p.Ordinal == ordinal)) is { } primary)
            throw AlterError(25584, "A primary key column cannot be nullable.", name, primary.Name);

        var columns = (Column[])old.Columns.Clone();
        columns[ordinal] = target;
        if (change) Heap.Layout(columns, ordinal);
        else columns[ordinal] = target with { Position = source.Position };
        SetColumnType(fields[ordinal], columns[ordinal]);
        for (int i = 0; i < columns.Length; i++)
            WriteUInt16LittleEndian(fields[i].AsSpan(53), checked((ushort)columns[i].Position));
        Heap.ValidateLayout(columns.ToList());
        var root = old.Root!;
        if (change && source.Identity != null)
        {
            var next = IdentityCounter.Read(root, source.Code);
            source.Identity.Initialize(root, target.Code, name);
            next.ConvertTo(target.Code, source.Identity.Increment).Write(root);
        }
        var altered = new Heap(columns, [], root)
        {
            Name = table, Indexes = old.Indexes,
            LongValues = old.LongValues ?? (target.Long ? new LargeValues(this, root) : null)
        };
        var convert = change ? Statement.ColumnConversion(source, target, ordinal) : null;
        foreach (var row in old.Rows)
        {
            if (!target.Nullable && (row[8 + ordinal / 8] & (1 << (ordinal % 8))) != 0)
                throw AlterError(25005, "The column cannot contain null values.", name, table);
            if (convert == null) continue;
            var values = old.DecodeStorage(row);
            values[ordinal] = convert(values);
            altered.Rows.Add(altered.Encode(values));
        }
        if (change) Save(altered);
        SaveCatalog(Int(pages[0], 24));
    }

    string? ReferencingKey(string table, int ordinal)
    {
        foreach (var fk in catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) == 2 && Same(Name(r, 0), table)))
        {
            int start = 93 + (Short(fk, 89) & 32767);
            if (start >= fk.Length || (fk.Length - start) % 20 != 0)
                throw new InvalidDataException("Invalid foreign key descriptor.");
            for (int pos = start; pos < fk.Length; pos += 20)
                if ((Int(fk, pos) & 4095) == ordinal) return Name(fk, 1);
        }
        return null;
    }

    void AlterDefault(string table, Column column, byte[] descriptor, string? expression, string? defaultName)
    {
        int objectId = Int(pages[0], 24);
        int position = catalog.IndexOf(descriptor);
        if (expression != null)
        {
            CheckConstraintName(table, defaultName);
            if (column.Code == CeType.RowVersion)
                throw AlterError(25625, $"Defaults cannot be created on row version columns. [ Name of table = {table},Name of column = {column.Name} ]", table, column.Name);
            if (column.Identity != null)
                throw AlterError(25554, $"Defaults cannot be created on identity columns. [ Name of table = {table},Name of column = {column.Name} ]", table, column.Name);
            if (column.Default != null) throw AlterError(25158, "This column already had a default.");
            AddDefault(table, column with { Default = expression }, ref descriptor, ref objectId, validate: false, constraintName: defaultName);
            catalog[position] = descriptor;
        }
        else
        {
            if (column.Default == null) return;
            int start = Short(descriptor, 77) & 32767;
            if (93 + (Short(descriptor, 79) & 32767) != descriptor.Length)
                throw new NotSupportedException("Unsupported default descriptor layout.");
            Array.Resize(ref descriptor, 93 + start);
            for (int slot = 77; slot <= 91; slot += 2)
                WriteUInt16LittleEndian(descriptor.AsSpan(slot), (ushort)start);
            descriptor[10] |= 64;
            catalog[position] = descriptor;
            catalog.RemoveAll(r => Short(r, 15) == 8 && Int(r, 61) == 3 &&
                Same(Name(r, 0), table) && Same(Name(r, 9), column.Name));
        }
        SaveCatalog(objectId);
    }
}
