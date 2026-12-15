namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal void VerifyRows(bool checkCounts = false)
    {
        foreach (var descriptor in catalog.Where(r => Short(r, 15) == 1))
        {
            string name = Name(descriptor, 1);
            var pointers = new List<int>();
            var heap = Table(name, false, pointers);
            int owner = Int(descriptor, 31);
            var root = pages[owner];
            DirectoryBitmap(root, pages.ReadLeaves(owner).Select(p => Int(p.Span, 4) & Mask).ToHashSet());
            heap.LongValues?.ValidateOwnership(heap);
            if (checkCounts && heap.Rows.Count != Int(root, 388))
                throw new InvalidDataException("Recovery row count mismatch.");
            var indexes = catalog.Where(r => Short(r, 15) == 2 && Same(Name(r, 0), name))
                .Select(r => ReadIndex(r, heap.Columns)).ToArray();
            var expected = indexes.Select(_ => new Dictionary<int, byte[]?>()).ToArray();
            for (int i = 0; i < heap.Rows.Count; i++)
            {
                var values = heap.DecodeStorage(heap.Rows[i]);
                for (int j = 0; j < indexes.Length; j++)
                {
                    var index = indexes[j];
                    // Unknown sort weights still permit structural and pointer checks.
                    bool known = !index.Parts.Any(p => values[p.Ordinal] is string text &&
                        text.Any(ch => ch is < ' ' or > '~') && TextKey(text, heap.Columns[p.Ordinal].Collation) == null);
                    expected[j].Add(pointers[i], known ? IndexBytes(index, heap.Columns, values) : null);
                }
            }
            for (int i = 0; i < indexes.Length; i++) VerifyIndex(indexes[i], expected[i]);
        }
    }

    void VerifyIndex(TableIndex index, Dictionary<int, byte[]?> expected)
    {
        var root = pages[index.Page];
        var separators = new List<byte[]>();
        var leaves = IndexLeaves(root, separators);
        byte[]? previous = null;
        for (int i = 0; i < leaves.Count; i++)
        {
            bool first = true;
            foreach (var entry in IndexEntries(leaves[i]))
            {
                if (!expected.Remove(entry.Pointer, out var key) ||
                    key != null && !key.AsSpan().SequenceEqual(entry.Key))
                    throw new InvalidDataException("Index entry does not match its row.");
                if (first && i > 0 && separators[i - 1].AsSpan().SequenceCompareTo(entry.Key) > 0)
                    throw new InvalidDataException("Invalid index separator.");
                first = false;
                int order = previous == null ? -1 : previous.AsSpan().SequenceCompareTo(entry.Key);
                if (order > 0 || order == 0 && index.Unique)
                    throw new InvalidDataException("Incorrect index order or duplicate unique key.");
                previous = entry.Key;
            }
        }
        if (expected.Count != 0) throw new InvalidDataException("Missing index entries.");
    }

    // CE keeps one 64 KiB extent in reserve. Evaluate the percentage before
    // rounding up to the next extent. Both calculations use physical pages.
    int ShrinkTarget(int threshold)
    {
        if (threshold is 0 or 100) return 0;
        int total = (int)(Length / Size);
        int required = pages.Count + 16;
        int target = (required + 15) & ~15;
        return target < total && (total - required) * 100 >= threshold * total ? target : 0;
    }

    // Work on a private prefix of the pending image. Keep the old addresses
    // available for existing readers and for retry after a failed commit.
    FileVersion TrimTail(int target)
    {
        var source = Image;
        var output = source.Fork((long)target * Size);
        var occupied = new uint[(target + 31) / 32];
        foreach (int address in pages.Addresses)
            if (address < target) occupied[address >> 5] |= 1U << (address & 31);

        int free = 1;
        var relocated = new Dictionary<int, int>();
        var metadata = new Dictionary<int, byte[]>();
        foreach (int id in pages.Keys)
        {
            int from = pages.Physical(id);
            if (from < target) continue;
            while (free < target && (occupied[free >> 5] & (1U << (free & 31))) != 0) free++;
            if (free >= target) throw new InvalidDataException("No free page for automatic shrink.");
            int to = free++;
            // Encryption and checksums depend on the logical page, so the
            // stored bytes can move without decrypting the payload.
            source.ReadPage(from).CopyTo(output.WritePage(to));
            if (id < 1027) relocated.Add(id, to);
            int parent = id == 1 ? 0 : id < 1027 ? 1 : 2 + (id - 1027) / 1527;
            if (!metadata.TryGetValue(parent, out var map))
                metadata.Add(parent, map = pages.Copy(parent));
            if (parent == 0)
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(map.AsSpan(44),
                    (Int(map, 44) & ~Mask) | to);
            else SetAddress(map, parent == 1 ? id - 2 : (id - 1027) % 1527, to);
        }
        foreach (var (id, map) in metadata)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(map, Checksum(map));
            map.CopyTo(output.WritePage(relocated.GetValueOrDefault(id, pages.Physical(id))));
        }
        return new FileVersion(output, slots);
    }

    // Only the header and map pages contain physical addresses. Preserve logical
    // IDs so row pointers, indexes and large value references stay intact.
    internal PageImage PackPages()
    {
        int count = Math.Min((int)(Image.Length / Size), (pages.Count + 15) / 16 * 16);
        var output = new PageImage((long)count * Size);
        // Keep source views bound to their original addresses until every
        // page has been copied. Only the output uses the packed offsets.
        var ids = pages.Keys.Order().ToArray();
        int physical = 0;
        foreach (int id in ids)
        {
            if (id == 1)
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(pages[0].AsSpan(44),
                    (Int(pages[0], 44) & ~Mask) | physical);
            else if (id is >= 2 and < 1027)
                SetAddress(pages[1], id - 2, physical);
            else if (id >= 1027)
                SetAddress(pages[2 + (id - 1027) / 1527], (id - 1027) % 1527, physical);
            physical++;
        }
        for (int i = 0; i < ids.Length; i++)
            EncodePage(pages[ids[i]], output.WritePage(i));
        return output;
    }

    // Reconstruct supported tables in dependency order. Never silently omit an
    // index, generated column or constraint from the destination.
    internal PageImage Rebuild(SqlCeConnectionStringBuilder options, bool useCreationDefault)
    {
        if (catalog.Any(r => Short(r, 15) is not (1 or 2 or 4 or 8)))
            throw new NotSupportedException("Unsupported catalog object.");
        int locale = options.InitialLcid == 0 || options.InitialLcid == -1 && !useCreationDefault
            ? pages.Locale : SqlCeEngine.CreationLocale(options);
        bool sensitive = options.ShouldSerialize("Case Sensitive") ? options.CaseSensitive : pages.CaseSensitive;
        var result = new Sdf(Empty(locale, options, sensitive), options);
        var systemTables = catalog.Where(r => Short(r, 15) == 1 && (r[13] & 1) != 0)
            .Select(r => Name(r, 1)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (systemTables.Any(name => name is not (TrackingTable or SequenceTable or DeletedRows)) ||
            systemTables.Count is not (0 or 3))
            throw new NotSupportedException("Unsupported or incomplete system schema.");
        var pending = catalog.Where(r => Short(r, 15) == 1).Select(r => Name(r, 1))
            .ToDictionary(name => name, name => Table(name, true), StringComparer.OrdinalIgnoreCase);
        var constraints = catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) != 3).ToLookup(r => Name(r, 0), StringComparer.OrdinalIgnoreCase);
        var defaults = catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) == 3)
            .ToLookup(r => Name(r, 0), StringComparer.OrdinalIgnoreCase);
        var deferred = new List<(string Table, ForeignKeyDefinition Key)>();
        while (pending.Count != 0)
        {
            // Keep the existing order for acyclic schemas. If no table is
            // ready, break the dependency cycle by postponing only references
            // whose parent has not been copied yet.
            string table = pending.Keys.FirstOrDefault(name => constraints[name].All(r =>
                Int(r, 61) != 2 || Same(name, Name(r, 7)) || !pending.ContainsKey(Name(r, 7)))) ?? pending.Keys.First();
            var source = pending[table];
            var keys = new List<KeyDefinition>();
            var references = new List<ForeignKeyDefinition>();
            foreach (var r in constraints[table])
            {
                if (Int(r, 61) != 2)
                {
                    var ix = source.Indexes.Single(i => Same(i.Name, Name(r, 5)));
                    if (!ix.Unique || ix.Primary != (Int(r, 61) == 0) || ix.Parts.Any(p => p.Descending))
                        throw new NotSupportedException("Unsupported constraint index.");
                    keys.Add(new(ix.Name, ix.Primary, ix.Parts.Select(p => source.Columns[p.Ordinal].Name).ToList()));
                    continue;
                }
                if (Int(r, 65) is < 0 or > 3 || Int(r, 69) is < 0 or > 3)
                    throw new NotSupportedException("Unsupported referential action.");
                string parentName = Name(r, 7);
                var parent = pending.GetValueOrDefault(parentName) ?? result.Table(parentName, true);
                var index = parent.Indexes.Single(i => Same(i.Name, Name(r, 6)));
                int start = 93 + (Short(r, 89) & 32767);
                if (start + index.Parts.Length * 20 != r.Length)
                    throw new InvalidDataException("Foreign key descriptor length mismatch.");
                var columns = Enumerable.Range(0, index.Parts.Length)
                    .Select(i => source.Columns[Int(r, start + 20 * i) & 4095].Name).ToList();
                var key = new ForeignKeyDefinition(Name(r, 1), columns, parentName,
                    index.Parts.Select(p => parent.Columns[p.Ordinal].Name).ToList(),
                    (ReferenceAction)Int(r, 65), (ReferenceAction)Int(r, 69));
                if (!Same(table, parentName) && pending.ContainsKey(parentName)) deferred.Add((table, key));
                else references.Add(key);
            }
            foreach (var ix in source.Indexes.Where(ix => !keys.Any(k => Same(k.Name!, ix.Name))))
            {
                if (ix.Primary) throw new InvalidDataException("Missing primary key constraint.");
                keys.Add(new(ix.Name, false, ix.Parts.Select(p => source.Columns[p.Ordinal].Name).ToList(),
                    ix.Unique, ix.Parts.Select(p => p.Descending).ToList(), Constraint: false));
            }
            var defaultNames = defaults[table].ToDictionary(r => Name(r, 9), r => Name(r, 1),
                StringComparer.OrdinalIgnoreCase);
            result.CreateTable(table, source.Columns.ToList(), keys, references, systemTables.Contains(table), defaultNames);
            var target = result.Table(table, true);
            if (source.Columns.FirstOrDefault(c => c.Identity != null) is { } generated)
            {
                var counter = IdentityCounter.Read(source.Root!, generated.Code);
                // Compact stores an int counter at column width even when a
                // previous narrowing retained the full bigint next value.
                if (generated.Code == CeType.Int)
                    counter = counter with { Value = unchecked((int)counter.Value) };
                counter.Write(target.Root!);
            }
            foreach (var row in source.Rows)
            {
                object[] values;
                try { values = source.DecodeStorage(row); }
                catch (InvalidDataException) when (PartialRecovery) { continue; }
                catch (SqlTypes.SqlTypeException) when (PartialRecovery) { continue; }
                var encoded = target.Encode(values);
                var decoded = target.DecodeStorage(encoded);
                if (!Collections.StructuralComparisons.StructuralEqualityComparer.Equals(values, decoded))
                    throw new InvalidDataException("A column value changed during conversion.");
                target.Rows.Add(encoded);
            }
            result.Save(target);
            pending.Remove(table);
        }
        // ALTER-style creation checks all copied rows before publication.
        foreach (var (table, key) in deferred) result.CreateForeignKey(table, key);
        if (Int(result.pages[0], 24) < Int(pages[0], 24))
        {
            // Preserve the high water mark for existing row versions.
            pages[0].AsSpan(24, sizeof(int)).CopyTo(result.pages[0].AsSpan(24));
            result.Store(result.pages[0]);
        }
        if (systemTables.Contains(SequenceTable))
        {
            // Rebuilding tables is not a user transaction. Retain the source's
            // next CSN so the next writer cannot reuse a committed sequence.
            pages[0].AsSpan(176, sizeof(long)).CopyTo(result.pages[0].AsSpan(176));
            result.Store(result.pages[0]);
        }
        return result.Image;
    }
}
