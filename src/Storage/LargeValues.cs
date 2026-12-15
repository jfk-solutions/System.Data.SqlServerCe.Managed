using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal sealed class LargeValues
    {
        const int Inline = 248;
        const int Block = Size - 16;
        const int MapSlots = 1527;
        const int DescriptorSlots = Inline / 8 * 3;
        const int MaxPayload = DescriptorSlots * MapSlots * Block;

        readonly Sdf db;
        readonly byte[] root;
        readonly HashSet<int> owned = [];
        readonly Dictionary<int, byte[]> bitmaps = [];

        internal LargeValues(Sdf db, byte[] root)
        {
            this.db = db;
            this.root = root;
            int count = Int(root, 208);
            int indirect = Int(root, 212);
            if (count < 0 || count > db.pages.Count || indirect is < 0 or > 1)
                throw new InvalidDataException("Invalid large value directory.");
            if (indirect == 0)
            {
                if (count > 33) throw new InvalidDataException("Invalid inline page list.");
                for (int i = 0; i < count; i++) owned.Add(Address(root, 75 + i));
            }
            else
            {
                bitmaps = db.ReadBitmaps(root, 75);
                foreach (var (group, map) in bitmaps)
                {
                    for (int bit = 0; bit < BitmapBits; bit++)
                        if ((map[32 + bit / 8] & (1 << (bit % 8))) != 0)
                            owned.Add(bit + group * BitmapBits);
                }
            }
            if (owned.Count != count || owned.Any(id => db.pages.LargeValueKind(id) is not (5 or 9)))
                throw new InvalidDataException("Large value directory ownership mismatch.");
        }

        internal void ValidateOwnership(Heap heap)
        {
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
                // A failed spill already requires rollback of the entire image.
                // Further writes here could hide the original storage error.
                if (owner.db.image.WriteFailed) return;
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

        int Allocate(int type, byte[] page)
        {
            db.AllocatePage(type, 0, page);
            int id = Int(page, 4) & Mask;
            scope?.Pages.Add(id);
            owned.Add(id);
            return id;
        }

        void Store(int id, byte[] page)
        {
            db.Store(page);
            db.pages.StoreLargeValue(id, db.Image, db.cipher, db.pages.Physical(id), Int(page, 4) >> 20);
        }

        internal byte[] Write(byte[] data)
        {
            // CE 4 reports STG_E_MEDIUMFULL when a parameter would require
            // more map pointers than fit in the row descriptor.
            if (data.Length > MaxPayload)
                throw new SqlCeException(new SqlCeError(0, unchecked((int)0x80030070),
                    "There is insufficient disk space to complete operation.", ["", "", ""]));
            int count = data.Length <= Inline ? 0 : (data.Length + Block - 1) / Block;
            int mapCount = count <= DescriptorSlots ? 0 : (count + MapSlots - 1) / MapSlots;
            int tail = count == 0 ? data.Length : PackedBytes(mapCount == 0 ? count : mapCount);
            var descriptor = new byte[8 + tail];
            WriteInt64LittleEndian(descriptor, data.Length);
            if (count == 0)
            {
                data.CopyTo(descriptor, 8);
                return descriptor;
            }

            db.ReservePages(count + mapCount);
            // Store replaces the temporary buffer with an address before the
            // next allocation, so a single scratch page covers the whole value.
            var page = new byte[Size];
            var ids = new int[count];
            for (int i = 0; i < count; i++)
            {
                ids[i] = Allocate(5, page);
                data.AsSpan(i * Block, Math.Min(Block, data.Length - i * Block)).CopyTo(page.AsSpan(16));
                Store(ids[i], page);
                if (mapCount == 0) SetSlot(descriptor, i, ids[i]);
            }
            for (int i = 0; i < mapCount; i++)
            {
                int id = Allocate(9, page);
                int entries = Math.Min(MapSlots, count - i * MapSlots);
                for (int j = 0; j < entries; j++)
                    SetAddress(page, j, ids[i * MapSlots + j]);
                WriteInt32LittleEndian(page.AsSpan(4088), entries);
                Store(id, page);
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
                foreach (var old in bitmaps.Values) db.ReleasePage(Int(old, 4) & Mask);
                bitmaps.Clear();
                return;
            }

            WriteInt32LittleEndian(root.AsSpan(212), 1);
            db.SaveBitmaps(root, 75, bitmaps, live);
        }

        static int Slot(ReadOnlySpan<byte> descriptor, int i)
        {
            int offset = 8 + i / 3 * 8;
            if (offset > descriptor.Length - 8) throw new InvalidDataException("Truncated large value descriptor.");
            return (int)(ReadUInt64LittleEndian(descriptor[offset..]) >> (i % 3 * 20)) & Mask;
        }

        void CheckReference(int id, int kind, HashSet<int> visited)
        {
            if (db.DiscardPage(id) || !owned.Contains(id) || !visited.Add(id) || db.pages.LargeValueKind(id) != kind)
                throw new InvalidDataException("Invalid or duplicate large value page.");
        }

        internal byte[] Read(ReadOnlySpan<byte> descriptor, HashSet<int>? references = null)
        {
            if (descriptor.Length < 8) throw new InvalidDataException("Missing large value length.");
            // CE command parameters leave the second DWORD zero. Result-set
            // inserts can repeat the payload length there, including for mapped values.
            int length = ReadInt32LittleEndian(descriptor);
            int secondary = ReadInt32LittleEndian(descriptor[4..]);
            if (length < 0 || length > 0x3fffffff || length > db.Length ||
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
            ReadOnlySpan<byte> map = default;
            for (int i = 0; i < count; i++)
            {
                if (count > DescriptorSlots && i % MapSlots == 0)
                {
                    int mapId = Slot(descriptor, i / MapSlots);
                    CheckReference(mapId, 9, visited);
                    map = db.pages.Read(mapId);
                    if (Int(map, 4088) != Math.Min(MapSlots, count - i))
                        throw new InvalidDataException("Invalid large value map count.");
                }
                int id = map.IsEmpty ? Slot(descriptor, i) : Address(map, i % MapSlots);
                CheckReference(id, 5, visited);
                if (references == null)
                    db.pages.Read(id).Slice(16, Math.Min(Block, length - i * Block)).CopyTo(result.AsSpan(i * Block));
            }
            return result;
        }
    }
}
