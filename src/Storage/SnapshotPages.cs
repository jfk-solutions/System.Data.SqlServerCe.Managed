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
        class View(PageImage image, PageCipher? cipher)
        {
            internal ReadOnlyMemory<byte> Scan(int physical, ExtentCache.Sequential scan)
            {
                var page = image.ScanPage(physical, scan);
                return cipher == null ? page : scan.Decode(page, cipher);
            }

            internal ReadOnlyMemory<byte> Read(int physical, bool point = false)
            {
                ReadOnlyMemory<byte> encoded = point ? image.PointPage(physical) : image.Block(physical).AsMemory(PageImage.Within(physical), Size);
                if (cipher == null) return encoded;
                var decoded = encoded.ToArray();
                cipher.Page(encoded.Span, decoded, false);
                return decoded;
            }

            internal byte[] CopyPage(int physical)
            {
                var page = Read(physical, point: true);
                // Only cold mapped reads and decrypted pages own an exact
                // array. Resident pages are slices of immutable extents.
                return System.Runtime.InteropServices.MemoryMarshal.TryGetArray(page, out var segment) &&
                    segment.Array is { Length: Size } array ? array : page.ToArray();
            }
        }

        // A large index often has thousands of leaves, but a seek uses only
        // one. Open has already checked each page against the immutable image.
        // Cache its private array on first read for repeated index traversals.
        sealed class IndexLeaf(PageImage image) : View(image, null)
        {
            byte[]? cached;

            internal byte[] Materialize(int physical)
            {
                if (Volatile.Read(ref cached) is { } ready) return ready;
                var bytes = CopyPage(physical);
                return Interlocked.CompareExchange(ref cached, bytes, null) ?? bytes;
            }
        }

        readonly record struct Buffer(object Source, int Address, int Owner = 0)
        {
            // Physical addresses occupy 20 bits. Immutable heap views keep
            // the number of row heads plus one in the remaining bits.
            internal int Physical => Address & Mask;
            internal int Heads => (Address >>> 20) - 1;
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

        internal bool CaseSensitive => (Int(buffers[0].Memory.Span, 56) & 4) != 0;
        internal int Locale => Int(buffers[0].Memory.Span, 40);

        internal byte[] Copy(int id) => buffers[id].Memory.ToArray();

        internal void Install(int id, byte[] page, int physical)
        {
            if (writable) throw new InvalidOperationException();
            buffers[id] = new(page, physical);
        }

        internal int Count => buffers.Count;
        internal void Reserve(int capacity) => buffers.Reserve(capacity);
        internal IEnumerable<int> Keys => buffers.Keys;

        // Keep the physical address with both borrowed and detached data.
        // Address-only operations must never materialize or decrypt a page.
        internal int Physical(int id) => buffers[id].Physical;
        internal bool ContainsKey(int id) => buffers.ContainsKey(id);
        internal bool TryPhysical(int id, out int physical)
        {
            bool found = buffers.TryGetValue(id, out var buffer);
            physical = buffer.Physical;
            return found;
        }

        internal IEnumerable<int> Addresses
        {
            get
            {
                foreach (var buffer in buffers.Values) yield return buffer.Physical;
            }
        }

        internal void Add(int id, byte[] page, int physical) => buffers.Add(id, new(page, physical));
        internal void AddView(int id, PageImage image, PageCipher? cipher, int physical, int owner, int heads) =>
            buffers.Add(id, new(owner == -6 ? new IndexLeaf(image) : view ??= new View(image, cipher),
                physical | ((heads + 1) << 20), owner));

        // Once an allocated page has been encoded in the private image,
        // its construction buffer can be reused. Future writes detach it.
        internal void StoreView(int id, PageImage image, PageCipher? cipher, int owner)
        {
            buffers[id] = new(view ??= new View(image, cipher), Physical(id), owner);
            borrowed?.Remove(id);
        }

        // Heap owners are positive logical IDs. For large values the view
        // records the negated page kind validated on load or assigned on write.
        internal int LargeValueKind(int id)
        {
            if (!buffers.TryGetValue(id, out var buffer)) return 0;
            return buffer.IsView ? -buffer.Owner : Int(buffer.Memory.Span, 4) >> 20;
        }

        internal ReadOnlyMemory<byte> ReadPage(int id, ExtentCache.Sequential scan)
        {
            var buffer = buffers[id];
            return buffer.Source is View view ? view.Scan(buffer.Physical, scan) : buffer.Memory;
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
            if (!writable && buffer.Source is IndexLeaf leaf) return leaf.Materialize(buffer.Physical);
            var copy = buffer.Source is View view ? view.CopyPage(buffer.Physical) : buffer.Memory.ToArray();
            if (writable)
            {
                buffers[id] = new(copy, buffer.Physical);
                borrowed?.Remove(id);
            }
            return copy;
        }

        // Relocation checks need only the page type and heap owner.
        // Immutable views already carry both from the validated map walk.
        internal (int Kind, int Owner)? Describe(int id)
        {
            if (!buffers.TryGetValue(id, out var buffer)) return default;
            if (buffer.IsView) return buffer.Owner < 0 ? (-buffer.Owner, 0) : (4, buffer.Owner);
            var page = (byte[])buffer.Source;
            int kind = Int(page, 4) >> 20;
            return (kind, kind == 4 ? Int(page, 16) & Mask : 0);
        }

        internal int PointOrdinal(int owner, int pointer)
        {
            int target = pointer >>> 12, index = pointer & 4095, ordinal = 0;
            var walk = buffers.BasePages();
            while (walk.MoveNext())
            {
                var pair = walk.Current;
                var buffer = buffers.Resolve(pair);
                if (buffer.IsView)
                {
                    if (buffer.Owner != owner) continue;
                    if (pair.Key != target && buffer.Heads >= 0)
                    {
                        ordinal += buffer.Heads;
                        continue;
                    }
                }
                if (Visit(pair.Key, buffer)) return ordinal;
            }
            foreach (int id in buffers.ExtraKeys)
            {
                var buffer = buffers[id];
                if (buffer.IsView && buffer.Owner != owner) continue;
                if (Visit(id, buffer)) return ordinal;
            }
            throw new InvalidDataException("Index points outside the table.");

            bool Visit(int id, Buffer buffer)
            {
                // Modified pages lose their view when detached. Count their
                // current slots, including any gaps left by earlier deletes.
                var page = buffer.Memory.Span;
                if (Int(page, 4) >> 20 != 4 || (Int(page, 16) & Mask) != owner) return false;
                int count = SlotCount(page);
                if (id == target)
                {
                    if (index >= count) throw new InvalidDataException("Index points outside the table.");
                    ordinal += CountHeads(page, index);
                    return true;
                }
                ordinal += CountHeads(page, count);
                return false;
            }
        }

        // A heap view retains its validated owner. Inspect only detached
        // buffers when finding the tail or checking the heap directory.
        internal IEnumerable<int> LeafIds(int owner)
        {
            foreach (int id in buffers.Keys)
            {
                var buffer = buffers[id];
                if (buffer.IsView)
                {
                    if (buffer.Owner == owner) yield return id;
                    continue;
                }
                var page = (byte[])buffer.Source;
                if (Int(page, 4) >> 20 == 4 && (Int(page, 16) & Mask) == owner)
                    yield return id;
            }
        }

        internal IEnumerable<ReadOnlyMemory<byte>> ReadLeaves(int owner, ExtentCache.Sequential? scan = null)
        {
            foreach (var buffer in buffers.Values)
            {
                if (buffer.IsView && buffer.Owner != owner) continue;
                var page = scan != null && buffer.Source is View view
                    ? view.Scan(buffer.Physical, scan) : buffer.Memory;
                if (Int(page.Span, 4) >> 20 == 4 && (Int(page.Span, 16) & Mask) == owner)
                    yield return page;
            }
        }

        internal IEnumerable<byte[]> Leaves(int owner)
        {
            foreach (int id in LeafIds(owner)) yield return this[id];
        }

        internal bool RebindView(int id, SnapshotPages source, PageImage image, PageCipher? cipher, int physical)
        {
            if (source.Writable || writable || !source.buffers.TryGetValue(id, out var page) || !page.IsView)
                return false;
            AddView(id, image, cipher, physical, page.Owner, page.Heads);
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
