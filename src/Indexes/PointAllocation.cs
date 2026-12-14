using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Reservations are local to the append plan. Each index can request
    // new pages without publishing them before the other indexes succeed.
    sealed class PointReservations(Sdf db)
    {
        readonly HashSet<int> occupied = db.offsets.Values.ToHashSet();
        int logical = 1026, address;

        internal (int Id, int Physical) Next()
        {
            do { logical++; } while (logical <= Mask && db.offsets.ContainsKey(logical));
            do { address++; } while (address < db.Length / Size && occupied.Contains(address * Size));
            return (logical, address);
        }
    }

    Action? ReservePointPage(PointReservations reservations, int kind, int owner, out byte[] reserved)
    {
        reserved = [];
        if (nextPhysical != 0 || released.Count != 0) return null;
        var (id, physical) = reservations.Next();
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

    Action? PlanRightSplit(PointReservations reservations, int priorChanges, bool primary,
        byte[] parent, byte[] leaf, byte[] planned, int count, int pointer, byte[] key)
    {
        if (count < 2) return null;
        bool promote = parent == leaf;
        int separators = promote ? 0 : Int(parent, 24) & 4095;
        int countOffset = promote ? 28 : 36 + (Short(parent, Size - 2 * separators) >> 4);
        int oldCount = promote ? count : Int(parent, countOffset);
        if (!promote && (primary ? oldCount != count : oldCount < 1)) return null;
        Action? allocateLeft = null;
        var left = leaf;
        if (promote)
        {
            allocateLeft = ReservePointPage(reservations, 6, 0, out left);
            if (allocateLeft == null) return null;
        }
        var allocate = ReservePointPage(reservations, 6, 0, out var right);
        if (allocate == null) return null;
        int leftId = Int(left, 4) & Mask, rightId = Int(right, 4) & Mask;
        var last = IndexEntries(leaf).Last();
        // Keep the previous maximum as the first entry and separator of
        // the new leaf. The old leaf retains its unused payload and offsets.
        WriteInt32LittleEndian(right.AsSpan(24), leftId << 12);
        if (!TryInsertIndexSlot(right, 0, 0, last.Pointer, last.Key) ||
            !TryInsertIndexSlot(right, 1, 1, pointer, key)) return null;
        // Earlier index changes in the same statement also advance the
        // revision assigned to newly allocated children.
        AdvancePage(right, priorChanges + (promote ? 6 : 7));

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
            AdvancePage(left, priorChanges + 5);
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
        WriteInt32LittleEndian(separator, primary ? 2 : 1);
        WriteInt32LittleEndian(separator.AsSpan(4), rightId);
        last.Key.CopyTo(separator, 8);
        if (!TryInsertIndexSlot(branch, separators, separators, last.Pointer, separator)) return null;
        WriteInt32LittleEndian(branch.AsSpan(countOffset), oldCount - 1);
        AdvancePage(branch, primary ? 2 : 1);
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
