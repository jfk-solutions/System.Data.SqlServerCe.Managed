using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Only the connection's immutable committed image is eligible. A new
    // publication gets a fresh cache, even when it reuses the same pages.
    HashSet<(int Owner, string Index)>? currentStatistics;

    internal bool MayNeedStatistics(Heap heap, IndexCursor cursor)
    {
        if (heap.IndexOwner is not int owner) return false;
        var root = pages.Read(owner);
        return root.Length == Size && (uint)Int(root, 380) > 500u + (uint)Int(root, 388) / 5 &&
            currentStatistics?.Contains((owner, cursor.Name)) != true;
    }

    internal Sdf? RefreshStatistics(Heap heap, IndexCursor cursor, SqlCeConnectionStringBuilder settings)
    {
        if (heap.Name == null || heap.Name.StartsWith("__", StringComparison.Ordinal) ||
            heap.IndexOwner is not int owner) return null;
        int descriptor = catalog.FindIndex(r => Short(r, 15) == 2 && Same(Name(r, 0), heap.Name) &&
            Same(Name(r, 1), cursor.Name));
        if (descriptor < 0) return null;
        var row = catalog[descriptor];
        int offset = 93 + (Short(row, 81) & 32767);
        int end = 93 + (Short(row, 83) & 32767);
        if (end != row.Length || end - offset < 16) return null;
        var field = row.AsSpan(offset);
        ReadOnlySpan<byte> payload = Int(field, 0) > 248
            ? new LargeValues(this, pages[1027]).Read(field) : field[8..];
        if (payload.Length < 68 || Int(payload, 44) != 0 || ReadUInt16LittleEndian(payload[22..]) != 1)
            return null;
        var root = pages.Read(owner);
        int changes = Int(root, 380), count = Int(root, 388);
        if (count <= 0 || unchecked((uint)(changes - Int(payload, 24))) <= 500u + (uint)count / 5)
        {
            (currentStatistics ??= []).Add((owner, cursor.Name));
            return null;
        }

        var scan = new IndexCursor(cursor.Name, cursor.Parts, heap.Columns, null);
        var keys = new IndexReader(this, heap, scan, false, null).IntegerKeys();
        if (keys.Count != count) throw new InvalidDataException("Inconsistent integer index row count.");
        var copy = CopyForWrite(settings);
        copy.ValidateCatalog();
        copy.ReleaseStatistics(row);
        var fresh = new byte[offset + 76];
        row.AsSpan(0, offset).CopyTo(fresh);
        WriteInt16LittleEndian(fresh.AsSpan(offset + 30), 1);
        WriteInt32LittleEndian(fresh.AsSpan(offset + 32), changes);
        WriteInt32LittleEndian(fresh.AsSpan(offset + 64), 1);
        copy.catalog[descriptor] = fresh;
        copy.WriteIntegerStatistics(descriptor, keys, cursor.Parts[0].Descending);
        copy.SaveCatalog(Int(copy.pages[0], 24));
        return copy;
    }
}

public sealed partial class SqlCeConnection
{
    sealed partial class TableLocks
    {
        internal bool TryReserveStatistics(Session session, Sdf source)
        {
            if (!Monitor.TryEnter(this)) return false;
            try
            {
                if (writers.Count != 0 || readers.Count != 0 || session.Shared.Users != 1 ||
                    session.Shared.Version != source.Version)
                    return false;
                exclusiveWriter = session.Number;
                writers.Add(session.Number, new(StringComparer.OrdinalIgnoreCase));
                session.Writing = true;
                return true;
            }
            finally { Monitor.Exit(this); }
        }
    }

    internal void RefreshStatistics(Sdf source, Heap heap, IndexCursor cursor)
    {
        if (ReadOnly || transaction != null || source != database || file is not { Writing: false } session ||
            session.Shared.Users != 1) return;
        Sdf? copy;
        try
        {
            copy = source.RefreshStatistics(heap, cursor, settings);
            if (copy == null) return;
            CheckSize(copy.Length);
        }
        catch (NotSupportedException) { return; }
        catch (SqlCeException error) when (error.NativeError == 25104) { return; }

        // Do the expensive work against the original immutable snapshot.
        // Never wait behind a writer or publish statistics over a newer commit.
        if (!session.Shared.Locks.TryReserveStatistics(session, source)) return;
        using var scope = new WriteScope(this);
        Apply(copy);
    }
}
