namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Null rows reserve the whole table. A secondary index reservation
    // still permits non-key edits on unaffected child rows.
    internal readonly record struct CascadeLock(List<long>? Rows, List<IndexLock>? Indexes);

    internal Dictionary<string, CascadeLock>? CascadeLocks(string table, Heap parent, long key,
        PointLock point, bool delete, int threshold, object[]? replacement, out List<ParentLink>? inherited)
    {
        inherited = null;
        if (parent.IndexOwner == null || parent.RowVersionOrdinal >= 0 || parent.Columns.Any(c => c.Long) ||
            HasTable(TrackingTable) || HasTable(ObjectTable) || table.StartsWith("__", StringComparison.Ordinal))
            return null;
        var links = catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) == 2).ToArray();
        if (links.Any(fk => Same(Name(fk, 0), table))) return null;
        var locks = new Dictionary<string, CascadeLock>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string Table, bool Delete, long? OldKey, object? NewKey)>();
        var encoded = point.Encoded?.Cursor;
        object[]? original = null;
        pending.Enqueue((table, delete, encoded == null ? key : null, null));
        while (pending.TryDequeue(out var current))
        {
            foreach (var fk in links)
            {
                if (!Same(Name(fk, 7), current.Table)) continue;
                string child = Name(fk, 0);
                var action = (ReferenceAction)Int(fk, current.Delete ? 65 : 69);
                var target = ReferenceIndex(current.Table, fk);
                bool direct = Same(current.Table, table);
                if (direct && !delete && point.Targets is { } assignments &&
                    !ReadParts(target, parent.Columns).Any(p => assignments.Contains(parent.Columns[p.Ordinal].Name)))
                    continue;
                // NO ACTION checks the parent move but writes no children.
                // A second cascading path is rejected by AddForeignKey.
                if (action == ReferenceAction.NoAction && direct) continue;
                if (action is not (ReferenceAction.Cascade or ReferenceAction.SetNull or ReferenceAction.SetDefault) ||
                    batches.ContainsKey(child) || !locks.TryAdd(child, default)) return null;
                // The first pass only reserves the source row. The second
                // pass has the encoded SET result and a fresh snapshot.
                if (!delete && replacement == null) continue;
                int start = 93 + (Short(fk, 89) & 32767);
                long? oldKey = current.OldKey;
                byte[]? match = direct ? encoded?.MatchKey : null;
                TableIndex? index = match == null ? null : ReadIndex(target, parent.Columns);
                if (Short(target, 59) != 1)
                {
                    if (!direct) return null;
                    // WHERE identifies the primary row. The children store
                    // the original candidate key, not the primary lock ID.
                    original ??= CascadeSource(parent, point);
                    if (original == null) return null;
                    index = ReadIndex(target, parent.Columns);
                    if (!index.Unique || index.Parts.Any(p => parent.Columns[p.Ordinal].WideNumeric)) return null;
                    match = IndexBytes(index, parent.Columns, original);
                    oldKey = null;
                }
                int width = index?.Parts.Length ?? 1;
                if (start + 20 * width != fk.Length) return null;
                var heap = Table(child, false, indexOnly: true);
                if (heap.RowVersionOrdinal >= 0 || heap.Columns.Any(c => c.Long)) return null;
                var sources = new int[width];
                for (int i = 0; i < width; i++)
                {
                    int source = sources[i] = Int(fk, start + 20 * i) & 4095;
                    if (source >= heap.Columns.Length) return null;
                    var type = heap.Columns[source].Code;
                    if (index == null ? type is not (CeType.Int or CeType.BigInt)
                        : type != parent.Columns[index.Parts[i].Ordinal].Code) return null;
                }

                // A cascade can also move a reference to a second parent.
                // Only an actual change to a child needs a parent reservation.
                bool shared = false;
                foreach (var other in links)
                {
                    if (other == fk || !Same(Name(other, 0), child)) continue;
                    if (Same(Name(other, 7), child)) return null;
                    bool sameParent = Same(Name(other, 7), current.Table);
                    if (sameParent && Int(other, current.Delete ? 65 : 69) != 0) return null;
                    int first = 93 + (Short(other, 89) & 32767);
                    if (first >= other.Length || (other.Length - first) % 20 != 0) return null;
                    for (int i = first; i < other.Length; i += 20)
                    {
                        int column = Int(other, i) & 4095;
                        if (column >= heap.Columns.Length) return null;
                        if (!sources.Contains(column)) continue;
                        if (sameParent) return null;
                        shared = true;
                    }
                }

                // SET NULL and SET DEFAULT propagate as updates. If the FK
                // is also the primary key, descendants reference the same old
                // value. Deleting multiple distinct keys needs broader locks.
                bool remove = current.Delete && action == ReferenceAction.Cascade;
                var indexes = catalog.Where(r => Short(r, 15) == 2 && Same(Name(r, 0), child)).ToArray();
                var primary = indexes.FirstOrDefault(r => Short(r, 59) == 1);
                int id = primary != null && ReadParts(primary, heap.Columns) is [var part] &&
                    heap.Columns[part.Ordinal].Code is CeType.Int or CeType.BigInt ? part.Ordinal : -1;
                object[]? Destination()
                {
                    if (remove) return null;
                    if (action == ReferenceAction.Cascade)
                    {
                        if (!direct) return current.NewKey == null ? null : [current.NewKey];
                        if (replacement == null) return null;
                        return ReadParts(target, parent.Columns).Select(p => replacement[p.Ordinal]).ToArray();
                    }
                    var result = new object[width];
                    for (int i = 0; i < width; i++)
                    {
                        var column = heap.Columns[sources[i]];
                        result[i] = DBNull.Value;
                        if (action == ReferenceAction.SetNull) continue;
                        // Never evaluate a generated default while planning locks.
                        if (column.Default == null && !column.RowGuid) continue;
                        if (column.Code is not (CeType.Int or CeType.BigInt) ||
                            !long.TryParse(column.Default?.Trim('(', ')'), System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out long value) ||
                            column.Code == CeType.Int && value is < int.MinValue or > int.MaxValue) return null;
                        result[i] = Statement.DefaultValue(column);
                    }
                    return result;
                }
                if (links.Any(r => Same(Name(r, 7), child)))
                {
                    if (id < 0) return null;
                    bool propagate = width == 1 && id == sources[0];
                    pending.Enqueue((child, remove, propagate ? oldKey : null, propagate ? Destination()?[0] : null));
                }
                if (shared && (current.Delete || action != ReferenceAction.Cascade || !Same(current.Table, table)))
                    return null;
                if (id < 0 || sources.Contains(id) || (oldKey == null && match == null))
                {
                    if (shared) return null;
                    continue;
                }
                List<TableIndex>? affectedIndexes = null;
                foreach (var descriptor in indexes)
                    if (ReadParts(descriptor, heap.Columns).Any(p => sources.Contains(p.Ordinal)))
                        (affectedIndexes ??= []).Add(ReadIndex(descriptor, heap.Columns));
                if (remove && affectedIndexes == null) continue;
                List<IndexLock>? ranges = null;
                int[]? projection = null;
                object[]? destination = null;
                if (affectedIndexes != null && !remove)
                {
                    ranges = [];
                    destination = Destination();
                    if (destination != null)
                    {
                        projection = affectedIndexes.SelectMany(ix => ix.Parts).Select(p => p.Ordinal).Distinct().ToArray();
                    }
                    else foreach (var ix in affectedIndexes) ranges.Add(new(ix.Name, null, null));
                }
                // Match every part using the parent index collation. The lock
                // hash alone cannot identify rows affected by a cascade.
                var values = index == null && projection == null ? null : new object[heap.Columns.Length];
                bool fixedKey = projection != null && index == null && projection.All(sources.Contains);
                var rows = new List<long>();
                using var reader = new HeapReader(this, heap, [], int.MaxValue);
                while (reader.ReadRecord() is { IsEmpty: false } row)
                {
                    if (index == null)
                    {
                        if (heap.NullableIntegerKey(row, sources[0]) != oldKey) continue;
                    }
                    else
                    {
                        heap.DecodeKeys(row, sources, values!);
                        if (HasNullPart(values!, sources) ||
                            !IndexBytes(index, heap.Columns, values!, sources).AsSpan().SequenceEqual(match)) continue;
                    }
                    if (projection != null && (!fixedKey || rows.Count == 0))
                    {
                        // A key can cross several leaves. Protect its two
                        // endpoints without locking intervening keys.
                        heap.DecodeKeys(row, projection, values!);
                        foreach (var ix in affectedIndexes!)
                            ranges!.Add(LeafLock(ix.Name, pages[ix.Page], IndexBytes(ix, heap.Columns, values!)));
                        for (int i = 0; i < sources.Length; i++)
                            values![sources[i]] = destination![i];
                        foreach (var ix in affectedIndexes)
                            ranges!.Add(LeafLock(ix.Name, pages[ix.Page], IndexBytes(ix, heap.Columns, values!)));
                    }
                    rows.Add(heap.IntegerKey(row, id));
                    if (remove || rows.Count >= threshold) break;
                }
                // More than 677 equal entries cannot fit on one CE leaf.
                // Keep independent data edits possible even for a wide index lock.
                if (fixedKey && rows.Count > 677 && rows.Count < threshold)
                    ranges = affectedIndexes!.Select(ix => new IndexLock(ix.Name, null, null)).ToList();
                if (rows.Count == 0) locks[child] = new(rows, null);
                else if (!remove && rows.Count < threshold) locks[child] = new(rows, ranges);
                if (shared && rows.Count != 0 &&
                    !MapCascadeReferences(table, ReadIndex(target, parent.Columns), child, heap, sources, ref inherited))
                    return null;
            }
        }
        return locks.Count == 0 ? null : locks;
    }

    object[]? CascadeSource(Heap parent, PointLock point)
    {
        var cursor = point.Encoded?.Cursor;
        if (cursor == null)
        {
            int ordinal = parent.Index(point.Column);
            if (parent.Columns[ordinal].Code == CeType.Int && point.Key is < int.MinValue or > int.MaxValue) return null;
            object value = parent.Columns[ordinal].Code == CeType.Int ? (object)(int)point.Key : point.Key;
            cursor = Lookup(parent, ordinal, new KeyRange(DbRangeOptions.Match, [value], null));
        }
        return cursor == null ? null : ScanIndex(parent, cursor, bookmarks: false).SingleOrDefault().Values;
    }

    // Map the shared columns to the incoming parent tuple. For partial
    // overlaps, the remaining key values come from each affected child.
    bool MapCascadeReferences(string table, TableIndex origin, string child, Heap heap,
        int[] sources, ref List<ParentLink>? inherited)
    {
        var targets = new WriteTargets(heap.Columns[sources[0]].Name,
            sources.Length == 1 ? null : sources.Skip(1).Select(i => heap.Columns[i].Name).ToList());
        if (!CanMergeRows(child, heap, targets, false, out var references) || references == null)
            return false;
        foreach (var link in references)
        {
            if (Same(link.Index.Table, table)) continue;
            var mapped = new List<int>(link.Sources.Length);
            foreach (int column in link.Sources)
            {
                int position = Array.IndexOf(sources, column);
                if (position >= 0) mapped.Add(origin.Parts[position].Ordinal);
            }
            var projection = mapped.Count == link.Sources.Length ? null :
                new PartialReference(child, origin, sources, link);
            (inherited ??= []).Add(link with { Sources = mapped.ToArray(), Partial = projection });
        }
        return true;
    }

    static bool HasNullPart(object[] values, int[] sources)
    {
        foreach (int i in sources)
            if (values[i] is DBNull) return true;
        return false;
    }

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
    sealed partial class TableLocks
    {
        sealed class Footprint
        {
            HashSet<long>? keys = [];
            HashSet<long>? updates, exclusive;
            bool tableUpdate, tableExclusive;

            internal void Reserve(long? key, bool x)
            {
                if (key == null)
                {
                    tableUpdate = true;
                    tableExclusive |= x;
                    return;
                }
                (updates ??= []).Add(key.Value);
                if (x) (exclusive ??= []).Add(key.Value);
            }

            internal bool BlocksRead(long? key, bool update, bool x)
            {
                if (x) return Overlaps(key);
                if (tableExclusive || update && tableUpdate) return true;
                var reserved = update ? updates : exclusive;
                return reserved != null && (key == null || reserved.Contains(key.Value));
            }
            internal bool Serializable { get; private set; }
            internal bool IndexChanged;
            internal bool SingleDelete;
            internal List<Sdf.IndexLock>? DeleteRanges;
            internal bool MovingKey;
            internal Sequence? Identity;
            internal List<Sdf.IndexLock>? Secondary;
            internal bool Escalated { get; private set; }
            int retryAt;

            internal bool Due(int threshold) =>
                keys != null && keys.Count >= Math.Max(threshold - 4, retryAt);

            internal void Defer() => retryAt = keys!.Count + 71;

            internal void Escalate()
            {
                Escalated = true;
                Add(null, serializable: true);
            }

            internal void Add(long? key, bool serializable = false)
            {
                Serializable |= serializable;
                if (key == null || Serializable) keys = null;
                else keys?.Add(key.Value);
            }

            internal bool Overlaps(long? key) => keys == null || key == null || keys.Contains(key.Value);

            internal bool Conflicts(List<Sdf.IndexLock> requested)
            {
                if (IndexChanged) return true;
                if (Secondary != null)
                    foreach (var held in Secondary)
                        foreach (var next in requested)
                            if (held.Overlaps(next)) return true;
                return false;
            }

            internal void Reserve(Sdf.IndexLock next)
            {
                Secondary ??= [];
                // Repeated edits on the same leaf only need one reservation.
                for (int i = Secondary.Count - 1; i >= 0; i--)
                {
                    if (!next.Overlaps(Secondary[i])) continue;
                    next = next.Union(Secondary[i]);
                    Secondary.RemoveAt(i);
                }
                Secondary.Add(next);
            }
        }

        // A timed-out insert can consume a value while another session
        // owns the index. Keep only the counter, never a connection reference.
        internal enum CounterBoundary { Commit, Rollback, Save, Restore, Upgrade }

        sealed class Sequence(long id, long increment)
        {
            internal readonly long Id = id, Increment = increment;
            internal IdentityCounter Next;
            internal bool Gap;
            internal IdentityCounter? External;
        }

        internal IdentityCounter AdvanceIdentity(int session, string table, long id, ref IdentityCounter current, long increment, bool alreadyReserved)
        {
            lock (this)
            {
                var writes = writers[session][table];
                if (writes.Identity is { Gap: true } gap) current = gap.Next;
                var next = alreadyReserved ? current : current.Advance(increment);
                var sequence = writes.Identity ??= new(id, increment);
                sequence.Next = next;
                sequence.Gap = false;
                return sequence.Next;
            }
        }

        void ReserveBeforeWait(SqlCeConnection owner, string table)
        {
            foreach (var (number, tables) in writers)
            {
                if (number == owner.file!.Number || !tables.TryGetValue(table, out var changes) ||
                    changes.Identity is not { } sequence) continue;
                var target = owner.transaction == null ? owner.sessionTarget : owner.transactionTarget;
                if (target?.Id == sequence.Id) return;
                var counter = sequence.Next;
                sequence.Next = counter.Advance(sequence.Increment);
                sequence.Gap = true;
                sequence.External = sequence.Next;
                owner.waitingIdentity = (sequence.Id, counter.Value);
                owner.RecordIdentity(counter.Value);
                return;
            }
        }

        internal void FinishIdentities(SqlCeConnection owner, CounterBoundary boundary)
        {
            bool changed = false;
            lock (this)
            {
                if (!writers.TryGetValue(owner.file!.Number, out var tables)) return;
                foreach (var writes in tables.Values)
                {
                    if (writes.Identity is not { } sequence) continue;
                    // Rolling back a local savepoint cannot reclaim an ID
                    // already handed to a different transaction.
                    if (sequence.External is { } external)
                    {
                        foreach (var point in owner.savepoints)
                        {
                            point.Counters[sequence.Id] = external;
                            (point.External ??= [])[sequence.Id] = external;
                        }
                        sequence.External = null;
                    }
                    if (sequence.Gap && boundary != CounterBoundary.Restore)
                    {
                        owner.reserved[sequence.Id] = sequence.Next;
                        changed = true;
                    }
                    if (boundary != CounterBoundary.Save) writes.Identity = null;
                    else sequence.Gap = false;
                }
            }
            if (changed && boundary != CounterBoundary.Rollback)
            {
                owner.pending!.FlushInserts();
                owner.pending.RestoreCounters(owner.reserved);
            }
        }

        static Footprint For(Dictionary<string, Footprint> tables, string table)
        {
            if (!tables.TryGetValue(table, out var item)) tables.Add(table, item = new());
            return item;
        }

        readonly Dictionary<int, Dictionary<string, Footprint>> readers = [];
        readonly Dictionary<int, Dictionary<string, Footprint>> writers = [];
        int exclusiveWriter;

        Footprint? OtherWrite(int session, string table, long? key, bool writing = false)
        {
            foreach (var (number, tables) in writers)
                if (number != session && tables.TryGetValue(table, out var changes) &&
                    (changes.Overlaps(key) || writing && changes.IndexChanged))
                    return changes;
            return null;
        }

        bool CascadeBlocked(int session, Dictionary<string, Sdf.CascadeLock> cascade)
        {
            foreach (var (child, request) in cascade)
                foreach (var (number, tables) in writers)
                {
                    if (number == session || !tables.TryGetValue(child, out var peer)) continue;
                    // A completed point delete exposes its actual leaf ranges.
                    // Until then, or for mixed writes, retain the broad lock.
                    if (!peer.SingleDelete || peer.DeleteRanges == null || request.Rows == null ||
                        request.Indexes == null || request.Rows.Any(id => peer.Overlaps(id)) ||
                        peer.DeleteRanges.Any(held => request.Indexes.Any(held.Overlaps))) return true;
                }
            return false;
        }

        bool HasMovingParent(int session, List<Sdf.ParentLink> links)
        {
            foreach (var (number, tables) in writers)
                if (number != session)
                    foreach (var link in links)
                        if (tables.TryGetValue(link.Index.Table, out var parent) && parent.MovingKey) return true;
            return false;
        }

        // A candidate key can appear or disappear while its owner is
        // moving it. Wait before probing, including for currently absent keys.
        internal void WaitForParent(Session session, string table, int timeout)
        {
            lock (this)
            {
                long deadline = Environment.TickCount64 + timeout;
                while (writers.Any(pair => pair.Key != session.Number &&
                    pair.Value.TryGetValue(table, out var changes) && changes.MovingKey))
                    Wait(session, deadline, table, "s lock (x blocks)");
            }
        }

        bool HasSecondaryWriter(int session, string table)
        {
            foreach (var (number, tables) in writers)
                if (number != session && tables.TryGetValue(table, out var changes) && changes.Secondary != null)
                    return true;
            return false;
        }

        bool InsertBlocked(int session, string table)
        {
            foreach (var (number, tables) in writers)
                if (number != session && tables.TryGetValue(table, out var changes) &&
                    (changes.IndexChanged || changes.Escalated)) return true;
            return false;
        }

        internal void ReserveIndexes(Session session, string table, List<Sdf.IndexLock> indexes, int timeout)
        {
            lock (this)
            {
                long deadline = Environment.TickCount64 + timeout;
                // The row is already locked. Reserve the complete set together
                // so a composite key and an overlapping index cannot race.
                while (writers.Any(pair => pair.Key != session.Number &&
                    pair.Value.TryGetValue(table, out var peer) &&
                    peer.Conflicts(indexes)))
                    Wait(session, deadline, table, "u lock (x blocks)");
                var changes = writers[session.Number][table];
                if (changes.SingleDelete) changes.DeleteRanges = indexes;
                // An insert or delete already owns the index for later writers.
                if (changes.IndexChanged) return;
                foreach (var next in indexes) changes.Reserve(next);
            }
        }

        Footprint Held(int session, string table)
        {
            if (!readers.TryGetValue(session, out var tables))
                readers.Add(session, tables = new(StringComparer.OrdinalIgnoreCase));
            return For(tables, table);
        }

        // CE checks the retained key count before the next successful seek.
        // On a single integer primary key the first promotion is at N - 3.
        // A conflicting peer defers promotion without blocking a disjoint row.
        void Retain(Session session, string table, long key, Footprint? writes, bool reference = false)
        {
            var held = Held(session.Number, table);
            if (held.Due(session.Shared.LockEscalation))
            {
                bool blocked = OtherWrite(session.Number, table, null) != null ||
                    writes != null && readers.Any(p => p.Key != session.Number && p.Value.ContainsKey(table));
                if (blocked) held.Defer();
                else held.Escalate();
            }
            held.Add(key);
            if (writes != null)
            {
                if (held.Escalated) writes.Escalate();
                // Two child rows can share a parent in the same table.
                else if (!reference) writes.Add(key);
            }
        }

        internal void PromoteScan(Session session, string table)
        {
            lock (this)
            {
                if (!readers.TryGetValue(session.Number, out var tables) ||
                    !tables.TryGetValue(table, out var held)) return;
                if (OtherWrite(session.Number, table, null) != null) return;
                if (writers.GetValueOrDefault(session.Number)?.GetValueOrDefault(table) is { } changes)
                {
                    if (readers.Any(p => p.Key != session.Number && p.Value.ContainsKey(table))) return;
                    changes.Escalate();
                }
                held.Escalate();
            }
        }

        internal void Release(int session, bool endTransaction)
        {
            lock (this)
            {
                bool notify = endTransaction && readers.Remove(session);
                if (exclusiveWriter == session) exclusiveWriter = 0;
                notify |= writers.Remove(session);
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

        bool OtherReservation(int session, string table, long? key, bool update, bool exclusive)
        {
            foreach (var (number, tables) in readers)
                if (number != session && tables.TryGetValue(table, out var held) &&
                    held.BlocksRead(key, update, exclusive)) return true;
            return false;
        }

        internal void Read(Session session, string table, IsolationLevel level, int timeout, bool update, bool exclusive, long? key, bool found, bool reference = false)
        {
            lock (this)
            {
                long deadline = Environment.TickCount64 + timeout;
                while (OtherWrite(session.Number, table, key) != null ||
                    OtherReservation(session.Number, table, key, update, exclusive))
                    Wait(session, deadline, table, OtherWrite(session.Number, table, key)?.Escalated == true
                        ? "is lock (x blocks)" : "s lock (x blocks)");
                if (!found) return;
                if (update || exclusive)
                    Held(session.Number, table).Reserve(key, exclusive);
                if (key is long value)
                    Retain(session, table, value, writers.GetValueOrDefault(session.Number)?.GetValueOrDefault(table), reference);
                else Held(session.Number, table).Add(null, update || level == IsolationLevel.Serializable);
            }
        }

        internal void Write(SqlCeConnection owner, string table, bool insert, bool delete, PointLock? point = null, bool singleInsert = false,
            object[]? replacement = null)
        {
            var session = owner.file!;
            owner.waitingIdentity = null;
            lock (this)
            {
                long deadline = Environment.TickCount64 + owner.settings.DefaultLockTimeout;
                while (true)
                {
                    if (exclusiveWriter != 0 && exclusiveWriter != session.Number)
                    {
                        Wait(session, deadline, table, "u lock (x blocks)");
                        continue;
                    }
                    // A previous writer may have committed a different schema
                    // while we waited. Resolve cascades against the new image.
                    if (!session.Writing || session.PointWriter) owner.RefreshUpdates();
                    var current = owner.pending ?? owner.database!;
                    bool upgrading = readers.GetValueOrDefault(session.Number)?.GetValueOrDefault(table)?.Escalated == true;
                    // Once the table is protected, further writes need no key probe.
                    bool found = true;
                    Heap? targetHeap = null;
                    long? key = upgrading ? null : current.LockKey(table, point, out found, out targetHeap, owner.transaction != null);
                    List<Sdf.ParentLink>? links = null;
                    bool movesKey = point is { MovesKey: true };
                    bool share = exclusiveWriter == 0 && !upgrading && !movesKey && (singleInsert
                        ? current.CanMergeInsert(table, out links)
                        : key != null && current.CanMergeRows(table, targetHeap!, point!.Value.Targets, delete, out links));
                    List<Sdf.ParentLink>? inherited = null;
                    var cascade = !share && exclusiveWriter == 0 && key != null
                        ? current.CascadeLocks(table, targetHeap!, key.Value, point!.Value, delete, session.Shared.LockEscalation, replacement, out inherited) : null;
                    bool pendingCascade = cascade != null && !delete && replacement == null;
                    if (cascade != null)
                    {
                        if (pendingCascade)
                        {
                            cascade = null;
                            movesKey = false;
                        }
                        share = true;
                        links = inherited;
                    }
                    // A primary key move reserves both the old and new key.
                    if (movesKey || delete && cascade != null) key = null;
                    bool peers = writers.Count > (session.Writing ? 1 : 0);
                    if (peers &&
                        (!share || cascade != null && CascadeBlocked(session.Number, cascade) ||
                        (singleInsert
                            ? InsertBlocked(session.Number, table)
                            : OtherWrite(session.Number, table, key, writing: true) != null)))
                    {
                        if (singleInsert && owner.waitingIdentity == null) ReserveBeforeWait(owner, table);
                        Wait(session, deadline, table, "u lock (x blocks)");
                        continue;
                    }
                    var affected = insert || share ? null : current.CascadeTargets(table, delete);
                    affected?.Remove(table);
                    string? blocked = null;
                    bool tableConflict = insert;
                    foreach (var pair in readers)
                    {
                        if (pair.Key == session.Number) continue;
                        if (pair.Value.TryGetValue(table, out var footprint) &&
                            (upgrading || (insert ? footprint.Serializable : footprint.Overlaps(key))))
                        {
                            blocked = table;
                            tableConflict |= footprint.Escalated;
                        }
                        else if (affected != null) blocked = affected.FirstOrDefault(pair.Value.ContainsKey);
                        else if (cascade != null)
                            foreach (var (child, request) in cascade)
                                if (pair.Value.TryGetValue(child, out var held) &&
                                    (request.Indexes == null || request.Rows == null || request.Rows.Any(id => held.Overlaps(id))))
                                {
                                    blocked = child;
                                    break;
                                }
                        if (blocked != null) break;
                    }
                    if (blocked != null)
                    {
                        Wait(session, deadline, blocked, upgrading && blocked == table ? "x lock (is blocks)" :
                            tableConflict ? "ix lock (s blocks)" : "x lock (s blocks)");
                        continue;
                    }
                    if (!writers.TryGetValue(session.Number, out var written))
                        writers.Add(session.Number, written = new(StringComparer.OrdinalIgnoreCase));
                    if (!share)
                    {
                        if (session.PointWriter && owner.reserved.Count != 0) FinishIdentities(owner, CounterBoundary.Upgrade);
                        exclusiveWriter = session.Number;
                    }
                    session.PendingCascade = pendingCascade;
                    session.ParentLinks = share ? links : null;
                    session.MovingParent = peers && share && links != null && HasMovingParent(session.Number, links);
                    // Earlier updates may own only part of a secondary index.
                    // Check their ranges once the stored row values are known.
                    session.CheckSecondary = peers && share && found && (delete || insert) &&
                        HasSecondaryWriter(session.Number, table);
                    session.PointWriter = share;
                    session.Writing = true;
                    if (found)
                    {
                        bool firstDelete = delete && share && cascade == null && owner.transaction != null &&
                            !written.ContainsKey(table);
                        var writes = For(written, table);
                        writes.SingleDelete = firstDelete;
                        session.CheckSecondary |= firstDelete;
                        // INSERT and DELETE still block subsequent point writers.
                        writes.IndexChanged |= delete || insert || movesKey;
                        writes.MovingKey |= cascade != null;
                        if (upgrading) writes.Escalate();
                        else if (key is long value && owner.transaction != null) Retain(session, table, value, writes);
                        else writes.Add(key);
                        if (cascade != null)
                        {
                            foreach (var (child, reservation) in cascade)
                            {
                                var (rows, indexes) = reservation;
                                var dependent = For(written, child);
                                dependent.SingleDelete = false;
                                if (indexes != null)
                                    foreach (var range in indexes) dependent.Reserve(range);
                                if (rows == null)
                                {
                                    dependent.IndexChanged = true;
                                    dependent.MovingKey = true;
                                    dependent.Add(null);
                                }
                                else foreach (long id in rows) dependent.Add(id);
                            }
                        }
                    }
                    if (affected != null)
                        foreach (var target in affected) For(written, target).Add(null);
                    return;
                }
            }
        }
    }

    internal int ScanThreshold => file!.Shared.LockEscalation - 2;

    internal void PromoteScan(string table)
    {
        if (file is { } session) session.Shared.Locks.PromoteScan(session, table);
    }

    internal bool ProtectRead(string table, bool hold = false, bool update = false, bool exclusive = false, PointLock? point = null)
    {
        if (transaction == null) return true;
        var level = hold || exclusive ? IsolationLevel.Serializable : transaction.IsolationLevel;
        if (!update && level is not (IsolationLevel.Serializable or IsolationLevel.RepeatableRead))
            return true;
        var session = file!;
        bool found = true;
        long? key = update || exclusive || hold || level == IsolationLevel.RepeatableRead
            ? (pending ?? database!).LockKey(table, point, out found, out _) : null;
        session.Shared.Locks.Read(session, table, level, settings.DefaultLockTimeout, update, exclusive, key, found);
        // Re-run the projection if a writer committed while this statement was
        // acquiring its locks. All previously acquired read locks stay held.
        return session.Shared.Version == database!.Version;
    }
}
