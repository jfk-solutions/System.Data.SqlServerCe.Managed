using System.Diagnostics.CodeAnalysis;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A committed snapshot is immutable. A statement can borrow its validated
    // pages, but must detach a buffer before exposing it to any mutable code.
    sealed class SnapshotPages(bool writable)
    {
        readonly Dictionary<int, byte[]> buffers = new();
        readonly HashSet<int>? borrowed = writable ? new() : null;

        internal SnapshotPages(SnapshotPages committed, bool writable) : this(writable)
        {
            if (committed.borrowed != null) throw new InvalidOperationException();
            buffers = new(committed.buffers);
            if (writable) borrowed = new(buffers.Keys);
        }

        internal byte[] Copy(int id) => (byte[])buffers[id].Clone();

        internal void Install(int id, byte[] page)
        {
            if (borrowed != null) throw new InvalidOperationException();
            buffers[id] = page;
        }

        internal int Count => buffers.Count;
        internal IEnumerable<int> Keys => buffers.Keys;
        internal IEnumerable<byte[]> Values => Keys.Select(id => this[id]);

        internal void Add(int id, byte[] page) => buffers.Add(id, page);

        internal void Remove(int id)
        {
            borrowed?.Remove(id);
            buffers.Remove(id);
        }

        internal byte[] this[int id] => Detach(id, buffers[id]);

        internal bool TryGetValue(int id, [NotNullWhen(true)] out byte[]? page)
        {
            if (!buffers.TryGetValue(id, out page)) return false;
            page = Detach(id, page);
            return true;
        }

        byte[] Detach(int id, byte[] page)
        {
            if (borrowed?.Contains(id) != true) return page;
            var copy = (byte[])page.Clone();
            buffers[id] = copy;
            borrowed.Remove(id);
            return copy;
        }

        internal IEnumerable<byte[]> Leaves(int owner, bool readOnly = false)
        {
            foreach (var (id, page) in buffers)
                if (Int(page, 4) >> 20 == 4 && (Int(page, 16) & Mask) == owner)
                    yield return readOnly ? page : Detach(id, page);
        }

        internal bool Reuse(int id, SnapshotPages source)
        {
            // A pending statement can hold changes that have not reached its
            // encoded image yet. Only pass on its still-immutable buffers.
            if (source.borrowed != null && !source.borrowed.Contains(id)) return false;
            if (!source.buffers.TryGetValue(id, out var page)) return false;
            buffers.Add(id, page);
            borrowed?.Add(id);
            return true;
        }
    }
}
