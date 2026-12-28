using System.Data.SqlTypes;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    static int IntegerKeyValue(ReadOnlySpan<byte> key) => ReadInt32BigEndian(key[1..]) ^ int.MinValue;

    readonly record struct IntegerStep(int Key, int Frequency, int Interior = 0);
    const int MaxIntegerSteps = 200;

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
                    steps[used - 2] = new(value, frequency, previous.Interior + 2);
                    used--;
                }
                else steps[used - 1] = new(value, frequency, 1);
            }
            else
            {
                // Keep the empty descriptor when a sampled histogram is required.
                if (used == steps.Length) return;
                steps[used++] = new(value, frequency);
            }
        }
        StoreIntegerStatistics(descriptor, entries.Count, nulls, distinct, steps[..used]);
    }

    void WriteIntegerStatistics(int descriptor, int first, int count)
    {
        Span<IntegerStep> steps = stackalloc IntegerStep[3];
        int used = 0;
        steps[used++] = new(first, 1);
        if (count > 2)
        {
            int lastPair = (count - 1) & ~1;
            steps[used++] = new(first + lastPair, 1, lastPair - 1);
        }
        if (count % 2 == 0) steps[used++] = new(first + (count - 1), 1);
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
            var (key, frequency, interior) = steps[i];
            rangeRows += interior * frequency;
            WriteSingleLittleEndian(step, interior * frequency);
            WriteSingleLittleEndian(step[4..], interior == 0 ? 0f : frequency);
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
