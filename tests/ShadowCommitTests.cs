using System.Data.SqlServerCe;
using System.Reflection;

internal static class ShadowCommitTests
{
    const string Switch = "System.Data.SqlServerCe.Managed.InPlaceShadowCommits";

    const string Recovery = "System.Data.SqlServerCe.Managed.RecoverShadowCommits";
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly string[] Modes = ["", ";Password=Shadow123", ";Password=Shadow123;Encryption Mode=Engine Default"];

    static object Shared(SqlCeConnection db)
    {
        var session = db.GetType().GetField("file", Flags)!.GetValue(db)!;
        return session.GetType().GetField("Shared", Flags)!.GetValue(session)!;
    }

    // A staged replacement closes the original stream. Check the handle so
    // this test cannot silently pass by falling back on every transaction.
    static FileStream Handle(SqlCeConnection db)
    {
        var shared = Shared(db);
        return (FileStream)shared.GetType().GetField("Stream", Flags)!.GetValue(shared)!;
    }

    static T Inject<T>(SqlCeConnection db, Func<T> create) where T : FileStream
    {
        var shared = Shared(db);
        Handle(db).Dispose();
        var stream = create();
        shared.GetType().GetField("Stream", Flags)!.SetValue(shared, stream);
        return stream;
    }

    // Pause on a real file descriptor. The parent terminates this process
    // without letting Commit return, or running rollback or close handlers.
    sealed class InterruptedWrite(string path, string phase)
        : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Position != 0 && phase != "page")
            {
                base.Write(buffer);
                return;
            }
            int length = phase switch { "page" => 256, "before" => 0, "torn" => 4, "published" => 512,
                _ => throw new ArgumentException(phase) };
            if (length != 0) base.Write(buffer[..length]);
            base.Flush(true);
            Console.WriteLine(phase);
            Console.ReadLine();
            throw new Exception("Worker resumed unexpectedly.");
        }
    }

    internal static void Worker(string path, int encryption, string phase)
    {
        // A fresh worker has no switch override. Exercise the exclusive default.
        using var db = new SqlCeConnection("Data Source=" + path + ";Mode=Exclusive" + Modes[encryption]);
        db.Open();
        using var stream = Inject(db, () => new InterruptedWrite(path, phase));
        using var tx = db.BeginTransaction();
        using var q = new SqlCeCommand("UPDATE Items SET V=99 WHERE Id=7", db, tx);
        if (q.ExecuteNonQuery() != 1) throw new Exception("Missing interruption row.");
        tx.Commit(CommitMode.Immediate);
        throw new Exception("Unexpected staged fallback.");
    }

    static void Interrupt(string seed, string mode, string phase, bool export)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string result = path + ".repaired.sdf";
        string Options(string file) => "Data Source=" + file + ";Mode=Exclusive" + mode;
        File.Copy(seed, path);
        try
        {
            using var worker = PublicationTests.StartWorker("--shadow-worker", path,
                Array.IndexOf(Modes, mode).ToString(), phase);
            try { PublicationTests.Expect(worker, phase); }
            finally
            {
                if (!worker.HasExited) worker.Kill();
                if (!worker.WaitForExit(10000)) throw new Exception("Worker did not terminate.");
            }
            using var engine = new SqlCeEngine(Options(path));
            if (phase == "torn")
            {
                if (engine.Verify()) throw new Exception("Torn selector verified.");
                engine.Repair(Options(result), RepairOption.RecoverAllPossibleRows);
                using var repaired = new SqlCeEngine(Options(result));
                if (!repaired.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid salvage image.");
                using (var salvage = new SqlCeConnection(Options(result)))
                {
                    salvage.Open();
                    using var read = new SqlCeCommand("SELECT V FROM Items WHERE Id=7", salvage);
                    if (read.ExecuteScalar() is not 99) throw new Exception("Wrong salvage generation.");
                }
                CheckRecovery(path, mode);
                if (export) File.Copy(path, seed + ".recovered.sdf");
            }
            if (phase == "published")
            {
                var complete = File.ReadAllBytes(path);
                var old = File.ReadAllBytes(seed);
                foreach (int split in new[] { 4, 8, 9, 16, 44 })
                {
                    var partial = (byte[])complete.Clone();
                    old.AsSpan(split, 512 - split).CopyTo(partial.AsSpan(split));
                    if (partial.AsSpan().SequenceEqual(complete)) continue;
                    File.WriteAllBytes(path, partial);
                    CheckRecovery(path, mode);
                    if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(complete))
                        throw new Exception("Recovery did not restore the exact published bytes.");
                }
            }
            string cs = Options(path);
            using var check = new SqlCeEngine(cs);
            if (!check.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid interrupted image.");
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = new SqlCeCommand("SELECT Id, V FROM Items ORDER BY Id", db);
            using var reader = q.ExecuteReader();
            bool updated = phase is "torn" or "published";
            for (int id = 1; id <= 256; id++)
                if (!reader.Read() || reader.GetInt32(0) != id || reader.GetInt32(1) != (updated && id == 7 ? 99 : 0))
                    throw new Exception($"Incorrect row {id} after interruption at {phase}.");
            if (reader.Read()) throw new Exception("Unexpected row after interruption.");
        }
        finally { File.Delete(path); File.Delete(result); }
    }

    static void CheckRecovery(string path, string mode)
    {
        string cs = "Data Source=" + path + mode;
        string exclusive = cs + ";Mode=Exclusive";
        var damaged = File.ReadAllBytes(path);
        void Refuse(string connection, byte[] expected)
        {
            using var db = new SqlCeConnection(connection);
            try { db.Open(); throw new Exception("Unexpected recovery."); }
            catch (SqlCeException e) when (e.NativeError == 25017 || e.NativeError == 25028) { }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
                throw new Exception("Failed recovery changed the source.");
        }

        AppContext.TryGetSwitch(Recovery, out bool original);
        try
        {
            AppContext.SetSwitch(Recovery, false);
            Refuse(exclusive, damaged);
            AppContext.SetSwitch(Recovery, true);
            Refuse(cs, damaged);
            if (mode.Length != 0) Refuse(exclusive.Replace("Shadow123", "Wrong"), damaged);
            var offsets = new List<int> { 0, 9, 40, 45, 600 };
            for (int page = 4096; page < damaged.Length; page += 4096)
                if (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(damaged.AsSpan(page + 4)) == 0x100001)
                    offsets.Add(page);
            if (offsets.Count < 7) throw new Exception("Missing recovery roots.");
            foreach (int offset in offsets)
            {
                var invalid = (byte[])damaged.Clone();
                invalid[offset] ^= 128;
                File.WriteAllBytes(path, invalid);
                Refuse(exclusive, invalid);
            }
            var duplicate = new byte[damaged.Length + 4096];
            damaged.CopyTo(duplicate, 0);
            damaged.AsSpan(offsets[^1], 4096).CopyTo(duplicate.AsSpan(damaged.Length));
            File.WriteAllBytes(path, duplicate);
            Refuse(exclusive, duplicate);
            File.WriteAllBytes(path, damaged);
            using var recovered = new SqlCeConnection(exclusive);
            recovered.Open();
            using var query = new SqlCeCommand("SELECT V FROM Items WHERE Id=7", recovered);
            if (query.ExecuteScalar() is not 99) throw new Exception("Wrong shadow generation.");
        }
        finally { AppContext.SetSwitch(Recovery, original); }
    }

    // Inject a write that reports success with incorrect contents. The
    // normal FileStream and all flushes still operate on a disposable SDF.
    sealed class DamagedWrite(string path, bool header, int prefix = 4, bool fail = false)
        : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
    {
        internal bool Injected;
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Injected || (Position == 0) != header)
            {
                base.Write(buffer);
                return;
            }
            Injected = true;
            if (header)
            {
                base.Write(buffer[..prefix]);
                if (fail) throw new IOException("Injected header failure.");
            }
            else
            {
                var copy = buffer.ToArray();
                copy[^1] ^= 1;
                base.Write(copy);
            }
        }
    }

    static void CheckReadback(string seed, string mode, bool header, int prefix = 4, bool fail = false)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Mode=Exclusive" + mode;
        File.Copy(seed, path);
        try
        {
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using var fault = Inject(db, () => new DamagedWrite(path, header, prefix, fail));
                using var tx = db.BeginTransaction();
                using var q = new SqlCeCommand("UPDATE Items SET V=99 WHERE Id=7", db, tx);
                if (q.ExecuteNonQuery() != 1) throw new Exception("Missing readback test row.");
                try { tx.Commit(CommitMode.Immediate); throw new Exception("Damaged write was acknowledged."); }
                catch (IOException e) when (fault.Injected && e.Message.Contains(fail ? "Injected header failure" : "readback")) { }
                tx.Rollback();
                try { db.BeginTransaction(); throw new Exception("Reused faulted session."); }
                catch (System.Data.DBConcurrencyException) { }
            }
            using var engine = new SqlCeEngine(cs);
            bool complete = header && prefix == 512;
            if (!complete && !File.ReadAllBytes(seed).AsSpan(0, 4096).SequenceEqual(File.ReadAllBytes(path).AsSpan(0, 4096)))
                throw new Exception("Previous header was not preserved.");
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Unreadable recovery image.");
            using var reopened = new SqlCeConnection(cs);
            reopened.Open();
            using var read = new SqlCeCommand("SELECT V FROM Items WHERE Id=7", reopened);
            if (!Equals(read.ExecuteScalar(), complete ? 99 : 0)) throw new Exception("Wrong recovered generation.");
        }
        finally { File.Delete(path); }
    }

    sealed class HeaderFault(string path, bool unrelated)
        : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
    {
        internal int Attempts;
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Position != 0) { base.Write(buffer); return; }
            if (++Attempts > 1) throw new IOException("Restore failed.");
            base.Write(buffer[..4]);
            if (unrelated) { Position = 100; WriteByte((byte)(buffer[100] ^ 1)); }
        }
    }

    static void CheckHeaderFault(string seed, string mode, bool unrelated)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(seed, path);
        try
        {
            using var db = new SqlCeConnection("Data Source=" + path + ";Mode=Exclusive" + mode);
            db.Open();
            var stream = Inject(db, () => new HeaderFault(path, unrelated));
            using var tx = db.BeginTransaction();
            using var cmd = new SqlCeCommand("UPDATE Items SET V=99 WHERE Id=7", db, tx);
            if (cmd.ExecuteNonQuery() != 1) throw new Exception("Missing header test row.");
            try { tx.Commit(CommitMode.Immediate); throw new Exception("Accepted damaged header."); }
            catch (IOException e)
            {
                if (unrelated)
                {
                    if (stream.Attempts != 1 || !e.Message.Contains("readback")) throw;
                }
                else if (stream.Attempts != 2 || e.InnerException is not AggregateException errors ||
                    errors.InnerExceptions.Count != 2 || !errors.InnerExceptions[0].Message.Contains("readback") ||
                    errors.InnerExceptions[1].Message != "Restore failed.") throw;
            }
        }
        finally { File.Delete(path); }
    }

    sealed class CountWrites(string path)
        : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
    {
        internal List<int>? PageIds;
        internal long Bytes;
        internal int Writes;
        internal volatile int Flushes;
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            if (PageIds != null)
                for (int i = 0; i + 4096 <= buffer.Length; i += 4096)
                    PageIds.Add(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buffer[(i + 4)..]) & 0xfffff);
            Bytes += buffer.Length;
            Writes++;
        }

        public override void Flush(bool flushToDisk)
        {
            base.Flush(flushToDisk);
            if (flushToDisk) Flushes++;
        }
    }

    static void CheckDeferred(string seed, string mode, bool multiple, bool timer)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Mode=Exclusive;Flush Interval=" + (timer ? 1 : 60) + mode;
        File.Copy(seed, path);
        try
        {
            using var db = new SqlCeConnection(cs);
            db.Open();
            var stream = Inject(db, () => new CountWrites(path));
            using var q = new SqlCeCommand("UPDATE Items SET V=12 WHERE Id=7", db);
            if (q.ExecuteNonQuery() != 1) throw new Exception("Deferred update failed.");
            if (multiple)
            {
                q.CommandText = "DELETE FROM Items WHERE Id=8";
                if (q.ExecuteNonQuery() != 1) throw new Exception("Deferred delete failed.");
            }
            if (timer)
            {
                if (!SpinWait.SpinUntil(() => stream.Flushes == 2, 10000))
                    throw new Exception("No deferred shadow flush.");
            }
            else if (stream.Bytes != 0) throw new Exception("Published before close.");
            db.Close();
            if (multiple ? stream.Bytes != 0 : stream.Flushes != 2 || stream.Bytes <= 512 || stream.Bytes >= new FileInfo(seed).Length)
                throw new Exception("Unexpected deferred publication path.");
            if (!multiple && stream.Writes >= 1 + (stream.Bytes - 512) / 4096)
                throw new Exception("Adjacent shadow pages were written individually.");
            if (!multiple)
            {
                string staged = path + ".staged.sdf";
                try
                {
                    File.Copy(seed, staged);
                    AppContext.SetSwitch(Switch, false);
                    using (var control = new SqlCeConnection("Data Source=" + staged + ";Mode=Exclusive" + mode))
                    {
                        control.Open();
                        using var update = new SqlCeCommand("UPDATE Items SET V=12 WHERE Id=7", control);
                        update.ExecuteNonQuery();
                    }
                    if (!File.ReadAllBytes(staged).AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                        throw new Exception("Deferred shadow publication changed the file layout.");
                }
                finally
                {
                    AppContext.SetSwitch(Switch, true);
                    File.Delete(staged);
                }
            }
            using var engine = new SqlCeEngine(cs);
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid deferred image.");
            db.Open();
            q.CommandText = "SELECT SUM(V) FROM Items";
            if (q.ExecuteScalar() is not 12) throw new Exception("Missing deferred update.");
            q.CommandText = "SELECT COUNT(*) FROM Items";
            if (!Equals(q.ExecuteScalar(), multiple ? 255 : 256)) throw new Exception("Incorrect deferred count.");
        }
        finally { File.Delete(path); }
    }

    static void CheckDeferredFault(string seed, string mode)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Mode=Exclusive;Flush Interval=60" + mode;
        File.Copy(seed, path);
        try
        {
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                var stream = Inject(db, () => new DamagedWrite(path, header: false));
                using var q = new SqlCeCommand("UPDATE Items SET V=12 WHERE Id=7", db);
                if (q.ExecuteNonQuery() != 1) throw new Exception("Missing deferred row.");
                try { db.Close(); throw new Exception("Deferred readback failure went unnoticed."); }
                catch (IOException e) when (stream.Injected && e.Message.Contains("readback")) { }
            }
            using var check = new SqlCeConnection(cs);
            check.Open();
            using var read = new SqlCeCommand("SELECT V FROM Items WHERE Id=7", check);
            if (read.ExecuteScalar() is not 0) throw new Exception("Published a damaged deferred write.");
        }
        finally { File.Delete(path); }
    }

    internal static void CheckNative(string prefix)
    {
        foreach (var mode in Modes)
        {
            var path = ShadowPath(prefix, mode) + ".recovered.sdf";
            using var db = new SqlCeConnection("Data Source=" + path + mode);
            db.Open();
            using var q = new SqlCeCommand("SELECT Id, V FROM Items ORDER BY Id", db);
            using var reader = q.ExecuteReader();
            for (int id = 1; id <= 257; id++)
                if (!reader.Read() || reader.GetInt32(0) != id || reader.GetInt32(1) != (id == 7 ? 99 : 0))
                    throw new Exception($"Incorrect row {id} after native write to recovered file.");
            if (reader.Read()) throw new Exception("Unexpected row after native write to recovered file.");
        }
        Console.WriteLine("Reopened all three recovered files after native inserts.");
    }

    static string ShadowPath(string prefix, string mode) =>
        prefix + ".shadow" + (mode == "" ? 0 : mode.Contains("Default") ? 4 : 3) + ".sdf";

    static void CheckMapOrder()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Mode=Exclusive;Flush Interval=60";
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using var tx = db.BeginTransaction();
                using var q = new SqlCeCommand("CREATE TABLE Wide (Id int PRIMARY KEY, V int, Pad nchar(1900))", db, tx);
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Wide VALUES (@id,0,'x')";
                var id = q.Parameters.AddWithValue("@id", 1);
                for (int i = 1; i <= 1800; i++)
                {
                    id.Value = i;
                    q.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
            // The first indexed write can grow the catalog. Exercise that
            // separately before tracing point-only map relocation order.
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using var miss = new SqlCeCommand("DELETE FROM Wide WHERE Id=1801", db);
                if (miss.ExecuteNonQuery() != 0) throw new Exception("Unexpected map test delete.");
            }
            var histogram = StatisticsLayout.Read(path).Single().Value;
            if (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(histogram.AsSpan(8)) != 1800)
                throw new Exception("Missing pre-write statistics on the wide table.");
            using (var file = new FileStream(path, FileMode.Append)) file.Write(new byte[256 * 1024]);
            int total = 0;
            foreach (var mode in new[] { CommitMode.Immediate, CommitMode.Deferred })
            foreach (int count in new[] { 31, 32, 33 })
            {
                using var db = new SqlCeConnection(cs);
                db.Open();
                var stream = Inject(db, () => new CountWrites(path) { PageIds = new() });
                using (var tx = db.BeginTransaction())
                {
                    using var q = new SqlCeCommand("UPDATE Wide SET V=V+1 WHERE Id=@id", db, tx);
                    var id = q.Parameters.AddWithValue("@id", 1);
                    for (int i = 0; i < count; i++)
                    {
                        id.Value = (i % 2 == 0 ? 1700 : 1) + i;
                        if (q.ExecuteNonQuery() != 1) throw new Exception("Missing map test row.");
                    }
                    tx.Commit(mode);
                }
                db.Close();
                var ids = stream.PageIds!;
                var data = ids.TakeWhile(id => id >= 1027).ToArray();
                var maps = data.Select(id => 2 + (id - 1027) / 1527).Distinct().Reverse().ToArray();
                if (stream.Flushes != 2 || maps.Length < 2 || data.Length < count ||
                    !ids.Skip(data.Length).SequenceEqual(maps.Append(1)))
                    throw new Exception("Unexpected relocation order: " + string.Join(",", ids));
                total += count;
                db.Open();
                using var read = new SqlCeCommand("SELECT SUM(V) FROM Wide", db);
                if (!Equals(read.ExecuteScalar(), total)) throw new Exception("Lost multi-map updates.");
            }
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid multi-map image.");
        }
        finally { File.Delete(path); }
    }

    static void CheckGrowth(string mode)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string control = path + ".control.sdf";
        string Options(string file) => "Data Source=" + file + ";Mode=Exclusive" + mode;
        try
        {
            using var engine = new SqlCeEngine(Options(path));
            engine.CreateDatabase();
            using (var db = new SqlCeConnection(Options(path)))
            {
                db.Open();
                using var tx = db.BeginTransaction();
                using var cmd = new SqlCeCommand("CREATE TABLE Wide (Id int PRIMARY KEY, V int, Pad nchar(512))", db, tx);
                cmd.ExecuteNonQuery();
                cmd.CommandText = "INSERT INTO Wide VALUES (@id,0,'x')";
                var id = cmd.Parameters.AddWithValue("@id", 1);
                for (int i = 1; i <= 128; i++)
                {
                    id.Value = i;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
            File.Copy(path, control);
            long length = new FileInfo(path).Length;
            foreach (bool fast in new[] { false, true })
            {
                AppContext.SetSwitch(Switch, fast);
                using var db = new SqlCeConnection(Options(fast ? path : control));
                db.Open();
                var handle = Handle(db);
                using var tx = db.BeginTransaction();
                using var cmd = new SqlCeCommand("UPDATE Wide SET V=1 WHERE Id=@id", db, tx);
                var id = cmd.Parameters.AddWithValue("@id", 1);
                for (int i = 1; i <= 128; i += 2)
                {
                    id.Value = i;
                    if (cmd.ExecuteNonQuery() != 1) throw new Exception("Missing wide row.");
                }
                tx.Commit(CommitMode.Immediate);
                if (ReferenceEquals(handle, Handle(db)) != fast || Handle(db).Length <= length)
                    throw new Exception("Unexpected growth path.");
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(control)) ||
                !engine.Verify(VerifyOption.Enhanced)) throw new Exception("Incorrect expanded image.");
        }
        finally
        {
            File.Delete(path);
            File.Delete(control);
        }
    }

    // Tests for rename conflicts must exercise replacement even when
    // the chosen statement also qualifies for page-level publication.
    internal static void WithReplacement(Action test)
    {
        bool original = !AppContext.TryGetSwitch(Switch, out bool enabled) || enabled;
        AppContext.SetSwitch(Switch, false);
        try { test(); }
        finally { AppContext.SetSwitch(Switch, original); }
    }

    static void CheckPublicationMode(string seed, string mode, string fileMode, bool inPlace)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(seed, path);
        try
        {
            using var db = new SqlCeConnection("Data Source=" + path + mode + fileMode);
            db.Open();
            var handle = Handle(db);
            using var tx = db.BeginTransaction();
            using var cmd = new SqlCeCommand("UPDATE Items SET V=12 WHERE Id=7", db, tx);
            if (cmd.ExecuteNonQuery() != 1) throw new Exception("Missing publication mode row.");
            tx.Commit(CommitMode.Immediate);
            if (ReferenceEquals(handle, Handle(db)) != inPlace)
                throw new Exception("Unexpected commit path for " + fileMode);
        }
        finally { File.Delete(path); }
    }

    static void CheckSafeMode(string seed, string mode)
    {
        const string safe = "System.Data.SqlServerCe.Managed.SafeFileReplacement";
        AppContext.TryGetSwitch(safe, out bool original);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            AppContext.SetSwitch(safe, true);
            CheckPublicationMode(seed, mode, "", false);
            CheckPublicationMode(seed, mode, ";Mode=Exclusive", false);
            foreach (bool atCommit in new[] { false, true })
            {
                File.Copy(seed, path, true);
                AppContext.SetSwitch(safe, atCommit);
                using var db = new SqlCeConnection("Data Source=" + path + mode + ";Flush Interval=60");
                db.Open();
                var stream = Inject(db, () => new CountWrites(path));
                using var cmd = new SqlCeCommand("UPDATE Items SET V=12 WHERE Id=7", db);
                if (cmd.ExecuteNonQuery() != 1) throw new Exception("Missing safe mode row.");
                AppContext.SetSwitch(safe, !atCommit);
                db.Close();
                if (stream.Bytes != 0) throw new Exception("Safe mode wrote to the original file.");
                db.Open();
                cmd.CommandText = "SELECT V FROM Items WHERE Id=7";
                if (cmd.ExecuteScalar() is not 12) throw new Exception("Safe mode lost deferred update.");
            }
        }
        finally
        {
            AppContext.SetSwitch(safe, original);
            File.Delete(path);
        }
    }

    static void CheckPeers(string seed, string mode, CommitMode commit)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(seed, path);
        try
        {
            string cs = "Data Source=" + path + mode + ";Flush Interval=60";
            using var db = new SqlCeConnection(cs);
            using var peer = new SqlCeConnection(cs);
            db.Open();
            peer.Open();
            var handle = Handle(db);
            using (var external = OperatingSystem.IsWindows()
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
            {
                using var tx = db.BeginTransaction();
                using var cmd = new SqlCeCommand("UPDATE Items SET V=12 WHERE Id=7", db, tx);
                if (cmd.ExecuteNonQuery() != 1) throw new Exception("Missing peer row.");
                tx.Commit(commit);
                db.Close();
                using var read = new SqlCeCommand("SELECT V FROM Items WHERE Id=7", peer);
                if (!ReferenceEquals(handle, Handle(peer)) || read.ExecuteScalar() is not 12)
                    throw new Exception("Lost shared commit.");
                peer.Close();
            }
            peer.Open();
            using var check = new SqlCeCommand("SELECT V FROM Items WHERE Id=7", peer);
            if (check.ExecuteScalar() is not 12) throw new Exception("Shared change was not durable.");
        }
        finally { File.Delete(path); }
    }

    static void CheckDetachedWriter(string seed, string mode)
    {
        if (OperatingSystem.IsWindows()) return;
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(seed, path);
        try
        {
            using var db = new SqlCeConnection("Data Source=" + path + mode);
            db.Open();
            using var tx = db.BeginTransaction();
            using var cmd = new SqlCeCommand("UPDATE Items SET V=12 WHERE Id=7", db, tx);
            if (cmd.ExecuteNonQuery() != 1) throw new Exception("Missing detached row.");
            File.Move(path, path + ".old");
            File.Copy(seed, path);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            try { tx.Commit(CommitMode.Immediate); throw new Exception("Committed to a detached file."); }
            catch (System.Data.DBConcurrencyException) { tx.Rollback(); }
            db.Close();
            var expected = File.ReadAllBytes(seed);
            if (!expected.AsSpan().SequenceEqual(File.ReadAllBytes(path)) ||
                !expected.AsSpan().SequenceEqual(File.ReadAllBytes(path + ".old")))
                throw new Exception("Detached commit changed a file.");
        }
        finally { File.Delete(path); File.Delete(path + ".old"); }
    }

    internal static void Run(string? output)
    {
        string prefix = output ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        bool original = !AppContext.TryGetSwitch(Switch, out bool enabled) || enabled;
        try
        {
            CheckMapOrder();
            foreach (var mode in Modes)
            {
                string path = ShadowPath(prefix, mode);
                string control = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
                if (File.Exists(path)) throw new IOException("Shadow test requires a fresh file.");
                try
                {
                    string Options(string file) => "Data Source=" + file + ";Mode=Exclusive" + mode;
                    using var engine = new SqlCeEngine(Options(path));
                    engine.CreateDatabase();
                    using (var seed = new SqlCeConnection(Options(path)))
                    {
                        seed.Open();
                        using var tx = seed.BeginTransaction();
                        using var q = new SqlCeCommand("CREATE TABLE Items (Id int PRIMARY KEY, V int)", seed, tx);
                        q.ExecuteNonQuery();
                        q.CommandText = "INSERT INTO Items VALUES(@id,0)";
                        var id = q.Parameters.AddWithValue("@id", 1);
                        for (int i = 1; i <= 256; i++)
                        {
                            id.Value = i;
                            q.ExecuteNonQuery();
                        }
                        tx.Commit(CommitMode.Immediate);
                    }
                    using (var file = new FileStream(path, FileMode.Append))
                        file.Write(new byte[65536]);
                    CheckPublicationMode(path, mode, "", true);
                    CheckPublicationMode(path, mode, ";Mode=Exclusive", true);
                    CheckPublicationMode(path, mode, ";Mode=Shared Read", false);
                    WithReplacement(() => CheckPublicationMode(path, mode, "", false));
                    CheckPeers(path, mode, CommitMode.Immediate);
                    CheckPeers(path, mode, CommitMode.Deferred);
                    CheckDetachedWriter(path, mode);
                    CheckGrowth(mode);
                    AppContext.SetSwitch(Switch, true);
                    CheckSafeMode(path, mode);
                    foreach (var phase in new[] { "page", "before", "torn", "published" })
                        Interrupt(path, mode, phase, output != null);
                    CheckReadback(path, mode, false);
                    CheckReadback(path, mode, true);
                    CheckReadback(path, mode, true, 1);
                    CheckReadback(path, mode, true, 44, fail: true);
                    CheckReadback(path, mode, true, 512, fail: true);
                    CheckHeaderFault(path, mode, unrelated: true);
                    CheckHeaderFault(path, mode, unrelated: false);
                    CheckDeferred(path, mode, multiple: false, timer: false);
                    CheckDeferred(path, mode, multiple: true, timer: false);
                    CheckDeferred(path, mode, multiple: false, timer: true);
                    CheckDeferredFault(path, mode);
                    File.Copy(path, control);
                    foreach (bool fast in new[] { false, true })
                    {
                        AppContext.SetSwitch(Switch, fast);
                        using var db = new SqlCeConnection(Options(fast ? path : control));
                        db.Open();
                        void Change(string sql, bool rollback = false, bool eligible = true)
                        {
                            var before = Handle(db);
                            using var tx = db.BeginTransaction();
                            using var cmd = new SqlCeCommand(sql, db, tx);
                            if (cmd.ExecuteNonQuery() != 1) throw new Exception(sql);
                            if (rollback) tx.Rollback();
                            else tx.Commit(CommitMode.Immediate);
                            if (ReferenceEquals(before, Handle(db)) != (rollback || fast && eligible))
                                throw new Exception("Unexpected publication path for " + sql);
                        }
                        Change("UPDATE Items SET V=99 WHERE Id=2", rollback: true);
                        for (int i = 0; i < 6; i++) Change("UPDATE Items SET V=V+1 WHERE Id=7");
                        var handle = Handle(db);
                        using (var tx = db.BeginTransaction())
                        {
                            void Run(string sql)
                            {
                                using var cmd = new SqlCeCommand(sql, db, tx);
                                cmd.ExecuteNonQuery();
                            }
                            Run("UPDATE Items SET V=41 WHERE Id=7");
                            Run("SAVEPOINT first");
                            Run("UPDATE Items SET V=99 WHERE Id=7");
                            Run("DELETE FROM Items WHERE Id=240");
                            Run("ROLLBACK TO first");
                            Run("UPDATE Items SET V=V-35 WHERE Id=7");
                            Run("UPDATE Items SET V=1 WHERE Id=240");
                            Run("UPDATE Items SET V=V-1 WHERE Id=240");
                            using var readBack = new SqlCeCommand("SELECT SUM(V) FROM Items", db, tx);
                            if (Convert.ToInt32(readBack.ExecuteScalar()) != 6) throw new Exception("Savepoint changed.");
                            tx.Commit(CommitMode.Immediate);
                        }
                        if (ReferenceEquals(handle, Handle(db)) != fast) throw new Exception("Unexpected batch path.");
                        Change("DELETE FROM Items WHERE Id=8");
                        using var prior = new SqlCeCommand("UPDATE Items SET V=11 WHERE Id=3", db);
                        prior.ExecuteNonQuery();
                        Change("UPDATE Items SET V=12 WHERE Id=4", eligible: false);
                        Change("UPDATE Items SET V=13 WHERE Id=5");
                    }
                    if (!File.ReadAllBytes(control).AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                        throw new Exception("Shadow commit changed the physical file layout.");
                    if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid shadow file.");
                    using var reopened = new SqlCeConnection(Options(path));
                    reopened.Open();
                    using var read = new SqlCeCommand("SELECT SUM(V) FROM Items", reopened);
                    if (read.ExecuteScalar() is not 42) throw new Exception("Wrong shadow data.");
                }
                finally
                {
                    File.Delete(control);
                    if (output == null) File.Delete(path);
                }
            }
        }
        finally { AppContext.SetSwitch(Switch, original); }
        Console.WriteLine("Shared and exclusive shadow commits matched staged bytes across all three encryption settings.");
    }
}
