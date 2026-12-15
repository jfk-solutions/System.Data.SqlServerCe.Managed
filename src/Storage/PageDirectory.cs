namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Fork only from an immutable committed snapshot. Replacements shadow
    // existing entries without retaining a chain of older generations.
    // Structural changes detach to keep Dictionary ordering and slot reuse.
    sealed class PageDirectory<T> where T : struct
    {
        Dictionary<int, T> entries;
        Dictionary<int, T>? edits;

        internal PageDirectory() => entries = new();

        internal PageDirectory(PageDirectory<T> source)
        {
            if (source.Count < 256)
                entries = new(source.entries);
            else
            {
                entries = source.entries;
                edits = source.edits == null ? new() : new(source.edits);
            }
        }

        internal int Count => entries.Count;
        internal void Reserve(int capacity) => entries.EnsureCapacity(capacity);
        internal IEnumerable<int> Keys => entries.Keys;
        internal IEnumerable<T> Values
        {
            get
            {
                var changes = edits;
                foreach (var pair in entries)
                    yield return changes != null && changes.TryGetValue(pair.Key, out var value) ? value : pair.Value;
            }
        }

        internal bool ContainsKey(int id) => entries.ContainsKey(id);
        internal bool TryGetValue(int id, out T value) =>
            edits != null && edits.TryGetValue(id, out value) || entries.TryGetValue(id, out value);

        internal T this[int id]
        {
            get => edits != null && edits.TryGetValue(id, out var value) ? value : entries[id];
            set
            {
                if (edits != null && edits.Count < 256 && entries.ContainsKey(id))
                    edits[id] = value;
                else
                    Detach()[id] = value;
            }
        }

        internal void Add(int id, T value) => Detach().Add(id, value);
        internal bool Remove(int id, out T value) => Detach().Remove(id, out value);

        Dictionary<int, T> Detach()
        {
            if (edits == null) return entries;
            var copy = new Dictionary<int, T>(entries);
            foreach (var pair in edits) copy[pair.Key] = pair.Value;
            edits = null;
            return entries = copy;
        }
    }
}
