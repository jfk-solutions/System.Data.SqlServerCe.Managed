using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal sealed class LargeValues
    {
        const int Inline = 248;
        const int Block = Size - 16;
        const int MapSlots = 1527;

        readonly Sdf db;
        readonly byte[] root;
        readonly HashSet<int> owned = [];
        readonly List<byte[]> bitmaps = [];

        internal LargeValues(Sdf db, byte[] root)
        {
            this.db = db;
            this.root = root;
            int count = Int(root, 208);
            int indirect = Int(root, 212);
            if (count < 0 || count > db.pages.Count || indirect is < 0 or > 32)
                throw new InvalidDataException("Invalid large value directory.");
            if (indirect == 0)
            {
                if (count > 33) throw new InvalidDataException("Invalid inline page list.");
                for (int i = 0; i < count; i++) owned.Add(Address(root, 75 + i));
            }
            else
            {
                for (int i = 0; i < indirect; i++)
                {
                    int id = Address(root, 75 + i);
                    if (!db.pages.TryGetValue(id, out var map) || Int(map, 4) >> 20 != 8)
                        throw new InvalidDataException("Invalid large value bitmap.");
                    bitmaps.Add(map);
                    for (int bit = 0; bit < (Size - 32) * 8; bit++)
                        if ((map[32 + bit / 8] & (1 << (bit % 8))) != 0)
                            owned.Add(bit + i * (Size - 32) * 8);
                }
            }
            if (owned.Count != count || owned.Any(id => !db.pages.TryGetValue(id, out var p) ||
                    Int(p, 4) >> 20 is not (5 or 9)))
                throw new InvalidDataException("Large value directory ownership mismatch.");
        }

        internal void ValidateOwnership(Heap heap)
        {
            if (bitmaps.Count > 1)
                throw new NotSupportedException("Multiple large value bitmap groups are not writable yet.");
            if (!owned.SetEquals(heap.ReferencedPages()))
                throw new InvalidDataException("Large value references disagree with the table directory.");
        }

        // Allocations made while encoding a rejected insert must not remain in
        // a transaction that later commits other statements.
        internal sealed class AllocationScope(LargeValues owner) : IDisposable
        {
            internal readonly List<int> Pages = [];
            internal void Accept() => Pages.Clear();
            public void Dispose()
            {
                owner.scope = null;
                foreach (int id in Pages)
                {
                    owner.owned.Remove(id);
                    owner.db.ReleasePage(id);
                }
            }
        }

        AllocationScope? scope;
        internal AllocationScope BeginInsert() => scope = new(this);

        static int PackedBytes(int count) => (count + 2) / 3 * 8;

        static void SetSlot(Span<byte> descriptor, int i, int id)
        {
            var word = descriptor[(8 + i / 3 * 8)..];
            WriteUInt64LittleEndian(word, ReadUInt64LittleEndian(word) | ((ulong)id << (i % 3 * 20)));
        }

        int Allocate(int type, out byte[] page)
        {
            page = db.AllocatePage(type, 0);
            int id = Int(page, 4) & Mask;
            scope?.Pages.Add(id);
            if (id >= (Size - 32) * 8)
                throw new NotSupportedException("Large value requires another bitmap group.");
            owned.Add(id);
            return id;
        }

        internal byte[] Write(byte[] data)
        {
            int count = data.Length <= Inline ? 0 : (data.Length + Block - 1) / Block;
            int mapCount = count <= 93 ? 0 : (count + MapSlots - 1) / MapSlots;
            if (mapCount > 93) throw new NotSupportedException("Additional large value map level required.");
            int tail = count == 0 ? data.Length : PackedBytes(mapCount == 0 ? count : mapCount);
            var descriptor = new byte[8 + tail];
            WriteInt64LittleEndian(descriptor, data.Length);
            if (count == 0)
            {
                data.CopyTo(descriptor, 8);
                return descriptor;
            }

            db.ReservePages(count + mapCount);
            var ids = new int[count];
            for (int i = 0; i < count; i++)
            {
                ids[i] = Allocate(5, out var page);
                data.AsSpan(i * Block, Math.Min(Block, data.Length - i * Block)).CopyTo(page.AsSpan(16));
                db.Store(page);
                if (mapCount == 0) SetSlot(descriptor, i, ids[i]);
            }
            for (int i = 0; i < mapCount; i++)
            {
                int id = Allocate(9, out var map);
                int entries = Math.Min(MapSlots, count - i * MapSlots);
                for (int j = 0; j < entries; j++)
                    SetAddress(map, j, ids[i * MapSlots + j]);
                WriteInt32LittleEndian(map.AsSpan(4088), entries);
                db.Store(map);
                SetSlot(descriptor, i, id);
            }
            return descriptor;
        }

        internal void Save(Heap heap)
        {
            var live = heap.ReferencedPages();
            foreach (int obsolete in owned.Except(live).ToArray())
                db.ReleasePage(obsolete);
            owned.IntersectWith(live);

            Array.Clear(root, 208, 96);
            WriteInt32LittleEndian(root.AsSpan(208), live.Count);
            if (live.Count <= 32)
            {
                int slot = 75;
                foreach (int id in live.Order()) SetAddress(root, slot++, id);
                foreach (var old in bitmaps) db.ReleasePage(Int(old, 4) & Mask);
                bitmaps.Clear();
                return;
            }

            if (bitmaps.Count == 0) bitmaps.Add(db.AllocatePage(8, 0));
            var bitmap = bitmaps[0];
            WriteInt32LittleEndian(root.AsSpan(212), 1);
            SetAddress(root, 75, Int(bitmap, 4) & Mask);
            Array.Clear(bitmap, 16, Size - 16);
            WriteUInt16LittleEndian(bitmap.AsSpan(16), checked((ushort)live.Count));
            WriteUInt16LittleEndian(bitmap.AsSpan(18), checked((ushort)live.Min()));
            WriteUInt16LittleEndian(bitmap.AsSpan(20), checked((ushort)live.Max()));
            foreach (int id in live) bitmap[32 + id / 8] |= (byte)(1 << (id % 8));
            db.Store(bitmap);
        }

        static int Slot(ReadOnlySpan<byte> descriptor, int i)
        {
            int offset = 8 + i / 3 * 8;
            if (offset > descriptor.Length - 8) throw new InvalidDataException("Truncated large value descriptor.");
            return (int)(ReadUInt64LittleEndian(descriptor[offset..]) >> (i % 3 * 20)) & Mask;
        }

        byte[] Resolve(int id, int kind, HashSet<int> visited)
        {
            if (db.DiscardPage(id) || !owned.Contains(id) || !visited.Add(id) || Int(db.pages[id], 4) >> 20 != kind)
                throw new InvalidDataException("Invalid or duplicate large value page.");
            return db.pages[id];
        }

        internal byte[] Read(ReadOnlySpan<byte> descriptor, HashSet<int>? references = null)
        {
            if (descriptor.Length < 8) throw new InvalidDataException("Missing large value length.");
            // CE command parameters leave the second DWORD zero. Result-set
            // inserts can repeat the payload length there, including for mapped values.
            int length = ReadInt32LittleEndian(descriptor);
            int secondary = ReadInt32LittleEndian(descriptor[4..]);
            if (length < 0 || length > 0x3fffffff || length > db.Image.Length ||
                (secondary != 0 && secondary != length))
                throw new InvalidDataException("Invalid large value size.");
            if (length <= Inline)
            {
                if (descriptor.Length < 8 + length) throw new InvalidDataException("Truncated inline value.");
                return references == null ? descriptor.Slice(8, length).ToArray() : [];
            }

            var visited = references ?? [];
            int count = (length + Block - 1) / Block;
            if (count > owned.Count) throw new InvalidDataException("Missing large value pages.");
            var result = references == null ? new byte[length] : [];
            byte[]? map = null;
            for (int i = 0; i < count; i++)
            {
                if (count > 93 && i % MapSlots == 0)
                {
                    map = Resolve(Slot(descriptor, i / MapSlots), 9, visited);
                    if (Int(map, 4088) != Math.Min(MapSlots, count - i))
                        throw new InvalidDataException("Invalid large value map count.");
                }
                int id = map == null ? Slot(descriptor, i) : Address(map, i % MapSlots);
                var page = Resolve(id, 5, visited);
                if (references == null)
                    page.AsSpan(16, Math.Min(Block, length - i * Block)).CopyTo(result.AsSpan(i * Block));
            }
            return result;
        }
    }
}
