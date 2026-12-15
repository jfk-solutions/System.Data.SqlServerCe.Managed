using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Immediate commits visit the most recent statement first, retaining
    // its internal page order. A statement copy inherits the previous list
    // with an empty prefix for its own writes.
    List<int> pointOrder = [];
    int statementPages;

    // Immutable once published. Large snapshots carry the occupancy of
    // their active addresses so the next point write can skip a full walk.
    uint[]? activeAddresses;

    void MarkActive(Span<uint> bits)
    {
        foreach (int physical in physicalPages.Values)
            bits[physical >> 5] |= 1U << (physical & 31);
    }

    uint[] ActiveAddresses(int words)
    {
        if (Volatile.Read(ref activeAddresses) is { } current) return current;
        var bits = new uint[words];
        MarkActive(bits);
        return Interlocked.CompareExchange(ref activeAddresses, bits, null) ?? bits;
    }

    void RememberPoint(byte[] page)
    {
        int id = Int(page, 4) & Mask;
        int prior = pointOrder.IndexOf(id);
        if (prior >= 0)
        {
            pointOrder.RemoveAt(prior);
            if (prior < statementPages) statementPages--;
        }
        pointOrder.Insert(statementPages++, id);
    }

    internal Sdf PublishSnapshot(Sdf previous, CommitMode mode, SqlCeConnectionStringBuilder settings, bool consume,
        int shrinkThreshold, int databaseLimit, out Dictionary<int, int>? moved)
    {
        int target = ShrinkTarget(shrinkThreshold);
        moved = null;
        var version = target != 0 ? TrimTail(target) :
            PublicationVersion(previous, mode, databaseLimit * 1024L * 1024, consume, out moved);
        if (version.Base.Cache is { } cache && version.Pages.Count > cache.Capacity * 16)
        {
            // Bound accumulated point replacements, including dirty metadata.
            version = new FileVersion(version.Image.Fork(), version.Slots);
            moved = null;
        }
        if (version.Pages.IsEmpty && version.Base != previous.image) version.Base.Seal();
        var snapshot = moved == null ? new Sdf(version, settings, previous) : new Sdf(previous, version, moved);
        // A peer that observes this commit can use the same validated page
        // directory as the publishing connection, including relocated pages.
        Interlocked.CompareExchange(ref version.Layout, new SessionLayout(snapshot), null);
        return snapshot;
    }

    // Only the publishing connection knows the full set of changed addresses.
    // Recheck each relocated page against the new maps, retaining the validated
    // catalog and untouched buffers of the same committed generation.
    Sdf(Sdf previous, FileVersion version, Dictionary<int, int> moved)
    {
        committed = version;
        image = version.Base;
        slots = version.Slots;
        cipher = previous.cipher;
        catalog = previous.catalog;
        catalogPointers = previous.catalogPointers;
        pages = new SnapshotPages(previous.pages, writable: false);
        physicalPages = new(previous.physicalPages);
        if (previous.activeAddresses is { } oldAddresses)
        {
            activeAddresses = new uint[(Length / Size + 31) / 32];
            oldAddresses.CopyTo(activeAddresses, 0);
        }
        foreach (var (id, physical) in moved)
        {
            // Store and Place have already sealed these private patches with
            // checksums. Plain pages are immutable in both the file version
            // and the committed snapshot. Writers detach them before editing.
            var page = version.Pages[physical];
            int kind = previous.pages.TryGetValue(id, out var prior) ? Int(prior, 4) >> 20 : Int(page, 4) >> 20;
            if (Int(page, 4) != (kind << 20 | id))
                throw new InvalidDataException("Relocated page tag mismatch.");
            if (cipher != null && kind > 2) page = DecodePage(id, physical, kind);
            pages.Install(id, page);
            if (activeAddresses != null)
            {
                // Relocation destinations are disjoint from old active pages
                // except for the header, which stays at address zero.
                if (previous.physicalPages.TryGetValue(id, out int priorAddress))
                    activeAddresses[priorAddress >> 5] &= ~(1U << (priorAddress & 31));
                activeAddresses[physical >> 5] |= 1U << (physical & 31);
            }
            physicalPages[id] = physical;
        }
        foreach (var (id, physical) in moved)
        {
            int mapped = id switch
            {
                0 => 0,
                1 => Int(pages[0], 44) & Mask,
                < 1027 => Address(pages[1], id - 2),
                _ => Address(pages[2 + (id - 1027) / 1527], (id - 1027) % 1527)
            };
            if (physical != mapped) throw new InvalidDataException("Relocated page address mismatch.");
        }
    }

    FileVersion PublicationVersion(Sdf committed, CommitMode mode, long capacity, bool consume,
        out Dictionary<int, int>? moved)
    {
        moved = null;
        if (pointOrder.Count == 0 || Length != committed.Length) return Version;

        // A new heap tail or index split may fill vacant map slots. Verify
        // the complete map so other allocation changes use the full writer.
        // Include inactive space in the comparison so mixed statements never
        // discard a change made by the regular writer.
        var dirty = new HashSet<int>(pointOrder);
        // One bit per physical page. Files up to 4 MiB need only
        // stack space. The 20-bit page limit bounds the bitmap at 128 KiB.
        int words = ((int)(committed.Length / Size) + 31) / 32;
        Span<uint> local = words <= 32 ? stackalloc uint[words] : default;
        if (!local.IsEmpty)
        {
            local.Clear();
            committed.MarkActive(local);
        }
        ReadOnlySpan<uint> occupied = local.IsEmpty ? committed.ActiveAddresses(words) : local;
        int mapOffset = -1;
        int[]? added = null;
        if (physicalPages.Count != committed.physicalPages.Count)
        {
            int delta = physicalPages.Count - committed.physicalPages.Count;
            if (delta < 1 || delta > pointOrder.Count) return Version;
            added = pointOrder.Where(id => !committed.physicalPages.ContainsKey(id)).ToArray();
            if (added.Length != delta || added[0] < 1029) return Version;
            int mapId = 2 + (added[0] - 1027) / 1527;
            if (!committed.physicalPages.TryGetValue(mapId, out mapOffset) || physicalPages[mapId] != mapOffset) return Version;
            var expected = (byte[])committed.pages[mapId].Clone();
            foreach (int id in added)
            {
                if (id < 1029 || 2 + (id - 1027) / 1527 != mapId ||
                    !physicalPages.TryGetValue(id, out int address) || (occupied[address >> 5] & (1U << (address & 31))) != 0 ||
                    Int(pages[id], 4) >> 20 is not (4 or 6)) return Version;
                int slot = (id - 1027) % 1527;
                if (Address(expected, slot) != 0) return Version;
                SetAddress(expected, slot, address);
            }
            WriteInt32LittleEndian(expected.AsSpan(4088), Int(expected, 4088) + delta);
            WriteUInt32LittleEndian(expected, Checksum(expected));
            if (!expected.AsSpan().SequenceEqual(pages[mapId])) return Version;
        }
        // Store allocates a fresh encoded buffer on every write. Relocation
        // reads these buffers without modifying the pending transaction, so
        // even an explicit commit can retry from the same original addresses.
        bool sparse = origin != null && origin == committed.Version;
        IEnumerable<int> candidates = sparse ? changes!.Keys : Enumerable.Range(0, (int)(Length / Size));
        foreach (int offset in candidates)
        {
            var bytes = sparse ? changes![offset].AsSpan() : Image.ReadPage(offset);
            if (offset == mapOffset || bytes.SequenceEqual(committed.Encoded(offset))) continue;
            int id = ReadInt32LittleEndian(bytes[4..]) & Mask;
            if (id < 1029 || !dirty.Remove(id) ||
                added?.Contains(id) != true && (!committed.physicalPages.TryGetValue(id, out int old) || old != offset) ||
                !physicalPages.TryGetValue(id, out int current) || current != offset) return Version;
        }
        if (dirty.Count != 0) return Version;

        // Each newly touched secondary map goes to the front of the map
        // list. Revisiting a map changes its counter but keeps its position.
        IEnumerable<int> sequence = mode == CommitMode.Immediate ? pointOrder : pointOrder.Order().ToArray();
        var maps = sequence.GroupBy(id => 2 + (id - 1027) / 1527).Reverse().ToArray();
        int required = committed.physicalPages.Count + pointOrder.Count + maps.Length + 1;
        long length = Math.Max(Length, ((required + 15L) / 16) * 16 * Size);
        if (length > capacity) return Version;
        // Only a disposable autocommit statement can surrender its private
        // encoded image. A failed explicit commit must remain retryable.
        bool reuse = added == null && !sparse && consume && Length == length && Image != committed.Image;
        var patches = sparse && (length == Length || Length % PageImage.Extent == 0) ? new Dictionary<int, byte[]>() : null;
        var image = patches != null ? null : reuse ? Image : committed.Image.Fork();
        image?.Grow(length);
        int next = 1;
        static int Reserve(ReadOnlySpan<uint> bits, ref int next)
        {
            while ((next >> 5) < bits.Length)
            {
                int word = next >> 5;
                uint free = ~bits[word] & (uint.MaxValue << (next & 31));
                if (free != 0)
                {
                    next = word * 32 + System.Numerics.BitOperations.TrailingZeroCount(free);
                    break;
                }
                next = (word + 1) * 32;
            }
            return next++;
        }
        void Place(byte[] page, int physical)
        {
            WriteUInt32LittleEndian(page, Checksum(page));
            if (patches != null) patches.Add(physical, page);
            else page.CopyTo(image!.WritePage(physical));
        }

        var locations = new Dictionary<int, int>();
        foreach (int id in sequence)
        {
            int target = Reserve(occupied, ref next);
            locations.Add(id, target);
            // Copy encoded bytes, preserving page encryption and checksum.
            int source = physicalPages[id];
            if (patches != null) patches.Add(target, changes![source]);
            else Image.ReadPage(source).CopyTo(image!.WritePage(target));
            // Targets are disjoint from every old active address. Restore
            // the old generation after moving each modified page out of it.
            if (reuse) committed.Image.ReadPage(source).CopyTo(image!.WritePage(source));
        }
        var root = pages.Copy(1);
        foreach (var group in maps)
        {
            var map = pages.Copy(group.Key);
            foreach (int id in group) SetAddress(map, (id - 1027) % 1527, locations[id]);
            AdvancePage(map, group.Count());
            int physical = Reserve(occupied, ref next);
            Place(map, physical);
            locations.Add(group.Key, physical);
            SetAddress(root, group.Key - 2, physical);
        }
        AdvancePage(root);
        int rootAddress = Reserve(occupied, ref next);
        Place(root, rootAddress);
        var header = pages.Copy(0);
        WriteInt32LittleEndian(header.AsSpan(44), (Int(header, 44) & ~Mask) | rootAddress);
        AdvancePage(header);
        Place(header, 0);
        if (patches == null) return new FileVersion(image!, slots);
        static bool CatalogLeaf(byte[] page) => Int(page, 4) >> 20 == 4 && (Int(page, 16) & Mask) == 1027;
        if (header.AsSpan(76, 136).SequenceEqual(committed.Encoded(0).Slice(76, 136)) &&
            !pointOrder.Any(id => CatalogLeaf(pages[id]) ||
                committed.pages.TryGetValue(id, out var prior) && CatalogLeaf(prior)))
        {
            locations.Add(1, rootAddress);
            locations.Add(0, 0);
            moved = locations;
        }
        var result = origin!.Replace(slots, patches);
        if (length == Length) return result;
        // Only whole extents are appended. No bytes from a previously
        // shortened extent can become visible in the new free space.
        var expanded = result.Base.Fork();
        expanded.Grow(length);
        return new FileVersion(expanded, slots, result.Pages);
    }
}
