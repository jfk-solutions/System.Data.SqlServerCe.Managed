using System.Diagnostics.CodeAnalysis;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A committed snapshot is immutable. A statement can borrow its validated
    // pages, but must detach a buffer before exposing it to any mutable code.
    sealed class SnapshotPages(bool writable)
    {
        readonly Dictionary<int, byte[]> buffers = new();
        // A whole-snapshot copy can compare references against the immutable
        // source dictionary. Only the loader mixes new pages with individually
        // borrowed buffers and needs a separate set of their IDs.
        readonly Dictionary<int, byte[]>? inherited;
        HashSet<int>? borrowed;

        internal SnapshotPages(SnapshotPages committed, bool writable) : this(writable)
        {
            if (committed.Writable) throw new InvalidOperationException();
            buffers = new(committed.buffers);
            if (writable) inherited = committed.buffers;
        }

        bool Writable => writable;

        bool IsBorrowed(int id, byte[] page) => inherited != null
            ? inherited.TryGetValue(id, out var original) && original == page
            : borrowed?.Contains(id) == true;

        internal int Locale => Int(buffers[0], 40);

        internal byte[] Copy(int id) => (byte[])buffers[id].Clone();

        internal void Install(int id, byte[] page)
        {
            if (writable) throw new InvalidOperationException();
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
            if (!writable || !IsBorrowed(id, page)) return page;
            var copy = (byte[])page.Clone();
            buffers[id] = copy;
            borrowed?.Remove(id);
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
            if (!source.buffers.TryGetValue(id, out var page)) return false;
            if (source.Writable && !source.IsBorrowed(id, page)) return false;
            buffers.Add(id, page);
            if (writable) (borrowed ??= new()).Add(id);
            return true;
        }
    }
}
