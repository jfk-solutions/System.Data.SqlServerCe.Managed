using System.Collections.Immutable;

namespace System.Data.SqlServerCe;

// Heap writes repack records. Keep bookmarks independent of byte offsets and
// row ordinals for the lifetime of the shared file. Only a delete needs to
// materialize a map. Inserts occupy the implicit contiguous tail.
internal sealed class RowSlots(long[] prefix, long next, int generation)
{
    internal static readonly RowSlots Initial = new([], 0, 0);
    internal int Generation => generation;

    internal long Id(int index) => index < prefix.Length ? prefix[index] : next + index - prefix.Length;

    internal int Find(long id, int count)
    {
        long index = id < next ? Array.BinarySearch(prefix, id) : id - next + prefix.Length;
        return index >= 0 && index < count ? (int)index : -1;
    }

    internal RowSlots Without(int count, HashSet<int> removed)
    {
        var kept = new long[count - removed.Count];
        for (int i = 0, j = 0; i < count; i++)
            if (!removed.Contains(i)) kept[j++] = Id(i);
        return new(kept, Id(count), generation);
    }
}

// Keep at most one replacement per physical offset, independent of the
// number of commits. Readers may still hold earlier immutable versions.
internal sealed class FileVersion(byte[] original, ImmutableDictionary<string, RowSlots> slots,
    ImmutableDictionary<int, byte[]>? replacements = null)
{
    internal readonly ImmutableDictionary<string, RowSlots> Slots = slots;
    internal readonly byte[] Base = original;
    internal readonly ImmutableDictionary<int, byte[]> Pages = replacements ?? ImmutableDictionary<int, byte[]>.Empty;
    byte[]? materialized;

    internal byte[] Image
    {
        get
        {
            if (Pages.IsEmpty) return Base;
            if (Volatile.Read(ref materialized) is { } cached) return cached;
            var bytes = (byte[])Base.Clone();
            foreach (var (offset, page) in Pages) page.CopyTo(bytes, offset);
            return Interlocked.CompareExchange(ref materialized, bytes, null) ?? bytes;
        }
    }

    internal FileVersion Replace(ImmutableDictionary<string, RowSlots> bookmarks, Dictionary<int, byte[]> pages) =>
        Volatile.Read(ref materialized) is { } bytes
            ? new(bytes, bookmarks, pages.ToImmutableDictionary())
            : new(Base, bookmarks, Pages.SetItems(pages));

    internal FileVersion(byte[] bytes) : this(bytes,
        ImmutableDictionary.Create<string, RowSlots>(StringComparer.OrdinalIgnoreCase)) { }
}

internal sealed partial class Sdf
{
    internal object Revision { get; private set; } = new();
    readonly FileVersion? committed;
    FileVersion? origin;
    Dictionary<int, byte[]>? changes;
    internal FileVersion Version => committed ?? new(Image, slots);
    internal int Length => image.Length;
    ReadOnlySpan<byte> Encoded(int offset) =>
        committed != null && committed.Pages.TryGetValue(offset, out var page)
            ? page : image.AsSpan(offset, Size);

    // Clone validated metadata from this connection only. A transaction
    // snapshot can contain unencoded changes and must use the normal loader.
    Sdf(Sdf source)
    {
        origin = source.committed!;
        image = origin.Base;
        changes = new();
        slots = source.slots;
        cipher = source.cipher;
        pages = new SnapshotPages(true);
        offsets = new(source.offsets);
        foreach (int id in offsets.Keys)
            if (!pages.Reuse(id, source.pages)) throw new InvalidOperationException();
        foreach (var row in source.catalog) catalog.Add((byte[])row.Clone());
        catalogPointers.AddRange(source.catalogPointers);
    }

    ImmutableDictionary<string, RowSlots> slots =
        ImmutableDictionary.Create<string, RowSlots>(StringComparer.OrdinalIgnoreCase);

    internal Sdf(FileVersion version, SqlCeConnectionStringBuilder options, Sdf? previous = null, bool writable = false) :
        this(version.Base, options, previous: previous, writable: writable, version: writable ? null : version) => slots = version.Slots;

    internal Sdf CopyForWrite(SqlCeConnectionStringBuilder options) =>
        committed != null ? new Sdf(this) :
        new(new FileVersion((byte[])Image.Clone(), slots), options, this, writable: true)
        {
            statisticsSaved = new(statisticsSaved),
            pointOrder = new(pointOrder)
        };

    internal RowSlots Bookmarks(string name) => slots.GetValueOrDefault(name, RowSlots.Initial);

    internal void ForgetTable(string name) =>
        slots = slots.SetItem(name, new RowSlots([], 0, Bookmarks(name).Generation + 1));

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
