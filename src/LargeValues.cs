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

        static int Slot(ReadOnlySpan<byte> descriptor, int i)
        {
            int offset = 8 + i / 3 * 8;
            if (offset > descriptor.Length - 8) throw new InvalidDataException("Truncated large value descriptor.");
            return (int)(ReadUInt64LittleEndian(descriptor[offset..]) >> (i % 3 * 20)) & Mask;
        }

        byte[] Resolve(int id, int kind, HashSet<int> visited)
        {
            if (!owned.Contains(id) || !visited.Add(id) || Int(db.pages[id], 4) >> 20 != kind)
                throw new InvalidDataException("Invalid or duplicate large value page.");
            return db.pages[id];
        }

        internal byte[] Read(ReadOnlySpan<byte> descriptor, HashSet<int>? references = null)
        {
            if (descriptor.Length < 8) throw new InvalidDataException("Missing large value length.");
            long size = ReadInt64LittleEndian(descriptor);
            if (size < 0 || size > 0x3fffffff || size > db.Image.Length)
                throw new InvalidDataException("Invalid large value size.");
            int length = (int)size;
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
