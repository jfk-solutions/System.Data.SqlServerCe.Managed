using System.Data.SqlTypes;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    static int StatisticsKind(CeType code) => code switch
    {
        CeType.Int => 0, CeType.TinyInt => 1, CeType.SmallInt => 2,
        CeType.BigInt => 3, CeType.Bit => 4, CeType.Real => 5, CeType.Float => 6,
        CeType.NVarChar => 7, CeType.NChar => 8, CeType.UniqueIdentifier => 9,
        CeType.Money => 10, CeType.DateTime => 11, CeType.Numeric => 12,
        CeType.VarBinary => 15, CeType.Binary => 16,
        _ => throw new NotSupportedException($"Unsupported key type {code}.")
    };

    internal static bool FixedStatisticsType(CeType code) =>
        code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt or
            CeType.Bit or CeType.Real or CeType.Float or CeType.Money or CeType.DateTime or CeType.UniqueIdentifier or CeType.Numeric;

    static long IntegerKeyValue(ReadOnlySpan<byte> key, bool descending)
    {
        long value = key.Length switch
        {
            2 => key[1],
            3 => ReadInt16BigEndian(key[1..]) ^ short.MinValue,
            5 => ReadInt32BigEndian(key[1..]) ^ int.MinValue,
            9 => ReadInt64BigEndian(key[1..]) ^ long.MinValue,
            _ => throw new InvalidDataException("Invalid integer key width.")
        };
        if (!descending) return value;
        return key.Length == 2 ? value ^ byte.MaxValue : ~value;
    }

    readonly record struct HistogramStep(long Key, int Frequency, int Interior = 0, int RangeRows = 0);
    const int MaxHistogramSteps = 200;

    // Retain both endpoints and space intermediate boundaries by row rank.
    // A group of duplicates always ends in the same bucket.
    static int BoundaryRank(int step, int count) =>
        (int)((long)step * (count - 1) / (MaxHistogramSteps - 1));

    // CE stops folding consecutive keys when a unit increment can no
    // longer be represented exactly in the histogram's range calculation.
    static bool DenseInterval(long first, long last, int distance) =>
        first >= -(1L << 53) && last <= 1L << 53 && last - first == distance;

    // A unique index has no missing keys between two boundaries if the
    // distance between them equals the difference in their row ranks.
    // Coalesce adjacent dense ranges without another scan of the heap.
    static int CompactOrderedRanges(Span<HistogramStep> steps)
    {
        int used = 1;
        bool previousDense = false;
        for (int i = 1; i < steps.Length; i++)
        {
            var next = steps[i];
            var prior = steps[used - 1];
            bool dense = DenseInterval(prior.Key, next.Key, next.Interior + 1);
            if (previousDense && dense)
            {
                int interior = prior.Interior + 1 + next.Interior;
                steps[used - 1] = new(next.Key, 1, interior, interior);
            }
            else steps[used++] = next;
            previousDense = dense;
        }
        return used;
    }

    void WriteFixedStatistics(int descriptor, IndexKeys entries, bool descending, CeType type)
    {
        if (entries.Count == 0) return;
        bool fold = type is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt;
        // Histograms always run from low to high, including for DESC indexes.
        long Key(int i)
        {
            var key = entries.At(descending ? entries.Count - 1 - i : i);
            if (type == CeType.Bit)
                return (key[0] ^ (descending ? 255 : 0)) switch
                {
                    0x45 => 0, 0x65 => -1,
                    _ => throw new InvalidDataException("Invalid bit index key.")
                };
            // Restore the original bits from a signed, sortable key. Negative
            // floating-point keys invert the magnitude as well as the sign.
            long raw = IntegerKeyValue(key, descending);
            if (raw < 0 && type == CeType.Real) return ~raw ^ int.MinValue;
            if (raw < 0 && type == CeType.Float) return ~raw ^ long.MinValue;
            return raw;
        }
        // Wide keys need more than 64 bits for equality. Keep only the physical
        // ordinal in the step and copy the boundary before the leaf changes.
        long Group(ref int position)
        {
            if (type is CeType.UniqueIdentifier or CeType.Numeric)
            {
                int ordinal = descending ? entries.Count - 1 - position : position;
                Span<byte> boundary = stackalloc byte[type == CeType.Numeric ? 18 : 17];
                var first = entries.At(ordinal);
                if (first.Length != boundary.Length) throw new InvalidDataException("Invalid wide index key.");
                first.CopyTo(boundary);
                position++;
                while (position < entries.Count &&
                    boundary.SequenceEqual(entries.At(descending ? entries.Count - 1 - position : position)))
                    position++;
                return ordinal;
            }
            long value = Key(position++);
            while (position < entries.Count && Key(position) == value) position++;
            return value;
        }

        int nulls = 0;
        byte nullMarker = descending ? (byte)0xfa : (byte)5;
        while (nulls < entries.Count && entries.At(descending ? entries.Count - 1 - nulls : nulls)[0] == nullMarker) nulls++;
        Span<HistogramStep> steps = stackalloc HistogramStep[MaxHistogramSteps];
        int used = 0, distinct = 0;

        void FillByRank(Span<HistogramStep> output)
        {
            // The sorted entries are already available. Revisit them without
            // allocating a second copy or splitting a repeated key.
            int count = entries.Count - nulls;
            int target = 0, last = nulls, interior = 0;
            // Keep the rank sample as a fallback. Only a strictly uniform
            // progression can be compacted without losing a gap or duplicate.
            bool uniform = type == CeType.Int && nulls == 0 && count >= 2 * MaxHistogramSteps;
            long previous = 0, stride = 0;
            used = distinct = 0;
            for (int j = nulls; j < entries.Count;)
            {
                int begin = j;
                long key = Group(ref j);
                if (uniform)
                {
                    if (begin == 1) stride = key - previous;
                    uniform = j == begin + 1 && (begin == 0 || stride > 1 && key - previous == stride);
                    previous = key;
                }
                distinct++;
                if (j - nulls <= BoundaryRank(target, count))
                {
                    interior++;
                    continue;
                }
                output[used++] = new(key, j - begin, interior, begin - last);
                last = j;
                interior = 0;
                do { target++; }
                while (target < MaxHistogramSteps && BoundaryRank(target, count) < j - nulls);
            }
            if (type == CeType.BigInt && nulls == 0 && distinct == count && count < 2 * MaxHistogramSteps - 2 &&
                (double)output[0].Key == (double)output[used - 1].Key &&
                output[used - 1].Key - output[0].Key == count - 1)
                CompactTiedPairs(output, count, descending);
            if (uniform) used = CompactUniformRange(output, count, stride, descending);
        }

        for (int i = nulls; i < entries.Count;)
        {
            int start = i;
            long value = Group(ref i);
            int frequency = i - start;
            distinct++;
            // CE folds consecutive pairs with the same frequency into a
            // range. Its first key remains an explicit boundary.
            if (fold && used >= 2 && steps[used - 1].Interior == 0 && steps[used - 1].Frequency == frequency &&
                DenseInterval(steps[used - 2].Key, value, 2) && steps[used - 1].Key == value - 1)
            {
                var previous = steps[used - 2];
                if (previous.Interior > 0 && previous.Frequency == frequency)
                {
                    steps[used - 2] = new(value, frequency, previous.Interior + 2, previous.RangeRows + 2 * frequency);
                    used--;
                }
                else steps[used - 1] = new(value, frequency, 1, frequency);
            }
            else
            {
                if (used == steps.Length)
                {
                    FillByRank(steps);
                    break;
                }
                steps[used++] = new(value, frequency);
            }
        }
        if (fold && descending && distinct == entries.Count && distinct >= 1024 &&
            DenseInterval(Key(0), Key(entries.Count - 1), distinct - 1))
            WriteIntegerStatistics(descriptor, Key(0), distinct, true);
        else StoreFixedStatistics(descriptor, entries.Count, nulls, distinct, steps[..used], entries);
    }

    // When every consecutive bigint converts to the same double, all
    // adjacent pairs have equal cost. In the first compaction pass CE
    // alternates old pairs in binary heap order with newly appended pairs.
    // Once pairs have to merge again, the rank sampler remains the fallback.
    static void CompactTiedPairs(Span<HistogramStep> steps, int count, bool descending)
    {
        const int last = MaxHistogramSteps - 2;
        Span<bool> removed = stackalloc bool[2 * MaxHistogramSteps];
        removed.Clear();
        removed[1] = true;
        int remaining = (count - MaxHistogramSteps) / 2;

        // After the root is removed the final heap entry sinks down the
        // leftmost branch. Only disjoint pairs participate in this pass.
        void Visit(int rank, Span<bool> marks, bool leftmost)
        {
            if (remaining == 0 || rank >= last) return;
            marks[rank] = true;
            remaining--;
            if (leftmost && rank * 2 >= last && remaining > 0)
            {
                marks[last] = true;
                remaining--;
            }
            Visit(rank * 2, marks, leftmost);
            Visit(rank * 2 + 2, marks, false);
        }
        Visit(4, removed, true);
        Visit(6, removed, false);
        for (int i = MaxHistogramSteps; i <= count - 3; i += 2) removed[i] = true;

        long first = steps[0].Key;
        int used = 1, previous = 0;
        for (int i = 1; i < count; i++)
        {
            if (i < count - 1 && removed[descending ? count - 2 - i : i]) continue;
            int interior = i - previous - 1;
            steps[used++] = new(first + i, 1, interior, interior);
            previous = i;
        }
    }

    static int CompactUniformRange(Span<HistogramStep> steps, int count, long stride, bool descending)
    {
        // CE keeps a short tail at the end of the scan. The first sampled
        // group sizes observed on regular int indexes are four, six and eight.
        int group = count < 760 ? 4 : count < 864 ? 6 : 8;
        int offset = (group == 6 ? 0 : 1) + (descending ? 1 : 0);
        int tail = ((long)count + offset) % group == 0 ? 1 : 0;
        long first = steps[0].Key;
        if (descending)
        {
            if (tail != 0) steps[1] = new(first + stride, 1);
            int interior = count - tail - 2;
            steps[1 + tail] = new(first + stride * (count - 1), 1, interior, interior);
            return 2 + tail;
        }
        int end = count - 2 - tail;
        steps[1] = new(first + stride * end, 1, end - 1, end - 1);
        for (int i = 0; i <= tail; i++) steps[2 + i] = new(first + stride * (end + 1 + i), 1);
        return 3 + tail;
    }

    void WriteIntegerStatistics(int descriptor, long first, int count, bool descending)
    {
        Span<HistogramStep> steps = stackalloc HistogramStep[3];
        int used = 0;
        steps[used++] = new(first, 1);
        if (count > 2)
        {
            int lastPair = descending ? count - 1 : (count - 1) & ~1;
            steps[used++] = new(first + lastPair, 1, lastPair - 1, lastPair - 1);
        }
        if (!descending && count % 2 == 0) steps[used++] = new(first + (count - 1), 1);
        StoreFixedStatistics(descriptor, count, 0, count, steps[..used]);
    }

    void StoreFixedStatistics(int descriptor, int count, int nulls, int distinct, ReadOnlySpan<HistogramStep> steps, IndexKeys entries = default)
    {
        const int header = 76;
        var row = catalog[descriptor];
        int offset = 93 + (Short(row, 81) & 32767);
        if (row.Length != offset + header) return;
        int kind = Int(row, offset + 52);
        int width = kind switch
        {
            0 or 5 => 4, 1 => 1, 2 or 4 => 2, 3 or 6 or 10 or 11 => 8, 9 => 16, 12 => 19,
            _ => throw new InvalidDataException("Invalid fixed-width histogram kind.")
        };
        // Datetime stores two adjacent 32-bit fields. Values shorter
        // than four bytes leave zero padding at the end of each step.
        int stepSize = width switch { 16 or 19 => 40, 8 => 32, _ => 24 };
        int length = header + steps.Length * stepSize;
        Array.Resize(ref row, offset + length);
        var stats = row.AsSpan(offset);
        WriteInt32LittleEndian(stats, stats.Length - 8);
        var time = new SqlDateTime(DateTime.Now);
        WriteInt32LittleEndian(stats[8..], time.TimeTicks);
        WriteInt32LittleEndian(stats[12..], time.DayTicks);
        WriteInt32LittleEndian(stats[16..], count);
        WriteInt32LittleEndian(stats[20..], count);
        WriteInt32LittleEndian(stats[24..], count);
        WriteInt16LittleEndian(stats[28..], (short)steps.Length);
        WriteSingleLittleEndian(stats[36..], width);
        WriteInt32LittleEndian(stats[44..], count);
        WriteInt32LittleEndian(stats[48..], nulls);
        WriteInt32LittleEndian(stats[60..], steps.Length * stepSize);
        WriteSingleLittleEndian(stats[68..], width);
        WriteSingleLittleEndian(stats[72..], 1f / (distinct + (nulls == 0 ? 0 : 1)));
        int rangeRows = 0;
        for (int i = 0; i < steps.Length; i++)
        {
            var step = stats[(header + stepSize * i)..];
            var (key, frequency, interior, rows) = steps[i];
            rangeRows += rows;
            WriteSingleLittleEndian(step, rows);
            WriteSingleLittleEndian(step[4..], interior == 0 ? 0f : (float)rows / interior);
            WriteSingleLittleEndian(step[8..], frequency);
            switch (width)
            {
                case 1: step[20] = checked((byte)key); break;
                case 2: WriteInt16LittleEndian(step[20..], checked((short)key)); break;
                case 4: WriteInt32LittleEndian(step[20..], checked((int)key)); break;
                case 19:
                    var number = entries.At(checked((int)key));
                    var raw = step.Slice(20, 19);
                    stats.Slice(56, 2).CopyTo(raw);
                    raw[2] = (number[1] == 255) != (number[0] == 0xba) ? (byte)1 : (byte)0;
                    // Negative and descending keys each invert the magnitude.
                    for (int j = 0; j < 16; j++) raw[3 + j] = (byte)(number[17 - j] ^ (255 - number[1]));
                    break;
                case 16:
                    // Reverse the SQL sort permutation used by KeyPart.
                    var encoded = entries.At(checked((int)key));
                    var guid = step.Slice(20, 16);
                    encoded[13..17].CopyTo(guid);
                    encoded[11..13].CopyTo(guid[4..]);
                    encoded[9..11].CopyTo(guid[6..]);
                    encoded[7..9].CopyTo(guid[8..]);
                    encoded[1..7].CopyTo(guid[10..]);
                    if (encoded[0] == 0xba)
                        for (int j = 0; j < guid.Length; j++) guid[j] ^= 0xff;
                    break;
                case 8: WriteInt64LittleEndian(step[(kind == 11 ? 20 : 24)..], key); break;
            }
        }
        if (rangeRows != 0)
            WriteSingleLittleEndian(stats[40..], (float)rangeRows / (distinct - steps.Length) / count);

        if (length > 256)
        {
            var values = new LargeValues(this, pages[1027]);
            byte[] pointer = values.Write(stats[8..].ToArray());
            values.SaveDirectory();
            Array.Resize(ref row, offset + pointer.Length);
            pointer.CopyTo(row, offset);
        }
        for (int i = 83; i <= 91; i += 2)
            WriteUInt16LittleEndian(row.AsSpan(i), checked((ushort)(row.Length - 93)));
        catalog[descriptor] = row;
    }

    void ReleaseStatistics(byte[] row)
    {
        int start = 93 + (Short(row, 81) & 32767);
        int end = 93 + (Short(row, 83) & 32767);
        if (end - start < 16 || end > row.Length || Int(row, start) <= 248) return;
        var values = new LargeValues(this, pages[1027]);
        values.Release(row.AsSpan(start, end - start));
    }
}
