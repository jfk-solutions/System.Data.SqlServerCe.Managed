namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A transaction owns this entire image. Keep the decoded table and unique
    // keys across inserts, then rewrite its pages once at a statement barrier.
    readonly Dictionary<string, InsertBatch> batches = new(StringComparer.OrdinalIgnoreCase);
    bool failedFlush;

    // Keys are private, immutable CE index encodings. Equality must include
    // collation, direction and the checksum suffix of truncated keys.
    sealed class KeyBytes : IEqualityComparer<byte[]>
    {
        internal static readonly KeyBytes Instance = new();
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);
        public int GetHashCode(byte[] key)
        {
            var hash = new HashCode();
            hash.AddBytes(key);
            return hash.ToHashCode();
        }
    }

    // Integer equality is independent of index direction. Keep the first
    // dense run inline. Once a gap appears the interval stays frozen, so
    // duplicate checks never need to migrate or rescan earlier keys.
    sealed class IntegerKeys(int ordinal)
    {
        internal readonly int Ordinal = ordinal;
        long first = 1, last;
        HashSet<long>? sparse;

        internal bool Contains(long key) =>
            key >= first && key <= last || sparse?.Contains(key) == true;

        internal bool Add(long key)
        {
            if (first > last) first = last = key;
            else if (key >= first && key <= last) return false;
            else if (sparse != null) return sparse.Add(key);
            else if (last != long.MaxValue && key == last + 1) last = key;
            else if (first != long.MinValue && key == first - 1) first = key;
            else sparse = [key];
            return true;
        }
    }

    sealed class InsertBatch
    {
        internal readonly Heap Heap;
        internal readonly int OriginalCount;
        internal readonly IntegerKeys? Integers;
        internal readonly Dictionary<string, HashSet<byte[]>> Keys = new(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, byte[]> Pending = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<Reference> References = [];
        internal bool Dirty;
        internal bool Bound;
        internal bool Mergeable;
        internal List<ParentLink>? ParentLinks;
        int[]? keyColumns;
        object[]? keyValues;

        internal object[] ReadKeys(byte[] row)
        {
            keyColumns ??= Heap.Indexes.SelectMany(ix => ix.Parts.Select(p => p.Ordinal))
                .Concat(References.SelectMany(fk => fk.Columns)).Distinct().ToArray();
            keyValues ??= new object[Heap.Columns.Length];
            Heap.DecodeKeys(row, keyColumns, keyValues);
            return keyValues;
        }

        internal readonly long? ExistingMaximum;

        internal InsertBatch(Heap heap, long? existingMaximum = null)
        {
            Heap = heap;
            OriginalCount = heap.RowCount;
            ExistingMaximum = existingMaximum;
            if (heap.Indexes is [{ Unique: true, Parts: [var part] }] &&
                heap.Columns[part.Ordinal] is { Nullable: false, Code: CeType.Int or CeType.BigInt })
            {
                Integers = new(part.Ordinal);
                if (existingMaximum == null)
                    foreach (var row in heap.Rows) Integers.Add(heap.IntegerKey(row, part.Ordinal));
                return;
            }
            var unique = heap.Indexes.Where(ix => ix.Unique).ToArray();
            foreach (var ix in unique)
                Keys.Add(ix.Name, new(OriginalCount, KeyBytes.Instance));
            if (Keys.Count == 0) return;
            var columns = unique.SelectMany(ix => ix.Parts.Select(p => p.Ordinal)).Distinct().ToArray();
            var values = new object[heap.Columns.Length];
            foreach (var row in heap.Rows)
            {
                heap.DecodeKeys(row, columns, values);
                foreach (var ix in unique)
                    Keys[ix.Name].Add(IndexBytes(ix, heap.Columns, values));
            }
        }
    }

    sealed record Reference(string Name, int[] Columns, InsertBatch Parent, TableIndex Index);

    InsertBatch GetBatch(string name)
    {
        if (failedFlush || image.WriteFailed) throw new InvalidOperationException("The transaction must be rolled back.");
        return batches.TryGetValue(name, out var batch) ? batch : CreateBatch(name);
    }

    // Keep the deferred reader closure off the per-row lookup path.
    InsertBatch CreateBatch(string name)
    {
        var heap = Table(name, true, pointWrite: repair == null);
        long? maximum = null;
        if (heap.IndexOwner is int owner)
        {
            int count = Int(heap.Root!, 388);
            if (count >= 1024 && heap.Indexes is [{ Primary: true, Unique: true, Parts: [var part] }] &&
                heap.Columns[part.Ordinal] is { Nullable: false, Code: CeType.Int or CeType.BigInt } &&
                IndexExtreme(heap, part.Ordinal, true) is { } high && high is int or long)
            {
                maximum = Convert.ToInt64(high);
                heap.DeferPrefix(count, () => Records(owner));
            }
            else heap.LoadBatchRows(Records(owner));
        }
        var batch = new InsertBatch(heap, maximum);
        batches.Add(name, batch);
        return batch;
    }

    internal bool HasInsertBatch(string name, Column[] columns) =>
        batches.TryGetValue(name, out var batch) && batch.Bound && batch.Heap.Columns == columns;

    internal Heap InsertTable(string name)
    {
        var batch = GetBatch(name);
        if (batch.Bound) return batch.Heap;
        return BindInsertTable(name, batch);
    }

    Heap BindInsertTable(string name, InsertBatch batch)
    {
        var references = new List<Reference>();
        foreach (var fk in catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) == 2 && Same(Name(r, 0), name)))
        {
            var parent = GetBatch(Name(fk, 7));
            var index = parent.Heap.Indexes.Single(i => i.Unique && Same(i.Name, Name(fk, 6)));
            int start = 93 + (Short(fk, 89) & 32767);
            if (start + 20 * index.Parts.Length != fk.Length)
                throw new InvalidDataException("Foreign key descriptor length mismatch.");
            var columns = Enumerable.Range(0, index.Parts.Length).Select(i => Int(fk, start + 20 * i) & 4095).ToArray();
            references.Add(new(Name(fk, 1), columns, parent, index));
        }
        batch.References.AddRange(references);
        batch.Bound = true;
        return batch.Heap;
    }

    internal void StageInsert(Heap heap, byte[] row, object[]? values = null)
    {
        var batch = batches[heap.Name!];
        if (batch.Integers is { } integers)
        {
            long key = heap.IntegerKey(row, integers.Ordinal);
            // The index excludes this batch. Only keys within the original
            // range need a seek. IntegerKeys covers all staged duplicates.
            if (batch.ExistingMaximum is long high && key <= high &&
                ContainsKey(heap.Indexes[0], heap.Columns,
                    heap.Columns[integers.Ordinal].Code == CeType.Int ? (object)(int)key : key))
                throw SqlCeException.Duplicate(heap.Name!, heap.Indexes[0].Name);
            if (batch.References.Count != 0)
            {
                if (integers.Contains(key)) throw SqlCeException.Duplicate(heap.Name!, heap.Indexes[0].Name);
                CheckInsertReferences(batch, heap, values ?? batch.ReadKeys(row), key);
            }
            if (!integers.Add(key)) throw SqlCeException.Duplicate(heap.Name!, heap.Indexes[0].Name);
        }
        else if (heap.Indexes is [{ Unique: true } ix] && batch.References.Count == 0)
        {
            if (!batch.Keys[ix.Name].Add(IndexBytes(ix, heap.Columns, values ?? batch.ReadKeys(row))))
                throw SqlCeException.Duplicate(ix.Table, ix.Name);
        }
        else if (heap.Indexes.Length != 0 || batch.References.Count != 0)
            CheckInsertKeys(batch, heap, values ?? batch.ReadKeys(row));
        heap.AppendBatchRow(row, batch.OriginalCount);
        Revision = new object();
        batch.Dirty = true;
    }

    static void CheckInsertKeys(InsertBatch batch, Heap heap, object[] values)
    {
        var keys = batch.Pending;
        keys.Clear();
        foreach (var ix in heap.Indexes)
        {
            var key = IndexBytes(ix, heap.Columns, values);
            if (!ix.Unique) continue;
            if (batch.Keys[ix.Name].Contains(key)) throw SqlCeException.Duplicate(ix.Table, ix.Name);
            keys.Add(ix.Name, key);
        }
        CheckInsertReferences(batch, heap, values, null);
        // Failed statements must not reserve unique keys.
        foreach (var pair in keys) batch.Keys[pair.Key].Add(pair.Value);
    }

    static void CheckInsertReferences(InsertBatch batch, Heap heap, object[] values, long? pendingInteger)
    {
        foreach (var fk in batch.References)
        {
            if (fk.Columns.Any(i => values[i] is DBNull)) continue;
            if (fk.Parent.Integers is { } integers)
            {
                long parent = Convert.ToInt64(values[fk.Columns[0]]);
                if (!integers.Contains(parent) && !(fk.Parent == batch && pendingInteger == parent))
                    throw ReferenceError(fk.Name, false);
                continue;
            }
            var key = IndexBytes(fk.Index, heap.Columns, values, fk.Columns);
            if (!fk.Parent.Keys[fk.Index.Name].Contains(key) &&
                !(fk.Parent == batch && batch.Pending[fk.Index.Name].AsSpan().SequenceEqual(key)))
                throw ReferenceError(fk.Name, false);
        }
    }

    internal void FlushInserts()
    {
        if (failedFlush || image.WriteFailed) throw new InvalidOperationException("The transaction must be rolled back.");
        if (batches.Count == 0) return;
        try
        {
            foreach (var batch in batches.Values)
            {
                if (!batch.Dirty) continue;
                var heap = batch.Heap;
                if (heap.HasPackedRows || batch.OriginalCount != Int(heap.Root!, 388) || !CanWriteLocally(heap.Name!, heap.Columns) ||
                    !TryAppend(heap, heap.AppendedRows(batch.OriginalCount)))
                    Save(heap);
            }
            batches.Clear();
        }
        catch
        {
            failedFlush = true;
            throw;
        }
    }
}
