namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal void VerifyRows()
    {
        foreach (var descriptor in catalog.Where(r => Short(r, 15) == 1))
        {
            var heap = Table(Name(descriptor, 1), false);
            foreach (var row in heap.Rows) heap.Decode(row);
        }
    }

    // Only the header and map pages contain physical addresses. Preserve logical
    // IDs so row pointers, indexes and large value references stay intact.
    internal byte[] PackPages()
    {
        int count = Math.Min(Image.Length / Size, (pages.Count + 15) / 16 * 16);
        Image = new byte[checked(count * Size)];
        int physical = 0;
        foreach (int id in pages.Keys.Order())
        {
            offsets[id] = physical * Size;
            if (id == 1)
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(pages[0].AsSpan(44),
                    (Int(pages[0], 44) & ~Mask) | physical);
            else if (id is >= 2 and < 1027)
                SetAddress(pages[1], id - 2, physical);
            else if (id >= 1027)
                SetAddress(pages[2 + (id - 1027) / 1527], (id - 1027) % 1527, physical);
            physical++;
        }
        foreach (var page in pages.Values) Store(page);
        return Image;
    }

    // Reconstruct supported tables in dependency order. Never silently omit an
    // index, generated column or constraint from the destination.
    internal byte[] Rebuild(SqlCeConnectionStringBuilder options)
    {
        if (catalog.Any(r => Short(r, 15) is not (1 or 2 or 4 or 8)))
            throw new NotSupportedException("Unsupported catalog object.");
        int locale = options.InitialLcid == -1 ? Int(pages[0], 40) : options.InitialLcid;
        if (locale <= 0 || locale is 127 or 4096) throw new ArgumentOutOfRangeException(nameof(options.InitialLcid));
        var result = new Sdf(Empty(locale, options.Password), options);
        var systemTables = catalog.Where(r => Short(r, 15) == 1 && (r[13] & 1) != 0)
            .Select(r => Name(r, 1)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (systemTables.Any(name => name is not (TrackingTable or SequenceTable or DeletedRows)) ||
            systemTables.Count is not (0 or 3))
            throw new NotSupportedException("Unsupported or incomplete system schema.");
        var pending = catalog.Where(r => Short(r, 15) == 1).Select(r => Name(r, 1))
            .ToDictionary(name => name, name => Table(name, true), StringComparer.OrdinalIgnoreCase);
        var constraints = catalog.Where(r => Short(r, 15) == 8 && Int(r, 61) != 3).ToLookup(r => Name(r, 0), StringComparer.OrdinalIgnoreCase);
        while (pending.Count != 0)
        {
            string table = pending.Keys.FirstOrDefault(name => constraints[name].All(r =>
                Int(r, 61) != 2 || Same(name, Name(r, 7)) || !pending.ContainsKey(Name(r, 7)))) ??
                throw new NotSupportedException("Cyclic foreign keys cannot be rebuilt.");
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
                var parent = Same(table, Name(r, 7)) ? source : result.Table(Name(r, 7), true);
                var index = parent.Indexes.Single(i => Same(i.Name, Name(r, 6)));
                int start = 93 + (Short(r, 89) & 32767);
                if (start + index.Parts.Length * 20 != r.Length)
                    throw new InvalidDataException("Foreign key descriptor length mismatch.");
                var columns = Enumerable.Range(0, index.Parts.Length)
                    .Select(i => source.Columns[Int(r, start + 20 * i) & 4095].Name).ToList();
                references.Add(new(Name(r, 1), columns, Name(r, 7),
                    index.Parts.Select(p => parent.Columns[p.Ordinal].Name).ToList(),
                    (ReferenceAction)Int(r, 65), (ReferenceAction)Int(r, 69)));
            }
            foreach (var ix in source.Indexes.Where(ix => !keys.Any(k => Same(k.Name!, ix.Name))))
            {
                if (ix.Primary) throw new InvalidDataException("Missing primary key constraint.");
                keys.Add(new(ix.Name, false, ix.Parts.Select(p => source.Columns[p.Ordinal].Name).ToList(),
                    ix.Unique, ix.Parts.Select(p => p.Descending).ToList(), Constraint: false));
            }
            result.CreateTable(table, source.Columns.ToList(), keys, references, systemTables.Contains(table));
            var target = result.Table(table, true);
            if (source.Columns.Any(c => c.Identity != null))
                Identity.SetNext(target.Root!, Identity.Next(source.Root!));
            foreach (var row in source.Rows)
            {
                object[] values;
                try { values = source.Decode(row); }
                catch (InvalidDataException) when (PartialRecovery) { continue; }
                catch (SqlTypes.SqlTypeException) when (PartialRecovery) { continue; }
                var encoded = target.Encode(values);
                var decoded = target.Decode(encoded);
                if (!Collections.StructuralComparisons.StructuralEqualityComparer.Equals(values, decoded))
                    throw new InvalidDataException("A column value changed during conversion.");
                target.Rows.Add(encoded);
            }
            result.Save(target);
            pending.Remove(table);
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
