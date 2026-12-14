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
        readonly Dictionary<int, Dictionary<string, IsolationLevel>> readers = [];
        readonly Dictionary<string, (int Session, bool Exclusive)> reservations = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> written = new(StringComparer.OrdinalIgnoreCase);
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

        internal void Read(Session session, string table, IsolationLevel level, int timeout, bool update, bool exclusive)
        {
            lock (this)
            {
                long deadline = Environment.TickCount64 + timeout;
                while (writer != session.Number && written.Contains(table) ||
                    reservations.TryGetValue(table, out var other) && other.Session != session.Number &&
                        (other.Exclusive || update || exclusive) ||
                    exclusive && readers.Any(p => p.Key != session.Number && p.Value.ContainsKey(table)))
                    Wait(session, deadline, table, "s lock (x blocks)");
                if (!readers.TryGetValue(session.Number, out var held))
                    readers.Add(session.Number, held = new(StringComparer.OrdinalIgnoreCase));
                if (update || exclusive)
                    reservations[table] = (session.Number, exclusive || reservations.GetValueOrDefault(table).Exclusive);
                if (held.GetValueOrDefault(table) != IsolationLevel.Serializable) held[table] = level;
            }
        }

        internal void Write(SqlCeConnection owner, string table, bool insert, bool delete)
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
                    var affected = insert ? null : (owner.pending ?? owner.database!).CascadeTargets(table, delete);
                    string? blocked = null;
                    foreach (var pair in readers)
                    {
                        if (pair.Key == session.Number) continue;
                        if (pair.Value.TryGetValue(table, out var level) &&
                            (!insert || level == IsolationLevel.Serializable))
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
                    written.Add(table);
                    if (affected != null) written.UnionWith(affected);
                    return;
                }
            }
        }
    }

    internal bool ProtectRead(string table, bool hold = false, bool update = false, bool exclusive = false)
    {
        if (transaction == null) return true;
        var level = hold || exclusive ? IsolationLevel.Serializable : transaction.IsolationLevel;
        if (!update && level is not (IsolationLevel.Serializable or IsolationLevel.RepeatableRead))
            return true;
        var session = file!;
        session.Shared.Locks.Read(session, table, level, settings.DefaultLockTimeout, update, exclusive);
        // Re-run the projection if a writer committed while this statement was
        // acquiring its locks. All previously acquired read locks stay held.
        return session.Writing || session.Shared.Version == database!.Version;
    }
}
