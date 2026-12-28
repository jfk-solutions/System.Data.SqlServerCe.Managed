using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed record IndexPart(int Ordinal, bool Descending);
internal sealed record TableIndex(string Table, string Name, int Page, bool Unique, bool Primary, IndexPart[] Parts, int Ordinal);

internal sealed partial class Sdf
{
    internal void CreateIndex(string table, KeyDefinition definition)
    {
        ValidateCatalog();
        var pointers = new List<int>();
        var heap = Table(table, true, pointers);
        int objectId = Int(pages[0], 24);
        string name = Name(catalog.Single(r => Short(r, 15) == 1 && Same(Name(r, 1), table)), 1);
        if (definition.Constraint) ValidateNewKey(name, heap, definition);
        int descriptor = catalog.Count;
        AddKey(name, heap.Columns.ToList(), definition, heap.Indexes.Length, ref objectId);
        SavePreviousCounts(heap.Root!);
        WriteInt32LittleEndian(heap.Root!.AsSpan(308), heap.Indexes.Length + 1);
        heap.Indexes = [ReadIndex(catalog[descriptor], heap.Columns)];
        if (heap.Indexes[0].Parts is [var key] && heap.Columns[key.Ordinal].Code == CeType.Int && heap.RowCount != 0)
        {
            var row = catalog[descriptor];
            int offset = 93 + (Short(row, 81) & 32767);
            WriteInt32LittleEndian(row.AsSpan(offset + 32), Int(heap.Root!, 380));
        }
        try { RebuildIndexes(heap, new RowPointers(pointers), descriptor); }
        catch (SqlCeException error) when (definition.Constraint && error.NativeError == 25016)
        {
            throw SqlCeException.Duplicate(name, heap.Indexes[0].Name, -2147467259);
        }
        SaveCatalog(objectId);
    }

    void ReleaseIndex(TableIndex index)
    {
        var root = pages[index.Page];
        var branches = new List<byte[]>();
        foreach (var page in IndexLeaves(root, branches: branches).Concat(branches))
            if (page != root) ReleasePage(Int(page, 4) & Mask);
        ReleasePage(index.Page);
    }

    internal void DropIndex(string table, string name)
    {
        ValidateCatalog();
        var heap = Table(table, true);
        var index = heap.Indexes.Single(i => Same(i.Name, name));
        var row = catalog.Single(r => Short(r, 15) == 2 && Same(Name(r, 0), table) && Same(Name(r, 1), name));
        if (row[14] != 0 || index.Primary || catalog.Any(r => Short(r, 15) == 8 &&
            (Int(r, 61) == 2 ? Same(Name(r, 7), table) && Same(Name(r, 6), name)
                             : Int(r, 61) is 0 or 1 && Same(Name(r, 0), table) && Same(Name(r, 5), name))))
            throw new InvalidOperationException("The index is required by a constraint.");
        RemoveIndex(table, heap, index, row);
    }

    void RemoveIndex(string table, Heap heap, TableIndex index, byte[] row)
    {
        SavePreviousCounts(heap.Root!);
        int start = DistinctOffset(index);
        int end = 392 + heap.Indexes.Length * 4;
        if (start >= end) throw new InvalidDataException("Invalid index statistics.");
        heap.Root!.AsSpan(start + 4, end - start - 4).CopyTo(heap.Root.AsSpan(start));
        WriteInt32LittleEndian(heap.Root.AsSpan(end - 4), 0);
        ReleaseStatistics(row);
        ReleaseIndex(index);
        catalog.Remove(row);
        int ordinal = 0;
        foreach (var other in catalog.Where(r => Short(r, 15) == 2 && Same(Name(r, 0), table)).OrderBy(r => Short(r, 25)))
            WriteUInt16LittleEndian(other.AsSpan(25), checked((ushort)ordinal++));
        WriteInt32LittleEndian(heap.Root!.AsSpan(308), ordinal);
        SaveCatalog(Int(pages[0], 24));
    }

    // CE stores the comparison flags on every key part, including numeric columns.
    int IndexComparisonFlags => pages.CaseSensitive ? 0x30000 : 0x30001;

    void AddKey(string table, List<Column> columns, KeyDefinition key, int ordinal, ref int objectId, bool system = false)
    {
        var prefix = key.Primary ? "PK" : "UQ";
        string name = key.Name ?? $"{prefix}__{table}__{++objectId:X16}";
        if (name.Length is 0 or > 128 || catalog.Any(r =>
            (Short(r, 15) == 2 || key.Constraint && Short(r, 15) == 8) &&
            Same(Name(r, 0), table) && Same(Name(r, 1), name)))
            throw new ArgumentException("Invalid or duplicate index or constraint name.");
        if (key.Columns.Count is < 1 or > 16 ||
            key.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != key.Columns.Count)
            throw new ArgumentException("Invalid key column list.");

        var parts = new byte[20 * key.Columns.Count];
        var stats = new byte[68 + 8 * key.Columns.Count];
        WriteInt32LittleEndian(stats, stats.Length - 8);
        WriteInt16LittleEndian(stats.AsSpan(30), (short)key.Columns.Count);
        WriteInt32LittleEndian(stats.AsSpan(64), 1);
        for (int i = 0; i < key.Columns.Count; i++)
        {
            int id = columns.FindIndex(c => c.Name.Equals(key.Columns[i], StringComparison.OrdinalIgnoreCase));
            if (id < 0) throw new ArgumentException("Unknown key column.");
            var c = columns[id];
            WriteInt32LittleEndian(parts.AsSpan(20 * i), id | (key.Descending?[i] == true ? 4096 : 0) | (int)c.Code << 14);
            WriteInt32LittleEndian(parts.AsSpan(20 * i + 8), IndexComparisonFlags);
            WriteSingleLittleEndian(stats.AsSpan(72 + i * 8), 1f);
            if (i == 0)
            {
                int kind = c.Code switch
                {
                    CeType.Int => 0, CeType.TinyInt => 1, CeType.SmallInt => 2,
                    CeType.BigInt => 3, CeType.Bit => 4, CeType.Real => 5, CeType.Float => 6,
                    CeType.NVarChar => 7, CeType.NChar => 8, CeType.UniqueIdentifier => 9,
                    CeType.Money => 10, CeType.DateTime => 11, CeType.Numeric => 12,
                    CeType.VarBinary => 15, CeType.Binary => 16,
                    _ => throw new NotSupportedException($"Unsupported key type {c.Code}.")
                };
                WriteInt32LittleEndian(stats.AsSpan(52), kind);
                if (c.Code is CeType.NVarChar or CeType.NChar or CeType.VarBinary or CeType.Binary)
                    WriteInt32LittleEndian(stats.AsSpan(56), c.Size);
                if (c.Code == CeType.Numeric)
                {
                    stats[56] = c.Precision;
                    stats[57] = c.Scale;
                }
            }
        }

        if (system)
        {
            stats = [];
            for (int i = 0; i < key.Columns.Count; i++)
            {
                parts[20 * i + 2] |= 128;
                WriteInt32LittleEndian(parts.AsSpan(20 * i + 8),
                    columns[ReadInt32LittleEndian(parts.AsSpan(20 * i)) & 4095].Code == CeType.NVarChar ? 1 : 0);
            }
        }
        var leaf = AllocatePage(6, 0);
        Store(leaf);
        var record = CatalogRecord(table, name);
        int start = record.Length;
        Array.Resize(ref record, start + parts.Length + stats.Length);
        record[8] = 128;
        record[9] = record[10] = record[12] = 255;
        record[11] = system ? (byte)224 : (byte)192;
        record[13] = key.Unique ? (byte)128 : (byte)0;
        record[14] = key.Constraint ? (byte)1 : (byte)0;
        record[15] = 2;
        WriteInt64BigEndian(record.AsSpan(17), objectId + 3);
        WriteUInt16LittleEndian(record.AsSpan(25), (ushort)ordinal);
        WriteInt32LittleEndian(record.AsSpan(55), Int(leaf, 4) & Mask);
        record[59] = key.Primary ? (byte)1 : (byte)0;
        parts.CopyTo(record, start);
        stats.CopyTo(record, start + parts.Length);
        WriteUInt16LittleEndian(record.AsSpan(81), (ushort)(start - 93 + parts.Length));
        for (int i = 83; i <= 91; i += 2)
            WriteUInt16LittleEndian(record.AsSpan(i), (ushort)(record.Length - 93));
        catalog.Add(record);

        if (!key.Constraint)
        {
            objectId += 4;
            return;
        }
        var constraint = CatalogRecord(table, name);
        AppendCatalogText(ref constraint, 5, name);
        constraint[8] = 128;
        constraint[9] = constraint[10] = 255;
        constraint[11] = 63;
        constraint[12] = 243;
        constraint[15] = 8;
        WriteInt64BigEndian(constraint.AsSpan(17), objectId + 2);
        constraint[25] = constraint[26] = 255;
        constraint[61] = key.Primary ? (byte)0 : (byte)1;
        constraint.AsSpan(65, 8).Fill(255);

        catalog.Add(constraint);
        objectId += 4;
    }

    internal bool ProjectsUniqueIndex(Heap heap, List<int> projection)
    {
        foreach (var row in catalog.Where(r => Short(r, 15) == 2 && Same(Name(r, 0), heap.Name!)))
        {
            if ((row[13] & 128) == 0) continue;
            var parts = ReadParts(row, heap.Columns);
            if (parts.Length == projection.Count && parts.All(p => projection.Contains(p.Ordinal))) return true;
        }
        return false;
    }

    internal void DescribeKeys(DataTable result, Heap? heap = null)
    {
        string? table = null;
        bool mixed = false;
        foreach (DataColumn column in result.Columns)
        {
            if (column.ExtendedProperties["Origin"] is not ColumnOrigin origin) continue;
            table ??= origin.Table;
            mixed |= !Same(table, origin.Table);
        }
        var keys = new HashSet<int>();
        var unique = new HashSet<int>();
        if (table != null && !mixed)
        {
            heap ??= Table(table, false, indexOnly: true);
            foreach (var row in catalog.Where(r => Short(r, 15) == 2 && Same(Name(r, 0), table)))
            {
                if ((row[13] & 128) == 0) continue;
                var parts = ReadParts(row, heap.Columns);
                if (parts.Length == 1) unique.Add(parts[0].Ordinal);
                // CE marks every projected part of a composite unique index
                // as a key, even if another primary key is also projected.
                if (parts.Length > 1 || Short(row, 59) == 1)
                    foreach (var part in parts) keys.Add(part.Ordinal);
            }
        }
        foreach (DataColumn column in result.Columns)
        {
            var properties = column.ExtendedProperties;
            int ordinal = (properties["Origin"] as ColumnOrigin)?.Ordinal ?? -1;
            properties["IsKey"] = keys.Contains(ordinal);
            properties["IsUnique"] = unique.Contains(ordinal);
        }
    }

    internal IEnumerable<(int Ordinal, IndexPart[] Parts, bool EmptyStats)> IndexDefinitions(string table, Column[] columns)
    {
        foreach (var row in catalog)
        {
            if (Short(row, 15) != 2 || !Same(Name(row, 0), table)) continue;
            IndexPart[] parts;
            try { parts = ReadParts(row, columns); }
            catch (NotSupportedException) { continue; }
            int stats = 93 + (Short(row, 81) & 32767);
            int end = 93 + (Short(row, 83) & 32767);
            bool empty = end - stats >= 76 && end <= row.Length && Int(row, stats + 16) == 0;
            yield return (Short(row, 25), parts, empty);
        }
    }

    internal bool LeadingKey(string table, Column[] columns, int ordinal) =>
        LeadingDirection(table, columns, ordinal).HasValue;

    internal bool? LeadingDirection(string table, Column[] columns, int ordinal)
    {
        foreach (var (_, parts, _) in IndexDefinitions(table, columns))
            if (parts[0].Ordinal == ordinal) return parts[0].Descending;
        return null;
    }

    byte[]? AdjacentLeaf(byte[] leaf, bool previous)
    {
        int adjacent = Int(leaf, previous ? 24 : 20) >>> 12;
        if (adjacent == 0) return null;
        if (!pages.TryGetValue(adjacent, out var next) || Int(next, 4) >> 20 != 6 ||
            Int(next, 16) != 0 || Int(next, previous ? 20 : 24) >>> 12 != (Int(leaf, 4) & Mask))
            throw new InvalidDataException("Invalid index neighbor.");
        return next;
    }

    // Secondary branch counts need not be current. Seek to the NULL boundary
    // and subtract whole leaf counts on its NULL side from the table count.
    internal int? IndexCount(Heap heap, int ordinal)
    {
        if (heap.IndexOwner == null) return null;
        int total = RowCount(heap);
        if (total == 0) return 0;
        foreach (var row in catalog)
        {
            if (Short(row, 15) != 2 || Short(row, 59) != 0 || !Same(Name(row, 0), heap.Name!)) continue;
            IndexPart[] parts;
            try { parts = ReadParts(row, heap.Columns); }
            catch (NotSupportedException) { continue; }
            if (parts[0].Ordinal != ordinal) continue;
            bool descending = parts[0].Descending;
            var nonNull = new IndexCursor(Name(row, 1), parts, heap.Columns,
                new KeyRange(DbRangeOptions.ExcludeNulls, null, null));
            var leaf = IndexLeaves(pages[Int(row, 55)], range: nonNull, last: descending).Single();
            var (lower, upper) = PointBounds(leaf, nonNull, branch: false);
            int count = Int(leaf, 24) & 4095;
            if (count == 0) return null;
            if (lower == upper && (Int(leaf, descending ? 24 : 20) >>> 12) == 0) return 0;
            int remaining = total - (descending ? count - upper : lower);
            while (AdjacentLeaf(leaf, previous: !descending) is { } next)
            {
                leaf = next;
                count = Int(leaf, 24) & 4095;
                if (count == 0) return null;
                if (count > 677 || count > remaining)
                    throw new InvalidDataException("Invalid index count.");
                remaining -= count;
            }
            if (remaining < 0) throw new InvalidDataException("Invalid index count.");
            return remaining;
        }
        return null;
    }

    // null requests a regular scan. DBNull represents an empty input.
    internal object? IndexExtreme(Heap heap, int ordinal, bool maximum, bool forRange = false)
    {
        if (heap.IndexOwner is not int owner) return null;
        var column = heap.Columns[ordinal];
        if (column.Long || column.Bit || column.Code == CeType.RowVersion) return null;
        // Text and varbinary ties can have different representations. A fixed
        // binary key uses nine bytes per eight input bytes plus two markers.
        if (!forRange && (column.Code is CeType.NChar or CeType.NVarChar or CeType.VarBinary ||
            column.Code == CeType.Binary && column.Size > 448)) return null;
        if (RowCount(heap) == 0) return DBNull.Value;
        foreach (var row in catalog)
        {
            if (Short(row, 15) != 2 || Short(row, 59) > 1 || !Same(Name(row, 0), heap.Name!)) continue;
            IndexPart[] parts;
            try { parts = ReadParts(row, heap.Columns); }
            catch (NotSupportedException) { continue; }
            var first = parts[0];
            if (first.Ordinal != ordinal) continue;
            bool last = maximum != first.Descending;
            var root = pages[Int(row, 55)];
            var leaf = IndexLeaves(root, last: last).Single();
            int count = Int(leaf, 24) & 4095;
            if (count == 0) return null;
            if (count > 677) throw new InvalidDataException("Invalid index count.");
            int pointer = IndexSlot(leaf, last ? count - 1 : 0, count, false).Pointer;
            var value = heap.DecodeColumn(heap.ExpandOlderRow(IndexedRecord(owner, pointer)), ordinal);
            if (value is not DBNull || maximum) return value;
            // Seek past the whole NULL run, including duplicate keys spanning leaves.
            var nonNull = new IndexCursor(Name(row, 1), parts, heap.Columns,
                new KeyRange(DbRangeOptions.ExcludeNulls, null, null));
            leaf = IndexLeaves(root, range: nonNull, last: last).Single();
            var (lower, upper) = PointBounds(leaf, nonNull, branch: false);
            if (lower == upper)
            {
                // A separator can be the first key of the neighboring leaf.
                if (AdjacentLeaf(leaf, previous: last) is not { } adjacent) return DBNull.Value;
                leaf = adjacent;
                (lower, upper) = PointBounds(leaf, nonNull, branch: false);
                if (lower == upper) return null;
            }
            pointer = IndexSlot(leaf, last ? upper - 1 : lower, Int(leaf, 24) & 4095, false).Pointer;
            return heap.DecodeColumn(heap.ExpandOlderRow(IndexedRecord(owner, pointer)), ordinal);
        }
        return null;
    }

    internal IndexCursor? Lookup(Heap heap, int ordinal, KeyRange range, bool allowRange = false, int secondOrdinal = -1)
    {
        var type = heap.Columns[ordinal].Code;
        if (type is not (CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt or CeType.UniqueIdentifier) &&
            !(allowRange && type is CeType.Numeric or CeType.Money or CeType.DateTime)) return null;
        bool equality = range.Options == DbRangeOptions.Match;
        byte[]? selected = null;
        IndexPart[] parts = [];
        bool point = false;
        foreach (var row in catalog)
        {
            if (Short(row, 15) != 2) continue;
            bool unique = equality && (row[13] & 128) != 0;
            if (!unique && (!allowRange || selected != null)) continue;
            if (!Same(Name(row, 0), heap.Name!)) continue;
            IndexPart[] candidate;
            try { candidate = ReadParts(row, heap.Columns); }
            catch (NotSupportedException) { continue; }
            if (candidate[0].Ordinal != ordinal) continue;
            if (secondOrdinal >= 0 && (candidate.Length < 2 || candidate[1].Ordinal != secondOrdinal)) continue;
            point = unique && candidate.Length == 1;
            if (!point && (!allowRange || selected != null || Short(row, 59) > 1)) continue;
            selected = row;
            parts = candidate;
            // An equality predicate may also have a unique single-column index
            // later in the catalog. Only that index can bind a scalar point plan.
            if (point || !equality) break;
        }
        if (selected == null) return null;
        range = IndexRange(heap.Columns[ordinal], parts[0], range);
        try { return new IndexCursor(Name(selected, 1), parts, heap.Columns, range) { SingleLookup = point }; }
        catch (Exception ex) when (allowRange && ex is OverflowException or SqlTypes.SqlTypeException)
        {
            // A comparison can be valid even when its boundary lies outside
            // the column's storage domain. Evaluate it against the rows.
            return null;
        }
    }

    static KeyRange IndexRange(Column column, IndexPart part, KeyRange range)
    {
        // SQL comparisons exclude NULL even when the only bound is an upper limit.
        if (range.Start == null && column.Nullable)
            range = new(range.Options | DbRangeOptions.ExclusiveStart, [DBNull.Value], range.End);
        if (range.Options != DbRangeOptions.Match && part.Descending)
        {
            var options = DbRangeOptions.Default;
            if (range.Options.HasFlag(DbRangeOptions.ExclusiveEnd)) options |= DbRangeOptions.ExclusiveStart;
            if (range.Options.HasFlag(DbRangeOptions.ExclusiveStart)) options |= DbRangeOptions.ExclusiveEnd;
            range = new(options, range.End, range.Start);
        }
        return range;
    }

    // A separator is a lower bound for its right child. Equal keys can
    // straddle it, so check the adjacent leaf when a boundary falls in a gap.
    (byte[] Leaf, int Lower, int Upper)? RangeEdge(byte[] root, IndexCursor cursor, bool last)
    {
        var leaf = IndexLeaves(root, range: cursor, last: last).Single();
        var (lower, upper) = PointBounds(leaf, cursor, branch: false);
        if (lower == upper)
        {
            if (AdjacentLeaf(leaf, previous: last) is not { } neighbor) return null;
            leaf = neighbor;
            (lower, upper) = PointBounds(leaf, cursor, branch: false);
            if (lower == upper) return null;
        }
        return (leaf, lower, upper);
    }

    internal Func<bool>? CompositeExists(Heap heap, int a, KeyRange first, int b, KeyRange? second, Func<object>? read)
    {
        if (a == b) return null;
        // A missing second bound is supplied by the current outer row.
        var placeholder = second ?? new KeyRange(DbRangeOptions.Match, [DBNull.Value], null);
        // Prefer seeking the outer value over scanning a constant range
        // for its suffix on every outer row.
        return Bind(b, placeholder, a, first, true) ?? Bind(a, first, b, placeholder, false);

        Func<bool>? Bind(int leading, KeyRange range, int trailing, KeyRange match, bool reverse)
        {
            bool correlatedPrefix = reverse && read != null;
            if (!correlatedPrefix && match.Options != DbRangeOptions.Match ||
                heap.Columns[trailing].Code is not (CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt or
                    CeType.UniqueIdentifier or CeType.DateTime or CeType.Money or CeType.Numeric) ||
                Lookup(heap, leading, range, allowRange: true, secondOrdinal: trailing) is not { } index) return null;
            try
            {
                if (correlatedPrefix)
                {
                    var part = index.Parts[1];
                    var bounds = IndexRange(heap.Columns[trailing], part, match);
                    var restriction = new IndexCursor(index.Name, [part], heap.Columns, bounds);
                    return ExistenceProbe(heap, index, read, null, restriction);
                }
                var root = IndexRoot(heap, index);
                if (range.Options == DbRangeOptions.Match)
                {
                    IndexCursor Pair(object value) => new(index.Name, index.Parts, heap.Columns,
                        new(DbRangeOptions.Match, reverse ? [value, first.Start![0]] : [first.Start![0], value], null));
                    var fixedPair = Pair(placeholder.Start![0]);
                    if (read == null) return () => RangeEdge(root, fixedPair, false) != null;
                    var cache = new EqualityLeaf(this, root);
                    return () => read() is { } value && value is not DBNull && cache.Find(Pair(value)) != null;
                }
                var suffix = new IndexCursor(index.Name, [index.Parts[1]], heap.Columns, match);
                // SQL comparisons exclude NULL leading keys, so the first
                // component has a fixed encoded width throughout this range.
                int width = heap.Columns[leading].Code == CeType.Numeric ? 18 : heap.Columns[leading].Size + 1;
                if (read == null) return () => HasSuffix(root, index, width, suffix.MatchKey);
                return () => read() is { } value && value is not DBNull &&
                    HasSuffix(root, index, width, suffix.MatchKeyFor(value));
            }
            catch (Exception ex) when (ex is OverflowException or SqlTypes.SqlTypeException) { return null; }
        }
    }

    bool HasSuffix(byte[] root, IndexCursor index, int width, ReadOnlySpan<byte> suffix)
    {
        Span<byte> key = stackalloc byte[Size];
        var leaf = IndexLeaves(root, range: index, last: false).Single();
        HashSet<int>? visited = null;
        int lastId = -1;
        // Check both ends first. The remaining pages are traversed in order.
        while (true)
        {
            if (LeafHasSuffix(leaf, index, width, suffix, key, out bool pastEnd)) return true;
            if (pastEnd || AdjacentLeaf(leaf, previous: false) is not { } next) return false;
            if (lastId < 0)
            {
                if (RangeEdge(root, index, true) is not { } last) return false;
                lastId = Int(last.Leaf, 4) & Mask;
                if (lastId == (Int(leaf, 4) & Mask)) return false;
                if (LeafHasSuffix(last.Leaf, index, width, suffix, key, out _)) return true;
            }
            if ((Int(next, 4) & Mask) == lastId) return false;
            if (!(visited ??= []).Add(Int(leaf, 4) & Mask)) throw new InvalidDataException("Repeated index leaf.");
            leaf = next;
        }

        static bool LeafHasSuffix(byte[] leaf, IndexCursor index, int width, ReadOnlySpan<byte> suffix,
            Span<byte> key, out bool pastEnd)
        {
            pastEnd = false;
            int count = Int(leaf, 24) & 4095;
            if (count > 677) throw new InvalidDataException("Invalid index count.");
            int length = 0;
            for (int i = 0; i < count; i++)
            {
                var (_, start, end, prefix) = IndexSlot(leaf, i, count, false);
                length = ExpandIndexKey(leaf, key, length, start, end, prefix);
                int side = index.RangePosition(key[..length]);
                if (side > 0)
                {
                    pastEnd = true;
                    return false;
                }
                if (side < 0) continue;
                if (length <= width) throw new InvalidDataException("Missing index component.");
                if (key[width..length].StartsWith(suffix)) return true;
            }
            return false;
        }
    }

    internal delegate bool RecordTest(ReadOnlySpan<byte> record, bool first);

    internal Func<bool> ExistenceProbe(Heap heap, IndexCursor index, Func<object>? read, RecordTest? check,
        IndexCursor? suffix = null)
    {
        var root = IndexRoot(heap, index);
        var cache = read == null ? null : new EqualityLeaf(this, root);
        var records = check == null ? null : new PredicateRecords(this, heap.IndexOwner!.Value, check);
        IndexCursor? integer = null;
        return () =>
        {
            var value = read?.Invoke();
            if (value is DBNull) return false;
            var cursor = index;
            if (value is int or long)
            {
                // This cursor belongs only to this synchronous probe. Reuse
                // its encoded bound after the preceding search has finished.
                if (integer == null) integer = index.Match(value, suffix);
                else WriteIntegerKey(integer.MatchKey, value is int i ? i : (long)value, index.Parts[0].Descending);
                cursor = integer;
            }
            else if (value != null) cursor = index.Match(value, suffix);
            if ((cache == null ? RangeEdge(root, cursor, false) : cache.Find(cursor, records != null)) is not { } edge) return false;
            return records == null || AnyMatchingRecord(root, cursor, edge, records);
        };
    }

    // Consecutive probes commonly refer to the same data page. Keep one
    // statement-local read buffer, including for mapped and encrypted pages.
    sealed class PredicateRecords(Sdf db, int owner, RecordTest check)
    {
        readonly ExtentCache.Sequential scan = new(sparse: true);
        RecordChain? chain;
        int pageId = -1;
        ReadOnlyMemory<byte> page;

        internal bool Matches(int pointer, bool first)
        {
            int id = pointer >>> 12;
            if (pageId != id)
            {
                if (!db.pages.ContainsKey(id)) throw new InvalidDataException("Missing record page.");
                page = db.pages.ReadPage(id, scan);
                pageId = id;
            }
            var head = RecordPart(page.Span, owner, pointer & 4095, true);
            return check(Int(head, 0) == 0 ? head : (chain ??= new()).Assemble(db, owner, head), first);
        }
    }

    // EXISTS does not expose row order. Follow the range one leaf at a time
    // so the first qualifying record can end the search immediately.
    bool AnyMatchingRecord(byte[] root, IndexCursor cursor, (byte[] Leaf, int Lower, int Upper) edge,
        PredicateRecords records)
    {
        var (leaf, lower, upper) = edge;
        HashSet<int>? visited = null;
        bool first = true;
        int lastPage = -1;
        while (lower < upper)
        {
            int count = Int(leaf, 24) & 4095;
            for (int i = lower; i < upper; i++)
            {
                int pointer = IndexSlot(leaf, i, count, false).Pointer;
                if (records.Matches(pointer, first)) return true;
                first = false;
            }
            if (upper < count || cursor.SingleLookup || AdjacentLeaf(leaf, previous: false) is not { } next) break;
            // Check the far end before walking a long range. This also covers
            // descending indexes where early heap records sort last.
            if (lastPage < 0 && RangeEdge(root, cursor, true) is { } last)
            {
                lastPage = Int(last.Leaf, 4) & Mask;
                if (lastPage == (Int(leaf, 4) & Mask)) break;
                int slots = Int(last.Leaf, 24) & 4095;
                for (int i = last.Upper - 1; i >= last.Lower; i--)
                {
                    int pointer = IndexSlot(last.Leaf, i, slots, false).Pointer;
                    if (records.Matches(pointer, false)) return true;
                }
            }
            if ((Int(next, 4) & Mask) == lastPage) break;
            if (!(visited ??= []).Add(Int(leaf, 4) & Mask)) throw new InvalidDataException("Repeated index leaf.");
            leaf = next;
            (lower, upper) = PointBounds(leaf, cursor, branch: false);
        }
        return false;
    }

    internal (int Count, object Min, object Max)? RangeSummary(Heap heap, int ordinal, KeyRange range,
        bool countRows, bool minimum, bool maximum)
    {
        if (heap.IndexOwner is not int owner || Lookup(heap, ordinal, range, allowRange: true) is not { } cursor)
            return null;
        var root = IndexRoot(heap, cursor);
        bool descending = cursor.Parts[0].Descending;
        var empty = (0, (object)DBNull.Value, (object)DBNull.Value);

        object Read(byte[] leaf, int slot)
        {
            int pointer = IndexSlot(leaf, slot, Int(leaf, 24) & 4095, false).Pointer;
            return heap.DecodeColumn(heap.ExpandOlderRow(IndexedRecord(owner, pointer)), ordinal);
        }

        object low = DBNull.Value, high = DBNull.Value;
        bool readFirst = descending ? maximum : minimum;
        bool readLast = descending ? minimum : maximum;
        int count = 0;
        if (countRows || readFirst)
        {
            if (RangeEdge(root, cursor, false) is not { } first) return empty;
            if (readFirst) low = Read(first.Leaf, first.Lower);
            if (countRows)
            {
                // Secondary indexes only maintain exact counts in their leaves.
                if (RangeEdge(root, cursor, true) is not { } end) return null;
                count = end.Upper - first.Lower;
                int lastId = Int(end.Leaf, 4) & Mask;
                int total = RowCount(heap);
                var leaf = first.Leaf;
                while ((Int(leaf, 4) & Mask) != lastId)
                {
                    int slots = Int(leaf, 24) & 4095;
                    if (slots is 0 or > 677 || count > total - slots) return null;
                    count += slots;
                    if (AdjacentLeaf(leaf, previous: false) is not { } next) return null;
                    leaf = next;
                }
                if (count < 0 || count > total) return null;
                if (readLast) high = Read(end.Leaf, end.Upper - 1);
            }
        }
        if (!countRows && readLast)
        {
            if (RangeEdge(root, cursor, true) is not { } last) return empty;
            high = Read(last.Leaf, last.Upper - 1);
        }
        return descending ? (count, high, low) : (count, low, high);
    }

    internal IndexCursor OpenIndex(Heap heap, string name, KeyRange? range)
    {
        var row = catalog.SingleOrDefault(r => Short(r, 15) == 2 && Same(Name(r, 0), heap.Name!) && Same(Name(r, 1), name))
            ?? throw new SqlCeException(new SqlCeError(0, -2147217867,
                $"The specified index does not exist. [ {name} ]", [name, "", ""]));
        return new IndexCursor(name, ReadParts(row, heap.Columns), heap.Columns, range);
    }

    internal IEnumerable<(int Index, object[] Values, byte[] Key, byte[] Record, int Pointer)> ScanIndex(
        Heap heap, IndexCursor cursor, bool bookmarks, Heap.SnapshotProjection? projection = null)
    {
        if (heap.IndexOwner is not int owner)
        {
            // Unflushed transaction rows have no physical pointer yet.
            var pending = heap.Rows.Select((bytes, i) => (Index: i, Values: heap.Decode(bytes)))
                .Select(r => (r.Index, r.Values, Key: cursor.Key(r.Values)))
                .Where(r => cursor.RangePosition(r.Key) == 0)
                .OrderBy(r => r.Key, Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b)));
            foreach (var item in pending) yield return (item.Index, item.Values, item.Key, heap.Rows[item.Index], 0);
            yield break;
        }

        var root = IndexRoot(heap, cursor);
        // A single DELETE needs the ordinal only up to the matching page.
        // A failed lookup needs no heap walk at all.
        var starts = bookmarks && !cursor.SingleLookup ? PageOrdinals(owner) : null;
        var seen = new HashSet<int>();
        foreach (var leaf in IndexLeaves(root, range: cursor))
        foreach (var entry in (cursor.SingleLookup ? PointEntries(leaf, cursor) : IndexEntries(leaf)))
        {
            int position = cursor.RangePosition(entry.Key);
            if (position < 0) continue;
            if (position > 0) yield break;
            if (!seen.Add(entry.Pointer)) throw new InvalidDataException("Duplicate index pointer.");
            var record = heap.ExpandOlderRow(IndexedRecord(owner, entry.Pointer, cursor.SingleLookup,
                forWrite: cursor.SingleLookup && heap.Root != null));
            var values = projection == null ? heap.Decode(record) : heap.DecodeRange(record, projection);
            if (values == null) continue;
            int index = !bookmarks ? -1 : cursor.SingleLookup
                ? pages.PointOrdinal(owner, entry.Pointer) : RecordOrdinal(starts!, entry.Pointer);
            yield return (index, values, entry.Key, record, entry.Pointer);
        }
    }

    static IndexPart[] ReadParts(byte[] row, Column[] columns)
    {
        int start = 93 + (Short(row, 79) & 32767);
        int end = 93 + (Short(row, 81) & 32767);
        if (start >= end || end > row.Length || (end - start) % 20 != 0)
            throw new InvalidDataException("Invalid index descriptor.");
        var parts = new IndexPart[(end - start) / 20];
        for (int i = start; i < end; i += 20)
        {
            int descriptor = Int(row, i);
            int ordinal = descriptor & 0xfff;
            if (ordinal >= columns.Length || (descriptor & ~0x800000) >> 14 != (int)columns[ordinal].Code)
                throw new NotSupportedException("Unsupported index column.");
            parts[(i - start) / 20] = new(ordinal, (descriptor & 4096) != 0);
        }
        return parts;
    }

    TableIndex ReadIndex(byte[] row, Column[] columns)
    {
        int page = Int(row, 55);
        if (!pages.TryGetValue(page, out var leaf) || Int(leaf, 4) >> 20 != 6 ||
            Short(row, 59) > 1 || !damaged.Contains(page) && ((Int(leaf, 16) & 4095) != 0 || Int(leaf, 20) != 0))
            throw new NotSupportedException("Writing this index requires a different tree or null policy.");
        return new(Name(row, 0), Name(row, 1), page, (row[13] & 128) != 0, Short(row, 59) == 1, ReadParts(row, columns), Short(row, 25));
    }

    internal static byte[] KeyPart(object value, Column column)
    {
        if (value is DBNull) return [5];
        if (value is string text) return TextKey(text, column.Collation)
            ?? throw new NotSupportedException("Unsupported index sort weight.");
        if (value is Guid guid)
        {
            // SQL GUID comparison starts with the node, then the clock sequence.
            Span<byte> raw = stackalloc byte[16];
            guid.TryWriteBytes(raw);
            return [0x45, .. raw[10..], .. raw[8..10], .. raw[6..8], .. raw[4..6], .. raw[..4]];
        }
        if (column.Code == CeType.Numeric)
        {
            // The column scale is implicit. Negative magnitudes use one's complement.
            Span<byte> raw = stackalloc byte[19];
            column.Encode(raw, value);
            var key = new byte[18];
            key[0] = 0x45;
            key[1] = 0xff;
            raw[3..].CopyTo(key.AsSpan(2));
            key.AsSpan(2).Reverse();
            if (raw[2] == 0)
                for (int i = 1; i < key.Length; i++) key[i] ^= 0xff;
            return key;
        }
        if (value is byte[] binary && column.Code is CeType.Binary or CeType.VarBinary)
        {
            ReadOnlySpan<byte> data = binary;
            if (column.Code == CeType.Binary) data = data.TrimEnd((byte)0);
            if (data.Length == 0) return [0x45, 0x70];
            // Each eight-byte block ends with 9 for continuation or the
            // number of significant bytes in the last, zero-padded block.
            var key = new byte[2 + 9 * ((data.Length + 7) / 8)];
            key[0] = 0x45;
            key[1] = 0x71;
            for (int i = 0, j = 2; i < data.Length; i += 8, j += 9)
            {
                int remaining = data.Length - i;
                data.Slice(i, Math.Min(8, remaining)).CopyTo(key.AsSpan(j));
                key[j + 8] = (byte)Math.Min(9, remaining);
            }
            return key;
        }
        if (value is bool bit) return [bit ? (byte)0x65 : (byte)0x45];
        if (value is byte b) return [0x45, b];
        if (column.Code is not (CeType.Int or CeType.SmallInt or CeType.BigInt or CeType.Money or CeType.DateTime
            or CeType.Real or CeType.Float))
            throw new NotSupportedException($"Unsupported index type {column.Code}.");
        byte[] part = new byte[1 + column.Size];
        part[0] = 0x45;
        column.Encode(part.AsSpan(1), value);
        part.AsSpan(1).Reverse();
        if (column.Code is CeType.Real or CeType.Float && (part[1] & 128) != 0)
        {
            // Normalize negative zero and reverse the order of negative IEEE magnitudes.
            if (part[1] == 128 && part.AsSpan(2).IndexOfAnyExcept((byte)0) < 0) return part;
            for (int i = 1; i < part.Length; i++) part[i] ^= 0xff;
        }
        else part[1] ^= 128;
        return part;
    }

    // CE reserves the last four bytes even when a complete key is exactly
    // 512 bytes. Partial bounds cannot predict the checksum of omitted parts.
    internal static byte[] StoredKey(byte[] key, bool partial = false)
    {
        if (partial) return key.Length <= 508 ? key : key[..508];
        if (key.Length < 512) return key;
        uint checksum = ComputeChecksum(key);
        Array.Resize(ref key, 512);
        WriteUInt32LittleEndian(key.AsSpan(508), checksum);
        return key;
    }

    static byte[] IndexBytes(TableIndex index, Column[] columns, object[] values, int[]? ordinals = null)
    {
        var key = index.Parts.Length == 1 ? null : new List<byte>();
        for (int i = 0; i < index.Parts.Length; i++)
        {
            var part = index.Parts[i];
            int ordinal = ordinals?[i] ?? part.Ordinal;
            var bytes = KeyPart(values[ordinal], columns[ordinal]);
            if (part.Descending)
                for (int j = 0; j < bytes.Length; j++) bytes[j] ^= 255;
            if (key == null) return StoredKey(bytes);
            key.AddRange(bytes);
        }
        return StoredKey(key!.ToArray());
    }

    // A freshly packed page has consecutive slots. A continuation can
    // occupy slot zero, so retain the first actual row pointer of each run.
    // Existing tables can have holes and use their explicit slot list.
    struct RowPointers(List<int>? slots)
    {
        readonly List<(int Start, int Pointer)> runs = [];
        int run;

        internal void Add(int row, int pointer)
        {
            if (slots != null) slots.Add(pointer);
            else if (runs.Count == 0 || (runs[^1].Pointer >>> 12) != (pointer >>> 12))
                runs.Add((row, pointer));
        }

        // Each index gets a fresh copy of the forward cursor.
        internal int At(int row)
        {
            if (slots != null) return slots[row];
            while (run + 1 < runs.Count && runs[run + 1].Start <= row) run++;
            var current = runs[run];
            return current.Pointer + (row - current.Start);
        }
    }

    void RebuildIndexes(Heap heap, RowPointers pointers, int newDescriptor = -1)
    {
        foreach (var index in heap.Indexes)
        {
            if (heap.RowCount >= 1024 && index is { Unique: true, Parts: [var part] } &&
                heap.Columns[part.Ordinal] is { Nullable: false, Code: CeType.Int or CeType.BigInt } &&
                TryOrderedIntegers(heap, pointers, index, part, newDescriptor))
            {
                Store(pages[index.Page]);
                continue;
            }
            var cursor = pointers;
            var columns = index.Parts.Select(p => p.Ordinal).ToArray();
            var entries = new List<(int Pointer, byte[] Key)>(heap.RowCount);
            var values = new object[heap.Columns.Length];
            var rows = heap.ReadRows();
            for (int i = 0; i < heap.RowCount; i++)
            {
                heap.DecodeKeys(rows.Next(), columns, values);
                entries.Add((cursor.At(i), IndexBytes(index, heap.Columns, values)));
            }
            var leaf = pages[index.Page];
            WriteEntries(leaf, entries, index);
            if (newDescriptor >= 0 && index.Parts is [var key] && heap.Columns[key.Ordinal].Code == CeType.Int)
                WriteIntegerStatistics(newDescriptor, new IndexKeys(entries.Count, i => entries[i].Key), key.Descending);
            if (!index.Unique)
            {
                int distinct = 0;
                for (int i = 0; i < entries.Count; i++)
                    if (i == 0 || !entries[i].Key.AsSpan().SequenceEqual(entries[i - 1].Key)) distinct++;
                WriteInt32LittleEndian(heap.Root!.AsSpan(DistinctOffset(index)), distinct);
            }
            Store(leaf);
        }
    }

    // Each branch contributes one separator between adjacent child subtrees.
    // In-order traversal therefore gives exactly one boundary per pair of leaves.
    List<byte[]> IndexLeaves(byte[] root, List<byte[]>? separators = null, List<byte[]>? branches = null,
        IndexCursor? range = null, bool? last = null, List<byte[]>? probes = null)
    {
        var leaves = new List<byte[]>();
        var seen = new HashSet<int> { Int(root, 4) & Mask };
        int leafDepth = -1;
        bool skippedLeft = false, skippedRight = false;
        int probe = 0;
        HashSet<int>? gaps = null;
        void Child(int id, int depth)
        {
            if (depth > 32 || id < 1029 || !seen.Add(id) || !pages.TryGetValue(id, out var page) ||
                Int(page, 4) >> 20 != 6 || (Int(page, 16) & 4095) != 0)
                throw new InvalidDataException("Invalid or repeated index child.");
            Visit(page, depth);
        }
        void Visit(byte[] page, int depth)
        {
            int first = Int(page, 16) >>> 12;
            if (first == 0)
            {
                if (leafDepth >= 0 && depth != leafDepth) throw new InvalidDataException("Unbalanced index.");
                leafDepth = depth;
                leaves.Add(page);
                return;
            }
            if (probes != null)
            {
                // Separators are lower bounds for the right child. An equal
                // leading key can occur on both sides, even across branches.
                int count = Int(page, 24) & 4095;
                if (count > 677) throw new InvalidDataException("Invalid index count.");
                Span<byte> key = stackalloc byte[Size];
                int length = 0, childId = first;
                for (int slot = 0; slot < count; slot++)
                {
                    var (_, start, end, prefix) = IndexSlot(page, slot, count, true);
                    length = ExpandIndexKey(page, key, length, start, end, prefix);
                    if (probe < probes.Count && IndexCursor.Compare(key[..length], probes[probe]) >= 0)
                        Child(childId, depth + 1);
                    else (gaps ??= []).Add(leaves.Count);
                    while (probe < probes.Count && IndexCursor.Compare(key[..length], probes[probe]) > 0) probe++;
                    childId = BranchChild(page, slot);
                    if (probe == probes.Count) { skippedRight = true; return; }
                }
                Child(childId, depth + 1);
                return;
            }
            if (last.HasValue)
            {
                int count = Int(page, 24) & 4095;
                if (count > 677) throw new InvalidDataException("Invalid index count.");
                if (range != null)
                {
                    var (lower, upper) = PointBounds(page, range, branch: true);
                    int slot = last.Value ? upper : lower;
                    skippedLeft |= slot > 0;
                    skippedRight |= slot < count;
                    if (slot != 0) first = BranchChild(page, slot - 1);
                }
                else if (count != 0)
                {
                    if (last.Value)
                    {
                        skippedLeft = true;
                        _ = IndexSlot(page, count - 1, count, branch: true);
                        first = BranchChild(page, count - 1);
                    }
                    else skippedRight = true;
                }
                Child(first, depth + 1);
                return;
            }
            // Bounded readers only need child slots. Expand compressed separators
            // into one reusable buffer instead of materializing each key.
            if (range is { HasBounds: true } && separators == null && branches == null)
            {
                var (lower, upper) = PointBounds(page, range, branch: true);
                skippedLeft |= lower > 0;
                skippedRight |= upper < (Int(page, 24) & 4095);
                // An equal separator can bound either child.
                for (int slot = lower; slot <= upper; slot++)
                    Child(slot == 0 ? first : BranchChild(page, slot - 1), depth + 1);
                return;
            }
            if (page != root) branches?.Add(page);
            int i = 0, child = first;
            foreach (var entry in IndexEntries(page, branch: true))
            {
                // Equality can span adjacent children. Only prune a subtree
                // when its entire interval falls outside the requested range.
                int side = range?.RangePosition(entry.Key) ?? 0;
                if (side < 0) skippedLeft = true;
                else Child(child, depth + 1);
                if (side > 0) { skippedRight = true; return; }
                separators?.Add(entry.Key);
                child = BranchChild(page, i++);
            }
            Child(child, depth + 1);
        }
        Visit(root, 0);
        int Id(int i) => i < 0 || i >= leaves.Count ? 0 : Int(leaves[i], 4) & Mask;
        for (int i = 0; i < leaves.Count; i++)
            if ((!skippedLeft || i > 0) && gaps?.Contains(i) != true && Int(leaves[i], 24) >>> 12 != Id(i - 1) ||
                (!skippedRight || i < leaves.Count - 1) && gaps?.Contains(i + 1) != true && Int(leaves[i], 20) >>> 12 != Id(i + 1))
                throw new InvalidDataException("Inconsistent index leaf links.");
        return leaves;
    }

    static int BranchChild(byte[] page, int slot) =>
        Int(page, 32 + (Short(page, Size - 2 - 2 * slot) >> 4) + 8);

    // Each leaf restarts prefix compression. A branch entry has two extra
    // words (subtree count and child page ID) before its key suffix.
    // Prefix-compressed keys depend on their predecessors. Reuse one
    // scratch key while seeking and copy only matching keys for the caller.
    static List<(int Pointer, byte[] Key)> PointEntries(byte[] page, IndexCursor cursor)
    {
        var hits = new List<(int, byte[])>();
        PointBounds(page, cursor, false, hits);
        return hits;
    }

    static int ExpandIndexKey(byte[] page, Span<byte> key, int length, int start, int end, int prefix)
    {
        if (prefix > length || prefix + end - start > key.Length)
            throw new InvalidDataException("Invalid index prefix.");
        page.AsSpan(start, end - start).CopyTo(key[prefix..]);
        return prefix + end - start;
    }

    static (int Lower, int Upper) PointBounds(byte[] page, IndexCursor cursor, bool branch,
        List<(int, byte[])>? hits = null)
    {
        int count = Int(page, 24) & 4095;
        if (count > 677) throw new InvalidDataException("Invalid index count.");
        int lower = 0;
        Span<byte> key = stackalloc byte[Size];
        int length = 0;
        for (int i = 0; i < count; i++)
        {
            var (pointer, start, end, prefix) = IndexSlot(page, i, count, branch);
            length = ExpandIndexKey(page, key, length, start, end, prefix);
            int side = cursor.RangePosition(key[..length]);
            if (side > 0) return (lower, i);
            if (side < 0) lower = i + 1;
            else hits?.Add((pointer, key[..length].ToArray()));
        }
        return (lower, count);
    }

    static IEnumerable<(int Pointer, byte[] Key)> IndexEntries(byte[] page, bool branch = false)
    {
        byte[] previous = [];
        int count = Int(page, 24) & 4095;
        if (count > 677) throw new InvalidDataException("Invalid index count.");
        for (int i = 0; i < count; i++)
        {
            var (pointer, keyStart, end, prefix) = IndexSlot(page, i, count, branch);
            if (prefix > previous.Length || prefix + end - keyStart > Size)
                throw new InvalidDataException("Invalid index prefix.");
            byte[] key = new byte[prefix + end - keyStart];
            previous.AsSpan(0, prefix).CopyTo(key);
            page.AsSpan(keyStart, end - keyStart).CopyTo(key.AsSpan(prefix));
            yield return (pointer, key);
            previous = key;
        }
    }

    static (int Pointer, int KeyStart, int End, int Prefix) IndexSlot(byte[] page, int i, int count, bool branch)
    {
        int slot = Short(page, Size - 2 * (i + 1));
        int start = 32 + (slot >> 4);
        int end = 32 + (Short(page, Size - 2 * (i + 2)) >> 4);
        int keyStart = start + (branch ? 12 : 4);
        if (end <= keyStart || end > Size - 2 * (count + 1))
            throw new InvalidDataException("Invalid index slot.");
        int prefix = (slot & 1) == 0 ? 0 : page[keyStart++];
        if ((prefix & 128) != 0)
        {
            if (keyStart >= end) throw new InvalidDataException("Truncated index prefix.");
            prefix = ((prefix & 127) << 8) | page[keyStart++];
        }
        return (Int(page, start), keyStart, end, prefix);
    }

    void ValidateCatalogIndex(byte[] index, List<(int Pointer, byte[] Key)> expected)
    {
        var byPointer = expected.ToDictionary(e => e.Pointer, e => e.Key);
        bool legacyDigits = Int(pages[0], 172) == 0x60101 && pages.Locale == 1033;
        foreach (var leaf in IndexLeaves(index))
        foreach (var entry in IndexEntries(leaf))
            if (!byPointer.Remove(entry.Pointer, out var key) ||
                !key.AsSpan().SequenceEqual(entry.Key) && !(legacyDigits && LegacyCatalogKey(entry.Pointer, entry.Key)))
                throw new NotSupportedException("Existing catalog keys require a different layout or collation.");
        if (byPointer.Count != 0) throw new InvalidDataException("Missing catalog index entries.");
    }

    // Older English CE 4 catalogs use 0D19, 0D1A and 0D20 for 1, 2 and 8.
    // Accept only a complete match, including owner, kind and both terminators.
    // SaveCatalog regenerates the index with current weights on the next DDL.
    bool LegacyCatalogKey(int pointer, byte[] stored)
    {
        var row = catalog[catalogPointers.IndexOf(pointer)];
        if (Short(row, 15) is not (2 or 4 or 8)) return false;
        string label = Name(row, 1).TrimEnd(' ');
        if (label.Any(c => c is < ' ' or > '~')) return false;
        var name = CatalogSortKey(label);
        for (int i = 0; i < label.Length; i++)
        {
            switch (label[i])
            {
                case '1': name[3 + i * 2] = 0x19; break;
                case '2': name[3 + i * 2] = 0x1a; break;
                case '8': name[3 + i * 2] = 0x20; break;
            }
        }
        byte[] key = [0x45, 0, row[15], .. CatalogSortKey(Name(row, 0)), .. name];
        return StoredKey(key).AsSpan().SequenceEqual(stored);
    }

    void WriteEntries(byte[] index, List<(int Pointer, byte[] Key)> entries, TableIndex? definition)
    {
        static int Compare((int Pointer, byte[] Key) x, (int Pointer, byte[] Key) y)
        {
            int comparison = x.Key.AsSpan().SequenceCompareTo(y.Key);
            return comparison != 0 ? comparison : ((uint)x.Pointer).CompareTo((uint)y.Pointer);
        }

        // Entries are complete before packing. Never grow the list while
        // borrowing its storage. Sequential primary keys are often in order.
        var ordered = CollectionsMarshal.AsSpan(entries);
        for (int i = 1; i < ordered.Length; i++)
            if (Compare(ordered[i - 1], ordered[i]) > 0)
            {
                ordered.Sort(Compare);
                break;
            }
        var ends = new List<int>();
        int available = Size - 34;
        byte[]? previous = null;
        for (int i = 0; i < ordered.Length; i++)
        {
            var entry = ordered[i];
            if (definition is { Unique: true } && previous != null && previous.AsSpan().SequenceEqual(entry.Key))
                throw SqlCeException.Duplicate(definition.Table, definition.Name);
            int prefix = SharedPrefix(previous, entry.Key);
            int required = entry.Key.Length + 6 - prefix + PrefixSize(prefix);
            previous = entry.Key;
            if (required > available)
            {
                required = entry.Key.Length + 6;
                if (required > Size - 34) throw new NotSupportedException("Index key exceeds page capacity.");
                ends.Add(i);
                available = Size - 34;
            }
            available -= required;
        }
        ends.Add(ordered.Length);
        WriteLeaves(index, ends, ordered, default);
    }

    // Plan splits without retaining a key per row. Only a strictly ordered
    // unique index can skip the general sort. No page changes before this
    // pass completes, so unordered input falls back without undo work.
    bool TryOrderedIntegers(Heap heap, RowPointers pointers, TableIndex index, IndexPart part, int newDescriptor)
    {
        var input = new IntegerLeaves(heap, pointers, part);
        var ends = new List<int>();
        int available = Size - 34;
        Span<byte> pair = stackalloc byte[18];
        var prior = pair[..input.Width];
        var key = pair.Slice(9, input.Width);
        bool collect = newDescriptor >= 0 && input.Width == 5;
        Span<IntegerStep> boundaries = stackalloc IntegerStep[collect ? MaxIntegerSteps : 0];
        int next = collect ? 0 : -1;
        int target = part.Descending ? MaxIntegerSteps - 1 : 0;
        for (int i = 0; i < heap.RowCount; i++)
        {
            input.Next(key);
            if (i == next)
            {
                int value = IntegerKeyValue(key);
                int rank = part.Descending ? heap.RowCount - 1 - i : i;
                int interior = target == 0 ? 0 : rank - BoundaryRank(target - 1, heap.RowCount) - 1;
                boundaries[target] = new(part.Descending ? ~value : value, 1, interior, interior);
                target += part.Descending ? -1 : 1;
                if ((uint)target < MaxIntegerSteps)
                {
                    next = BoundaryRank(target, heap.RowCount);
                    if (part.Descending) next = heap.RowCount - 1 - next;
                }
            }
            if (i > 0 && prior.SequenceCompareTo(key) >= 0) return false;
            int prefix = i == 0 ? 0 : SharedPrefix(prior, key);
            int required = key.Length + 6 - prefix + PrefixSize(prefix);
            if (required > available)
            {
                required = key.Length + 6;
                ends.Add(i);
                available = Size - 34;
            }
            available -= required;
            key.CopyTo(prior);
        }
        ends.Add(heap.RowCount);
        // The pass above proved strict ordering. Equal row count and
        // inclusive span therefore prove density without another scan.
        if (collect)
        {
            if ((long)boundaries[^1].Key - boundaries[0].Key + 1 == heap.RowCount)
                WriteIntegerStatistics(newDescriptor, boundaries[0].Key, heap.RowCount, part.Descending);
            else
            {
                int used = CompactOrderedRanges(boundaries);
                StoreIntegerStatistics(newDescriptor, heap.RowCount, 0, heap.RowCount, boundaries[..used]);
            }
        }
        input.Rewind();
        WriteLeaves(pages[index.Page], ends, default, input);
        return true;
    }

    static void WriteIntegerKey(Span<byte> key, long value, bool descending)
    {
        key[0] = descending ? (byte)0xba : (byte)0x45;
        if (descending) value = ~value;
        if (key.Length == 5) WriteInt32BigEndian(key[1..], (int)value ^ int.MinValue);
        else WriteInt64BigEndian(key[1..], value ^ long.MinValue);
    }

    ref struct IntegerLeaves(Heap heap, RowPointers pointers, IndexPart part)
    {
        Heap.RowReader rows = heap.ReadRows();
        (int Pointer, byte[] Key)[] buffer = [];
        internal readonly int Width = heap.Columns[part.Ordinal].Code == CeType.Int ? 5 : 9;

        internal void Next(scoped Span<byte> key)
        {
            long value = heap.IntegerKey(rows.Next(), part.Ordinal);
            WriteIntegerKey(key[..Width], value, part.Descending);
        }

        internal void Rewind()
        {
            rows = heap.ReadRows();
            buffer = new (int, byte[])[Size / 6];
        }

        internal ReadOnlySpan<(int Pointer, byte[] Key)> Take(int start, int end)
        {
            // The first key becomes a branch separator. Keep it independent
            // while reusing all remaining key buffers on the next leaf.
            buffer[0].Key = new byte[Width];
            for (int i = start; i < end; i++)
            {
                ref var entry = ref buffer[i - start];
                entry.Pointer = pointers.At(i);
                Next(entry.Key ??= new byte[Width]);
            }
            return buffer.AsSpan(0, end - start);
        }
    }

    void WriteLeaves(byte[] index, List<int> ends, ReadOnlySpan<(int Pointer, byte[] Key)> ordered,
        IntegerLeaves integers)
    {
        var branches = new List<byte[]>();
        var leaves = IndexLeaves(index, branches: branches);
        if (leaves[0] == index) leaves.Clear();
        int owner = Int(index, 16) & 4095;
        int children = ends.Count > 1 ? ends.Count : 0;
        while (leaves.Count > children)
        {
            ReleasePage(Int(leaves[^1], 4) & Mask);
            leaves.RemoveAt(leaves.Count - 1);
        }
        int used = 0;
        if (children == 0)
        {
            WriteInt32LittleEndian(index.AsSpan(16), owner);
            PackIndex(index, integers.Width == 0 ? ordered : integers.Take(0, ends[0]), 0, 0);
        }
        else
        {
            // Only the next page ID is needed to link a leaf. Allocate one
            // ahead and alternate two buffers when extending the index.
            byte[] Leaf(int i, byte[]? scratch) =>
                i < leaves.Count ? leaves[i] : AllocatePage(6, 0, scratch);

            var level = new List<IndexNode>(children);
            byte[]? scratch = null;
            var current = Leaf(0, null);
            int previous = 0;
            for (int i = 0; i < children; i++)
            {
                var next = i + 1 < children ? Leaf(i + 1, scratch) : null;
                int id = Int(current, 4) & Mask;
                int begin = i == 0 ? 0 : ends[i - 1];
                var group = integers.Width == 0 ? ordered[begin..ends[i]] : integers.Take(begin, ends[i]);
                PackIndex(current, group, previous, next == null ? 0 : Int(next, 4) & Mask);
                Store(current);
                if (i >= leaves.Count)
                {
                    pages.StoreView(id, Image, cipher, -6);
                    scratch = current;
                }
                level.Add(new(id, group.Length, group[0]));
                previous = id;
                if (next != null) current = next;
            }
            // Promote the first key of each subtree. Only the final level
            // occupies the root referenced by the catalog.
            while (level.Count > 1)
            {
                var parents = new List<IndexNode>();
                for (int start = 0; start < level.Count;)
                {
                    int end = start + 1, remaining = Size - 34;
                    while (end < level.Count)
                    {
                        byte[] key = level[end].First.Key;
                        int prefix = end == start + 1 ? 0 : SharedPrefix(level[end - 1].First.Key, key);
                        int size = 14 + key.Length - prefix + PrefixSize(prefix);
                        if (size > remaining) break;
                        remaining -= size;
                        end++;
                    }
                    if (end == start + 1) throw new NotSupportedException("Index separator exceeds page capacity.");
                    if (end == level.Count - 1 && end - start > 2) end--;
                    bool top = start == 0 && end == level.Count;
                    byte[] page = top ? index : used < branches.Count ? branches[used++] : AllocatePage(6, 0);
                    var first = level[start];
                    int count = first.Count;
                    var separators = new List<(int Pointer, byte[] Key)>();
                    for (int i = start + 1; i < end; i++)
                    {
                        var child = level[i];
                        count += child.Count;
                        var key = new byte[child.First.Key.Length + 8];
                        WriteInt32LittleEndian(key, child.Count);
                        WriteInt32LittleEndian(key.AsSpan(4), child.Id);
                        child.First.Key.CopyTo(key, 8);
                        separators.Add((child.First.Pointer, key));
                    }
                    WriteInt32LittleEndian(page.AsSpan(16), (top ? owner : 0) | first.Id << 12);
                    PackIndex(page, CollectionsMarshal.AsSpan(separators), 0, 0, branch: true);
                    WriteInt32LittleEndian(page.AsSpan(28), first.Count);
                    if (!top) Store(page);
                    parents.Add(new(Int(page, 4) & Mask, count, first.First));
                    start = end;
                }
                level = parents;
            }
        }
        for (int i = used; i < branches.Count; i++) ReleasePage(Int(branches[i], 4) & Mask);
    }

    readonly record struct IndexNode(int Id, int Count, (int Pointer, byte[] Key) First);

    static int SharedPrefix(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> key)
    {
        int length = previous.CommonPrefixLength(key);
        return length >= 2 ? length : 0;
    }

    static int PrefixSize(int length) => length == 0 ? 0 : length < 128 ? 1 : 2;

    static void PackIndex(byte[] index, ReadOnlySpan<(int Pointer, byte[] Key)> entries, int previous, int next, bool branch = false)
    {
        Array.Clear(index, 20, Size - 20);
        WriteInt32LittleEndian(index.AsSpan(20), next << 12);
        WriteInt32LittleEndian(index.AsSpan(24), entries.Length | previous << 12);
        int cursor = 32, slot = Size - 2;
        ReadOnlySpan<byte> prior = default;
        int header = branch ? 8 : 0;
        foreach (var entry in entries)
        {
            // Branch child counts and page IDs are never part of the shared prefix.
            ReadOnlySpan<byte> key = entry.Key.AsSpan(header);
            int prefix = SharedPrefix(prior, key);
            prior = key;
            if (cursor + 4 + header + PrefixSize(prefix) + key.Length - prefix > Size - 2 * (entries.Length + 1))
                throw new NotSupportedException("Index requires an additional branch level.");
            WriteInt32LittleEndian(index.AsSpan(cursor), entry.Pointer);
            cursor += 4;
            entry.Key.AsSpan(0, header).CopyTo(index.AsSpan(cursor));
            cursor += header;
            if (prefix != 0)
            {
                index[slot] |= 1;
                if (prefix >= 128) index[cursor++] = (byte)(128 | (prefix >> 8));
                index[cursor++] = (byte)prefix;
            }
            key[prefix..].CopyTo(index.AsSpan(cursor));
            cursor += key.Length - prefix;
            slot -= 2;
            WriteUInt16LittleEndian(index.AsSpan(slot), (ushort)((cursor - 32) << 4));
        }
    }
}
