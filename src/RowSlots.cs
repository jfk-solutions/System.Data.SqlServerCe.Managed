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

internal sealed record FileVersion(byte[] Image, ImmutableDictionary<string, RowSlots> Slots)
{
    internal FileVersion(byte[] bytes) : this(bytes,
        ImmutableDictionary.Create<string, RowSlots>(StringComparer.OrdinalIgnoreCase)) { }
}

internal sealed partial class Sdf
{
    internal object Revision { get; private set; } = new();
    internal FileVersion Version => new(Image, slots);
    ImmutableDictionary<string, RowSlots> slots =
        ImmutableDictionary.Create<string, RowSlots>(StringComparer.OrdinalIgnoreCase);

    internal Sdf(FileVersion version, SqlCeConnectionStringBuilder options, Sdf? previous = null, bool writable = false) :
        this(version.Image, options, previous: previous, writable: writable) => slots = version.Slots;

    internal Sdf CopyForWrite(SqlCeConnectionStringBuilder options) =>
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
