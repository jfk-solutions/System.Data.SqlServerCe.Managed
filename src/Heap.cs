using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record Column(string Name, int Code, int Size, int Position, bool Nullable)
{
    internal bool Variable => Code is 31 or 63;
    internal Type Type => Code switch
    {
        1 => typeof(byte), 2 => typeof(short), 3 => typeof(int), 4 => typeof(long),
        5 => typeof(double), 6 => typeof(float), 31 => typeof(string),
        63 => typeof(byte[]), 101 => typeof(Guid),
        _ => throw new NotSupportedException($"Unsupported SQL CE type {Code}.")
    };

    internal object Decode(ReadOnlySpan<byte> data, bool compressed) => Code switch
    {
        1 => data[0], 2 => ReadInt16LittleEndian(data), 3 => ReadInt32LittleEndian(data),
        4 => ReadInt64LittleEndian(data), 5 => ReadDoubleLittleEndian(data),
        6 => ReadSingleLittleEndian(data), 63 => data.ToArray(), 101 => new Guid(data),
        31 => (compressed ? Encoding.Latin1 : Encoding.Unicode).GetString(data),
        _ => throw new NotSupportedException()
    };

    internal void Encode(Span<byte> data, object value)
    {
        switch (Code)
        {
            case 1: data[0] = (byte)value; break;
            case 2: WriteInt16LittleEndian(data, (short)value); break;
            case 3: WriteInt32LittleEndian(data, (int)value); break;
            case 4: WriteInt64LittleEndian(data, (long)value); break;
            case 5: WriteDoubleLittleEndian(data, (double)value); break;
            case 6: WriteSingleLittleEndian(data, (float)value); break;
            case 101: ((Guid)value).ToByteArray().CopyTo(data); break;
            default: throw new NotSupportedException();
        }
    }
}

internal sealed class Heap
{
    internal readonly Column[] Columns;
    internal readonly List<byte[]> Rows;
    internal readonly byte[]? Root;
    readonly int fixedStart, directory, payload;

    internal Heap(Column[] columns, List<byte[]> rows, byte[]? root)
    {
        Columns = columns;
        Rows = rows;
        Root = root;
        fixedStart = 8 + (columns.Length + 7) / 8;
        directory = fixedStart;
        int variables = 0;
        foreach (var c in columns)
        {
            _ = c.Type;
            if (c.Position != (c.Variable ? variables++ : directory - fixedStart))
                throw new NotSupportedException("Unsupported column layout.");
            if (!c.Variable) directory += c.Size;
        }
        payload = directory + 2 * variables;
    }

    internal int Index(string name)
    {
        int i = Array.FindIndex(Columns, c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 ? i : throw new IndexOutOfRangeException(name);
    }

    internal object[] Decode(byte[] row)
    {
        if (row.Length < payload || ReadInt32LittleEndian(row.AsSpan(4)) != Columns.Length)
            throw new InvalidDataException("Unexpected row layout.");
        var values = new object[Columns.Length];
        for (int i = 0; i < values.Length; i++)
        {
            var c = Columns[i];
            if ((row[8 + i / 8] & (1 << (i % 8))) != 0)
                values[i] = DBNull.Value;
            else if (!c.Variable)
                values[i] = c.Decode(row.AsSpan(fixedStart + c.Position, c.Size), false);
            else
            {
                int offset = directory + c.Position * 2;
                int entry = ReadUInt16LittleEndian(row.AsSpan(offset));
                int start = payload + (entry & 32767);
                int end = offset + 2 == payload ? row.Length :
                    payload + (ReadUInt16LittleEndian(row.AsSpan(offset + 2)) & 32767);
                values[i] = c.Decode(row.AsSpan(start, end - start), entry >= 32768);
            }
        }
        return values;
    }

    internal byte[] Encode(object[] values)
    {
        var row = new byte[payload + Math.Min(32767, Columns.Where(c => c.Variable).Sum(c => c.Size))];
        WriteInt32LittleEndian(row.AsSpan(4), Columns.Length);
        row.AsSpan(8, fixedStart - 8).Fill(255);
        int end = payload;
        for (int i = 0; i < values.Length; i++)
        {
            var c = Columns[i];
            object value = values[i];
            if (c.Variable)
                WriteUInt16LittleEndian(row.AsSpan(directory + c.Position * 2), (ushort)(end - payload));
            if (value is DBNull)
            {
                if (!c.Nullable) throw new NoNullAllowedException(c.Name);
                continue;
            }
            row[8 + i / 8] &= (byte)~(1 << (i % 8));
            if (!c.Variable)
                c.Encode(row.AsSpan(fixedStart + c.Position, c.Size), value);
            else
            {
                byte[] bytes = value is string s ? Encoding.Unicode.GetBytes(s) : (byte[])value;
                if (bytes.Length > c.Size) throw new ArgumentException($"Value too long for {c.Name}.");
                if (end + bytes.Length > row.Length) throw new NotSupportedException("Row requires overflow storage.");
                bytes.CopyTo(row, end);
                end += bytes.Length;
            }
        }
        return row[..end];
    }
}
