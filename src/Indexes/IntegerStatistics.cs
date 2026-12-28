using System.Data.SqlTypes;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    static int IntegerKeyValue(ReadOnlySpan<byte> key) => ReadInt32BigEndian(key[1..]) ^ int.MinValue;

    readonly record struct IntegerStep(int Key, int Frequency, int Interior = 0, int RangeRows = 0);
    const int MaxIntegerSteps = 200;

    // Retain both endpoints and space intermediate boundaries by row rank.
    // A group of duplicates always ends in the same bucket.
    static int BoundaryRank(int step, int count) =>
        (int)((long)step * (count - 1) / (MaxIntegerSteps - 1));

    // A unique index has no missing keys between two boundaries if the
    // distance between them equals the difference in their row ranks.
    // Coalesce adjacent dense ranges without another scan of the heap.
    static int CompactOrderedRanges(Span<IntegerStep> steps)
    {
        int used = 1;
        bool previousDense = false;
        for (int i = 1; i < steps.Length; i++)
        {
            var next = steps[i];
            var prior = steps[used - 1];
            bool dense = (long)next.Key - prior.Key == next.Interior + 1;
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

    void WriteIntegerStatistics(int descriptor, List<(int Pointer, byte[] Key)> entries, bool descending)
    {
        if (entries.Count == 0) return;
        // Histograms always run from low to high, including for DESC indexes.
        int Key(int i)
        {
            var key = entries[descending ? entries.Count - 1 - i : i].Key;
            return descending ? ~IntegerKeyValue(key) : IntegerKeyValue(key);
        }
        int nulls = 0;
        while (nulls < entries.Count && entries[descending ? entries.Count - 1 - nulls : nulls].Key.Length == 1) nulls++;
        Span<IntegerStep> steps = stackalloc IntegerStep[MaxIntegerSteps];
        int used = 0, distinct = 0;

        void FillByRank(Span<IntegerStep> output)
        {
            // The sorted entries are already available. Revisit them without
            // allocating a second copy or splitting a repeated key.
            int count = entries.Count - nulls;
            int target = 0, last = nulls, interior = 0;
            used = distinct = 0;
            for (int j = nulls; j < entries.Count;)
            {
                int begin = j, key = Key(j++);
                while (j < entries.Count && Key(j) == key) j++;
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
                while (target < MaxIntegerSteps && BoundaryRank(target, count) < j - nulls);
            }
        }

        for (int i = nulls; i < entries.Count;)
        {
            int value = Key(i), start = i++;
            while (i < entries.Count && Key(i) == value) i++;
            int frequency = i - start;
            distinct++;
            // CE folds consecutive pairs with the same frequency into a
            // range. Its first key remains an explicit boundary.
            if (used >= 2 && steps[used - 1].Interior == 0 && steps[used - 1].Frequency == frequency &&
                (long)steps[used - 2].Key + 2 == value && (long)steps[used - 1].Key + 1 == value)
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
        if (descending && distinct == entries.Count && distinct >= 1024 &&
            (long)Key(entries.Count - 1) - Key(0) + 1 == distinct)
            WriteIntegerStatistics(descriptor, Key(0), distinct, true);
        else StoreIntegerStatistics(descriptor, entries.Count, nulls, distinct, steps[..used]);
    }

    void WriteIntegerStatistics(int descriptor, int first, int count, bool descending)
    {
        Span<IntegerStep> steps = stackalloc IntegerStep[3];
        int used = 0;
        steps[used++] = new(first, 1);
        if (count > 2)
        {
            int lastPair = descending ? count - 1 : (count - 1) & ~1;
            steps[used++] = new(first + lastPair, 1, lastPair - 1, lastPair - 1);
        }
        if (!descending && count % 2 == 0) steps[used++] = new(first + (count - 1), 1);
        StoreIntegerStatistics(descriptor, count, 0, count, steps[..used]);
    }

    void StoreIntegerStatistics(int descriptor, int count, int nulls, int distinct, ReadOnlySpan<IntegerStep> steps)
    {
        const int header = 76, stepSize = 24;
        var row = catalog[descriptor];
        int offset = 93 + (Short(row, 81) & 32767);
        if (row.Length != offset + header) return;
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
        WriteSingleLittleEndian(stats[36..], sizeof(int));
        WriteInt32LittleEndian(stats[44..], count);
        WriteInt32LittleEndian(stats[48..], nulls);
        WriteInt32LittleEndian(stats[60..], steps.Length * stepSize);
        WriteSingleLittleEndian(stats[68..], sizeof(int));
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
            WriteInt32LittleEndian(step[20..], key);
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
