using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

// CE saves the next value and exhaustion separately. An int increment
// wraps at 32 bits, but narrowing a bigint keeps its full next value.
internal readonly record struct IdentityCounter(long Value, bool Exhausted, CeType Type)
{
    internal static IdentityCounter Read(byte[] root, CeType type) =>
        new(Identity.Next(root), ReadInt32LittleEndian(root.AsSpan(376)) != 0, type);

    internal void Write(byte[] root)
    {
        WriteInt64LittleEndian(root.AsSpan(312), Value);
        WriteInt32LittleEndian(root.AsSpan(376), Exhausted ? 1 : 0);
    }

    internal IdentityCounter ConvertTo(CeType type, long increment)
    {
        if (type == Type) return this;
        if (type == CeType.Int)
            return new(Value, Exhausted || Value is < int.MinValue or > int.MaxValue, type);
        long next = Value;
        if (Exhausted && Value is >= int.MinValue and <= int.MaxValue)
            next += increment > 0 ? 1L << 32 : -(1L << 32);
        return new(next, false, type);
    }

    internal IdentityCounter Advance(long increment)
    {
        if (Exhausted || Type == CeType.Int && Value is < int.MinValue or > int.MaxValue)
        {
            int generated = unchecked((int)Value);
            var error = new SqlCeError(25081, -2147467259,
                "The new value generated for the inserted row is outside the range for an INTEGER or BIGINT data type. " +
                $"[ Generated value = {generated} ]", ["", "", ""]);
            error.NumericErrorParameters[0] = generated;
            throw new SqlCeException(error);
        }
        Int128 sum = (Int128)Value + increment;
        long stored = Type == CeType.Int ? unchecked((int)sum) : unchecked((long)sum);
        return new(stored, stored != sum, Type);
    }
}

internal sealed record Identity(long Seed, long Increment)
{
    internal static long Next(byte[] root) => ReadInt64LittleEndian(root.AsSpan(312));

    internal static Identity? Read(byte[] descriptor, byte[] root)
    {
        if (ReadUInt16LittleEndian(descriptor.AsSpan(51)) != 0 || descriptor[13] != 8 ||
            (CeType)descriptor[45] is not (CeType.Int or CeType.BigInt)) return null;
        long increment = ReadInt64LittleEndian(root.AsSpan(328));
        if (increment == 0) throw new InvalidDataException("Invalid identity increment.");
        return new(ReadInt64LittleEndian(root.AsSpan(320)), increment);
    }

    internal void Initialize(byte[] root, CeType type, string name)
    {
        if (type is not (CeType.Int or CeType.BigInt))
            throw new SqlCeException(new SqlCeError(25551, -2147467259,
                "The identity column must be either an integer or big integer data type and cannot be NULL.", ["", "", ""]));
        if (type == CeType.Int && (Seed is < int.MinValue or > int.MaxValue ||
            Increment is < int.MinValue or > int.MaxValue))
            throw Statement.ArithmeticError();
        if (Increment == 0)
            throw new SqlCeException(new SqlCeError(25086, -2147467259,
                $"The identity column contains an increment value that is not valid. [ Column name = {name} ]",
                [name, "", ""]));
        new IdentityCounter(Seed, false, type).Write(root);
        WriteInt64LittleEndian(root.AsSpan(320), Seed);
        WriteInt64LittleEndian(root.AsSpan(328), Increment);
        WriteInt64LittleEndian(root.AsSpan(336), type == CeType.Int ? int.MinValue : long.MinValue);
        WriteInt64LittleEndian(root.AsSpan(344), type == CeType.Int ? int.MaxValue : long.MaxValue);
    }

    internal static SqlCeException ReadOnly(Column column, bool update) => new(new SqlCeError(
        update ? 25546 : 25004, update ? -2147217900 : -2147467259,
        $"The column cannot be modified. [ Column name = {column.Name} ]", [column.Name, "", ""]));
}

internal sealed partial class Statement
{
    Identity? ReadIdentity()
    {
        if (!Take("IDENTITY")) return null;
        if (!Take("(")) return new(1, 1);
        long seed = IdentityLiteral();
        if (!Take(",")) throw TokenError(position);
        long increment = IdentityLiteral();
        Require(")");
        return new(seed, increment);
    }

    long IdentityLiteral()
    {
        int start = position;
        string token = Next();
        if (token is "+" or "-") token += Next();
        if (token.Contains('.') && decimal.TryParse(token, System.Globalization.NumberStyles.AllowLeadingSign |
            System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out _))
            throw new SqlCeException(new SqlCeError(25580, -2147217900,
                "Identity seed or increment value is invalid.", ["", "", ""]));
        try { return long.Parse(token, System.Globalization.CultureInfo.InvariantCulture); }
        catch (OverflowException) { throw ArithmeticError(-2147217900); }
        catch (FormatException) { throw TokenError(start); }
    }
}

internal sealed partial class Sdf
{
    internal long Reseed(string table, string name, Identity identity)
    {
        var (heap, ordinal) = ColumnForAlter(table, name);
        var column = heap.Columns[ordinal];
        if (column.Identity == null)
            throw AlterError(27004,
                $"The column cannot become an identity column after it is created. [ {table},{name} ]", table, name);
        identity.Initialize(heap.Root!, column.Code, column.Name);
        SaveCounter(heap);
        return IdentityId(table);
    }

    internal void SaveCounter(Heap heap) => Store(heap.Root!);

    // Match by column object ID because a transaction can drop
    // and recreate a table under the same name before rolling back.
    internal long IdentityId(string table) => ReadInt64BigEndian(catalog.Single(r =>
        Short(r, 15) == 4 && Short(r, 51) == 0 && Same(Name(r, 0), table)).AsSpan(17));

    internal (string Name, long Id) IdentityTarget(string table)
    {
        var row = catalog.SingleOrDefault(r => Short(r, 15) == 1 && Same(Name(r, 1), table))
            ?? throw new SqlCeException(new SqlCeError(0, -2147217865,
                $"The specified table does not exist. [ {table} ]", [table, "", ""]));
        if (!catalog.Any(r => Short(r, 15) == 4 && Same(Name(r, 0), table) &&
            Identity.Read(r, pages[Int(row, 31)]) != null))
            throw new SqlCeException(new SqlCeError(25136, -2147217860,
                "Table does not have a IDENTITY column.", ["", "", ""]));
        return (Name(row, 1), IdentityId(table));
    }

    internal bool RestoreCounters(Dictionary<long, IdentityCounter> counters)
    {
        bool changed = false;
        foreach (var column in catalog.Where(r => Short(r, 15) == 4 && Short(r, 51) == 0))
        {
            if (!counters.TryGetValue(ReadInt64BigEndian(column.AsSpan(17)), out var next)) continue;
            var table = catalog.Single(t => Short(t, 15) == 1 && Same(Name(t, 1), Name(column, 0)));
            var root = pages[Int(table, 31)];
            next.ConvertTo((CeType)column[45], ReadInt64LittleEndian(root.AsSpan(328))).Write(root);
            Store(root);
            changed = true;
        }
        return changed;
    }
}

public sealed partial class SqlCeConnection
{
    (string Name, long Id)? sessionTarget, transactionTarget;

    internal void SetIdentityInsert(SqlCeTransaction? tx, string table, bool enabled)
    {
        var db = Snapshot(tx, false);
        var target = db.IdentityTarget(table);
        ref var current = ref (tx == null ? ref sessionTarget : ref transactionTarget);
        if (current is { } other && other.Id != target.Id)
        {
            if (!enabled) return;
            throw new SqlCeException(new SqlCeError(25135, -2147217838,
                "IDENTITY_INSERT is already ON for another table. Cannot perform SET operation for this table. " +
                $"[ Other Table Name = {other.Name}, This Table Name = {target.Name} ]",
                [other.Name, target.Name, ""]));
        }
        current = enabled ? target : null;
    }

    readonly Dictionary<long, IdentityCounter> reserved = [];
    // A rollback keeps reservations before ALTER but discards the new sequence.
    readonly HashSet<long> reseeded = [];

    internal void Reseed(Sdf db, string table, string column, Identity identity)
    {
        long id = db.Reseed(table, column, identity);
        Apply(db);
        if (transaction != null) reseeded.Add(id);
    }

    decimal? sessionIdentity, transactionIdentity;
    // The index owner persists reservations made by waiters. When this
    // statement resumes, use its assigned value without advancing again.
    (long Id, long Assigned)? waitingIdentity;
    internal object LastIdentity => (object?)(transaction == null ? sessionIdentity : transactionIdentity) ?? DBNull.Value;

    // A failed statement still consumes its identity. Publish just the counter
    // from a fresh snapshot, never the failed statement's partial changes.
    internal sealed class Reservation(SqlCeConnection owner, Sdf db, Heap heap, IdentityCounter next) : IDisposable
    {
        bool accepted;
        internal void Accept() => accepted = true;
        public void Dispose()
        {
            if (accepted || owner.file == null) return;
            if (db == owner.pending || db == owner.deferred) db.SaveCounter(heap);
            else
            {
                var copy = owner.Snapshot(owner.transaction, true);
                var counters = new Dictionary<long, IdentityCounter> { [db.IdentityId(heap.Name!)] = next };
                if (copy.RestoreCounters(counters)) owner.Apply(copy, owner.PointWriter ? new CounterEdit(counters) : null);
            }
        }
    }

    internal void RecordIdentity(long value)
    {
        if (transaction == null) sessionIdentity = value;
        else transactionIdentity = value;
    }

    internal Reservation? GenerateIdentity(Sdf db, Heap heap, object[] values)
    {
        int i = Array.FindIndex(heap.Columns, c => c.Identity != null);
        if (i < 0) return null;
        var column = heap.Columns[i];
        var target = transaction == null ? sessionTarget : transactionTarget;
        if (target is { } active && active.Id == db.IdentityId(heap.Name!))
        {
            if (values[i] is DBNull)
                throw new SqlCeException(new SqlCeError(25005, -2147217873,
                    $"The column cannot contain null values. [ Column name = {column.Name},Table name = {active.Name} ]",
                    [column.Name, active.Name, ""]));
            return null;
        }
        var counter = IdentityCounter.Read(heap.Root!, column.Code);
        long increment = column.Identity!.Increment;
        long id = transaction == null && waitingIdentity == null ? 0 : db.IdentityId(heap.Name!);
        var waiting = waitingIdentity;
        waitingIdentity = null;
        bool assigned = waiting?.Id == id;
        var next = transaction != null && PointWriter
            ? file!.Shared.Locks.AdvanceIdentity(file.Number, heap.Name!, id, ref counter, increment, assigned)
            : assigned ? counter : counter.Advance(increment);
        long value = assigned ? waiting!.Value.Assigned : counter.Value;
        values[i] = column.Code == CeType.Int ? (object)checked((int)value) : value;
        next.Write(heap.Root!);
        RecordIdentity(value);
        if (transaction != null && !reseeded.Contains(id)) reserved[id] = next;
        return new(this, db, heap, next);
    }
}
