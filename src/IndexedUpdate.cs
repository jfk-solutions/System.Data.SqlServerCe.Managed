using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal void SaveIndexedUpdate(Heap heap, int pointer, object[] original, byte[] replacement)
    {
        // Compare the stored values after encoding (including rounding and
        // fixed-width padding). An unchanged index key keeps its row pointer.
        object[] stored = heap.Decode(replacement);
        if (heap.Indexes.All(ix => IndexBytes(ix, heap.Columns, original).AsSpan()
                .SequenceEqual(IndexBytes(ix, heap.Columns, stored))) &&
            TryReplaceSlot(pointer, replacement)) return;

        // A key change, spanning record or page split needs the regular
        // writer. Reuse the evaluated row even for non-deterministic SETs.
        var pointers = new List<int>();
        var full = Table(heap.Name!, true, pointers);
        int ordinal = pointers.IndexOf(pointer);
        if (ordinal < 0) throw new InvalidDataException("Index points outside the table.");
        full.Rows[ordinal] = replacement;
        Save(full, updating: true);
    }

    bool TryReplaceSlot(int pointer, byte[] replacement)
    {
        // IndexedRecord already validated ownership and the selected slot.
        // Move only a dense run of complete, non-overlapping records.
        var page = pages[pointer >>> 12];
        int index = pointer & 4095;
        int count = SlotCount(page);
        int used = Int(page, 20) >>> 12;
        int limit = Size - 24 - 4 * count;
        int end = 0;
        for (int i = 0; i < count; i++)
        {
            int slot = Int(page, Size - 4 * (i + 1));
            int length = (slot >>> 12) & 4095;
            if (slot >>> 24 != 2 || (slot & 4095) != end || length < 4 ||
                end + length > limit || Int(page, 24 + end) != 0) return false;
            end += length;
        }
        if (end != used) return false;

        int address = Size - 4 * (index + 1);
        int current = Int(page, address);
        int start = current & 4095;
        int oldLength = (current >>> 12) & 4095;
        int delta = replacement.Length - oldLength;
        if (used + delta > limit) return false;
        if (delta != 0)
        {
            int next = start + oldLength;
            page.AsSpan(24 + next, used - next).CopyTo(page.AsSpan(24 + next + delta));
            if (delta < 0) page.AsSpan(24 + used + delta, -delta).Clear();
            WriteInt32LittleEndian(page.AsSpan(20), (used + delta) << 12 | count);
            WriteInt32LittleEndian(page.AsSpan(address), 2 << 24 | replacement.Length << 12 | start);
            for (int i = index + 1; i < count; i++)
            {
                int offset = Size - 4 * (i + 1);
                WriteInt32LittleEndian(page.AsSpan(offset), Int(page, offset) + delta);
            }
        }
        replacement.CopyTo(page, 24 + start);
        RememberPoint(page);
        AdvancePage(page);
        Store(page);
        return true;
    }
}
