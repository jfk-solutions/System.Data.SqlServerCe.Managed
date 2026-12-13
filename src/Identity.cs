using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record Identity(long Seed, long Increment)
{
    internal static long Next(byte[] root) => ReadInt64LittleEndian(root.AsSpan(312));
    internal static void SetNext(byte[] root, long value) => WriteInt64LittleEndian(root.AsSpan(312), value);

    internal static Identity? Read(byte[] descriptor, byte[] root)
    {
        if (ReadUInt16LittleEndian(descriptor.AsSpan(51)) != 0 || descriptor[13] != 8 ||
            (CeType)descriptor[45] is not (CeType.Int or CeType.BigInt)) return null;
        long increment = ReadInt64LittleEndian(root.AsSpan(328));
        if (increment == 0) throw new InvalidDataException("Invalid identity increment.");
        return new(ReadInt64LittleEndian(root.AsSpan(320)), increment);
    }

    internal void Initialize(byte[] root, CeType type)
    {
        if (type is not (CeType.Int or CeType.BigInt) || Increment == 0 ||
            type == CeType.Int && Seed is < int.MinValue or > int.MaxValue)
            throw new ArgumentException("Invalid identity definition.");
        SetNext(root, Seed);
        WriteInt64LittleEndian(root.AsSpan(320), Seed);
        WriteInt64LittleEndian(root.AsSpan(328), Increment);
        WriteInt64LittleEndian(root.AsSpan(336), type == CeType.Int ? int.MinValue : long.MinValue);
        WriteInt64LittleEndian(root.AsSpan(344), type == CeType.Int ? int.MaxValue : long.MaxValue);
    }

    internal static SqlCeException ReadOnly(Column column, bool update) => new(new SqlCeError(
        update ? 25546 : 25004, update ? -2147217900 : -2147467259,
        $"The column cannot be modified. [ Column name = {column.Name} ]", [column.Name, "", ""]));
}

internal sealed partial class Sdf
{
    internal void SaveCounter(Heap heap) => Store(heap.Root!);

    // Match by column object ID because a transaction can drop
    // and recreate a table under the same name before rolling back.
    internal long IdentityId(string table) => ReadInt64BigEndian(catalog.Single(r =>
        Short(r, 15) == 4 && Short(r, 51) == 0 && Same(Name(r, 0), table)).AsSpan(17));

    internal bool RestoreCounters(Dictionary<long, long> counters)
    {
        bool changed = false;
        foreach (var column in catalog.Where(r => Short(r, 15) == 4 && Short(r, 51) == 0))
        {
            if (!counters.TryGetValue(ReadInt64BigEndian(column.AsSpan(17)), out long next)) continue;
            var table = catalog.Single(t => Short(t, 15) == 1 && Same(Name(t, 1), Name(column, 0)));
            var root = pages[Int(table, 31)];
            Identity.SetNext(root, next);
            Store(root);
            changed = true;
        }
        return changed;
    }
}

public sealed partial class SqlCeConnection
{
    readonly Dictionary<long, long> reserved = [];
    decimal? sessionIdentity, transactionIdentity;
    internal object LastIdentity => (object?)(transaction == null ? sessionIdentity : transactionIdentity) ?? DBNull.Value;

    // A failed statement still consumes its identity. Publish just the counter
    // from a fresh snapshot, never the failed statement's partial changes.
    internal sealed class Reservation(SqlCeConnection owner, Sdf db, Heap heap, long next) : IDisposable
    {
        bool accepted;
        internal void Accept() => accepted = true;
        public void Dispose()
        {
            if (accepted || owner.file == null) return;
            if (db == owner.pending || db == owner.deferred) db.SaveCounter(heap);
            else
            {
                var copy = owner.Snapshot(null, true);
                if (copy.RestoreCounters(new() { [db.IdentityId(heap.Name!)] = next })) owner.Publish(copy);
            }
        }
    }

    internal Reservation? GenerateIdentity(Sdf db, Heap heap, object[] values)
    {
        int i = Array.FindIndex(heap.Columns, c => c.Identity != null);
        if (i < 0) return null;
        var column = heap.Columns[i];
        long value = Identity.Next(heap.Root!);
        long next = checked(value + column.Identity!.Increment);
        values[i] = column.Code == CeType.Int ? (object)checked((int)value) : value;
        Identity.SetNext(heap.Root!, next);
        if (transaction == null) sessionIdentity = value;
        else
        {
            transactionIdentity = value;
            reserved[db.IdentityId(heap.Name!)] = next;
        }
        return new(this, db, heap, next);
    }
}
