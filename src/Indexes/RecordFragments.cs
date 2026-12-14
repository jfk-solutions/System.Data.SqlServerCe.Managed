using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // CE lists a previously full page after a shrink accumulates 64 free
    // bytes. Multiple fragments can register pages in the same statement.
    void RegisterFreedSpace(byte[] root, byte[] page)
    {
        int free = Size - 24 - 4 * SlotCount(page) - (Int(page, 20) >>> 12) + (Int(page, 16) >>> 20);
        if (free < 64 || !RememberFreeSpace(root, Int(page, 4) & Mask)) return;
        SavePreviousCounts(root);
        int rootId = Int(root, 4) & Mask;
        if (pointOrder.IndexOf(rootId, 0, statementPages) < 0) RememberPoint(root);
        Store(root);
    }

    void ReleaseSlot(byte[] page, int index, int length)
    {
        int count = SlotCount(page);
        int owner = Int(page, 16) & Mask;
        int released = (Int(page, 16) >>> 20) + length;
        int used = Int(page, 20) >>> 12;
        // CE keeps the payload in free space and marks the slot unused.
        // Only trailing unused slots disappear from the slot count.
        WriteInt32LittleEndian(page.AsSpan(Size - 4 * (index + 1)), 1 << 24);
        while (count > 0 && Int(page, Size - 4 * count) == 1 << 24) count--;
        WriteInt32LittleEndian(page.AsSpan(16), owner | released << 20);
        WriteInt32LittleEndian(page.AsSpan(20), used << 12 | count);
        AdvancePage(page);
        Store(page);
    }

    // Validate the entire chain before publishing any change. A null replacement
    // deletes the tails only. Index maintenance handles the head in that case.
    bool PlanFragments(byte[] root, int pointer, byte[]? replacement, List<Action> changes)
    {
        var seen = new HashSet<int>();
        int offset = 0;
        bool head = true;
        while (pointer != 0)
        {
            int id = pointer >>> 12;
            if (!seen.Add(id)) return false;
            var part = RecordPart(Int(root, 4) & Mask, pointer, head);
            int next = ReadInt32LittleEndian(part);
            var page = pages[id];
            int count = SlotCount(page);
            int live = LiveSlots(page, new int[count]);
            if (live < 1) return false;
            int length = part.Length;
            int slot = pointer;
            if (replacement != null && offset < replacement.Length - 4)
            {
                int available = Size - 24 - 4 * count - (Int(page, 20) >>> 12) + (Int(page, 16) >>> 20) + length;
                int bytes = Math.Min(next == 0 ? available : length, replacement.Length - offset);
                int start = offset;
                // The next pointer overwrites four bytes in the destination.
                // Reuse the preceding four source bytes as a placeholder.
                offset += bytes - 4;
                int link = offset < replacement.Length - 4 ? next : 0;
                if (link == 0 && offset < replacement.Length - 4) return false;
                changes.Add(() =>
                {
                    if (!TryWritePart(root, slot, replacement.AsSpan(start, bytes), false, link))
                        throw new InvalidDataException("Invalid fragment plan.");
                });
            }
            else if (!head)
            {
                if (live == 1) return false; // Removing a page needs the full writer.
                changes.Add(() =>
                {
                    ReleaseSlot(page, slot & 4095, length);
                    RememberPoint(page);
                    RegisterFreedSpace(root, page);
                });
            }
            head = false;
            pointer = next;
        }
        return true;
    }
}
