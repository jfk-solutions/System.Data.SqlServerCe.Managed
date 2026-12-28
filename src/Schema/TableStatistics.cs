using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // CE keeps the counts from before the first change in this transaction.
    // A statement snapshot inherits the set, a committed snapshot starts empty.
    HashSet<int> statisticsSaved = [];

    void SavePreviousCounts(byte[] root)
    {
        if (!statisticsSaved.Add(Int(root, 4) & Mask)) return;
        int indexes = Int(root, 308);
        if ((uint)indexes > 249) throw new InvalidDataException("Invalid statistics count.");
        WriteInt32LittleEndian(root.AsSpan(384), Int(root, 380));
        root.AsSpan(388, 4 * (indexes + 1)).CopyTo(root.AsSpan(1388));
    }

    static int DistinctOffset(TableIndex index)
    {
        if ((uint)index.Ordinal >= 249) throw new InvalidDataException("Invalid index statistics ordinal.");
        return 392 + 4 * index.Ordinal;
    }

    // Pending inserts have no index owner and live only in the transaction heap.
    internal int RowCount(Heap heap) =>
        heap.IndexOwner is int owner ? Int(pages[owner], 388) : heap.RowCount;

    // Count each changed row once, even when it moves in several indexes.
    internal void ReplaceRow(Heap heap, int ordinal, byte[] replacement, bool? keysChanged = null)
    {
        if (keysChanged ?? heap.IndexKeyChanged(heap.Rows[ordinal], replacement))
        {
            var root = heap.Root!;
            SavePreviousCounts(root);
            WriteInt32LittleEndian(root.AsSpan(380), unchecked(Int(root, 380) + 1));
        }
        heap.Rows[ordinal] = replacement;
    }

    void ChangeRowCount(Heap heap, int count)
    {
        var root = heap.Root!;
        int previous = Int(root, 388);
        if (count == previous) return;
        if (heap.Name != null)
        {
            SavePreviousCounts(root);
            if (heap.Indexes.Length != 0)
                WriteInt32LittleEndian(root.AsSpan(380), unchecked(Int(root, 380) + Math.Abs(count - previous)));
        }
        WriteInt32LittleEndian(root.AsSpan(388), count);
    }

    static void AdvancePage(byte[] page, int count = 1) =>
        WriteInt64LittleEndian(page.AsSpan(8), unchecked(ReadInt64LittleEndian(page.AsSpan(8)) + count));
}
