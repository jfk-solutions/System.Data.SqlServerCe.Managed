using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Reservations are local to the append plan. Each index can request
    // new pages without publishing them before the other indexes succeed.
    sealed class PointReservations
    {
        readonly Sdf db;
        readonly uint[] occupied;
        int logical = 1026, next = 1;

        internal PointReservations(Sdf db)
        {
            this.db = db;
            // Pending writes can have a different layout from the committed snapshot.
            occupied = new uint[(db.Length / Size + 31) / 32];
            db.MarkActive(occupied);
        }

        internal (int Id, int Physical) Next()
        {
            do { logical++; } while (logical <= Mask && db.pages.ContainsKey(logical));
            return (logical, ReserveAddress(occupied, ref next));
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
            pages.Add(id, page, physical);
            SetAddress(map, slot, physical);
            WriteInt32LittleEndian(map.AsSpan(4088), Int(map, 4088) + 1);
            Store(map);
        };
    }

    Action? PlanLeafSplit(PointReservations reservations, int priorChanges, bool primary,
        byte[] parent, byte[] leaf, byte[] planned, int count, int at, int pointer, byte[] key)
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
        // A right-edge append moves just the previous maximum. For an
        // interior key CE halves the existing leaf before inserting it.
        bool append = at == count;
        if (!append && !primary) return null;
        int split = append ? count - 1 : count / 2;
        bool insertLeft = at <= split;
        var first = IndexEntries(planned).ElementAt(split);
        WriteInt32LittleEndian(right.AsSpan(24), leftId << 12);
        if (!TryInsertIndexSlot(right, 0, 0, first.Pointer, first.Key)) return null;
        // The separator restarts compression. The rest of the right child
        // retains the old prefix flags and offsets relative to that key.
        int source = Short(planned, Size - 2 * (split + 2)) >> 4;
        int destination = 4 + first.Key.Length;
        int remaining = (Short(planned, Size - 2 * (count + 1)) >> 4) - source;
        if (32 + destination + remaining > Size - 2 * (count - split + 1)) return null;
        planned.AsSpan(32 + source, remaining).CopyTo(right.AsSpan(32 + destination));
        for (int i = split + 1; i <= count; i++)
        {
            int slot = Short(planned, Size - 2 * (i + 1));
            WriteUInt16LittleEndian(right.AsSpan(Size - 2 * (i - split + 1)),
                checked((ushort)(slot + ((destination - source) << 4))));
        }
        WriteInt32LittleEndian(right.AsSpan(24), leftId << 12 | (count - split));
        AdvancePage(right, priorChanges + (promote ? 5 : 6) + (insertLeft ? 0 : 1));

        planned[Size - 2 * (split + 1)] &= 0xf0;
        var branch = promote ? planned : (byte[])parent.Clone();
        if (promote)
        {
            // Moving the original root into a fresh child only copies live
            // entries. The old payload remains in the new branch's free space.
            int directory = Size - 2 * (split + 1);
            int bytes = Short(planned, directory) >> 4;
            planned.AsSpan(32, bytes).CopyTo(left.AsSpan(32));
            planned.AsSpan(directory).CopyTo(left.AsSpan(directory));
            WriteInt32LittleEndian(left.AsSpan(24), split);
            AdvancePage(left, priorChanges + (insertLeft ? 6 : 5));
            WriteInt32LittleEndian(branch.AsSpan(16), (Int(branch, 16) & 4095) | leftId << 12);
            WriteInt32LittleEndian(branch.AsSpan(24), 0);
        }
        else
        {
            WriteInt32LittleEndian(planned.AsSpan(24), (Int(planned, 24) & ~4095) | split);
            AdvancePage(planned, insertLeft ? 2 : 1);
        }
        var leftImage = promote ? left : planned;
        WriteInt32LittleEndian(leftImage.AsSpan(20), rightId << 12);
        if (insertLeft ? !TryInsertIndexSlot(leftImage, at, split, pointer, key)
                       : !TryInsertIndexSlot(right, at - split, count - split, pointer, key)) return null;
        int moved = count - split;
        var separator = new byte[8 + first.Key.Length];
        WriteInt32LittleEndian(separator, primary ? moved + (insertLeft ? 0 : 1) : 1);
        WriteInt32LittleEndian(separator.AsSpan(4), rightId);
        first.Key.CopyTo(separator, 8);
        if (!TryInsertIndexSlot(branch, separators, separators, first.Pointer, separator)) return null;
        WriteInt32LittleEndian(branch.AsSpan(countOffset), oldCount - moved + (insertLeft ? 1 : 0));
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
