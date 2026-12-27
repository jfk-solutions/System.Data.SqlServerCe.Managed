namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A correlated probe often revisits the same compressed leaf. Keep only
    // the compared prefix of each entry, scoped to this query and snapshot.
    sealed class EqualityLeaf(Sdf db, byte[] root)
    {
        byte[]? leaf;
        byte[] prefixes = [];
        int stride, count;

        void Load(byte[] page, int width)
        {
            leaf = page;
            count = Int(page, 24) & 4095;
            if (count > 677) throw new InvalidDataException("Invalid index count.");
            // A NULL component can be shorter than the probe. Preserve the
            // actual length to distinguish it from a zero-padded prefix.
            stride = width + 1;
            int capacity = stride * count;
            if (prefixes.Length < capacity) prefixes = new byte[capacity];
            Span<byte> key = stackalloc byte[Size];
            int length = 0;
            for (int i = 0; i < count; i++)
            {
                var (_, start, end, prefix) = IndexSlot(page, i, count, false);
                length = ExpandIndexKey(page, key, length, start, end, prefix);
                int n = Math.Min(width, length);
                prefixes[i * stride] = checked((byte)n);
                key[..n].CopyTo(prefixes.AsSpan(i * stride + 1));
            }
        }

        int Edge(ReadOnlySpan<byte> key, int lo, bool upper)
        {
            int hi = count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                int offset = mid * stride;
                int side = prefixes.AsSpan(offset + 1, prefixes[offset]).SequenceCompareTo(key);
                if (side < 0 || upper && side == 0) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        internal (byte[] Leaf, int Lower, int Upper)? Find(IndexCursor cursor)
        {
            var key = cursor.MatchKey;
            int lower = -1;
            if (leaf != null && stride == key.Length + 1)
            {
                lower = Edge(key, 0, false);
                // At a left boundary duplicates can start on the previous
                // page. Re-seek so a residual test sees every candidate.
                if (lower == 0 && Int(leaf, 24) >>> 12 != 0 ||
                    lower == count && Int(leaf, 20) >>> 12 != 0) lower = -1;
            }
            if (lower < 0)
            {
                Load(db.IndexLeaves(root, range: cursor, last: false).Single(), key.Length);
                lower = Edge(key, 0, false);
                if (lower == count && db.AdjacentLeaf(leaf!, previous: false) is { } next)
                {
                    Load(next, key.Length);
                    lower = Edge(key, 0, false);
                }
            }
            int upper = Edge(key, lower, true);
            return lower == upper ? null : (leaf!, lower, upper);
        }
    }
}
