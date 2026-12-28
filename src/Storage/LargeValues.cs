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
            db.pages.StoreView(id, db.Image, db.cipher, -(Int(page, 4) >> 20));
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
            SaveDirectory();
        }

        // Catalog records share a directory with other variable fields.
        // Release only pages referenced by the removed descriptor.
        internal void Release(ReadOnlySpan<byte> descriptor)
        {
            var references = new HashSet<int>();
            Read(descriptor, references);
            foreach (int id in references) db.ReleasePage(id);
            owned.ExceptWith(references);
            SaveDirectory();
        }

        internal void SaveDirectory()
        {
            var live = owned;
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

        int PayloadLength(ReadOnlySpan<byte> descriptor)
        {
            if (descriptor.Length < 8) throw new InvalidDataException("Missing large value length.");
            // Cursor inserts record the original byte count in the second DWORD.
            // A subsequent SQL UPDATE can leave it unchanged across inline and
            // mapped layouts. Only the first DWORD describes the current pages.
            int length = ReadInt32LittleEndian(descriptor);
            int original = ReadInt32LittleEndian(descriptor[4..]);
            if (length < 0 || length > 0x3fffffff || length > db.Length ||
                original < 0 || original > 0x3fffffff || original > db.Length)
                throw new InvalidDataException("Invalid large value size.");
            if (length <= Inline && descriptor.Length < 8 + length)
                throw new InvalidDataException("Truncated inline value.");
            if (length > Inline && (length + Block - 1) / Block > owned.Count)
                throw new InvalidDataException("Missing large value pages.");
            return length;
        }

        internal byte[] Read(ReadOnlySpan<byte> descriptor, HashSet<int>? references = null)
        {
            int length = PayloadLength(descriptor);
            if (length <= Inline) return references == null ? descriptor.Slice(8, length).ToArray() : [];
            var result = references == null ? new byte[length] : [];
            Visit(descriptor, length, references ?? [], result, null);
            return result;
        }

        // A snapshot reader may reuse its row buffer on the next fetch. Keep
        // validated page numbers only, never a span into that buffer.
        internal object Project(ReadOnlySpan<byte> descriptor, bool text)
        {
            int length = PayloadLength(descriptor);
            if (length <= Inline)
            {
                var data = descriptor.Slice(8, length);
                return text ? System.Text.Encoding.Unicode.GetString(data) : data.ToArray();
            }
            if (text && (length & 1) != 0) return System.Text.Encoding.Unicode.GetString(Read(descriptor));
            var pages = new int[(length + Block - 1) / Block];
            Visit(descriptor, length, new HashSet<int>(pages.Length), default, pages);
            return new Field(db, pages, length, text, descriptor.Length);
        }

        void Visit(ReadOnlySpan<byte> descriptor, int length, HashSet<int> visited, Span<byte> result, int[]? pages)
        {
            int count = (length + Block - 1) / Block;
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
                if (pages != null) pages[i] = id;
                if (!result.IsEmpty)
                    db.pages.Read(id).Slice(16, Math.Min(Block, length - i * Block)).CopyTo(result[(i * Block)..]);
            }
        }

        internal sealed class Field(Sdf db, int[] pages, int bytes, bool text, int descriptorSize) : Statement.DeferredField
        {
            internal bool IsText => text;
            internal int ByteLength => bytes;
            internal int DescriptorSize => descriptorSize;
            internal int Length => text ? bytes / 2 : bytes;

            internal void CopyBytes(int offset, Span<byte> target)
            {
                while (!target.IsEmpty)
                {
                    int start = offset % Block;
                    int n = Math.Min(Block - start, target.Length);
                    db.pages.Read(pages[offset / Block]).Slice(16 + start, n).CopyTo(target);
                    offset += n;
                    target = target[n..];
                }
            }

            char Unit(int index)
            {
                int offset = index * 2;
                return (char)ReadUInt16LittleEndian(db.pages.Read(pages[offset / Block])[(16 + offset % Block)..]);
            }

            internal void CopyChars(int offset, Span<char> target)
            {
                CopyBytes(offset * 2, System.Runtime.InteropServices.MemoryMarshal.AsBytes(target));
                if (!BitConverter.IsLittleEndian)
                    for (int i = 0; i < target.Length; i++) target[i] = (char)ReverseEndianness((ushort)target[i]);

                // Match Encoding.Unicode replacement for malformed UTF-16 while
                // allowing a caller to read either half of a valid pair.
                for (int i = 0; i < target.Length; i++)
                {
                    int skip = target[i..].IndexOfAnyInRange('\ud800', '\udfff');
                    if (skip < 0) break;
                    i += skip;
                    if (char.IsHighSurrogate(target[i]))
                    {
                        if (i + 1 < target.Length && char.IsLowSurrogate(target[i + 1])) { i++; continue; }
                        if (i + 1 == target.Length && offset + i + 1 < Length && char.IsLowSurrogate(Unit(offset + i + 1)))
                            continue;
                    }
                    else if (i == 0 && offset > 0 && char.IsHighSurrogate(Unit(offset - 1))) continue;
                    target[i] = '\ufffd';
                }
            }

            internal override object Read(bool materialize = false)
            {
                if (text) return string.Create(Length, this, static (span, field) => field.CopyChars(0, span));
                var data = new byte[bytes];
                CopyBytes(0, data);
                return data;
            }
        }
    }
}
