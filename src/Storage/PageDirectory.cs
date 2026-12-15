namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Fork only from an immutable committed snapshot. Replacements shadow
    // existing entries without retaining a chain of older generations.
    // New keys follow the base entries. Removal detaches before slot reuse.
    sealed class PageDirectory<T> where T : struct
    {
        Dictionary<int, T> entries;
        Dictionary<int, T>? edits;
        List<int>? appended;

        internal PageDirectory() => entries = new();

        internal PageDirectory(PageDirectory<T> source)
        {
            if (source.Count < 256)
                entries = new(source.entries);
            else
            {
                entries = source.entries;
                edits = source.edits == null ? new() : new(source.edits);
                if (source.appended != null) appended = new(source.appended);
            }
        }

        internal int Count => entries.Count + (appended?.Count ?? 0);
        internal void Reserve(int capacity) => entries.EnsureCapacity(capacity);
        internal IEnumerable<int> Keys => appended == null ? entries.Keys : entries.Keys.Concat(appended);

        // Walk the base dictionary directly for prefix scans. Appended keys
        // follow all base pages, and replacements keep the original position.
        internal Dictionary<int, T>.Enumerator BasePages() => entries.GetEnumerator();
        internal ReadOnlySpan<int> ExtraKeys => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(appended);

        internal T Resolve(KeyValuePair<int, T> pair) =>
            edits != null && edits.TryGetValue(pair.Key, out var value) ? value : pair.Value;

        internal IEnumerable<T> Values
        {
            get
            {
                var changes = edits;
                var extra = appended;
                foreach (var pair in entries)
                    yield return changes != null && changes.TryGetValue(pair.Key, out var value) ? value : pair.Value;
                if (extra != null)
                    foreach (int id in extra) yield return changes![id];
            }
        }

        internal bool ContainsKey(int id) => entries.ContainsKey(id) || appended != null && edits!.ContainsKey(id);
        internal bool TryGetValue(int id, out T value) =>
            edits != null && edits.TryGetValue(id, out value) || entries.TryGetValue(id, out value);

        internal T this[int id]
        {
            get => edits != null && edits.TryGetValue(id, out var value) ? value : entries[id];
            set
            {
                if (edits == null || edits.Count >= 256)
                    Detach()[id] = value;
                else if (ContainsKey(id))
                    edits[id] = value;
                else
                    Add(id, value);
            }
        }

        internal void Add(int id, T value)
        {
            if (edits == null || edits.Count >= 256)
            {
                Detach().Add(id, value);
                return;
            }
            if (entries.ContainsKey(id)) throw new ArgumentException("Duplicate page ID.", nameof(id));
            edits.Add(id, value);
            (appended ??= []).Add(id);
        }

        internal bool Remove(int id, out T value) => Detach().Remove(id, out value);

        Dictionary<int, T> Detach()
        {
            if (edits == null) return entries;
            var copy = new Dictionary<int, T>(entries);
            foreach (var pair in edits) copy[pair.Key] = pair.Value;
            appended = null;
            edits = null;
            return entries = copy;
        }
    }
}
