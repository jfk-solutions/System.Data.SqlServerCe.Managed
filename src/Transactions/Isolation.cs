namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // SET NULL and SET DEFAULT turn a delete into an update downstream.
    internal HashSet<string> CascadeTargets(string table, bool deleting)
    {
        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { table };
        var pending = new Queue<(string Name, bool Delete)>();
        pending.Enqueue((table, deleting));
        while (pending.TryDequeue(out var parent))
        {
            foreach (var fk in catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) == 2 &&
                         Same(Name(r, 7), parent.Name)))
            {
                int action = Int(fk, parent.Delete ? 65 : 69);
                if (action == 0) continue;
                string child = Name(fk, 0);
                if (affected.Add(child)) pending.Enqueue((child, parent.Delete && action == 1));
            }
        }
        return affected;
    }
}

public sealed partial class SqlCeConnection
{
    // Only session numbers are retained here. An abandoned session must still
    // be collectible so its finalizer can release any outstanding locks.
    sealed class TableLocks
    {
        sealed class Footprint
        {
            HashSet<long>? keys = [];
            internal bool Serializable { get; private set; }

            internal void Add(long? key, bool serializable = false)
            {
                Serializable |= serializable;
                if (key == null || Serializable) keys = null;
                else keys?.Add(key.Value);
            }

            internal bool Overlaps(long? key) => keys == null || key == null || keys.Contains(key.Value);
        }

        static Footprint For(Dictionary<string, Footprint> tables, string table)
        {
            if (!tables.TryGetValue(table, out var item)) tables.Add(table, item = new());
            return item;
        }

        readonly Dictionary<int, Dictionary<string, Footprint>> readers = [];
        readonly Dictionary<string, (int Session, bool Exclusive)> reservations = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Footprint> written = new(StringComparer.OrdinalIgnoreCase);
        int writer;

        internal void Release(int session, bool endTransaction)
        {
            lock (this)
            {
                bool notify = endTransaction && readers.Remove(session);
                if (endTransaction && reservations.Count != 0)
                    foreach (var key in reservations.Where(p => p.Value.Session == session).Select(p => p.Key).ToArray())
                    {
                        reservations.Remove(key);
                        notify = true;
                    }
                if (writer == session)
                {
                    written.Clear();
                    writer = 0;
                    notify = true;
                }
                if (notify) Monitor.PulseAll(this);
            }
        }

        void Wait(Session session, long deadline, string table, string conflict)
        {
            long remaining = deadline - Environment.TickCount64;
            if (remaining > 0 && Monitor.Wait(this, (int)remaining)) return;
            var error = new SqlCeError(25090, -2147467259,
                $"SQL Server Compact timed out waiting for a lock. [ Table name = {table},Conflict type = {conflict} ]",
                [table, conflict, "TAB"]);
            error.NumericErrorParameters[0] = session.Number;
            error.NumericErrorParameters[1] = Environment.CurrentManagedThreadId;
            error.NumericErrorParameters[2] = Environment.ProcessId;
            throw SqlCeException.FromError(error);
        }

        internal void Read(Session session, string table, IsolationLevel level, int timeout, bool update, bool exclusive, long? key)
        {
            lock (this)
            {
                long deadline = Environment.TickCount64 + timeout;
                while (writer != session.Number && written.TryGetValue(table, out var changes) && changes.Overlaps(key) ||
                    reservations.TryGetValue(table, out var other) && other.Session != session.Number &&
                        (other.Exclusive || update || exclusive) ||
                    exclusive && readers.Any(p => p.Key != session.Number && p.Value.ContainsKey(table)))
                    Wait(session, deadline, table, "s lock (x blocks)");
                if (!readers.TryGetValue(session.Number, out var held))
                    readers.Add(session.Number, held = new(StringComparer.OrdinalIgnoreCase));
                if (update || exclusive)
                    reservations[table] = (session.Number, exclusive || reservations.GetValueOrDefault(table).Exclusive);
                For(held, table).Add(key, level == IsolationLevel.Serializable);
            }
        }

        internal void Write(SqlCeConnection owner, string table, bool insert, bool delete, PointLock? point = null)
        {
            var session = owner.file!;
            lock (this)
            {
                long deadline = Environment.TickCount64 + owner.settings.DefaultLockTimeout;
                while (true)
                {
                    if (writer != 0 && writer != session.Number)
                    {
                        Wait(session, deadline, table, "u lock (x blocks)");
                        continue;
                    }
                    // A previous writer may have committed a different schema
                    // while we waited. Resolve cascades against the new image.
                    if (!session.Writing) owner.RefreshCommitted();
                    var current = owner.pending ?? owner.database!;
                    long? key = current.LockKey(table, point);
                    var affected = insert ? null : current.CascadeTargets(table, delete);
                    affected?.Remove(table);
                    string? blocked = null;
                    foreach (var pair in readers)
                    {
                        if (pair.Key == session.Number) continue;
                        if (pair.Value.TryGetValue(table, out var footprint) &&
                            (insert ? footprint.Serializable : footprint.Overlaps(key)))
                            blocked = table;
                        else if (affected != null) blocked = affected.FirstOrDefault(pair.Value.ContainsKey);
                        if (blocked != null) break;
                    }
                    if (blocked != null)
                    {
                        Wait(session, deadline, blocked, insert ? "ix lock (s blocks)" : "x lock (s blocks)");
                        continue;
                    }
                    writer = session.Number;
                    session.Writing = true;
                    For(written, table).Add(key);
                    if (affected != null)
                        foreach (var target in affected) For(written, target).Add(null);
                    return;
                }
            }
        }
    }

    internal bool ProtectRead(string table, bool hold = false, bool update = false, bool exclusive = false, PointLock? point = null)
    {
        if (transaction == null) return true;
        var level = hold || exclusive ? IsolationLevel.Serializable : transaction.IsolationLevel;
        if (!update && level is not (IsolationLevel.Serializable or IsolationLevel.RepeatableRead))
            return true;
        var session = file!;
        long? key = level == IsolationLevel.RepeatableRead && !update && !exclusive
            ? (pending ?? database!).LockKey(table, point) : null;
        session.Shared.Locks.Read(session, table, level, settings.DefaultLockTimeout, update, exclusive, key);
        // Re-run the projection if a writer committed while this statement was
        // acquiring its locks. All previously acquired read locks stay held.
        return session.Writing || session.Shared.Version == database!.Version;
    }
}
