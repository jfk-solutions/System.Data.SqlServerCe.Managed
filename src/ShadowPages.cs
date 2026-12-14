using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Keep the last visit to each page for immediate commits. A deferred
    // checkpoint instead visits dirty logical pages in ascending order.
    List<int> pointOrder = [];

    void RememberPoint(byte[] page)
    {
        int id = Int(page, 4) & Mask;
        pointOrder.Remove(id);
        pointOrder.Add(id);
    }

    internal FileVersion PublicationVersion(Sdf committed, CommitMode mode, long capacity, bool consume)
    {
        if (pointOrder.Count == 0 || Length != committed.Length) return Version;

        // A new heap tail may fill one previously empty map slot. Verify
        // the complete map so other allocation changes use the full writer.
        // Include inactive space in the comparison so mixed statements never
        // discard a change made by the regular writer.
        var dirty = new HashSet<int>(pointOrder);
        var occupied = new HashSet<int>(committed.offsets.Values);
        int added = -1, mapOffset = -1;
        if (offsets.Count != committed.offsets.Count)
        {
            if (offsets.Count != committed.offsets.Count + 1) return Version;
            added = pointOrder.FirstOrDefault(id => !committed.offsets.ContainsKey(id));
            if (added < 1029 || !offsets.TryGetValue(added, out int address) || occupied.Contains(address) ||
                Int(pages[added], 4) >> 20 != 4) return Version;
            int mapId = 2 + (added - 1027) / 1527, slot = (added - 1027) % 1527;
            if (!committed.offsets.TryGetValue(mapId, out mapOffset) || offsets[mapId] != mapOffset) return Version;
            var expected = (byte[])committed.pages[mapId].Clone();
            if (Address(expected, slot) != 0) return Version;
            SetAddress(expected, slot, address / Size);
            WriteInt32LittleEndian(expected.AsSpan(4088), Int(expected, 4088) + 1);
            WriteUInt32LittleEndian(expected, Checksum(expected));
            if (!expected.AsSpan().SequenceEqual(pages[mapId])) return Version;
        }
        bool sparse = consume && origin != null && origin == committed.Version;
        IEnumerable<int> candidates = sparse ? changes!.Keys : Enumerable.Range(0, Length / Size).Select(i => i * Size);
        foreach (int offset in candidates)
        {
            var bytes = sparse ? changes![offset].AsSpan() : Image.AsSpan(offset, Size);
            if (offset == mapOffset || bytes.SequenceEqual(committed.Encoded(offset))) continue;
            int id = ReadInt32LittleEndian(bytes[4..]) & Mask;
            if (id < 1029 || !dirty.Remove(id) ||
                id != added && (!committed.offsets.TryGetValue(id, out int old) || old != offset) ||
                !offsets.TryGetValue(id, out int current) || current != offset) return Version;
        }
        if (dirty.Count != 0) return Version;

        var maps = pointOrder.GroupBy(id => 2 + (id - 1027) / 1527).OrderBy(g => g.Key).ToArray();
        int required = occupied.Count + pointOrder.Count + maps.Length + 1;
        long length = Math.Max(Length, ((required + 15L) / 16) * 16 * Size);
        if (length > capacity || length > Array.MaxLength) return Version;
        // Only a disposable autocommit statement can surrender its private
        // encoded image. A failed explicit commit must remain retryable.
        bool reuse = added < 0 && !sparse && consume && Length == length && Image != committed.Image;
        var patches = sparse && length == Length ? new Dictionary<int, byte[]>() : null;
        byte[] image = patches != null ? [] : reuse ? Image : new byte[(int)length];
        if (patches == null && !reuse) committed.Image.CopyTo(image, 0);
        int next = 1;
        int Reserve()
        {
            while (occupied.Contains(next * Size)) next++;
            return next++;
        }
        void Place(byte[] page, int physical)
        {
            WriteUInt32LittleEndian(page, Checksum(page));
            if (patches != null) patches.Add(physical * Size, page);
            else page.CopyTo(image, physical * Size);
        }

        var locations = new Dictionary<int, int>();
        IEnumerable<int> sequence = mode == CommitMode.Immediate ? pointOrder : pointOrder.Order();
        foreach (int id in sequence)
        {
            int target = Reserve();
            locations.Add(id, target);
            // Copy encoded bytes, preserving page encryption and checksum.
            int source = offsets[id];
            if (patches != null) patches.Add(target * Size, changes![source]);
            else Image.AsSpan(source, Size).CopyTo(image.AsSpan(target * Size));
            // Targets are disjoint from every old active address. Restore
            // the old generation after moving each modified page out of it.
            if (reuse) committed.Image.AsSpan(source, Size).CopyTo(image.AsSpan(source));
        }
        var root = (byte[])pages[1].Clone();
        foreach (var group in maps)
        {
            var map = (byte[])pages[group.Key].Clone();
            foreach (int id in group) SetAddress(map, (id - 1027) % 1527, locations[id]);
            AdvancePage(map, group.Count());
            int physical = Reserve();
            Place(map, physical);
            SetAddress(root, group.Key - 2, physical);
        }
        AdvancePage(root, maps.Length);
        int rootAddress = Reserve();
        Place(root, rootAddress);
        var header = (byte[])pages[0].Clone();
        WriteInt32LittleEndian(header.AsSpan(44), (Int(header, 44) & ~Mask) | rootAddress);
        AdvancePage(header);
        Place(header, 0);
        return patches != null ? origin!.Replace(slots, patches) : new FileVersion(image, slots);
    }
}
