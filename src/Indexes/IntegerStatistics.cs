using System.Data.SqlTypes;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    static int IntegerKeyValue(ReadOnlySpan<byte> key) => ReadInt32BigEndian(key[1..]) ^ int.MinValue;

    // A dense run of distinct integers has a compact CE histogram. The
    // endpoints are explicit, with pairs of interior keys in the range.
    // Other distributions retain the ordinary empty statistics descriptor.
    void WriteIntegerStatistics(int descriptor, List<(int Pointer, byte[] Key)> entries)
    {
        int count = entries.Count;
        if (count == 0) return;
        int first = IntegerKeyValue(entries[0].Key);
        for (int i = 1; i < count; i++)
            if (IntegerKeyValue(entries[i].Key) != (long)first + i) return;

        WriteIntegerStatistics(descriptor, first, count);
    }

    void WriteIntegerStatistics(int descriptor, int first, int count)
    {
        int steps = count < 3 ? count : 2 + (count % 2 == 0 ? 1 : 0);
        const int header = 76, stepSize = 24;
        var row = catalog[descriptor];
        int offset = 93 + (Short(row, 81) & 32767);
        if (row.Length != offset + header) return;
        Array.Resize(ref row, row.Length + steps * stepSize);
        var stats = row.AsSpan(offset);
        WriteInt32LittleEndian(stats, stats.Length - 8);
        var time = new SqlDateTime(DateTime.Now);
        WriteInt32LittleEndian(stats[8..], time.TimeTicks);
        WriteInt32LittleEndian(stats[12..], time.DayTicks);
        WriteInt32LittleEndian(stats[16..], count);
        WriteInt32LittleEndian(stats[20..], count);
        WriteInt32LittleEndian(stats[24..], count);
        WriteInt16LittleEndian(stats[28..], (short)steps);
        WriteSingleLittleEndian(stats[36..], sizeof(int));
        if (count > 2) WriteSingleLittleEndian(stats[40..], 1f / count);
        WriteInt32LittleEndian(stats[44..], count);
        WriteInt32LittleEndian(stats[60..], steps * stepSize);
        WriteSingleLittleEndian(stats[68..], sizeof(int));
        WriteSingleLittleEndian(stats[72..], 1f / count);
        for (int i = 0; i < steps; i++)
        {
            var step = stats[(header + stepSize * i)..];
            int interior = i == 1 ? count - steps : 0;
            WriteSingleLittleEndian(step, interior);
            WriteSingleLittleEndian(step[4..], interior == 0 ? 0f : 1f);
            WriteSingleLittleEndian(step[8..], 1f);
            WriteInt32LittleEndian(step[20..], i == 0 ? first : first + (count - steps) + i);
        }
        for (int i = 83; i <= 91; i += 2)
            WriteUInt16LittleEndian(row.AsSpan(i), checked((ushort)(row.Length - 93)));
        catalog[descriptor] = row;
    }
}
