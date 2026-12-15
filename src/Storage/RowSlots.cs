using System.Collections.Immutable;

namespace System.Data.SqlServerCe;

// A bookmark is the original insertion number. Each gap records the first
// surviving ordinal after a deleted range and the cumulative number missing.
// Keep a gap at the end too, so inserts never reuse a deleted bookmark.
internal sealed class RowSlots((int Ordinal, long Missing)[] gaps, int generation)
{
    internal static readonly RowSlots Initial = new([], 0);
    internal int Generation => generation;

    internal long Id(int index)
    {
        int lo = 0, hi = gaps.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (gaps[mid].Ordinal <= index) lo = mid + 1;
            else hi = mid;
        }
        return lo == 0 ? index : index + gaps[lo - 1].Missing;
    }

    internal int Find(long id, int count)
    {
        int lo = 0, hi = gaps.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            var gap = gaps[mid];
            if (gap.Ordinal + gap.Missing <= id) lo = mid + 1;
            else hi = mid;
        }
        long index = lo == 0 ? id : id - gaps[lo - 1].Missing;
        int end = lo == gaps.Length ? count : Math.Min(count, gaps[lo].Ordinal);
        return index >= 0 && index < end ? (int)index : -1;
    }

    internal RowSlots Without(int count, int index)
    {
        if ((uint)index >= count) throw new InvalidDataException("Invalid deleted row ordinal.");
        // The gaps immediately before and after the deleted row coalesce.
        // Earlier gaps are unchanged. Later survivors move back one ordinal.
        int first = 0;
        while (first < gaps.Length && gaps[first].Ordinal < index) first++;
        int next = first;
        while (next < gaps.Length && gaps[next].Ordinal <= index + 1) next++;
        var result = new (int Ordinal, long Missing)[gaps.Length - (next - first) + 1];
        gaps.AsSpan(0, first).CopyTo(result);
        result[first] = (index, next == 0 ? 1 : gaps[next - 1].Missing + 1);
        for (int i = first + 1; next < gaps.Length; i++, next++)
            result[i] = (gaps[next].Ordinal - 1, gaps[next].Missing + 1);
        return new(result, generation);
    }

    internal RowSlots Without(int count, HashSet<int> removed)
    {
        if (removed.Count == 0) return this;
        if (removed.Count == 1) return Without(count, removed.First());
        var result = new List<(int Ordinal, long Missing)>();
        int prior = 0, deleted = 0;
        void Record(int ordinal, long missing)
        {
            if (result.Count != 0 && result[^1].Ordinal == ordinal) result.RemoveAt(result.Count - 1);
            result.Add((ordinal, missing));
        }
        void CopyThrough(int index)
        {
            while (prior < gaps.Length && gaps[prior].Ordinal <= index)
            {
                var gap = gaps[prior++];
                Record(gap.Ordinal - deleted, gap.Missing + deleted);
            }
        }
        foreach (int index in removed.Order())
        {
            if ((uint)index >= count) throw new InvalidDataException("Invalid deleted row ordinal.");
            CopyThrough(index);
            long missing = prior == 0 ? 0 : gaps[prior - 1].Missing;
            Record(index - deleted, missing + deleted + 1);
            deleted++;
        }
        CopyThrough(count);
        return new(result.ToArray(), generation);
    }
}

// Keep at most one replacement per physical page, independent of the
// number of commits. Readers may still hold earlier immutable versions.
internal sealed class FileVersion(PageImage original, ImmutableDictionary<string, RowSlots> slots,
    ImmutableDictionary<int, byte[]>? replacements = null)
{
    internal readonly ImmutableDictionary<string, RowSlots> Slots = slots;
    internal readonly PageImage Base = original;
    internal readonly ImmutableDictionary<int, byte[]> Pages = replacements ?? ImmutableDictionary<int, byte[]>.Empty;
    PageImage? materialized;
    internal Sdf.SessionLayout? Layout;

    internal PageImage Image
    {
        get
        {
            if (Pages.IsEmpty) return Base;
            if (Volatile.Read(ref materialized) is { } cached) return cached;
            var bytes = Base.Fork();
            foreach (var (offset, page) in Pages) page.CopyTo(bytes.WritePage(offset));
            bytes.Seal();
            return Interlocked.CompareExchange(ref materialized, bytes, null) ?? bytes;
        }
    }

    internal bool MatchesPage(int physical, ReadOnlySpan<byte> expected) =>
        Pages.TryGetValue(physical, out var page)
            ? expected.SequenceEqual(page)
            : Base.MatchesPage(physical, expected);

    // Stage and verify the full image without cloning it for a handful of
    // replacements. Bound the number of I/O requests for denser versions.
    // Consume each segment before advancing. Publication reuses its buffers.
    internal IEnumerable<ReadOnlyMemory<byte>> Segments()
    {
        var scan = Base.Cache is { Active: true } cache ? new ExtentCache.Scan(cache) : null;
        if (Pages.Count is 0 or > 64 || Volatile.Read(ref materialized) != null)
        {
            foreach (var segment in Image.Segments(0, (int)(Base.Length / 4096), scan)) yield return segment;
            yield break;
        }
        int start = 0;
        foreach (var (offset, page) in Pages.OrderBy(pair => pair.Key))
        {
            foreach (var segment in Base.Segments(start, offset, scan)) yield return segment;
            yield return page;
            start = offset + 1;
        }
        foreach (var segment in Base.Segments(start, (int)(Base.Length / 4096), scan)) yield return segment;
    }

    internal FileVersion Replace(ImmutableDictionary<string, RowSlots> bookmarks, Dictionary<int, byte[]> pages) =>
        Volatile.Read(ref materialized) is { } bytes
            ? new(bytes, bookmarks, pages.ToImmutableDictionary())
            : new(Base, bookmarks, Pages.SetItems(pages));

    internal FileVersion(PageImage bytes) : this(bytes,
        ImmutableDictionary.Create<string, RowSlots>(StringComparer.OrdinalIgnoreCase)) { }
}

internal sealed partial class Sdf
{
    internal object Revision { get; private set; } = new();
    readonly FileVersion? committed;
    FileVersion? origin;
    Dictionary<int, byte[]>? changes;
    internal FileVersion Version => committed ?? new(Image, slots);
    internal long Length => image.Length;
    ReadOnlySpan<byte> Encoded(int offset) =>
        committed != null && committed.Pages.TryGetValue(offset, out var page)
            ? page : image.ReadPage(offset);

    // Retain the immutable directory, never a chain of statement snapshots.
    readonly SnapshotPages? cleanPages;

    Sdf(Sdf source)
    {
        origin = source.committed ?? source.origin!;
        image = origin.Base;
        changes = source.committed != null ? new() : new(source.changes!);
        slots = source.slots;
        cipher = source.cipher;
        cleanPages = source.committed != null ? source.pages : source.cleanPages!;
        var baseline = cleanPages;
        if (changes.Count != 0)
        {
            // Store always replaces encoded arrays. Borrow them through an
            // immutable directory so only pages touched again need detaching.
            baseline = new SnapshotPages(cleanPages, writable: false);
            foreach (var (physical, encoded) in changes)
            {
                var page = encoded;
                if (cipher != null)
                {
                    page = (byte[])encoded.Clone();
                    cipher.Page(encoded, page, false);
                }
                baseline.Install(Int(page, 4) & Mask, page, physical);
            }
        }
        pages = new SnapshotPages(baseline, writable: true);
        foreach (var row in source.catalog) catalog.Add((byte[])row.Clone());
        catalogPointers.AddRange(source.catalogPointers);
    }

    ImmutableDictionary<string, RowSlots> slots =
        ImmutableDictionary.Create<string, RowSlots>(StringComparer.OrdinalIgnoreCase);

    // A version owns exactly one immutable set of validated page addresses.
    // Keep transaction buffers, reader state and query bindings session-local.
    internal sealed class SessionLayout(Sdf source)
    {
        readonly SnapshotPages pages = source.pages;
        readonly uint[]? occupied = source.activeAddresses;
        readonly List<byte[]> catalog = source.catalog;
        readonly List<int> pointers = source.catalogPointers;

        internal Sdf Open(FileVersion version, SqlCeConnectionStringBuilder options) =>
            new(version, options, pages, catalog, pointers) { activeAddresses = occupied };
    }

    internal static Sdf OpenSession(FileVersion version, SqlCeConnectionStringBuilder options)
    {
        if (Volatile.Read(ref version.Layout) is { } layout) return layout.Open(version, options);
        var snapshot = new Sdf(version, options);
        Interlocked.CompareExchange(ref version.Layout, new SessionLayout(snapshot), null);
        return snapshot;
    }

    Sdf(FileVersion version, SqlCeConnectionStringBuilder options, SnapshotPages validated,
        List<byte[]> rows, List<int> pointers)
    {
        // Authenticate each session, including peers of an encrypted database.
        cipher = PageCipher.Open(validated[0], options);
        committed = version;
        image = version.Base;
        slots = version.Slots;
        pages = validated;
        catalog = rows;
        catalogPointers = pointers;
    }

    internal Sdf(FileVersion version, SqlCeConnectionStringBuilder options, Sdf? previous = null, bool writable = false) :
        this(version.Base, options, previous: previous, writable: writable, version: writable ? null : version) => slots = version.Slots;

    bool CanReplayPoints()
    {
        if (origin == null || pointOrder.Count == 0 || changes!.Count != pointOrder.Count) return false;
        foreach (int id in pointOrder)
        {
            // A changed allocation map, catalog or non-point write needs the loader.
            if (id < 1029 || !pages.TryPhysical(id, out int offset) ||
                !changes.TryGetValue(offset, out var bytes) || (Int(bytes, 4) & Mask) != id ||
                Int(bytes, 4) >> 20 is not (3 or 4 or 6)) return false;
            if (Int(bytes, 4) >> 20 == 4 && (Int(pages.Read(id), 16) & Mask) == 1027) return false;
        }
        return true;
    }

    internal Sdf CopyForWrite(SqlCeConnectionStringBuilder options)
    {
        if (committed != null) return new Sdf(this);
        if (CanReplayPoints())
            return new Sdf(this) { statisticsSaved = new(statisticsSaved), pointOrder = new(pointOrder) };
        // Keep earlier statements from leaving untracked dirty blocks in
        // every later fork of a large transaction.
        Image.Seal();
        return new Sdf(new FileVersion(Image.Fork(), slots), options, this, writable: true)
        {
            statisticsSaved = new(statisticsSaved),
            pointOrder = new(pointOrder)
        };
    }

    internal RowSlots Bookmarks(string name) => slots.GetValueOrDefault(name, RowSlots.Initial);

    internal void ForgetTable(string name) =>
        slots = slots.SetItem(name, new RowSlots([], Bookmarks(name).Generation + 1));

    internal void DeleteRows(Heap heap, HashSet<int> removed)
    {
        if (removed.Count == 0) return;
        RecordDeletes(heap, removed);
        string name = heap.Name!;
        slots = slots.SetItem(name, Bookmarks(name).Without(heap.Rows.Count, removed));
        int index = 0;
        heap.Rows.RemoveAll(_ => removed.Contains(index++));
    }
}
