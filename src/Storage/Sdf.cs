using static System.Buffers.Binary.BinaryPrimitives;
using System.Text;
using System.Numerics;
using System.Runtime.InteropServices;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    const int Size = 4096;
    const int Mask = 0xfffff;
    readonly SnapshotPages pages;
    readonly bool heapPagesInIdOrder;
    readonly List<byte[]> catalog = new();
    readonly List<int> catalogPointers = new();
    internal TextSort Collation => pages.CaseSensitive ? CatalogCollation | TextSort.CaseSensitive : CatalogCollation;
    TextSort CatalogCollation => SortForLocale(pages.Locale);
    internal static TextSort SortForLocale(int locale) => locale switch
    {
        1031 or 1032 or 1033 or 1040 or 1043 or 1046 or 1059 or 2055 or 2057 or 2070 or 3079 or 3081 or 4105 => TextSort.Standard,
        1036 or 2060 or 3084 or 4108 or 5132 or 6156 => TextSort.French,
        1026 or 1049 => TextSort.CyrillicShortI,
        1058 => TextSort.Ukrainian,
        1035 or 1053 or 2077 => TextSort.Swedish,
        1030 => TextSort.Danish,
        1044 or 2068 => TextSort.Norwegian,
        1039 => TextSort.Icelandic,
        _ => TextSort.Fallback
    };
    PageImage image;
    internal PageImage Image
    {
        get
        {
            if (committed != null) return committed.Image;
            // Allocation changes and full rewrites require a private page image.
            if (origin != null)
            {
                image = origin.Image.Fork();
                foreach (var (offset, page) in changes!) page.CopyTo(image.WritePage(offset));
                origin = null;
                changes = null;
            }
            return image;
        }
        private set => image = value;
    }

    readonly PageCipher? cipher;
    readonly RepairOption? repair;
    readonly HashSet<int> damaged = [];
    bool PartialRecovery => repair is RepairOption.RecoverAllPossibleRows or RepairOption.DeleteCorruptedRows;
    bool DiscardPage(int id) => repair == RepairOption.DeleteCorruptedRows && damaged.Contains(id);

    internal static PageImage Empty(int locale, SqlCeConnectionStringBuilder options, bool? caseSensitive = null)
    {
        // CE 4 starts with one 64 KiB extent. Pages 5 through 15 are free.
        var image = new PageImage(16 * Size);
        var cipher = options.Password.Length == 0 ? null :
            new PageCipher(options.Password, options.EncryptionMode == "Engine Default");
        void Initialize(int physical, int logical, int kind, params (int Offset, int Value)[] fields)
        {
            var page = new byte[Size];
            WriteInt32LittleEndian(page.AsSpan(4), kind << 20 | logical);
            foreach (var (offset, value) in fields)
                WriteInt32LittleEndian(page.AsSpan(offset), value);
            if (kind == 0) cipher?.Initialize(page);
            WriteUInt32LittleEndian(page, Checksum(page));
            page.CopyTo(image.WritePage(physical));
            if (kind > 2) cipher?.Page(page, image.WritePage(physical), true);
        }

        // Format version, initial counters, locale, root address and CE 4 defaults.
        Initialize(0, 0, 0, (0x10, 4_000_000), (0x14, 1), (0x18, 1), (0x20, 1),
            (0x28, locale), (0x2c, 1), (0x30, 4), (0x34, 0x122ac), (0x38, (caseSensitive ?? options.CaseSensitive) ? 4 : 0),
            (0x40, 0x3f), (0x44, 0x24a), (0x48, 0x040a000f),
            (0xac, 0x60502), (0xb0, 1), (0xc0, 1), (0x224, 1));
        Initialize(1, 1, 1, (16, 2), (4088, 1));
        Initialize(2, 2, 2, (16, 3 | (4 << 20)), (4088, 2));
        Initialize(3, 1027, 3); // __SysObjects table
        Initialize(4, 1028, 6, (16, 1027)); // catalog index
        return image;
    }

    internal Sdf(PageImage image, SqlCeConnectionStringBuilder options, bool upgrade = false,
        RepairOption? repair = null, Sdf? previous = null, bool writable = false, FileVersion? version = null)
    {
        pages = new SnapshotPages(writable);
        this.repair = repair;
        this.image = image;
        committed = version;
        if (image.Length < Size || image.Length % Size != 0)
            throw new InvalidDataException("Invalid SDF length.");
        var header = LoadMetadata(0, 0, 0, options.DataSource);
        if (!header.AsSpan().ContainsAnyExcept((byte)0))
        {
            if (committed == null) throw new InvalidDataException("Missing database header.");
            string path = Path.GetFullPath(options.DataSource);
            var error = new SqlCeError(25127, -2147467259,
                $"Invalid provider type. [ Db version = 0,Requested version = 1,File name = {Path.GetFileName(path)} ]",
                [path, "", ""]);
            error.NumericErrorParameters[1] = 1;
            throw new SqlCeException(error);
        }
        bool legacy = Int(header, 16) == 3_505_053 && Int(header, 48) == 0x50003;
        if (legacy && !upgrade)
            throw SqlCeException.FromError(new SqlCeError(25138, -2147467259,
                "The database file has been created by an earlier version of SQL Server Compact. " +
                "Please upgrade using SqlCeEngine.Upgrade() method.", ["", "", ""]));
        if (!legacy && (Int(header, 16) != 4_000_000 || Int(header, 48) != 4))
            throw new NotSupportedException("Unsupported SQL CE version.");
        if (upgrade && !legacy)
            throw new SqlCeException(new SqlCeError(25169, -2147467259,
                "Database upgrade is not required, the database is already in a compatible format. " +
                $"[ Db name = {options.DataSource} ]", [options.DataSource, "", ""]));
        cipher = PageCipher.Open(header, options);
        int rootPhysical = Int(header, 44) & Mask;
        // The first extent is already resident. A large sparse file can
        // have very few allocation maps despite its physical length.
        var root = rootPhysical < 16 ? LoadMetadata(1, rootPhysical, 1, options.DataSource) : null;
        using var mapped = committed != null && previous == null
            ? image.CaptureMappedInput(cipher == null && committed.Pages.IsEmpty,
                Length <= 64L * 1024 * 1024 || root != null && HasDensePrefix(root)) : null;

        // The password has been verified independently for this snapshot.
        // Never reuse decoded bytes across a change of encryption parameters.
        if (previous != null && !header.AsSpan(76, 136).SequenceEqual(previous.Encoded(0).Slice(76, 136)))
            previous = null;
        bool useViews = !writable && (committed != null && cipher == null ||
            image.Cache is { } cache && image.Length > (long)cache.Capacity * PageImage.Extent);
        bool borrowIndexes = !writable && cipher == null && committed != null && previous == null;
        Span<byte> decoded = stackalloc byte[Size];
        root ??= LoadMetadata(1, rootPhysical, 1, options.DataSource);
        // Avoid repeated dictionary growth on the initial map walk. Bound the
        // estimate for sparse files and never size from an unverified page ID.
        if (committed != null && previous == null && Length >= 256 * Size)
        {
            int limit = (int)Math.Min(Length / Size, 16384);
            int capacity = 2; // Header and root
            for (int i = 0; i < 1025 && capacity < limit; i++)
                if (Address(root, i) != 0) capacity += 1 + 1527;
            pages.Reserve(Math.Min(capacity, limit));
        }
        // A first point commit needs the occupied addresses. Capture them
        // while walking the maps instead of enumerating the directory again.
        if (committed != null && !writable && Length > 1024L * Size)
        {
            activeAddresses = new uint[(Length / Size + 31) / 32];
            int rootAddress = Int(header, 44) & Mask;
            activeAddresses[0] = 1;
            activeAddresses[rootAddress >> 5] |= 1U << (rootAddress & 31);
        }
        for (int i = 0; i < 1025; i++)
        {
            int address = Address(root, i);
            if (address == 0) continue;
            var map = LoadMetadata(i + 2, address, 2, options.DataSource);
            if (mapped != null) image.ActiveMap(map);
            if (activeAddresses != null) activeAddresses[address >> 5] |= 1U << (address & 31);
            for (int j = 0; j < 1527; j++)
            {
                int physical = Address(map, j);
                if (physical == 0) continue;
                int id = 1027 + i * 1527 + j;
                if (physical >= Length / Size) throw new InvalidDataException("Page outside file.");
                if (activeAddresses != null) activeAddresses[physical >> 5] |= 1U << (physical & 31);
                if (previous != null && previous.pages.TryPhysical(id, out int old) && old == physical)
                {
                    bool shared = committed != null && previous.committed != null &&
                        image.SharesExtent(previous.image, physical) &&
                        !committed.Pages.ContainsKey(physical) && !previous.committed.Pages.ContainsKey(physical);
                    if (shared && pages.RebindView(id, previous.pages, image, cipher, physical) ||
                        (shared || Encoded(physical).SequenceEqual(previous.Encoded(physical))) && pages.Reuse(id, previous.pages))
                        continue;
                }
                // Only verified plaintext pages can carry cached metadata.
                // Match the logical ID before borrowing heap and index leaves.
                var info = image.Prechecked(physical);
                if (useViews && (info.Tag & Mask) == id &&
                    (info.Tag >> 20 == 4 || borrowIndexes && id > 1028 && info.Owner == -6))
                {
                    pages.AddView(id, image, null, physical, info.Owner, info.Heads);
                    continue;
                }
                scoped ReadOnlySpan<byte> page = default;
                if ((useViews || writable) && committed?.Pages.ContainsKey(physical) != true)
                    page = image.ReadPage(physical);
                int encodedKind = page.IsEmpty ? -1 : Int(page, 4) >> 20;
                if (encodedKind is 5 or 9 || useViews && encodedKind == 4 ||
                    borrowIndexes && encodedKind == 6 && id > 1028 && Int(page, 16) >>> 12 == 0)
                {
                    if (cipher != null)
                    {
                        page[..16].CopyTo(decoded);
                        cipher.Page(page, decoded, false);
                        page = decoded;
                    }
                    ValidatePage(page, id, physical, null);
                    int kind = Int(page, 4) >> 20;
                    int owner = kind == 4 ? Int(page, 16) & Mask : -kind;
                    int count = Int(page, 20) & 4095;
                    // Defer malformed slot errors to the record reader as before.
                    int heads = kind == 4 && count <= (Size - 24) / 4 ? CountHeads(page, count) : -1;
                    pages.AddView(id, image, cipher, physical, owner, heads);
                }
                else Load(id, physical);
            }
        }
        // The map walk adds data pages in logical ID order. Writable
        // directories and snapshots forked during publication can reuse slots.
        heapPagesInIdOrder = version != null && !writable && repair == null;
        if (repair != null)
        {
            if (!pages.TryGetValue(1027, out var catalogRoot) || Int(catalogRoot, 4) >> 20 != 3)
                throw new InvalidDataException("Missing catalog root.");
            DirectoryBitmap(catalogRoot, Leaves(1027).ToList());
        }
        catalog.AddRange(Records(1027, catalogPointers));
        if (catalog.Any(r => r.Length < 93 || Int(r, 4) != 38))
            throw new NotSupportedException("Unsupported catalog layout.");
        if (repair != null)
        {
            if (catalog.Count != Int(pages[1027], 388))
                throw new InvalidDataException("Catalog row count mismatch.");
            if (Leaves(1027).Any(p => damaged.Contains(Int(p, 4) & Mask)))
            {
                if (damaged.Contains(1028)) throw new InvalidDataException("Catalog and catalog index are damaged.");
                ValidateCatalog();
            }
        }
    }

    static bool HasDensePrefix(byte[] root)
    {
        // Ten consecutive maps span about 60 MiB of logical pages.
        // This is only a read-ahead hint. Validate every map below.
        for (int i = 0; i < 10; i++)
            if (Address(root, i) == 0) return false;
        return true;
    }

    internal static int Address(ReadOnlySpan<byte> map, int slot) =>
        (int)(ReadUInt64LittleEndian(map[(16 + slot / 3 * 8)..]) >> (slot % 3 * 20)) & Mask;

    byte[] Load(int id, int physical, int? type = null)
    {
        var page = DecodePage(id, physical, type);
        pages.Add(id, page, physical);
        return page;
    }

    byte[] DecodePage(int id, int physical, int? type)
    {
        if (physical >= Length / Size)
            throw new InvalidDataException("Page outside file.");
        byte[] page = Encoded(physical).ToArray();
        int tag = Int(page, 4);
        if (tag >> 20 > 2) cipher?.Page(Encoded(physical), page, false);
        ValidatePage(page, id, physical, type);
        return page;
    }

    void ValidatePage(ReadOnlySpan<byte> page, int id, int physical, int? type)
    {
        int tag = Int(page, 4);
        int kind = tag >> 20;
        if ((tag & Mask) != id || (type.HasValue && kind != type))
            throw new InvalidDataException($"Invalid SDF page {id} at {physical}.");
        if ((tag == 0 || image.Prechecked(physical).Tag != tag) && !ValidChecksum(page))
        {
            // Index contents can be rebuilt entirely from the catalog and heap.
            // Never guess the mapping of a damaged header or allocation map.
            if (repair == null || kind != 6 && (!PartialRecovery || kind is not (3 or 4 or 5 or 9)))
                throw new InvalidDataException($"Invalid SDF page {id} at {physical}.");
            damaged.Add(id);
        }
    }

    internal static PageImage.CheckedPage CheckPage(ReadOnlySpan<byte> page)
    {
        if (!ValidChecksum(page)) return default;
        int tag = Int(page, 4);
        int kind = tag >> 20;
        if (kind != 4)
            return new(tag, kind == 6 && Int(page, 16) >>> 12 == 0 ? -6 : 0, -1);
        int count = Int(page, 20) & 4095;
        return new(tag, Int(page, 16) & Mask, count <= (Size - 24) / 4 ? CountHeads(page, count) : -1);
    }

    internal static bool ValidChecksum(ReadOnlySpan<byte> page) => ReadUInt32LittleEndian(page) == Checksum(page);

    static uint Checksum(ReadOnlySpan<byte> page) => ComputeChecksum(page[4..]);

    static readonly Vector<uint> LaneWeights = new(
        Enumerable.Range(1, Vector<uint>.Count).Reverse().Select(i => (uint)i).ToArray());

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    static uint ComputeChecksum(ReadOnlySpan<byte> bytes)
    {
        ulong first = 0, second = 0;
        if (Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian && bytes.Length is >= 128 and <= Size)
        {
            // Each word contributes once per later block, then once for
            // each remaining position in its own block (including itself).
            // At most 256 blocks of 8 words fit in one page. Even with
            // all bits set, 2 * 65535 * (0 + ... + 255) fits in a uint.
            var words = MemoryMarshal.Cast<byte, ushort>(bytes);
            int width = Vector<ushort>.Count;
            var low = Vector<uint>.Zero;
            var high = Vector<uint>.Zero;
            var prior = Vector<uint>.Zero;
            int used = 0;
            while (used <= words.Length - width)
            {
                var block = Vector.LoadUnsafe(ref MemoryMarshal.GetReference(words), (nuint)used);
                prior += low + high;
                low += Vector.WidenLower(block);
                high += Vector.WidenUpper(block);
                used += width;
            }
            first = Vector.Sum(low + high);
            second = (Vector.Sum(Vector.WidenLower(prior)) + Vector.Sum(Vector.WidenUpper(prior))) * (uint)width
                + Vector.Dot(low + high, LaneWeights) + (ulong)Vector.Sum(low) * (uint)Vector<uint>.Count;
            bytes = bytes[(used * 2)..];
        }
        for (int i = 0; i + 1 < bytes.Length; i += 2)
        {
            first += ReadUInt16LittleEndian(bytes[i..]);
            second += first;
        }
        if ((bytes.Length & 1) != 0)
        {
            first += bytes[^1];
            second += first;
        }
        return (uint)((first % 65535) * 65535 + second % 65535);
    }

    static int Int(ReadOnlySpan<byte> b, int i) => ReadInt32LittleEndian(b[i..]);
    static int Short(byte[] b, int i) => ReadUInt16LittleEndian(b.AsSpan(i));

    IEnumerable<byte[]> Leaves(int owner) =>
        pages.Leaves(owner);

    List<byte[]> Records(int owner, List<int>? pointers = null)
    {
        // A record pointer uses the logical page ID above the 12-bit slot number.
        bool salvage = owner != 1027 && PartialRecovery;
        var heads = new List<byte[]>();
        var fragments = new Dictionary<int, byte[]>();
        foreach (var memory in pages.ReadLeaves(owner))
        {
            var page = memory.Span;
            if (salvage && DiscardPage(Int(page, 4) & Mask)) continue;
            int count = Int(page, 20) & 4095;
            int limit = Size - count * 4;
            if (limit < 24)
            {
                if (salvage) continue;
                throw new InvalidDataException("Invalid slot count.");
            }
            for (int i = 0; i < count; i++)
            {
                int slot = Int(page, Size - 4 * (i + 1));
                int flags = slot >> 24;
                if ((flags & 1) != 0) continue;
                int start = 24 + (slot & 4095);
                int length = slot >> 12 & 4095;
                if (length < 4 || start + length > limit)
                {
                    if (salvage) continue;
                    throw new InvalidDataException("Invalid record bounds.");
                }
                byte[] chunk = page.Slice(start, length).ToArray();
                if (flags == 2)
                {
                    heads.Add(chunk);
                    pointers?.Add((Int(page, 4) & Mask) << 12 | i);
                }
                else if (flags == 0) fragments.Add(Int(page, 4) << 12 | i, chunk);
                else if (!salvage || !damaged.Contains(Int(page, 4) & Mask))
                    throw new NotSupportedException("Unsupported record flags.");
            }
        }

        for (int i = 0; i < heads.Count; i++)
        {
            int next = Int(heads[i], 0);
            if (next == 0) continue;
            using var row = new MemoryStream();
            row.Write(heads[i]);
            do
            {
                if (!fragments.Remove(next, out var chunk) || row.Length + chunk.Length - 4 > 65536)
                {
                    if (salvage) break;
                    throw new InvalidDataException("Broken or cyclic record chain.");
                }
                row.Write(chunk.AsSpan(4));
                next = Int(chunk, 0);
            } while (next != 0);
            if (next != 0)
            {
                heads[i] = [];
                continue;
            }
            heads[i] = row.ToArray();
            Array.Clear(heads[i], 0, 4);
        }
        if (salvage) heads.RemoveAll(r => r.Length == 0);
        else if (fragments.Count != 0) throw new InvalidDataException("Unreferenced record fragment.");
        return heads;
    }

    static ReadOnlySpan<byte> NameBytes(byte[] r, int index, out Encoding encoding)
    {
        int start = 93 + (Short(r, 73 + index * 2) & 0x7fff);
        int end = index == 9 ? r.Length : 93 + (Short(r, 75 + index * 2) & 0x7fff);
        if (start >= end || end > r.Length) throw new InvalidDataException("Invalid catalog name.");
        encoding = (Short(r, 73 + index * 2) & 0x8000) != 0 ? Encoding.Latin1 : Encoding.Unicode;
        return r.AsSpan(start, end - start);
    }

    static string Name(byte[] r, int index)
    {
        var bytes = NameBytes(r, index, out var encoding);
        return encoding.GetString(bytes).TrimEnd('\0');
    }

    internal Heap Table(string name, bool write, List<int>? pointers = null, bool indexOnly = false, bool pointWrite = false)
    {
        if (batches.TryGetValue(name, out var batch)) return batch.Heap;
        bool Matches(string other) => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);
        var table = catalog.SingleOrDefault(r => Short(r, 15) == 1 && Matches(Name(r, 1)))
            ?? throw new SqlCeException(new SqlCeError(0, -2147217865,
                $"The specified table does not exist. [ {name} ]", [name, "", ""]));
        int owner = Int(table, 31);
        if (owner <= 1028 || !pages.TryGetValue(owner, out var root) || Int(root, 4) >> 20 != 3)
            throw new InvalidDataException("Invalid table root.");
        var columns = catalog.Where(r => Short(r, 15) == 4 && Matches(Name(r, 0)))
            .OrderBy(r => Short(r, 25))
            .Select(r => new Column(Name(r, 1), (CeType)Short(r, 45), Short(r, 47), Short(r, 53),
                (r[13] & 16) != 0, r[49], r[50], Identity.Read(r, root), ReadDefault(r), (r[13] & 1) != 0, IsRowGuid(r),
                Collation)).ToArray();
        if (pointWrite && CanWriteLocally(name, columns)) indexOnly = true;
        var heap = new Heap(columns, indexOnly ? [] : Records(owner, pointers), write ? root : null, indexOnly ? owner : null)
        {
            Name = name,
            StatisticsOwner = owner,
            LongValues = columns.Any(c => c.Long) ? new LargeValues(this, root) : null
        };
        heap.ExpandOlderRows();
        if (!write) return heap;
        if (!Same(name, ObjectTable) && HasTable(ObjectTable))
            foreach (var rule in Checks(name)) heap.CheckRow += Statement.BindCheck(this, heap, rule);
        if (repair != null)
        {
            DirectoryBitmap(root, Leaves(owner).ToList());
            if (!PartialRecovery && heap.Rows.Count != Int(root, 388))
                throw new InvalidDataException("Table row count mismatch.");
        }
        if (!PartialRecovery) heap.LongValues?.ValidateOwnership(heap);
        var objects = catalog.Where(r => Short(r, 15) != 1 && Matches(Name(r, 0))).ToArray();
        if (objects.Any(r => Short(r, 15) is not (2 or 4 or 8) ||
                Short(r, 15) == 4 && Short(r, 51) != 1000 && !IsRowGuid(r) &&
                !(Short(r, 51) == 2 && r[45] == (byte)CeType.RowVersion) && Identity.Read(r, root) == null) ||
            catalog.Any(r => Short(r, 15) == 8 && Int(r, 61) is not (0 or 1 or 2 or 3)))
            throw new NotSupportedException("Unsupported constraint or generated column.");
        heap.Indexes = objects.Where(r => Short(r, 15) == 2).Select(r => ReadIndex(r, columns)).ToArray();
        if (heap.Indexes.Length != Int(root, 308) ||
            objects.Where(r => Short(r, 15) == 8 && Int(r, 61) is 0 or 1).Any(r =>
                !heap.Indexes.Any(ix => ix.Unique && ix.Name == Name(r, 1))))
            throw new NotSupportedException("Incomplete index or constraint metadata.");
        return heap;
    }

    static void SetAddress(Span<byte> page, int slot, int address)
    {
        var field = page[(16 + slot / 3 * 8)..];
        int shift = slot % 3 * 20;
        ulong value = ReadUInt64LittleEndian(field) & ~((ulong)Mask << shift);
        WriteUInt64LittleEndian(field, value | ((ulong)address << shift));
    }

    void Store(byte[] page)
    {
        int offset = pages.Physical(Int(page, 4) & Mask);
        Span<byte> target = changes == null ? Image.WritePage(offset) : changes[offset] = new byte[Size];
        EncodePage(page, target);
    }

    void EncodePage(byte[] page, Span<byte> target)
    {
        WriteUInt32LittleEndian(page, Checksum(page));
        page.CopyTo(target);
        if (Int(page, 4) >> 20 > 2) cipher?.Page(page, target, true);
    }

    readonly Queue<int> released = new();
    int nextPhysical;
    int allocationHint;

    void ReservePages(int count)
    {
        if (nextPhysical == 0) nextPhysical = pages.Addresses.Max() + 1;
        int required = checked(nextPhysical + Math.Max(0, count - released.Count));
        Image.Grow(((required + 15L) / 16) * 16 * Size);
    }

    byte[] NewPage(int logical, int kind, int owner, byte[]? scratch = null)
    {
        ReservePages(1);
        int physical = released.TryDequeue(out int free) ? free : nextPhysical++;
        if (physical > Mask) throw new NotSupportedException("SDF page limit reached.");
        if (scratch != null) Array.Clear(scratch);
        var page = scratch ?? new byte[Size];
        WriteInt32LittleEndian(page.AsSpan(4), kind << 20 | logical);
        WriteInt32LittleEndian(page.AsSpan(16), owner);
        pages.Add(logical, page, physical);
        return page;
    }

    byte[] AllocatePage(int kind, int owner, byte[]? scratch = null)
    {
        while (allocationHint < Mask - 1027)
        {
            int logical = 1027 + allocationHint;
            int group = allocationHint / 1527, slot = allocationHint % 1527;
            allocationHint++;
            if (!pages.TryGetValue(group + 2, out var map))
            {
                map = NewPage(group + 2, 2, 0);
                var root = pages[1];
                SetAddress(root, group, pages.Physical(group + 2));
                Store(root);
            }
            if (Address(map, slot) != 0) continue;
            var page = NewPage(logical, kind, owner, scratch);
            SetAddress(map, slot, pages.Physical(logical));
            WriteInt32LittleEndian(map.AsSpan(4088), Int(map, 4088) + 1);
            Store(map);
            return page;
        }
        throw new NotSupportedException("No logical page IDs available.");
    }

    void ReleasePage(int id)
    {
        if (nextPhysical == 0) nextPhysical = pages.Addresses.Max() + 1;
        if (id < 1029) throw new InvalidDataException("Invalid page release.");
        var map = pages[2 + (id - 1027) / 1527];
        int slot = (id - 1027) % 1527;
        if (Address(map, slot) == 0 || !pages.TryPhysical(id, out int offset))
            throw new InvalidDataException("Page is already free.");
        SetAddress(map, slot, 0);
        WriteInt32LittleEndian(map.AsSpan(4088), Int(map, 4088) - 1);
        Store(map);
        Image.WritePage(offset).Clear();
        pages.Remove(id);
        statisticsSaved.Remove(id);
        released.Enqueue(offset);
        allocationHint = Math.Min(allocationHint, id - 1027);
    }

    const int BitmapBits = (Size - 32) * 8;

    // The indirect flag selects 33 packed pointers. Slot numbers are logical
    // page ranges, so a table created late in a file can start with empty slots.
    Dictionary<int, byte[]> ReadBitmaps(byte[] root, int first)
    {
        var maps = new Dictionary<int, byte[]>();
        for (int group = 0; group < 33; group++)
        {
            int id = Address(root, first + group);
            if (id == 0) continue;
            if (!pages.TryGetValue(id, out var map) || Int(map, 4) >> 20 != 8 || maps.ContainsValue(map))
                throw new InvalidDataException("Invalid directory bitmap.");
            int count = 0;
            foreach (ulong word in MemoryMarshal.Cast<byte, ulong>(map.AsSpan(32)))
                count += BitOperations.PopCount(word);
            if (count != Short(map, 16)) throw new InvalidDataException("Directory bitmap count mismatch.");
            maps.Add(group, map);
        }
        return maps;
    }

    void SaveBitmaps(byte[] root, int first, Dictionary<int, byte[]> maps, IEnumerable<int> ids)
    {
        var groups = ids.ToLookup(id => id / BitmapBits, id => id % BitmapBits);
        foreach (int obsolete in maps.Keys.Where(k => !groups.Contains(k)).ToArray())
        {
            ReleasePage(Int(maps[obsolete], 4) & Mask);
            maps.Remove(obsolete);
        }
        foreach (var group in groups)
        {
            if (!maps.TryGetValue(group.Key, out var map))
                maps.Add(group.Key, map = AllocatePage(8, 0));
            SetAddress(root, first + group.Key, Int(map, 4) & Mask);
            Array.Clear(map, 16, Size - 16);
            WriteUInt16LittleEndian(map.AsSpan(16), (ushort)group.Count());
            WriteUInt16LittleEndian(map.AsSpan(18), (ushort)group.Min());
            WriteUInt16LittleEndian(map.AsSpan(20), (ushort)group.Max());
            foreach (int bit in group) map[32 + bit / 8] |= (byte)(1 << (bit % 8));
            Store(map);
        }
    }

    Dictionary<int, byte[]>? DirectoryBitmap(byte[] root, List<byte[]> leaves) =>
        DirectoryBitmap(root, leaves.Select(p => Int(p, 4) & Mask).ToHashSet());

    // IDs from the snapshot directory are unique. Validate bitmap membership
    // and cardinality in one pass without allocating a set for large heaps.
    Dictionary<int, byte[]>? DirectoryBitmap(byte[] root, IEnumerable<int> ids)
    {
        int expected = Int(root, 16);
        if (Int(root, 20) == 0)
        {
            var inline = ids as HashSet<int> ?? ids.ToHashSet();
            if (expected != inline.Count) throw new InvalidDataException("Heap directory count mismatch.");
            if (inline.Count > 33 || !inline.SetEquals(
                Enumerable.Range(0, inline.Count).Select(i => Address(root, 3 + i))))
                throw new InvalidDataException("Invalid inline heap directory.");
            return null;
        }
        if (Int(root, 20) != 1) throw new NotSupportedException("Unsupported heap directory.");
        var maps = ReadBitmaps(root, 3);
        if (maps.Values.Sum(m => Short(m, 16)) != expected)
            throw new InvalidDataException("Heap bitmap count mismatch.");
        int count = 0;
        foreach (int id in ids)
        {
            count++;
            int bit = id % BitmapBits;
            if (!maps.TryGetValue(id / BitmapBits, out var map) || (map[32 + bit / 8] & (1 << (bit % 8))) == 0)
                throw new InvalidDataException("Heap bitmap mismatch.");
        }
        if (count != expected) throw new InvalidDataException("Heap directory count mismatch.");
        return maps;
    }

    // A freed logical page can precede existing leaves. Native scans expect
    // sorted addresses even when the new row is packed at the end of the heap.
    static void InsertHeapAddress(byte[] root, int count, int id)
    {
        int slot = 3 + count;
        while (slot > 3)
        {
            int previous = Address(root, slot - 1);
            if (previous < id) break;
            SetAddress(root, slot--, previous);
        }
        SetAddress(root, slot, id);
    }

    void SaveDirectory(byte[] root, List<int> leaves, Dictionary<int, byte[]>? maps)
    {
        WriteInt32LittleEndian(root.AsSpan(16), leaves.Count);
        if (leaves.Count <= 32 && maps == null) return;
        Array.Clear(root, 24, 88);
        WriteInt32LittleEndian(root.AsSpan(20), 1);
        SaveBitmaps(root, 3, maps ?? [], leaves);
    }

    internal void Save(Heap heap, bool deleting = false, HashSet<string>? path = null, bool updating = false,
        List<int>? physicalSlots = null)
    {
        byte[] root = heap.Root ?? throw new InvalidOperationException();
        var changes = updating ? UpdatedKeys(heap) : null;
        if (deleting && path == null && heap.Name != null)
            CheckReferences(heap.Name, false, new(StringComparer.OrdinalIgnoreCase));
        int owner = Int(root, 4) & Mask;
        var leaves = pages.LeafIds(owner).ToList();
        var bitmap = DirectoryBitmap(root, leaves);
        int existing = leaves.Count;
        byte[]? scratch = null;

        byte[] GetPage(int index)
        {
            if (index < leaves.Count) return pages[leaves[index]];
            var page = AllocatePage(4, owner, scratch);
            scratch = null;
            int id = Int(page, 4) & Mask;
            leaves.Add(id);
            if (bitmap == null && index < 32) InsertHeapAddress(root, index, id);
            return page;
        }

        // Every continuation starts at slot zero of the next page. Keep ordinary
        // records together when possible so small rows remain independently readable.
        int index = 0, used = 0, slots = 0;
        byte[] StartPage()
        {
            var page = GetPage(index);
            WriteInt32LittleEndian(page.AsSpan(16), owner);
            Array.Clear(page, 20, Size - 20);
            used = slots = 0;
            return page;
        }

        void EndPage(byte[] page)
        {
            WriteInt32LittleEndian(page.AsSpan(20), used << 12 | slots);
            Store(page);
            // Allocation has already forked the image. Only recycle new
            // pages after Store, including when a continuation is pending.
            if (index >= existing)
            {
                pages.StoreView(leaves[index], Image, cipher, owner);
                scratch = page;
            }
            index++;
        }

        // The catalog keeps every physical slot for metadata backlinks.
        // Rebuilt indexes consume row addresses in order, one page at a time.
        var pointers = new RowPointers(physicalSlots);
        byte[]? current = null;
        var rows = heap.ReadRows();
        for (int i = 0; i < heap.RowCount; i++)
        {
            var record = rows.Next();
            if (current != null && used + record.Length + (slots + 1) * 4 > Size - 24)
            {
                EndPage(current);
                current = null;
            }
            current ??= StartPage();
            if (physicalSlots != null || heap.Indexes.Length != 0)
                pointers.Add(i, (Int(current, 4) & Mask) << 12 | slots);
            int cursor = 4;
            do
            {
                int available = Size - 24 - used - (slots + 1) * 4;
                int length = Math.Min(record.Length - cursor + 4, available);
                int flags = cursor == 4 ? 2 : 0;
                int next = cursor + length - 4 < record.Length
                    ? (Int(GetPage(index + 1), 4) & Mask) << 12 : 0;
                WriteInt32LittleEndian(current.AsSpan(24 + used), next);
                record.Slice(cursor, length - 4).CopyTo(current.AsSpan(28 + used));
                slots++;
                WriteInt32LittleEndian(current.AsSpan(Size - slots * 4), flags << 24 | length << 12 | used);
                used += length;
                cursor += length - 4;
                if (next != 0)
                {
                    EndPage(current);
                    current = StartPage();
                }
            } while (cursor < record.Length);
        }
        if (current != null) EndPage(current);
        while (index < leaves.Count) EndPage(StartPage());
        SaveDirectory(root, leaves, bitmap);
        heap.LongValues?.Save(heap);
        WriteInt32LittleEndian(root.AsSpan(112), leaves.Count == 0 ? 0 : 1);
        Array.Clear(root, 120, 88);
        if (leaves.Count > 0) SetAddress(root, 39, leaves[^1]);
        ChangeRowCount(heap, heap.RowCount);
        RebuildIndexes(heap, pointers);
        Store(root);
        if (heap.Name != null)
            CheckReferences(heap.Name, deleting, path ?? new(StringComparer.OrdinalIgnoreCase), changes);
    }
}
