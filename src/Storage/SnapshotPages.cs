using System.Diagnostics.CodeAnalysis;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A committed snapshot is immutable. A statement can borrow its validated
    // pages, but must detach a buffer before exposing it to any mutable code.
    sealed class SnapshotPages(bool writable)
    {
        // An unencrypted heap or large value page can be a view into an immutable file image.
        // Never expose the backing file as a writable page.
        readonly record struct Buffer(byte[] Bytes, int Offset = 0)
        {
            internal ReadOnlyMemory<byte> Memory => Bytes.AsMemory(Offset, Size);
            internal bool IsView => Bytes.Length != Size;
        }

        readonly Dictionary<int, Buffer> buffers = new();
        // A whole-snapshot copy can compare references against the immutable
        // source dictionary. Only the loader mixes new pages with individually
        // borrowed buffers and needs a separate set of their IDs.
        readonly Dictionary<int, Buffer>? inherited;
        HashSet<int>? borrowed;

        internal SnapshotPages(SnapshotPages committed, bool writable) : this(writable)
        {
            if (committed.Writable) throw new InvalidOperationException();
            buffers = new(committed.buffers);
            if (writable) inherited = committed.buffers;
        }

        bool Writable => writable;

        bool IsBorrowed(int id, Buffer page) => inherited != null
            ? inherited.TryGetValue(id, out var original) && original == page
            : borrowed?.Contains(id) == true;

        internal int Locale => Int(buffers[0].Memory.Span, 40);

        internal byte[] Copy(int id) => buffers[id].Memory.ToArray();

        internal void Install(int id, byte[] page)
        {
            if (writable) throw new InvalidOperationException();
            buffers[id] = new(page);
        }

        internal int Count => buffers.Count;
        internal IEnumerable<int> Keys => buffers.Keys;
        internal IEnumerable<byte[]> Values => Keys.Select(id => this[id]);

        internal void Add(int id, byte[] page) => buffers.Add(id, new(page));
        internal void AddView(int id, byte[] image, int offset) => buffers.Add(id, new(image, offset));

        internal ReadOnlySpan<byte> Read(int id) =>
            buffers.TryGetValue(id, out var buffer) ? buffer.Memory.Span : default;

        internal void Remove(int id)
        {
            borrowed?.Remove(id);
            buffers.Remove(id);
        }

        internal byte[] this[int id] => Detach(id, buffers[id]);

        internal bool TryGetValue(int id, [NotNullWhen(true)] out byte[]? page)
        {
            page = buffers.TryGetValue(id, out var buffer) ? Detach(id, buffer) : null;
            return page != null;
        }

        byte[] Detach(int id, Buffer buffer)
        {
            if (!buffer.IsView && (!writable || !IsBorrowed(id, buffer))) return buffer.Bytes;
            var copy = buffer.Memory.ToArray();
            if (writable)
            {
                buffers[id] = new(copy);
                borrowed?.Remove(id);
            }
            return copy;
        }

        internal IEnumerable<ReadOnlyMemory<byte>> ReadLeaves(int owner)
        {
            foreach (var buffer in buffers.Values)
            {
                var page = buffer.Memory;
                if (Int(page.Span, 4) >> 20 == 4 && (Int(page.Span, 16) & Mask) == owner)
                    yield return page;
            }
        }

        internal IEnumerable<byte[]> Leaves(int owner)
        {
            foreach (var page in ReadLeaves(owner)) yield return this[Int(page.Span, 4) & Mask];
        }

        internal bool Reuse(int id, SnapshotPages source)
        {
            // A pending statement can hold changes that have not reached its
            // encoded image yet. Only pass on its still-immutable buffers.
            if (!source.buffers.TryGetValue(id, out var page)) return false;
            // Bind views to the current file when reloading a committed image.
            // Retaining a slice could otherwise keep an old extent alive.
            if (!writable && page.IsView) return false;
            if (source.Writable && !source.IsBorrowed(id, page)) return false;
            buffers.Add(id, page);
            if (writable) (borrowed ??= new()).Add(id);
            return true;
        }
    }
}
