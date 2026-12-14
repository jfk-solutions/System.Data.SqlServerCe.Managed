namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A transaction owns this entire image. Keep the decoded table and unique
    // keys across inserts, then rewrite its pages once at a statement barrier.
    readonly Dictionary<string, InsertBatch> batches = new(StringComparer.OrdinalIgnoreCase);
    bool failedFlush;

    sealed class InsertBatch
    {
        internal readonly Heap Heap;
        internal readonly int OriginalCount;
        internal readonly Dictionary<string, HashSet<string>> Keys = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<Reference> References = [];
        internal bool Dirty;
        internal bool Bound;
        int[]? keyColumns;

        internal object[] ReadKeys(byte[] row)
        {
            keyColumns ??= Heap.Indexes.SelectMany(ix => ix.Parts.Select(p => p.Ordinal))
                .Concat(References.SelectMany(fk => fk.Columns)).Distinct().ToArray();
            return Heap.DecodeKeys(row, keyColumns);
        }

        internal InsertBatch(Heap heap)
        {
            Heap = heap;
            OriginalCount = heap.Rows.Count;
            foreach (var ix in heap.Indexes.Where(ix => ix.Unique))
                Keys.Add(ix.Name, new(StringComparer.Ordinal));
            if (Keys.Count == 0) return;
            var columns = heap.Indexes.Where(ix => ix.Unique).SelectMany(ix => ix.Parts.Select(p => p.Ordinal)).Distinct().ToArray();
            foreach (var row in heap.Rows)
            {
                var values = heap.DecodeKeys(row, columns);
                foreach (var ix in heap.Indexes.Where(ix => ix.Unique))
                    Keys[ix.Name].Add(IndexKey(heap, ix, values));
            }
        }
    }

    sealed record Reference(string Name, int[] Columns, InsertBatch Parent, TableIndex Index);

    static string IndexKey(Heap heap, TableIndex ix, object[] values) =>
        Convert.ToHexString(IndexBytes(ix, heap.Columns, values));

    InsertBatch GetBatch(string name)
    {
        if (failedFlush || image.WriteFailed) throw new InvalidOperationException("The transaction must be rolled back.");
        if (!batches.TryGetValue(name, out var batch))
        {
            batch = new InsertBatch(Table(name, true));
            batches.Add(name, batch);
        }
        return batch;
    }

    internal Heap InsertTable(string name)
    {
        var batch = GetBatch(name);
        if (batch.Bound) return batch.Heap;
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
        values ??= batch.ReadKeys(row);
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ix in heap.Indexes)
        {
            string key = IndexKey(heap, ix, values);
            if (!ix.Unique) continue;
            if (batch.Keys[ix.Name].Contains(key)) throw SqlCeException.Duplicate(ix.Table, ix.Name);
            keys.Add(ix.Name, key);
        }
        foreach (var fk in batch.References)
        {
            if (fk.Columns.Any(i => values[i] is DBNull)) continue;
            var key = Convert.ToHexString(IndexBytes(fk.Index, heap.Columns, values, fk.Columns));
            if (!fk.Parent.Keys[fk.Index.Name].Contains(key) &&
                !(fk.Parent == batch && keys[fk.Index.Name] == key))
                throw ReferenceError(fk.Name, false);
        }

        // Failed statements must not reserve unique keys.
        foreach (var pair in keys) batch.Keys[pair.Key].Add(pair.Value);
        heap.Rows.Add(row);
        Revision = new object();
        batch.Dirty = true;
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
                if (batch.OriginalCount != Int(heap.Root!, 388) || !CanWriteLocally(heap.Name!, heap.Columns) ||
                    !TryAppend(heap, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(heap.Rows)[batch.OriginalCount..]))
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
