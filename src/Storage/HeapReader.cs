using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A forward reader holds its committed snapshot. Writers publish a new image,
    // so the current page and the remaining slot directory stay valid.
    internal sealed class HeapReader(Sdf db, Heap heap, int[] projection, int limit) : IDisposable
    {
        IEnumerator<ReadOnlyMemory<byte>> leaves = db.pages.ReadLeaves(heap.IndexOwner!.Value, new ExtentCache.Sequential()).GetEnumerator();
        readonly object[] values = new object[projection.Length];
        readonly int[] integers = new int[projection.Length];
        internal bool HasRows { get; } = limit > 0 && db.RowCount(heap) > 0;
        readonly int initialLimit = limit;
        int remaining = limit;
        int slot, count;
        internal int Pointer => (Int(leaves.Current.Span, 4) & Mask) << 12 | (slot - 1);
        RecordChain? chain;

        internal void Rewind()
        {
            leaves.Dispose();
            leaves = db.pages.ReadLeaves(heap.IndexOwner!.Value, new ExtentCache.Sequential()).GetEnumerator();
            remaining = initialLimit;
            slot = count = 0;
        }

        internal object[]? Read()
        {
            var row = NextRecord();
            if (row.IsEmpty) return null;
            heap.Project(row, projection, values, integers);
            remaining--;
            return values;
        }

        // Predicates and sorts can retain their input rows. Decode those
        // directly from the page into independent values before advancing.
        internal object[]? ReadDecoded(Heap.SnapshotProjection? projection)
        {
            while (ReadRecord() is { IsEmpty: false } row)
                if (heap.DecodeRange(row, projection) is { } decoded) return decoded;
            return null;
        }

        // Consume before advancing the scan, which can reuse the page buffer.
        internal ReadOnlySpan<byte> ReadRecord()
        {
            var row = NextRecord();
            if (!row.IsEmpty) remaining--;
            return row;
        }

        ReadOnlySpan<byte> NextRecord()
        {
            if (remaining <= 0) return default;
            while (true)
            {
                if (slot == count)
                {
                    if (!leaves.MoveNext()) return default;
                    count = SlotCount(leaves.Current.Span);
                    slot = 0;
                    if (count == 0) continue;
                }
                var page = leaves.Current.Span;
                int index = slot++;
                int entry = Int(page, Size - 4 * (index + 1));
                int flags = entry >>> 24;
                if ((flags & 1) != 0 || flags == 0) continue;
                if (flags != 2) throw new NotSupportedException("Unsupported record flags.");
                int start = 24 + (entry & 4095), length = (entry >> 12) & 4095;
                if (length < 4 || start + length > Size - count * 4)
                    throw new InvalidDataException("Invalid record bounds.");
                ReadOnlySpan<byte> row = page.Slice(start, length);
                if (ReadInt32LittleEndian(row) != 0)
                    row = (chain ??= new()).Assemble(db, heap.IndexOwner!.Value, row);
                if (row.Length >= 8 && ReadInt32LittleEndian(row[4..]) != heap.Columns.Length)
                    row = heap.ExpandOlderRow(row.ToArray());
                return row;
            }
        }

        public void Dispose() => leaves.Dispose();
    }
}
