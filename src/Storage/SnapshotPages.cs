using System.Diagnostics.CodeAnalysis;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A committed snapshot is immutable. A statement can borrow its validated
    // pages, but must detach a buffer before exposing it to any mutable code.
    sealed class SnapshotPages(bool writable)
    {
        // A view holds a page address, never an array from the eviction list.
        // Remember the owner so scanning a table skips unrelated extents.
        sealed class View(PageImage image, PageCipher? cipher)
        {
            internal ReadOnlyMemory<byte> Read(int physical, bool point = false)
            {
                ReadOnlyMemory<byte> encoded = point ? image.PointPage(physical) : image.Block(physical).AsMemory(PageImage.Within(physical), Size);
                if (cipher == null) return encoded;
                var decoded = encoded.ToArray();
                cipher.Page(encoded.Span, decoded, false);
                return decoded;
            }
        }

        readonly record struct Buffer(object Source, int Physical = 0, int Owner = 0)
        {
            internal ReadOnlyMemory<byte> Memory => Source is View view ? view.Read(Physical) : (byte[])Source;
            internal bool IsView => Source is View;
        }

        View? view;
        readonly PageDirectory<Buffer> buffers = new();
        // A whole-snapshot copy can compare references against the immutable
        // source dictionary. Only the loader mixes new pages with individually
        // borrowed buffers and needs a separate set of their IDs.
        readonly PageDirectory<Buffer>? inherited;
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
        internal void AddView(int id, PageImage image, PageCipher? cipher, int physical, int owner) =>
            buffers.Add(id, new(view ??= new View(image, cipher), physical, owner));

        // New long-value pages are immutable once their descriptor is built.
        // Keep only their addresses, including during an uncommitted batch.
        internal void StoreLargeValue(int id, PageImage image, PageCipher? cipher, int physical, int kind)
        {
            buffers[id] = new(view ??= new View(image, cipher), physical, -kind);
            borrowed?.Remove(id);
        }

        // Heap owners are positive logical IDs. For large values the view
        // records the negated page kind validated on load or assigned on write.
        internal int LargeValueKind(int id)
        {
            if (!buffers.TryGetValue(id, out var buffer)) return 0;
            return buffer.IsView ? -buffer.Owner : Int(buffer.Memory.Span, 4) >> 20;
        }

        internal ReadOnlySpan<byte> Read(int id, bool point = false)
        {
            if (!buffers.TryGetValue(id, out var buffer)) return default;
            return point && buffer.Source is View view ? view.Read(buffer.Physical, true).Span : buffer.Memory.Span;
        }

        internal void Remove(int id)
        {
            borrowed?.Remove(id);
            buffers.Remove(id, out _);
        }

        internal byte[] this[int id] => Detach(id, buffers[id]);

        internal bool TryGetValue(int id, [NotNullWhen(true)] out byte[]? page)
        {
            page = buffers.TryGetValue(id, out var buffer) ? Detach(id, buffer) : null;
            return page != null;
        }

        byte[] Detach(int id, Buffer buffer)
        {
            if (!buffer.IsView && (!writable || !IsBorrowed(id, buffer))) return (byte[])buffer.Source;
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
                if (buffer.IsView && buffer.Owner != owner) continue;
                var page = buffer.Memory;
                if (Int(page.Span, 4) >> 20 == 4 && (Int(page.Span, 16) & Mask) == owner)
                    yield return page;
            }
        }

        internal IEnumerable<byte[]> Leaves(int owner)
        {
            foreach (var page in ReadLeaves(owner)) yield return this[Int(page.Span, 4) & Mask];
        }

        internal bool RebindView(int id, SnapshotPages source, PageImage image, PageCipher? cipher, int physical)
        {
            if (source.Writable || writable || !source.buffers.TryGetValue(id, out var page) || !page.IsView)
                return false;
            AddView(id, image, cipher, physical, page.Owner);
            return true;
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
