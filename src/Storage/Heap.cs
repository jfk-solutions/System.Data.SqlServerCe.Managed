using System.Data.SqlTypes;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

// The native SQL type at catalog offset 45 distinguishes types sharing a storage code.
internal enum CeType
{
    TinyInt = 0, SmallInt = 1, Int = 3, BigInt = 5, NChar = 7, NVarChar = 8,
    NText = 9, Binary = 10, VarBinary = 11, Image = 12, DateTime = 13, UniqueIdentifier = 14, Bit = 15,
    Real = 16, Float = 17, Money = 18, Numeric = 19, RowVersion = 20
}

internal sealed record Column(string Name, CeType Code, int Size, int Position, bool Nullable,
    byte Precision = 0, byte Scale = 0, Identity? Identity = null, string? Default = null, bool SystemColumn = false, bool RowGuid = false, TextSort Collation = TextSort.Fallback)
{
    internal bool Long => Code is CeType.Image or CeType.NText;
    internal bool Variable => Long || Code is CeType.NVarChar or CeType.VarBinary;
    internal bool Bit => Code == CeType.Bit;
    internal Type Type => Code switch
    {
        CeType.TinyInt => typeof(byte), CeType.SmallInt => typeof(short),
        CeType.Int => typeof(int), CeType.BigInt => typeof(long),
        CeType.Float => typeof(double), CeType.Real => typeof(float),
        CeType.NChar or CeType.NVarChar or CeType.NText => typeof(string),
        CeType.RowVersion or CeType.Binary or CeType.VarBinary or CeType.Image => typeof(byte[]),
        CeType.UniqueIdentifier => typeof(Guid), CeType.Bit => typeof(bool),
        CeType.Money or CeType.Numeric => typeof(decimal), CeType.DateTime => typeof(DateTime),
        _ => throw new NotSupportedException($"Unsupported SQL CE type {Code}.")
    };

    // A materialized result may contain values beyond the CLR decimal range.
    // Keep its public field type separate from its internal storage type.
    internal bool WideNumeric => Code == CeType.Numeric && Precision > 28;
    // DataTable's typed floating-point storage returns +0 for either sign of
    // zero. Keep the original boxed bits and expose Type through the reader.
    // Numeric expressions can carry row-specific precision in SqlDecimal.
    internal Type ResultType => Code is CeType.Numeric or CeType.Real or CeType.Float ? typeof(object) : Type;

    internal static SqlDecimal ReadNumeric(ReadOnlySpan<byte> data) =>
        new(data[0], data[1], data[2] == 1, ReadInt32LittleEndian(data[3..]),
            ReadInt32LittleEndian(data[7..]), ReadInt32LittleEndian(data[11..]), ReadInt32LittleEndian(data[15..]));

    internal object Decode(ReadOnlySpan<byte> data, bool compressed) => Code switch
    {
        CeType.TinyInt => data[0], CeType.SmallInt => ReadInt16LittleEndian(data),
        CeType.Int => ReadInt32LittleEndian(data), CeType.BigInt => ReadInt64LittleEndian(data),
        CeType.Float => ReadDoubleLittleEndian(data), CeType.Real => ReadSingleLittleEndian(data),
        CeType.RowVersion or CeType.Binary or CeType.VarBinary => data.ToArray(), CeType.UniqueIdentifier => new Guid(data),
        CeType.NChar or CeType.NVarChar => (compressed ? Encoding.Latin1 : Encoding.Unicode).GetString(data),
        CeType.Money => ReadInt64LittleEndian(data) / 10000m,
        CeType.DateTime => new SqlDateTime(ReadInt32LittleEndian(data[4..]), ReadInt32LittleEndian(data)).Value,
        CeType.Numeric => WideNumeric ? (object)ReadNumeric(data) : ReadNumeric(data).Value,
        _ => throw new NotSupportedException()
    };

    internal void Encode(Span<byte> data, object value)
    {
        switch (Code)
        {
            case CeType.TinyInt: data[0] = (byte)value; break;
            case CeType.SmallInt: WriteInt16LittleEndian(data, (short)value); break;
            case CeType.Int: WriteInt32LittleEndian(data, (int)value); break;
            case CeType.BigInt: WriteInt64LittleEndian(data, (long)value); break;
            case CeType.Float: WriteDoubleLittleEndian(data, (double)value); break;
            case CeType.Real: WriteSingleLittleEndian(data, (float)value); break;
            case CeType.UniqueIdentifier: ((Guid)value).TryWriteBytes(data); break;
            case CeType.RowVersion:
            case CeType.Binary: ((byte[])value).CopyTo(data); break;
            case CeType.NChar: Encoding.Unicode.GetBytes(((string)value).PadRight(Size / 2), data); break;
            case CeType.Money:
                WriteInt64LittleEndian(data, (long)decimal.Round((decimal)value * 10000m, MidpointRounding.AwayFromZero));
                break;
            case CeType.DateTime:
                var date = new SqlDateTime((DateTime)value);
                WriteInt32LittleEndian(data, date.TimeTicks);
                WriteInt32LittleEndian(data[4..], date.DayTicks);
                break;
            case CeType.Numeric:
                var input = value is SqlDecimal sql ? sql : new SqlDecimal((decimal)value);
                var number = SqlDecimal.ConvertToPrecScale(input, Precision, Scale);
                data[0] = Precision;
                data[1] = Scale;
                data[2] = number.IsPositive ? (byte)1 : (byte)0;
                number.BinData.CopyTo(data[3..]);
                break;
            default: throw new NotSupportedException();
        }
    }
}

internal sealed class Heap
{
    internal Sdf.LargeValues? LongValues { get; init; }
    internal string? Name { get; init; }
    internal int? StatisticsOwner { get; init; }
    internal int? IndexOwner { get; private set; }
    internal TableIndex[] Indexes { get; set; } = [];
    internal readonly Column[] Columns;
    internal readonly int RowVersionOrdinal;
    List<byte[]> rows;
    PackedRows? packed;
    internal bool HasPackedRows => packed != null;

    int deferredCount;
    Func<List<byte[]>>? loadPrefix;
    internal int RowCount => deferredCount + rows.Count + (packed?.Count ?? 0);

    // Keep the original rows on disk while staging a short append. A scan
    // or a full rewrite needs them in front of both staged row buffers.
    internal void LoadBatchRows(List<byte[]> records)
    {
        IndexOwner = null;
        rows = records;
        ExpandOlderRows();
    }

    internal void DeferPrefix(int count, Func<List<byte[]>> load)
    {
        IndexOwner = null;
        deferredCount = count;
        loadPrefix = load;
    }

    void LoadPrefix()
    {
        if (loadPrefix == null) return;
        var prefix = loadPrefix();
        if (prefix.Count != deferredCount) throw new InvalidDataException("Table row count mismatch.");
        for (int i = 0; i < prefix.Count; i++) prefix[i] = ExpandOlderRow(prefix[i]);
        prefix.AddRange(rows);
        rows = prefix;
        deferredCount = 0;
        loadPrefix = null;
    }

    internal ReadOnlySpan<byte[]> AppendedRows(int originalCount) =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rows)[(originalCount - deferredCount)..];

    // General readers and mutators require individual arrays. Only expand
    // the packed suffix if such a consumer actually asks for the list.
    internal List<byte[]> Rows
    {
        get
        {
            LoadPrefix();
            if (packed == null) return rows;
            rows.EnsureCapacity(RowCount);
            var cursor = new PackedRows.Cursor(packed);
            for (int i = 0; i < packed.Count; i++) rows.Add(cursor.Next().ToArray());
            packed = null;
            return rows;
        }
    }

    internal void AppendBatchRow(byte[] record, int originalCount)
    {
        // Keep short batches eligible for local append. Larger batches
        // exceed the slot count of any one CE page and use Save instead.
        if (deferredCount + rows.Count - originalCount < 2048 || LongValues != null) rows.Add(record);
        else (packed ??= new(record.AsSpan(0, bitStart).ToArray())).Add(record);
    }

    // Retain only the appended suffix for a concurrent commit. A savepoint
    // flushes the batch, so later appends always use a different heap.
    AppendEdit? appended;

    internal void RecordInsert(List<IRowEdit> edits, byte[] row)
    {
        if (appended == null || (appended.Suffix != null && appended.Suffix != packed))
        {
            appended = new AppendEdit(Name!);
            edits.Add(appended);
        }
        if (packed == null) appended.Rows.Add(row);
        else appended.Suffix = packed;
    }

    sealed class AppendEdit(string table) : IRowEdit
    {
        internal readonly List<byte[]> Rows = [];
        internal PackedRows? Suffix;

        public void Replay(Sdf db)
        {
            var target = db.InsertTable(table);
            foreach (var row in Rows) db.StageInsert(target, row);
            if (Suffix == null) return;
            var cursor = new PackedRows.Cursor(Suffix);
            for (int i = 0; i < Suffix.Count; i++) db.StageInsert(target, cursor.Next().ToArray());
        }
    }

    internal RowReader ReadRows()
    {
        LoadPrefix();
        return new(this);
    }

    internal ref struct RowReader(Heap heap)
    {
        int position;
        PackedRows.Cursor suffix = new(heap.packed);
        internal ReadOnlySpan<byte> Next() => position < heap.rows.Count ? heap.rows[position++] : suffix.Next();
    }

    // Private to a pending transaction. No record crosses a 64 KiB block.
    // Small rows often share the whole header and NULL mask. The high bit
    // of the length marks those rows, leaving complete rows for other masks
    // and large values where reconstruction would cost more than it saves.
    sealed class PackedRows(byte[] prefix)
    {
        readonly byte[] header = prefix;
        const int SharedHeader = 0x8000;
        const int MaxSharedRow = 512;
        readonly List<byte[]> blocks = [];
        int used;
        byte[]? temporary;

        // Only the synchronous SQL batch append borrows this buffer. Add
        // copies the bytes before the next execution can overwrite them.
        internal byte[] Prepare(ReadOnlySpan<byte> row)
        {
            if (temporary == null || temporary.Length != row.Length)
                temporary = new byte[row.Length];
            row.CopyTo(temporary);
            return temporary;
        }

        internal int Count { get; private set; }

        internal void Add(byte[] row)
        {
            bool shared = row.Length <= MaxSharedRow && row.AsSpan().StartsWith(header);
            var body = row.AsSpan(shared ? header.Length : 0);
            if (blocks.Count == 0 || used + 2 + body.Length > PageImage.Extent)
            {
                blocks.Add(new byte[PageImage.Extent]);
                used = 0;
            }
            var destination = blocks[^1].AsSpan(used);
            WriteUInt16LittleEndian(destination, checked((ushort)(row.Length | (shared ? SharedHeader : 0))));
            body.CopyTo(destination[2..]);
            used += body.Length + 2;
            Count++;
        }

        internal struct Cursor(PackedRows? source)
        {
            int block, offset;
            byte[]? scratch;

            // Readers consume the current span before asking for the next row.
            internal ReadOnlySpan<byte> Next()
            {
                var bytes = source!.blocks[block];
                // Unused space at the end of a block is zero-filled.
                if (offset + 2 > bytes.Length || ReadUInt16LittleEndian(bytes.AsSpan(offset)) == 0)
                {
                    bytes = source.blocks[++block];
                    offset = 0;
                }
                int length = ReadUInt16LittleEndian(bytes.AsSpan(offset));
                offset += 2;
                if ((length & SharedHeader) == 0)
                {
                    offset += length;
                    return bytes.AsSpan(offset - length, length);
                }
                length &= ~SharedHeader;
                if (scratch == null)
                {
                    scratch = new byte[MaxSharedRow];
                    source.header.CopyTo(scratch, 0);
                }
                int remaining = length - source.header.Length;
                bytes.AsSpan(offset, remaining).CopyTo(scratch.AsSpan(source.header.Length));
                offset += remaining;
                return scratch.AsSpan(0, length);
            }
        }
    }
    internal readonly byte[]? Root;
    readonly int bitStart, fixedStart, directory, payload, encodeCapacity;
    readonly int[]? storageOrder;

    // ALTER COLUMN moves a converted field to the end of its section.
    // The logical ordinal still selects its NULL bit and public value.
    internal static void Layout(Column[] columns, int moved = -1)
    {
        int bits = 0, variables = 0, bytes = 0;
        foreach (int i in Enumerable.Range(0, columns.Length).OrderBy(i => i == moved ? int.MaxValue : columns[i].Position))
        {
            var c = columns[i];
            columns[i] = c with { Position = c.Bit ? bits++ : c.Variable ? variables++ : bytes };
            if (!c.Bit && !c.Variable) bytes += c.Size;
        }
    }

    internal Heap(Column[] columns, List<byte[]> rows, byte[]? root, int? indexOwner = null)
    {
        IndexOwner = indexOwner;
        Columns = columns;
        RowVersionOrdinal = Array.FindIndex(columns, c => c.Code == CeType.RowVersion);
        this.rows = rows;
        Root = root;
        bitStart = 8 + (columns.Length + 7) / 8;
        fixedStart = bitStart + (columns.Count(c => c.Bit) + 7) / 8;
        for (;;)
        {
            int variables = 0, bits = 0, bytes = 0, variableBytes = 0;
            bool valid = true;
            for (int j = 0; j < columns.Length; j++)
            {
                var c = columns[storageOrder == null ? j : storageOrder[j]];
                _ = c.Type;
                if (c.Position != (c.Bit ? bits++ : c.Variable ? variables++ : bytes)) { valid = false; break; }
                if (c.Variable) variableBytes += c.Long ? 256 : c.Size;
                else if (!c.Bit) bytes += c.Size;
            }
            if (valid)
            {
                directory = fixedStart + bytes;
                payload = directory + 2 * variables;
                encodeCapacity = Math.Max(payload, Math.Min(8068, payload + variableBytes));
                break;
            }
            if (storageOrder != null) throw new NotSupportedException("Unsupported column layout.");
            storageOrder = Enumerable.Range(0, columns.Length).OrderBy(i => columns[i].Position).ToArray();
        }
    }

    // CE can append nullable fields (including tracking columns) without
    // rewriting older records. Their two bitmaps and variable directory still
    // describe the original prefix, even when a later field was indexed.
    Dictionary<int, Heap>? layouts;

    internal void ExpandOlderRows()
    {
        for (int i = 0; i < Rows.Count; i++) Rows[i] = ExpandOlderRow(Rows[i]);
    }

    internal byte[] ExpandOlderRow(byte[] row)
    {
        if (row.Length < 8) return row;
        int count = ReadInt32LittleEndian(row.AsSpan(4));
        if (count <= 0 || count >= Columns.Length) return row;
        layouts ??= new();
        if (!layouts.TryGetValue(count, out var source))
        {
            if (Columns.Skip(count).Any(c => !c.Nullable || c.Default != null || c.RowGuid))
                return row;
            source = new Heap(Columns[..count], [], null);
            layouts.Add(count, source);
        }
        return Expand(source, row);
    }

    // The eight-byte record header precedes the 8,060-byte row budget.
    static void CheckLength(int length)
    {
        if (length > 8068)
            throw new SqlCeException(new SqlCeError(25027, -2147467259,
                "The table definition or the row size exceeds the maximum row size of 8060 bytes.", ["", "", ""]));
    }

    internal static void ValidateLayout(List<Column> columns)
    {
        if (columns.Where(c => c.RowGuid).Skip(1).FirstOrDefault() is { } duplicate)
            throw new SqlCeException(new SqlCeError(25064, -2147467259,
                $"Another column of same special column type found. [ Object name = {duplicate.Name} ]",
                [duplicate.Name, "", ""]));
        if (columns.Count > 1024) throw new NotSupportedException("Too many columns.");
        int length = 8 + (columns.Count + 7) / 8 + (columns.Count(c => c.Bit) + 7) / 8;
        CheckLength(length + columns.Sum(c => c.Bit ? 0 : c.Variable ? 2 : c.Size));
    }

    internal int Index(string name)
    {
        int i = Array.FindIndex(Columns, c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 ? i : throw new IndexOutOfRangeException(name);
    }

    ReadOnlySpan<byte> VariableData(ReadOnlySpan<byte> row, Column c, out bool compressed)
    {
        if (row.Length < payload) throw new InvalidDataException("Missing variable column directory.");
        int offset = directory + c.Position * 2;
        int entry = ReadUInt16LittleEndian(row.Slice(offset));
        int start = payload + (entry & 32767);
        int end = offset + 2 == payload ? row.Length :
            payload + (ReadUInt16LittleEndian(row.Slice(offset + 2)) & 32767);
        if (start > end || end > row.Length) throw new InvalidDataException("Invalid variable column bounds.");
        compressed = entry >= 32768;
        return row.Slice(start, end - start);
    }

    internal HashSet<int> ReferencedPages()
    {
        var ids = new HashSet<int>();
        foreach (var row in Rows)
            for (int i = 0; i < Columns.Length; i++)
                if (Columns[i].Long && (row[8 + i / 8] & (1 << (i % 8))) == 0)
                    LongValues!.Read(VariableData(row, Columns[i], out _), ids);
        return ids;
    }

    internal void CheckLayout(ReadOnlySpan<byte> row)
    {
        if (row.Length < directory || ReadInt32LittleEndian(row.Slice(4)) != Columns.Length)
            throw new InvalidDataException("Unexpected row layout.");
    }

    internal long IntegerKey(ReadOnlySpan<byte> row, int ordinal) =>
        NullableIntegerKey(row, ordinal) ?? throw new InvalidDataException("Null in a required integer key.");

    internal long? NullableIntegerKey(ReadOnlySpan<byte> row, int ordinal)
    {
        CheckLayout(row);
        if ((row[8 + ordinal / 8] & (1 << (ordinal % 8))) != 0)
            return null;
        var column = Columns[ordinal];
        var bytes = row.Slice(fixedStart + column.Position, column.Size);
        return column.Code == CeType.Int ? ReadInt32LittleEndian(bytes) : ReadInt64LittleEndian(bytes);
    }

    internal object DecodeColumn(byte[] row, int ordinal)
    {
        CheckLayout(row);
        return ReadColumn(row, ordinal);
    }

    object ReadColumn(ReadOnlySpan<byte> row, int i, bool deferLong = false)
    {
        var c = Columns[i];
        if ((row[8 + i / 8] & (1 << (i % 8))) != 0) return DBNull.Value;
        if (c.Bit) return (row[bitStart + c.Position / 8] & (1 << (c.Position % 8))) != 0;
        if (!c.Variable) return c.Decode(row.Slice(fixedStart + c.Position, c.Size), false);
        var data = VariableData(row, c, out bool compressed);
        if (!c.Long) return c.Decode(data, compressed);
        if (deferLong) return LongValues!.Project(data, c.Code != CeType.Image);
        byte[] bytes = LongValues!.Read(data);
        return c.Code == CeType.Image ? bytes : Encoding.Unicode.GetString(bytes);
    }

    internal void Project(ReadOnlySpan<byte> row, int[] projection, object[] values, int[] integers)
    {
        CheckLayout(row);
        for (int i = 0; i < projection.Length; i++)
        {
            int ordinal = projection[i];
            var column = Columns[ordinal];
            if (column.Code != CeType.Int)
            {
                values[i] = ReadStorageColumn(row, ordinal, deferLong: true);
                continue;
            }
            if ((row[8 + ordinal / 8] & (1 << (ordinal % 8))) != 0)
            {
                values[i] = DBNull.Value;
                continue;
            }
            // An int[] is never a CE field value. The reader boxes a copy only
            // when the caller requests an object instead of using GetInt32.
            integers[i] = ReadInt32LittleEndian(row.Slice(fixedStart + column.Position, column.Size));
            values[i] = integers;
        }
    }

    internal object[] Decode(byte[] row) => Decode(row, false);

    // Used only by the mutation scan. Unreferenced non-null long columns
    // keep their descriptors until an assignment supplies a replacement.
    static readonly object UnreadLongValue = new();

    internal object[] DecodeForChange(byte[] row, bool[]? required)
    {
        if (required == null) return Decode(row);
        CheckLayout(row);
        var values = new object[Columns.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = Columns[i].Long && !required[i] && (row[8 + i / 8] & (1 << (i % 8))) == 0
                ? UnreadLongValue : ReadColumn(row, i);
        return values;
    }

    // Keep all four magnitude words during storage operations. Converting
    // through System.Decimal would overflow for some valid CE numerics.
    internal object[] DecodeStorage(byte[] row, bool deferLong = false) => Decode(row, true, deferLong);

    // Keep source ordinals for composite indexes and foreign keys. A key
    // check must use the encoded column values but need not fetch other LOBs.
    internal bool IndexKeyChanged(byte[] before, byte[] after)
    {
        if (Indexes.Length == 0) return false;
        CheckLayout(before);
        CheckLayout(after);
        foreach (var index in Indexes)
        foreach (var part in index.Parts)
        {
            int i = part.Ordinal;
            var old = ReadStorageColumn(before, i);
            var current = ReadStorageColumn(after, i);
            if (Equals(old, current)) continue;
            // Collation, padding and storage precision can make different
            // input values equivalent in the persisted key.
            if (!Sdf.KeyPart(old, Columns[i]).AsSpan().SequenceEqual(Sdf.KeyPart(current, Columns[i])))
                return true;
        }
        return false;
    }

    internal object[] DecodeKeys(byte[] row, int[] ordinals)
    {
        if (ordinals.Length == 0) return [];
        var values = new object[Columns.Length];
        DecodeKeys(row, ordinals, values);
        return values;
    }

    // Only the requested slots are valid. Reuse within a fixed projection.
    internal void DecodeKeys(ReadOnlySpan<byte> row, int[] ordinals, object[] values)
    {
        CheckLayout(row);
        foreach (int i in ordinals) values[i] = ReadStorageColumn(row, i);
    }

    // Filled after binding a forward reader. Until Outputs is set, consumers
    // such as sorts and aggregates continue to receive complete rows.
    internal sealed class SnapshotProjection
    {
        internal ForwardRange? Forward;
        internal int[]? Outputs;
        internal int[] Inputs = [];
        internal int[] Slices = [];
        internal int[] SortInputs = [];
        internal int[] NullChecks = [];
        internal Func<object[], bool>? Filter;
        internal object[]? Rejected;
    }

    // Only a forward reader can consume this buffer. Sorting, grouping and
    // result sets retain rows and need independent arrays instead.
    internal sealed class ForwardRange(int key, long low, long high, DbRangeOptions flags, int[] columns)
    {
        readonly object[] values = new object[columns.Length];
        readonly int[] integers = new int[columns.Length];

        internal object[]? Read(Heap heap, ReadOnlySpan<byte> row)
        {
            if (heap.NullableIntegerKey(row, key) is not long value ||
                value < low || value > high ||
                value == low && (flags & DbRangeOptions.ExclusiveStart) != 0 ||
                value == high && (flags & DbRangeOptions.ExclusiveEnd) != 0) return null;
            heap.Project(row, columns, values, integers);
            return values;
        }
    }

    internal object[]? DecodeRange(ReadOnlySpan<byte> row, SnapshotProjection? projection = null)
    {
        if (row.Length >= 8 && ReadInt32LittleEndian(row[4..]) != Columns.Length)
            row = ExpandOlderRow(row.ToArray());
        if (projection?.Forward is { } forward) return forward.Read(this, row);
        if (projection?.Outputs == null) return Decode(row, false);
        CheckLayout(row);
        var values = projection.Rejected ?? new object[Columns.Length];
        if (projection.Filter != null)
        {
            // Every predicate slot is overwritten on each visit. Only a
            // matching row escapes into the reader and needs its own array.
            foreach (int i in projection.Inputs) values[i] = ReadColumn(row, i);
            foreach (int i in projection.Slices) values[i] = ReadColumn(row, i, deferLong: true);
            foreach (int i in projection.NullChecks)
                values[i] = (row[8 + i / 8] & (1 << (i % 8))) != 0 ? DBNull.Value : UnreadLongValue;
            if (!projection.Filter(values))
            {
                projection.Rejected = values;
                return null;
            }
            projection.Rejected = null;
        }
        foreach (int i in projection.SortInputs) values[i] = ReadColumn(row, i);
        foreach (int i in projection.Outputs) values[i] = ReadColumn(row, i, deferLong: true);
        return values;
    }

    internal void DecodePredicate(ReadOnlySpan<byte> row, int[] ordinals, object[] values)
    {
        if (row.Length >= 8 && ReadInt32LittleEndian(row[4..]) != Columns.Length)
            row = ExpandOlderRow(row.ToArray());
        CheckLayout(row);
        foreach (int i in ordinals) values[i] = ReadColumn(row, i);
    }

    object[] Decode(ReadOnlySpan<byte> row, bool storage, bool deferLong = false)
    {
        CheckLayout(row);
        var values = new object[Columns.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = storage ? ReadStorageColumn(row, i, deferLong) : ReadColumn(row, i);
        return values;
    }

    object ReadStorageColumn(ReadOnlySpan<byte> row, int i, bool deferLong = false)
    {
        var c = Columns[i];
        return c.Code == CeType.Numeric && (row[8 + i / 8] & (1 << (i % 8))) == 0
            ? Column.ReadNumeric(row.Slice(fixedStart + c.Position, c.Size))
            : ReadColumn(row, i, deferLong);
    }

    // Appending nullable columns moves both bitmaps and the variable directory.
    // Copy the payload verbatim to retain compressed strings and long-value page IDs.
    internal byte[] Expand(Heap source, byte[] row)
    {
        bool omitted = row.Length == source.directory && source.Columns.Select((c, i) =>
            !c.Variable || (row[8 + i / 8] & (1 << (i % 8))) != 0).All(x => x);
        if ((!omitted && row.Length < source.payload) || ReadInt32LittleEndian(row.AsSpan(4)) != source.Columns.Length)
            throw new InvalidDataException("Unexpected row layout.");
        int length = omitted ? 0 : row.Length - source.payload;
        int size = omitted ? directory : payload + length;
        CheckLength(size);
        var result = new byte[size];
        WriteInt32LittleEndian(result.AsSpan(4), Columns.Length);
        row.AsSpan(8, source.bitStart - 8).CopyTo(result.AsSpan(8));
        for (int i = source.Columns.Length; i < Columns.Length; i++)
            result[8 + i / 8] |= (byte)(1 << (i % 8));
        row.AsSpan(source.bitStart, source.fixedStart - source.bitStart).CopyTo(result.AsSpan(bitStart));
        row.AsSpan(source.fixedStart, source.directory - source.fixedStart).CopyTo(result.AsSpan(fixedStart));
        if (omitted) return result;
        int entries = source.payload - source.directory;
        row.AsSpan(source.directory, entries).CopyTo(result.AsSpan(directory));
        for (int pos = directory + entries; pos < payload; pos += 2)
            WriteUInt16LittleEndian(result.AsSpan(pos), checked((ushort)length));
        row.AsSpan(source.payload).CopyTo(result.AsSpan(payload));
        return result;
    }

    // Expand preserves all existing bytes, including long-value descriptors.
    internal void SetAddedFixedValue(byte[] row, int ordinal, object value)
    {
        var column = Columns[ordinal];
        row[8 + ordinal / 8] &= (byte)~(1 << (ordinal % 8));
        column.Encode(row.AsSpan(fixedStart + column.Position, column.Size), value);
    }

    // Copy surviving fields without decoding numeric values, recompressing
    // strings or allocating new long-value pages. Save releases orphaned pages.
    internal byte[] RemoveFields(Heap source, byte[] row, int first, int count)
    {
        if (row.Length < source.directory || ReadInt32LittleEndian(row.AsSpan(4)) != source.Columns.Length)
            throw new InvalidDataException("Unexpected row layout.");
        bool omitted = row.Length == source.directory;
        var result = new byte[row.Length];
        WriteInt32LittleEndian(result.AsSpan(4), Columns.Length);
        result.AsSpan(8, bitStart - 8).Fill(255);
        int end = omitted ? directory : payload;
        for (int slot = 0; slot < Columns.Length; slot++)
        {
            int i = storageOrder == null ? slot : storageOrder[slot];
            int j = i < first ? i : i + count;
            var old = source.Columns[j];
            var c = Columns[i];
            bool absent = (row[8 + j / 8] & (1 << (j % 8))) != 0;
            if (!absent) result[8 + i / 8] &= (byte)~(1 << (i % 8));
            if (c.Variable)
            {
                if (omitted && absent) continue;
                var data = source.VariableData(row, old, out bool compressed);
                WriteUInt16LittleEndian(result.AsSpan(directory + 2 * c.Position),
                    (ushort)((end - payload) | (compressed ? 32768 : 0)));
                data.CopyTo(result.AsSpan(end));
                end += data.Length;
            }
            else if (c.Bit)
            {
                if ((row[source.bitStart + old.Position / 8] & (1 << (old.Position % 8))) != 0)
                    result[bitStart + c.Position / 8] |= (byte)(1 << (c.Position % 8));
            }
            else row.AsSpan(source.fixedStart + old.Position, old.Size).CopyTo(result.AsSpan(fixedStart + c.Position));
        }
        Array.Resize(ref result, end);
        return result;
    }

    static bool SameLongValue(object original, object value) =>
        Equals(original, value) ||
        original is byte[] bytes && value is byte[] other && bytes.AsSpan().SequenceEqual(other);

    internal Action<object[]>? CheckRow;

    internal byte[] Encode(object[] values, byte[]? previous = null, object[]? original = null, bool batch = false)
    {
        // The header, null fields and padding start at zero. Packed inserts
        // immediately copy the result. Other callers own their record.
        byte[]? buffer = null;
        Span<byte> row = (payload != directory || batch && packed != null) && encodeCapacity <= 512
            ? stackalloc byte[encodeCapacity] : (buffer = new byte[encodeCapacity]);
        if (buffer == null) row.Clear();
        bool hasVariable = false;
        WriteInt32LittleEndian(row.Slice(4), Columns.Length);
        row.Slice(8, bitStart - 8).Fill(255);
        int end = payload;
        for (int slot = 0; slot < values.Length; slot++)
        {
            int i = storageOrder == null ? slot : storageOrder[slot];
            var c = Columns[i];
            object value = values[i];
            if (c.Variable)
                WriteUInt16LittleEndian(row.Slice(directory + c.Position * 2), (ushort)(end - payload));
            if (value is DBNull)
            {
                if (!c.Nullable) throw new NoNullAllowedException(c.Name);
                continue;
            }
            row[8 + i / 8] &= (byte)~(1 << (i % 8));
            hasVariable |= c.Variable;
            if (c.Long && previous != null && original != null && SameLongValue(original[i], value))
            {
                var descriptor = VariableData(previous, c, out bool compressed);
                if (compressed)
                    WriteUInt16LittleEndian(row.Slice(directory + c.Position * 2), (ushort)(0x8000 | (end - payload)));
                CheckLength(end + descriptor.Length);
                descriptor.CopyTo(row.Slice(end));
                end += descriptor.Length;
                continue;
            }
            if (c.Bit)
            {
                if ((bool)value) row[bitStart + c.Position / 8] |= (byte)(1 << (c.Position % 8));
            }
            else if (!c.Variable)
                c.Encode(row.Slice(fixedStart + c.Position, c.Size), value);
            else
            {
                if (c.Code == CeType.NVarChar && value is string text)
                {
                    if (text.Length > c.Size / 2) throw new ArgumentException($"Value too long for {c.Name}.");
                    bool narrow = !text.AsSpan().ContainsAnyExceptInRange((char)0, (char)255);
                    if (narrow)
                        WriteUInt16LittleEndian(row.Slice(directory + c.Position * 2), (ushort)(0x8000 | (end - payload)));
                    CheckLength(end + (narrow ? text.Length : text.Length * 2));
                    end += (narrow ? Encoding.Latin1 : Encoding.Unicode).GetBytes(text, row[end..]);
                }
                else
                {
                    var bytes = value is string s ? Encoding.Unicode.GetBytes(s) : (byte[])value;
                    if (c.Long) bytes = LongValues!.Write(bytes);
                    if (bytes.Length > c.Size) throw new ArgumentException($"Value too long for {c.Name}.");
                    CheckLength(end + bytes.Length);
                    bytes.CopyTo(row[end..]);
                    end += bytes.Length;
                }
            }
        }
        // Inserts with only NULL variable fields omit the directory. An
        // update retains an existing directory even after clearing its last value.
        if (!hasVariable && (previous == null || previous.Length == directory))
            end = directory;
        CheckLength(end);
        // Check the stored representation, including rounding and defaults.
        if (CheckRow != null)
        {
            var record = buffer != null && end == buffer.Length ? buffer : row[..end].ToArray();
            CheckRow(DecodeStorage(record));
            return record;
        }
        if (batch && packed != null && buffer == null) return packed.Prepare(row[..end]);
        return buffer != null && end == buffer.Length ? buffer : row[..end].ToArray();
    }
}
