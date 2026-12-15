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
        foreach (int physical in pages.Addresses)
            bits[physical >> 5] |= 1U << (physical & 31);
    }

    static int ReserveAddress(ReadOnlySpan<uint> bits, ref int next)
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
            int kind = previous.pages.Describe(id)?.Kind ?? Int(page, 4) >> 20;
            if (Int(page, 4) != (kind << 20 | id))
                throw new InvalidDataException("Relocated page tag mismatch.");
            if (cipher != null && kind > 2) page = DecodePage(id, physical, kind);
            pages.Install(id, page, physical);
            if (activeAddresses != null)
            {
                // Relocation destinations are disjoint from old active pages
                // except for the header, which stays at address zero.
                if (previous.pages.TryPhysical(id, out int priorAddress))
                    activeAddresses[priorAddress >> 5] &= ~(1U << (priorAddress & 31));
                activeAddresses[physical >> 5] |= 1U << (physical & 31);
            }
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

    bool TouchesCatalog(Sdf committed)
    {
        foreach (int id in pointOrder)
            if (pages.Describe(id) == (4, 1027) || committed.pages.Describe(id) == (4, 1027))
                return true;
        return false;
    }

    // Include inactive space so a mixed transaction cannot discard changes
    // made by the regular writer. Every planned page must match exactly once.
    bool MatchesPointPlan(Sdf committed, bool sparse, int mapOffset, int[]? added)
    {
        var dirty = pointOrder.Count > 32 ? new HashSet<int>(pointOrder) : null;
        uint remaining = dirty == null ? uint.MaxValue >> (32 - pointOrder.Count) : 0;
        if (sparse)
        {
            foreach (var (offset, bytes) in changes!)
                if (offset != mapOffset && !origin!.MatchesPage(offset, bytes) && !Match(offset, bytes))
                    return false;
        }
        else
        {
            for (int offset = 0; offset < Length / Size; offset++)
            {
                var bytes = Image.ReadPage(offset);
                if (offset != mapOffset && !bytes.SequenceEqual(committed.Encoded(offset)) && !Match(offset, bytes))
                    return false;
            }
        }
        return remaining == 0 && dirty is not { Count: > 0 };

        bool Match(int offset, ReadOnlySpan<byte> bytes)
        {
            int id = Int(bytes, 4) & Mask;
            if (id < 1029) return false;
            if (dirty != null)
            {
                if (!dirty.Remove(id)) return false;
            }
            else
            {
                int index = pointOrder.IndexOf(id);
                if (index < 0 || (remaining & (1U << index)) == 0) return false;
                remaining &= ~(1U << index);
            }
            return (added?.Contains(id) == true || committed.pages.TryPhysical(id, out int old) && old == offset)
                && pages.TryPhysical(id, out int current) && current == offset;
        }
    }

    FileVersion PublicationVersion(Sdf committed, CommitMode mode, long capacity, bool consume,
        out Dictionary<int, int>? moved)
    {
        moved = null;
        if (pointOrder.Count == 0 || Length != committed.Length) return Version;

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
        // A new heap tail or index split may fill vacant map slots. Verify
        // the complete map so other allocation changes use the full writer.
        int mapOffset = -1;
        int[]? added = null;
        if (pages.Count != committed.pages.Count)
        {
            int delta = pages.Count - committed.pages.Count;
            if (delta < 1 || delta > pointOrder.Count) return Version;
            added = new int[delta];
            int found = 0;
            foreach (int id in pointOrder)
            {
                if (committed.pages.ContainsKey(id)) continue;
                if (found == delta || id < 1029) return Version;
                added[found++] = id;
            }
            if (found != delta) return Version;
            int mapId = 2 + (added[0] - 1027) / 1527;
            if (!committed.pages.TryPhysical(mapId, out mapOffset) || pages.Physical(mapId) != mapOffset) return Version;
            Span<byte> expected = stackalloc byte[Size];
            committed.pages[mapId].CopyTo(expected);
            foreach (int id in added)
            {
                if (id < 1029 || 2 + (id - 1027) / 1527 != mapId ||
                    !pages.TryPhysical(id, out int address) || (occupied[address >> 5] & (1U << (address & 31))) != 0 ||
                    Int(pages[id], 4) >> 20 is not (4 or 6)) return Version;
                int slot = (id - 1027) % 1527;
                if (Address(expected, slot) != 0) return Version;
                SetAddress(expected, slot, address);
            }
            WriteInt32LittleEndian(expected[4088..], Int(expected, 4088) + delta);
            WriteUInt32LittleEndian(expected, Checksum(expected));
            if (!expected.SequenceEqual(pages[mapId])) return Version;
        }
        // Store allocates a fresh encoded buffer on every write. Relocation
        // reads these buffers without modifying the pending transaction, so
        // even an explicit commit can retry from the same original addresses.
        bool sparse = origin != null && origin == committed.Version;
        if (!MatchesPointPlan(committed, sparse, mapOffset, added)) return Version;

        // Each newly touched secondary map goes to the front of the map
        // list. Revisiting a map changes its counter but keeps its position.
        scoped ReadOnlySpan<int> sequence = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(pointOrder);
        scoped Span<int> sorted = default;
        if (mode != CommitMode.Immediate)
        {
            sorted = sequence.Length <= 32 ? stackalloc int[sequence.Length] : new int[sequence.Length];
            sequence.CopyTo(sorted);
            sorted.Sort();
            sequence = sorted;
        }
        // A 20-bit page ID bounds the map directory. Store one-based
        // positions so an untouched slot is zero, even for the first map.
        const int maxMaps = (Mask - 1027) / 1527 + 1;
        Span<ushort> positions = stackalloc ushort[maxMaps];
        positions.Clear();
        int limit = Math.Min(sequence.Length, maxMaps);
        Span<(int Key, int Count)> maps = limit <= 32
            ? stackalloc (int, int)[limit] : new (int, int)[limit];
        int mapCount = 0;
        foreach (int id in sequence)
        {
            int slot = (id - 1027) / 1527;
            if (positions[slot] == 0)
            {
                maps[mapCount] = (slot + 2, 0);
                positions[slot] = (ushort)++mapCount;
            }
            maps[positions[slot] - 1].Count++;
        }
        int patchCount = sequence.Length + mapCount + 2;
        int required = committed.pages.Count + patchCount - 1;
        long length = Math.Max(Length, ((required + 15L) / 16) * 16 * Size);
        if (length > capacity) return Version;
        // Only a disposable autocommit statement can surrender its private
        // encoded image. A failed explicit commit must remain retryable.
        bool reuse = added == null && !sparse && consume && Length == length && Image != committed.Image;
        var patches = sparse && (length == Length || Length % PageImage.Extent == 0)
            ? new Dictionary<int, byte[]>(patchCount) : null;
        var image = patches != null ? null : reuse ? Image : committed.Image.Fork();
        image?.Grow(length);
        int next = 1;
        void Place(byte[] page, int physical)
        {
            WriteUInt32LittleEndian(page, Checksum(page));
            if (patches != null) patches.Add(physical, page);
            else page.CopyTo(image!.WritePage(physical));
        }

        var locations = new Dictionary<int, int>(patchCount);
        var mapPages = new byte[mapCount][];
        for (int i = 0; i < mapCount; i++) mapPages[i] = pages.Copy(maps[i].Key);
        foreach (int id in sequence)
        {
            int target = ReserveAddress(occupied, ref next);
            locations.Add(id, target);
            SetAddress(mapPages[positions[(id - 1027) / 1527] - 1], (id - 1027) % 1527, target);
            // Copy encoded bytes, preserving page encryption and checksum.
            int source = pages.Physical(id);
            if (patches != null) patches.Add(target, changes![source]);
            else Image.ReadPage(source).CopyTo(image!.WritePage(target));
            // Targets are disjoint from every old active address. Restore
            // the old generation after moving each modified page out of it.
            if (reuse) committed.Image.ReadPage(source).CopyTo(image!.WritePage(source));
        }
        var root = pages.Copy(1);
        for (int i = mapCount - 1; i >= 0; i--)
        {
            var group = maps[i];
            var map = mapPages[i];
            AdvancePage(map, group.Count);
            int physical = ReserveAddress(occupied, ref next);
            Place(map, physical);
            locations.Add(group.Key, physical);
            SetAddress(root, group.Key - 2, physical);
        }
        AdvancePage(root);
        int rootAddress = ReserveAddress(occupied, ref next);
        Place(root, rootAddress);
        var header = pages.Copy(0);
        WriteInt32LittleEndian(header.AsSpan(44), (Int(header, 44) & ~Mask) | rootAddress);
        AdvancePage(header);
        Place(header, 0);
        if (patches == null) return new FileVersion(image!, slots);
        if (header.AsSpan(76, 136).SequenceEqual(committed.Encoded(0).Slice(76, 136)) &&
            !TouchesCatalog(committed))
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
