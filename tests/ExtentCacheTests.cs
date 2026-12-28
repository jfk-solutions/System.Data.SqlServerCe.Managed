using System.Data;
using System.Data.SqlServerCe;
using System.Reflection;

internal static class ExtentCacheTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    delegate Span<byte> WritePage(int physical);

    sealed class CountedInput(string path) : FileStream(path, FileMode.Open, FileAccess.ReadWrite,
        FileShare.None, 1, FileOptions.DeleteOnClose)
    {
        internal int Calls;
        internal readonly List<(long Offset, int Size)> Requests = [];
        internal int Limit = int.MaxValue;
        public override int Read(Span<byte> buffer)
        {
            Calls++;
            long offset = Position;
            int size = base.Read(buffer[..Math.Min(Limit, buffer.Length)]);
            Requests.Add((offset, size));
            return size;
        }
    }

    public static void BatchedExtents()
    {
        const int extent = 65536;
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(SqlCeConnection).Assembly.GetType("System.Data.SqlServerCe.PageImage")!;
        var open = type.GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic)!;
        using var file = new CountedInput(Path.GetTempFileName());
        var options = new SqlCeConnectionStringBuilder { MaxBufferSize = 256 };
        foreach (int blocks in new[] { 36, 35 })
        {
            file.SetLength(0);
            file.SetLength((blocks - 1) * extent + 4096);
            for (int i = 0; i < blocks; i++)
            {
                if (i % 3 == 0) continue;
                file.Position = i * extent + 32;
                file.WriteByte((byte)(i + 1));
                file.Position = i * extent + (i == blocks - 1 ? 4095 : extent - 1);
                file.WriteByte(197);
            }
            file.Calls = 0;
            file.Limit = blocks == 36 ? int.MaxValue : 37001;
            var image = open.Invoke(null, [file, options])!;
            using var cache = (IDisposable)type.GetProperty("Cache", instance)!.GetValue(image)!;
            if (blocks == 36) Check(file.Calls == 3, $"Expected 3 batched reads, got {file.Calls}.");
            var read = type.GetMethod("Block", instance)!.CreateDelegate<Func<int, byte[]>>(image);
            for (int i = blocks - 1; i >= 0; i--)
            {
                var data = read(16 * i);
                if (i % 3 == 0) Check(!data.AsSpan().ContainsAnyExcept((byte)0), "Nonzero gap.");
                else Check(data[32] == i + 1 && data[i == blocks - 1 ? 4095 : extent - 1] == 197,
                    "Incorrect inactive extent.");
                if (i == blocks - 1) Check(!data.AsSpan(4096).ContainsAnyExcept((byte)0), "Stale pooled tail.");
            }
        }
    }

    static void ActiveExtents(string path, string cs)
    {
        const int extent = 65536, page = 4096;
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags shared = BindingFlags.Static | BindingFlags.NonPublic;
        var provider = typeof(SqlCeConnection).Assembly;
        var imageType = provider.GetType("System.Data.SqlServerCe.PageImage")!;
        var versionType = provider.GetType("System.Data.SqlServerCe.FileVersion")!;
        var open = provider.GetType("System.Data.SqlServerCe.Sdf")!.GetMethod("OpenSession", shared)!;
        var options = new SqlCeConnectionStringBuilder(cs + ";Mode=Read Only");
        byte[] source = File.ReadAllBytes(path);
        int Address(int physical, int i) =>
            (int)(BitConverter.ToUInt64(source, physical * page + 16 + i / 3 * 8) >> (20 * (i % 3))) & 0xfffff;
        int root = BitConverter.ToInt32(source, 44) & 0xfffff;
        var active = new HashSet<int> { 0, root };
        for (int i = 0; i < 1025; i++)
        {
            int map = Address(root, i);
            if (map == 0) continue;
            active.Add(map);
            for (int j = 0; j < 1527; j++) active.Add(Address(map, j));
        }
        var expected = active.Select(p => p / 16).ToHashSet();
        using var file = new CountedInput(Path.GetTempFileName());
        file.Write(source);
        file.SetLength(source.Length + 4 * 1024 * 1024);
        void Load()
        {
            var image = imageType.GetMethod("BeginRead", shared)!.Invoke(null, [file, options])!;
            using var cache = (IDisposable)imageType.GetProperty("Cache", instance)!.GetValue(image)!;
            var version = Activator.CreateInstance(versionType, instance, null, [image], null)!;
            open.Invoke(null, [version, options]);
        }
        Load();
        var actual = new HashSet<int>();
        foreach (var (offset, size) in file.Requests)
            for (long pos = offset; pos < offset + size; pos += extent)
                Check(actual.Add((int)(pos / extent)), "Duplicate active extent read.");
        Check(expected.SetEquals(actual), "Read-ahead crossed an inactive extent or missed an active one.");
        Check(file.Calls < expected.Count / 2, $"Expected grouped active reads, got {file.Calls} for {expected.Count} extents.");
        Console.WriteLine($"Active snapshot: {file.Calls} reads for {expected.Count} extents.");
        var largest = file.Requests.MaxBy(r => r.Size);
        int damaged = active.First(p => p * page >= largest.Offset + extent && p * page < largest.Offset + largest.Size);
        file.Position = damaged * page + 57;
        file.WriteByte((byte)(source[damaged * page + 57] ^ 1));
        try { Load(); throw new Exception("Corrupt page in an active batch was accepted."); }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException failure &&
            failure.Message.Contains($"at {damaged}.")) { }
    }

    static void DirtyExtents()
    {
        const int extent = 65536, count = 64;
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(SqlCeConnection).Assembly.GetType("System.Data.SqlServerCe.PageImage")!;
        var open = type.GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic)!;
        var path = Path.GetTempFileName();
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.DeleteOnClose);
        file.SetLength(count * extent);
        file.Position = 9 * extent + 77;
        file.WriteByte(39);
        var options = new SqlCeConnectionStringBuilder { MaxBufferSize = 256 };
        var image = open.Invoke(null, [file, options])!;
        using var cache = (IDisposable)type.GetProperty("Cache", instance)!.GetValue(image)!;
        var write = type.GetMethod("WritePage", instance)!.CreateDelegate<WritePage>(image);
        var block = type.GetMethod("Block", instance)!;
        var read = block.CreateDelegate<Func<int, byte[]>>(image);

        write(0).Fill(17);
        var lent = read(0);
        write(16).Fill(31);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 2; i < count; i++) write(16 * i + 1).Fill((byte)i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(allocated < 16 * extent, $"Dirty cache allocated {allocated} bytes for a four-extent window.");
        Check(!lent.AsSpan(0, 4096).ContainsAnyExcept((byte)17), "An outstanding read was recycled.");
        Check(read(16)[0] == 31 && read(16 * 9)[77] == 39, "Spill lost an existing page.");
        for (int i = 2; i < count; i++)
        {
            var bytes = read(16 * i);
            Check(bytes[0] == 0 && bytes[4096] == i && bytes[^1] == 0, "Stale bytes after dirty eviction.");
        }

        write(0)[0] = 71;
        var fork = type.GetMethod("Fork", instance, Type.EmptyTypes)!.Invoke(image, null)!;
        var snapshot = block.CreateDelegate<Func<int, byte[]>>(fork);
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++) write(16 * i)[0] = 99;
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(allocated < 16 * extent, $"Rewriting spilled extents allocated {allocated} bytes.");
        Check(snapshot(0)[0] == 71 && snapshot(16)[0] == 31, "Subsequent spills changed the fork.");
        Check(read(0)[0] == 99 && read(0)[1] == 17, "Rewriting a spilled page lost unchanged bytes.");

        // Corrupt a cold, file-backed record before the writer detaches it.
        var record = ((object[])type.GetField("blocks", instance)!.GetValue(image)!)[12];
        var storage = (FileStream)cache.GetType().GetField("storage", instance)!.GetValue(cache)!;
        storage.Position = (long)record.GetType().GetField("Offset", instance)!.GetValue(record)!;
        storage.WriteByte(0);
        try { write(16 * 12); throw new Exception("Corrupt spill accepted for writing."); }
        catch (InvalidDataException) { }
        try { write(0); throw new Exception("Failed image still writable."); }
        catch (InvalidOperationException) { }
    }

    public static void ReadOnlyExtents()
    {
        const int extent = 65536, length = 16 * 1024 * 1024;
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (string password in new[] { "", ";Password=CacheTest123" })
        {
            var directory = Directory.CreateTempSubdirectory("ce-readonly-");
            string path = Path.Combine(directory.FullName, "data.sdf");
            try
            {
                string cs = $"Data Source={path};Max Buffer Size=256;Temp File Directory={directory.FullName};Autoshrink Threshold=0" + password;
                using var engine = new SqlCeEngine(cs);
                engine.CreateDatabase();
                using var writer = new SqlCeConnection(cs);
                writer.Open();
                using var change = writer.CreateCommand();
                change.CommandText = "CREATE TABLE T (Id int PRIMARY KEY)";
                change.ExecuteNonQuery();
                change.CommandText = "INSERT INTO T VALUES(1)";
                change.ExecuteNonQuery();
                writer.Close();
                long activeEnd = new FileInfo(path).Length;
                using (var data = File.OpenWrite(path))
                {
                    data.SetLength(length);
                    for (int i = length / 2; i < length; i += extent)
                    {
                        data.Position = i + 19;
                        data.WriteByte(42);
                    }
                }
                using var reader = new SqlCeConnection(cs + ";Mode=Read Only");
                reader.Open();
                using var query = new SqlCeCommand("SELECT Id FROM T", reader);
                using var snapshot = query.ExecuteReader();
                var session = reader.GetType().GetField("file", instance)!.GetValue(reader)!;
                var shared = session.GetType().GetField("Shared", instance)!.GetValue(session)!;
                var stream = (FileStream)shared.GetType().GetField("Stream", instance)!.GetValue(shared)!;
                Check(stream.Position <= activeEnd + extent, "Read-only open consumed the unallocated tail.");
                Check(!directory.EnumerateFiles("*.tmp").Any(), "Unused extents spilled to temporary storage.");

                // A failed writer attach must leave the reader and its original handle usable.
                using (var other = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    other.SetLength(length - extent);
                try { writer.Open(); throw new Exception("External truncation went unnoticed."); }
                catch (DBConcurrencyException) { }
                using (var other = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    other.SetLength(length);
                    other.Position = length - extent + 19;
                    other.WriteByte(43);
                }
                // Changing an already validated extent must still fail the full
                // image comparison, even if the file length stays the same.
                byte saved;
                using (var other = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    saved = (byte)other.ReadByte();
                    other.Position = 0;
                    other.WriteByte((byte)(saved ^ 1));
                }
                try { writer.Open(); throw new Exception("Active extent change went unnoticed."); }
                catch (DBConcurrencyException) { }
                using (var other = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                    other.WriteByte(saved);
                writer.Open();
                change.CommandText = "UPDATE T SET Id=2";
                Check(change.ExecuteNonQuery() == 1, "Failed write after read-only open.");
                Check(snapshot.Read() && snapshot.GetInt32(0) == 1, "Writer changed the old reader.");
                snapshot.Close();
                Check(Equals(query.ExecuteScalar(), 2), "New reader missed the committed value.");
                writer.Close();
                reader.Close();
                using var file = File.OpenRead(path);
                for (int i = length / 2; i < length; i += extent)
                {
                    file.Position = i + 19;
                    Check(file.ReadByte() == (i == length - extent ? 43 : 42), "A writer lost inactive bytes.");
                }
            }
            finally { directory.Delete(true); }
        }
    }

    internal static void Run()
    {
        ReadOnlyExtents();
        BatchedExtents();
        DirtyExtents();
        foreach (int value in new[] { 255, 262141 })
        {
            try
            {
                using var invalid = new SqlCeConnection("Data Source=invalid.sdf;Max Buffer Size=" + value);
                throw new Exception("Invalid cache size accepted.");
            }
            catch (ArgumentException e) when (e.Message.Contains("262140")) { }
        }
        foreach (int value in new[] { 256, 257, 262140 })
            using (new SqlCeConnection("Data Source=unused.sdf;SSCE:Max Buffer Size=" + value)) { }

        foreach (var password in new[] { "", ";Password=CacheTest123", ";Password=CacheTest123;Encryption Mode=Engine Default" })
        {
            var directory = Directory.CreateTempSubdirectory("ce-cache-");
            string path = Path.Combine(directory.FullName, "data.sdf");
            try
            {
                string cs = $"Data Source={path};Max Buffer Size=256;Temp File Directory={directory.FullName}" + password;
                using var engine = new SqlCeEngine(cs);
                engine.CreateDatabase();
                using var db = new SqlCeConnection(cs);
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Payload varbinary(3200))";
                command.ExecuteNonQuery();
                using (var tx = db.BeginTransaction())
                {
                    command.Transaction = tx;
                    command.CommandText = "INSERT INTO Entries VALUES(@id, @bytes)";
                    var id = command.Parameters.AddWithValue("@id", 0);
                    var bytes = command.Parameters.AddWithValue("@bytes", new byte[3200]);
                    for (int i = 0; i < 384; i++)
                    {
                        id.Value = i;
                        var payload = new byte[3200];
                        BitConverter.GetBytes(i).CopyTo(payload, 0);
                        bytes.Value = payload;
                        command.ExecuteNonQuery();
                    }
                    tx.Commit(CommitMode.Immediate);
                }
                db.Close();
                Check(new FileInfo(path).Length > 1024 * 1024, "Cache fixture too small.");
                ActiveExtents(path, cs);
                if (password.Length != 0)
                {
                    using var wrong = new SqlCeConnection(cs.Replace("CacheTest123", "bad"));
                    try { wrong.Open(); throw new Exception("Bad cache password accepted."); }
                    catch (SqlCeException e) when (e.NativeError == 25028) { }
                    Check(!directory.EnumerateFiles("*.tmp").Any(), "Failed open left a cache file.");
                }
                db.Open();
                if (password.Length != 0)
                {
                    using var denied = new SqlCeConnection(cs.Replace("CacheTest123", "wrong"));
                    try { denied.Open(); throw new Exception("Peer reused another session's password."); }
                    catch (SqlCeException e) when (e.NativeError == 25028) { }
                }
                // Cross several extent boundaries through one range cursor.
                // All returned payloads must be independent of its scratch pages.
                using (var range = new SqlCeCommand("SELECT Id, Payload FROM Entries WHERE Id BETWEEN 13 AND 110", db))
                using (var selected = range.ExecuteReader())
                {
                    for (int i = 13; i <= 110; i++)
                        Check(selected.Read() && selected.GetInt32(0) == i &&
                            BitConverter.ToInt32((byte[])selected[1]) == i, "Range reused a temporary page.");
                    Check(!selected.Read(), "Extra range row.");
                }
                using var peer = new SqlCeConnection(cs);
                peer.Open();
                using var scan = new SqlCeCommand("SELECT Id, Payload FROM Entries", db);
                using var reader = scan.ExecuteReader();
                Check(reader.Read() && reader.GetInt32(0) == 0, "Missing first row.");
                using var update = new SqlCeCommand("UPDATE Entries SET Payload=@p WHERE Id=370", peer);
                update.Parameters.AddWithValue("@p", BitConverter.GetBytes(-1));
                foreach (bool commit in new[] { false, true })
                {
                    using var tx = peer.BeginTransaction();
                    update.Transaction = tx;
                    Check(update.ExecuteNonQuery() == 1, "Cached update missed row.");
                    if (commit) tx.Commit(CommitMode.Immediate);
                    else tx.Rollback();
                    using var check = new SqlCeCommand("SELECT Payload FROM Entries WHERE Id=370", peer);
                    Check(BitConverter.ToInt32((byte[])check.ExecuteScalar()!) == (commit ? -1 : 370), "Wrong cached generation.");
                }
                // Rewrite the entire heap several times. Obsolete extents can
                // be reclaimed, but the original reader still owns its records.
                using (var rewrite = new SqlCeCommand("UPDATE Entries SET Payload=@p WHERE Id<>370", peer))
                {
                    var value = rewrite.Parameters.AddWithValue("@p", new byte[3200]);
                    for (int generation = 1; generation <= 3; generation++)
                    {
                        GC.Collect();
                        var data = new byte[3200];
                        data[0] = (byte)generation;
                        value.Value = data;
                        Check(rewrite.ExecuteNonQuery() == 383, "Missing rows in cache rewrite.");
                    }
                }
                peer.Close();
                GC.Collect();
                int count = 1;
                while (reader.Read())
                {
                    int id = reader.GetInt32(0);
                    Check(BitConverter.ToInt32((byte[])reader.GetValue(1)) == id, "Eviction changed old reader.");
                    count++;
                }
                Check(count == 384, "Truncated old reader.");
                reader.Close();
                scan.CommandText = "SELECT Payload FROM Entries WHERE Id=369";
                Check(((byte[])scan.ExecuteScalar()!)[0] == 3, "Missing final heap generation.");
                db.Close();
                Check(engine.Verify(VerifyOption.Enhanced), "Verification after eviction.");
                engine.Shrink();
                db.Open();
                using var verify = new SqlCeCommand("SELECT Payload FROM Entries WHERE Id=370", db);
                Check(BitConverter.ToInt32((byte[])verify.ExecuteScalar()!) == -1, "Reopen after shrink.");
                // Relocated heap and index pages must stay writable after packing.
                using (var edit = new SqlCeCommand("UPDATE Entries SET Payload=@p WHERE Id=369", db))
                {
                    edit.Parameters.AddWithValue("@p", BitConverter.GetBytes(-2));
                    Check(edit.ExecuteNonQuery() == 1, "Missing packed row.");
                }
                db.Close();
                Check(engine.Verify(VerifyOption.Enhanced), "Verification after editing packed pages.");
                db.Open();
                using (var packed = new SqlCeCommand("SELECT Id, Payload FROM Entries", db))
                using (var rows = packed.ExecuteReader())
                {
                    var seen = new HashSet<int>();
                    while (rows.Read())
                    {
                        int key = rows.GetInt32(0);
                        var expected = key switch { 369 => -2, 370 => -1, _ => 3 };
                        Check(seen.Add(key) && BitConverter.ToInt32((byte[])rows[1]) == expected,
                            "Incorrect payload after packing and updating.");
                    }
                    Check(seen.SetEquals(Enumerable.Range(0, 384)), "Missing keys after packing.");
                }
                db.Close();
                Check(!directory.EnumerateFiles("*.tmp").Any(), "Last close left temporary files.");
            }
            finally
            {
                File.Delete(path);
                directory.Delete();
            }
        }
        StorageFailureTests.Run();
        MixedBacking();
        MappedBoundary();
        Console.WriteLine("Bounded plain and encrypted snapshot caches passed.");
    }

    static void MappedBoundary()
    {
        const int count = 16640;
        const long boundary = 65536L + 64L * 1024 * 1024;
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = $"Data Source={path};Max Buffer Size=4096;Autoshrink Threshold=0";
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE BoundaryRows (Id int PRIMARY KEY, Payload varbinary(3200))";
            cmd.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT BoundaryRows VALUES (@id, @p)";
                var id = cmd.Parameters.AddWithValue("@id", 0);
                var bytes = new byte[3200];
                var payload = cmd.Parameters.AddWithValue("@p", bytes);
                for (int i = 0; i < count; i++)
                {
                    id.Value = i;
                    BitConverter.TryWriteBytes(bytes, i);
                    payload.Value = bytes;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
            db.Close();
            cmd.Transaction = null;
            cmd.Parameters.Clear();
            Check(new FileInfo(path).Length > boundary, "Missing file-backed tail.");
            long start = GC.GetAllocatedBytesForCurrentThread();
            db.Open();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Check(allocated < 16 * 1024 * 1024, $"Opening the mixed heap allocated {allocated} bytes.");
            cmd.CommandText = "SELECT Id, Payload FROM BoundaryRows";
            using (var reader = cmd.ExecuteReader())
            {
                for (int i = 0; i < count; i++)
                    Check(reader.Read() && reader.GetInt32(0) == i && BitConverter.ToInt32((byte[])reader[1]) == i,
                        "Incorrect record across the mapped boundary.");
                Check(!reader.Read(), "Unexpected record at end of mixed heap.");
            }
            db.Close();
            // The final mapped page and the first page read through scratch
            // both require active-page validation, even after a successful open.
            foreach (long offset in new[] { boundary - 4096, boundary })
            {
                int checksum;
                using (var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
                {
                    file.Position = offset;
                    checksum = file.ReadByte();
                    file.Position = offset;
                    file.WriteByte((byte)(checksum ^ 1));
                }
                try { db.Open(); throw new Exception("Corrupt boundary page accepted."); }
                catch (InvalidDataException) { }
                catch (SqlCeException e) when (e.NativeError == 25156) { }
                using var restore = File.OpenWrite(path);
                restore.Position = offset;
                restore.WriteByte((byte)checksum);
            }
            db.Open();
            cmd.CommandText = "SELECT Id FROM BoundaryRows WHERE Id=16639";
            Check(Equals(cmd.ExecuteScalar(), count - 1), "Missing final indexed record.");
            // Hold a reader over the original mapping while the writer
            // changes a cold mapped page and one in the file-backed tail.
            using var peer = new SqlCeConnection(cs);
            peer.Open();
            using var scan = new SqlCeCommand("SELECT Id, Payload FROM BoundaryRows", peer);
            using (var snapshot = scan.ExecuteReader())
            {
                Check(snapshot.Read(), "Missing first snapshot record.");
                foreach (int id in new[] { 7777, count - 1 })
                {
                    using var tx = db.BeginTransaction();
                    using var edit = new SqlCeCommand("UPDATE BoundaryRows SET Payload=@p WHERE Id=@id", db, tx);
                    edit.Parameters.AddWithValue("@p", BitConverter.GetBytes(-id));
                    edit.Parameters.AddWithValue("@id", id);
                    Check(edit.ExecuteNonQuery() == 1, "Missing point edit.");
                    tx.Commit(CommitMode.Immediate);
                }
                int seen = 0;
                while (snapshot.Read())
                {
                    int id = snapshot.GetInt32(0);
                    if (id != 7777 && id != count - 1) continue;
                    Check(BitConverter.ToInt32((byte[])snapshot[1]) == id, "Point edit changed an open snapshot.");
                    seen++;
                }
                Check(seen == 2, "Incomplete original snapshot.");
            }
            peer.Close();
            db.Close();
            db.Open();
            foreach (int id in new[] { 7777, count - 1 })
            {
                cmd.CommandText = $"SELECT Payload FROM BoundaryRows WHERE Id={id}";
                Check(BitConverter.ToInt32((byte[])cmd.ExecuteScalar()!) == -id, "Point edit lost after reopen.");
            }
        }
        finally { File.Delete(path); }
    }

    // Cover a snapshot larger than the anonymous paging limit. Distinct
    // inactive bytes on both sides must survive a point commit and reopen.
    static void MixedBacking()
    {
        const int extent = 65536;
        const int blocks = 1032;
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            // Preserve the deliberately appended inactive tail for byte comparison.
            string cs = $"Data Source={path};Max Buffer Size=4096;Autoshrink Threshold=0";
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE T (Id int PRIMARY KEY, Payload varbinary(3200))";
            cmd.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT T VALUES (@id,@p)";
                var id = cmd.Parameters.AddWithValue("@id", 0);
                cmd.Parameters.AddWithValue("@p", new byte[3200]);
                for (int i = 0; i < 1600; i++)
                {
                    id.Value = i;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
            db.Close();
            CheckColdAppend(path);
            // This dense image fits the direct mapped input path. Exercise
            // an open, a point update and a checksum failure beyond extent 0.
            db.Open();
            using (var tx = db.BeginTransaction())
            {
                using var change = new SqlCeCommand("UPDATE T SET Payload=@p WHERE Id=1000", db, tx);
                change.Parameters.AddWithValue("@p", new byte[] { 1, 2 });
                if (change.ExecuteNonQuery() != 1) throw new Exception("Mapped point update failed.");
                tx.Commit(CommitMode.Immediate);
            }
            VerifyPageDirectory(db);
            db.Close();
            var data = File.ReadAllBytes(path);
            var damaged = (byte[])data.Clone();
            // Leave the first mapped chunk intact. A later worker must
            // report invalid active pages even when the first chunk passed.
            for (int i = 65 * extent; i < damaged.Length; i += 4096) damaged[i] ^= 1;
            File.WriteAllBytes(path, damaged);
            try { db.Open(); throw new Exception("Invalid page accepted on mapped open."); }
            catch (InvalidDataException) { }
            catch (SqlCeException e) when (e.NativeError == 25156) { }
            // Reuse the same physical addresses, this time with valid checksums
            // but mismatched logical IDs. Cached slot counts cannot authorize a page.
            data.CopyTo(damaged, 0);
            int changed = 0;
            for (int i = 65 * extent; i < damaged.Length; i += 4096)
            {
                if (BitConverter.ToInt32(damaged, i + 4) >> 20 != 4) continue;
                damaged[i + 4] ^= 1;
                uint sum = ChecksumTests.Reference(damaged.AsSpan(i + 4, 4092));
                BitConverter.TryWriteBytes(damaged.AsSpan(i), sum);
                changed++;
            }
            Check(changed > 0, "Mapped fixture needs a heap leaf in a later chunk.");
            File.WriteAllBytes(path, damaged);
            try { db.Open(); throw new Exception("Mapped open ignored mismatched logical IDs."); }
            catch (InvalidDataException) { }
            catch (SqlCeException e) when (e.NativeError == 25156) { }
            File.WriteAllBytes(path, data);
            var buffer = new byte[extent];
            long start = new FileInfo(path).Length;
            using (var file = new FileStream(path, FileMode.Append))
                for (int i = 0; i < blocks; i++)
                {
                    BitConverter.TryWriteBytes(buffer, i + 1);
                    file.Write(buffer);
                }
            db.Open();
            using (var read = new SqlCeCommand("SELECT Payload FROM T WHERE Id=2", db))
                Check(((byte[])read.ExecuteScalar()!).Length == 3200, "Point read from a cold extent failed.");
            using (var delete = new SqlCeCommand("DELETE FROM T WHERE Id=1599", db))
                Check(delete.ExecuteNonQuery() == 1, "Last indexed delete failed.");
            db.Close();
            db.Open();
            using (var read = new SqlCeCommand("SELECT COUNT(*) FROM T", db))
                Check(read.ExecuteScalar() is 1599, "Wrong count on mixed cache reopen.");
            db.Close();
            using var input = File.OpenRead(path);
            input.Position = start;
            for (int i = 0; i < blocks; i++)
            {
                input.ReadExactly(buffer);
                Check(BitConverter.ToInt32(buffer) == i + 1 && !buffer.AsSpan(4).ContainsAnyExcept((byte)0),
                    "Inactive extent changed during publication.");
            }
        }
        finally { File.Delete(path); }
    }

    static void CheckColdAppend(string seed)
    {
        string path = seed + ".append";
        try
        {
            File.Copy(seed, path);
            using (var file = File.OpenWrite(path)) file.SetLength(file.Length + 256 * 1024);
            using var db = new SqlCeConnection($"Data Source={path};Max Buffer Size=256;Autoshrink Threshold=0");
            db.Open();
            using var insert = new SqlCeCommand("INSERT T VALUES (@id,@p)", db);
            var id = insert.Parameters.AddWithValue("@id", 1600);
            var payload = insert.Parameters.AddWithValue("@p", new byte[] { 42 });
            // First use spare space on the existing tail, then allocate a new leaf.
            foreach (int key in new[] { 1600, 1601 })
            {
                id.Value = key;
                if (key == 1601) payload.Value = new byte[3200];
                long start = GC.GetAllocatedBytesForCurrentThread();
                Check(insert.ExecuteNonQuery() == 1, "Missing cold append.");
                long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
                Check(bytes < 2 * 1024 * 1024, $"Cold append copied unrelated heap pages ({bytes} bytes).");
            }
            db.Close();
            db.Open();
            using var check = new SqlCeCommand("SELECT Id, Payload FROM T WHERE Id >= 1600", db);
            using var rows = check.ExecuteReader();
            Check(rows.Read() && rows.GetInt32(0) == 1600 && (byte[])rows[1] is [42] &&
                rows.Read() && rows.GetInt32(0) == 1601 && ((byte[])rows[1]).Length == 3200 &&
                !rows.Read(), "Missing durable tail after cold append.");
            rows.Close();
            db.Close();

            // Keep a reader alive across more additions than fit in the
            // directory overlay. Each payload occupies a new heap page.
            using (var file = File.OpenWrite(path)) file.SetLength(file.Length + 2 * 1024 * 1024);
            using var writer = new SqlCeConnection($"Data Source={path};Autoshrink Threshold=0");
            writer.Open();
            using var all = new SqlCeCommand("SELECT Id FROM T", writer);
            using var original = all.ExecuteReader();
            Check(original.Read() && original.GetInt32(0) == 0, "Empty append snapshot.");
            using var append = new SqlCeCommand("INSERT T VALUES (@id,@p)", writer);
            var next = append.Parameters.AddWithValue("@id", 1602);
            append.Parameters.AddWithValue("@p", new byte[3200]);
            for (int i = 1602; i < 1872; i++)
            {
                next.Value = i;
                Check(append.ExecuteNonQuery() == 1, "Missing appended page.");
            }
            for (int i = 1; i < 1602; i++)
                Check(original.Read() && original.GetInt32(0) == i, "Old directory changed during append.");
            Check(!original.Read(), "Appended page leaked into old snapshot.");
            original.Close();
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass == 1) { writer.Close(); writer.Open(); }
                using var current = all.ExecuteReader();
                for (int i = 0; i < 1872; i++)
                    Check(current.Read() && current.GetInt32(0) == i, "Directory lost append order.");
                Check(!current.Read(), "Repeated page after append.");
            }
        }
        finally { File.Delete(path); }
    }

    static void VerifyPageDirectory(SqlCeConnection db)
    {
        // Each original payload occupies its own page. Keep a streaming
        // reader over the old directory while edits cross the overlay limit.
        using var scan = new SqlCeCommand("SELECT Id, Payload FROM T", db);
        using var reader = scan.ExecuteReader();
        Check(reader.Read(), "Empty snapshot.");
        using var change = new SqlCeCommand("UPDATE T SET Payload=@p WHERE Id=@id", db);
        change.Parameters.AddWithValue("@p", new byte[] { 42 });
        var id = change.Parameters.AddWithValue("@id", 1);
        for (int i = 301; i <= 570; i++)
        {
            using var tx = db.BeginTransaction();
            change.Transaction = tx;
            id.Value = i;
            Check(change.ExecuteNonQuery() == 1, "Missing page during rollover.");
            if (i == 569) tx.Rollback();
            else tx.Commit(i == 570 ? CommitMode.Immediate : CommitMode.Deferred);
        }
        int seen = 0;
        while (reader.Read())
        {
            if (reader.GetInt32(0) is < 301 or > 570) continue;
            Check(((byte[])reader[1]).Length == 3200, "Previous generation was modified.");
            seen++;
        }
        Check(seen == 270, "Incomplete original snapshot.");
        reader.Close();
        db.Close();
        db.Open();
        using var read = scan.ExecuteReader();
        seen = 0;
        while (read.Read())
        {
            int key = read.GetInt32(0);
            if (key is < 301 or > 570) continue;
            var bytes = (byte[])read[1];
            Check(key == 569 ? bytes.Length == 3200 : bytes is [42], "Incorrect page after rollover.");
            seen++;
        }
        Check(seen == 270, "Incomplete new snapshot.");
    }
}
