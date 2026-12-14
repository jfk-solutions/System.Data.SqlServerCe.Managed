using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    Action? ReservePointPage(int kind, int owner, out byte[] reserved, bool second = false)
    {
        reserved = [];
        if (nextPhysical != 0 || released.Count != 0) return null;
        // Promotion plans the two children before either reservation
        // becomes visible. Skip the first vacant address in both spaces.
        int id = 1026;
        int physical = 0;
        var occupied = offsets.Values.ToHashSet();
        for (int i = 0; i < (second ? 2 : 1); i++)
        {
            do { id++; } while (id <= Mask && offsets.ContainsKey(id));
            do { physical++; } while (physical < Length / Size && occupied.Contains(physical * Size));
        }
        if (id > Mask) return null;
        int slot = (id - 1027) % 1527;
        if (!pages.TryGetValue(2 + (id - 1027) / 1527, out var map) || Address(map, slot) != 0)
            return null;
        if (physical >= Length / Size) return null;

        var page = reserved = new byte[Size];
        WriteInt32LittleEndian(page.AsSpan(4), kind << 20 | id);
        WriteInt32LittleEndian(page.AsSpan(16), owner);
        return () =>
        {
            offsets.Add(id, physical * Size);
            pages.Add(id, page);
            SetAddress(map, slot, physical);
            WriteInt32LittleEndian(map.AsSpan(4088), Int(map, 4088) + 1);
            Store(map);
        };
    }

    Action? PlanRightSplit(byte[] parent, byte[] leaf, byte[] planned, int count, int pointer, byte[] key)
    {
        if (count < 2) return null;
        bool promote = parent == leaf;
        int separators = promote ? 0 : Int(parent, 24) & 4095;
        int countOffset = promote ? 28 : 36 + (Short(parent, Size - 2 * separators) >> 4);
        if (!promote && Int(parent, countOffset) != count) return null;
        Action? allocateLeft = null;
        var left = leaf;
        if (promote)
        {
            allocateLeft = ReservePointPage(6, 0, out left);
            if (allocateLeft == null) return null;
        }
        var allocate = ReservePointPage(6, 0, out var right, second: promote);
        if (allocate == null) return null;
        int leftId = Int(left, 4) & Mask, rightId = Int(right, 4) & Mask;
        var last = IndexEntries(leaf).Last();
        // Keep the previous maximum as the first entry and separator of
        // the new leaf. The old leaf retains its unused payload and offsets.
        WriteInt32LittleEndian(right.AsSpan(24), leftId << 12);
        if (!TryInsertIndexSlot(right, 0, 0, last.Pointer, last.Key) ||
            !TryInsertIndexSlot(right, 1, 1, pointer, key)) return null;
        // CE 4 starts the new children at revisions 5 and 6 for root
        // promotion, or 7 for a sibling under an existing branch.
        AdvancePage(right, promote ? 6 : 7);

        planned[Size - 2 * count] &= 0xf0;
        var branch = promote ? planned : (byte[])parent.Clone();
        if (promote)
        {
            // Moving the original root into a fresh child only copies live
            // entries. The old payload remains in the new branch's free space.
            int directory = Size - 2 * count;
            int bytes = Short(planned, directory) >> 4;
            planned.AsSpan(32, bytes).CopyTo(left.AsSpan(32));
            planned.AsSpan(directory).CopyTo(left.AsSpan(directory));
            WriteInt32LittleEndian(left.AsSpan(24), count - 1);
            AdvancePage(left, 5);
            WriteInt32LittleEndian(branch.AsSpan(16), (Int(branch, 16) & 4095) | leftId << 12);
            WriteInt32LittleEndian(branch.AsSpan(24), 0);
        }
        else
        {
            WriteInt32LittleEndian(planned.AsSpan(24), Int(planned, 24) - 1);
            AdvancePage(planned);
        }
        var leftImage = promote ? left : planned;
        WriteInt32LittleEndian(leftImage.AsSpan(20), rightId << 12);
        var separator = new byte[8 + last.Key.Length];
        WriteInt32LittleEndian(separator, 2);
        WriteInt32LittleEndian(separator.AsSpan(4), rightId);
        last.Key.CopyTo(separator, 8);
        if (!TryInsertIndexSlot(branch, separators, separators, last.Pointer, separator)) return null;
        WriteInt32LittleEndian(branch.AsSpan(countOffset), count - 1);
        AdvancePage(branch, 2);
        return () =>
        {
            allocateLeft?.Invoke();
            allocate();
            if (!promote) planned.CopyTo(left, 0);
            branch.CopyTo(parent, 0);
            if (promote) RememberPoint(parent);
            RememberPoint(left);
            if (!promote) RememberPoint(parent);
            Store(left);
            Store(parent);
            RememberPoint(right);
            Store(right);
        };
    }
}
