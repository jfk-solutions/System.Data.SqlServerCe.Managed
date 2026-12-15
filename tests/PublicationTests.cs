using System.Data.SqlServerCe;
using System.Diagnostics;

internal static class PublicationTests
{
    static string Connection(string path) => "Data Source=" + path +
        ";Max Buffer Size=256;Password=PublicationSample;Encrypt Database=True;File Access Retry Timeout=15";

    // This entry point runs only in the disposable worker process. The parent
    // terminates it without executing finally blocks or closing the connection.
    internal static void Worker(string path, int interval)
    {
        // This worker tests the staged image and rename protocol.
        AppContext.SetSwitch("System.Data.SqlServerCe.Managed.InPlaceShadowCommits", false);
        using var db = new SqlCeConnection(Connection(path) + ";Autoshrink Threshold=0;Flush Interval=" + interval);
        db.Open();
        using var tx = db.BeginTransaction();
        using var command = new SqlCeCommand("UPDATE Journal SET Amount=Amount+10", db, tx);
        if (command.ExecuteNonQuery() != 2) throw new Exception("Worker data mismatch.");
        command.CommandText = "INSERT Journal VALUES (3,13)";
        command.ExecuteNonQuery();
        Console.WriteLine("pending");
        string? request = Console.ReadLine();
        if (request is not ("commit" or "defer")) return;
        try
        {
            tx.Commit(request == "commit" ? CommitMode.Immediate : CommitMode.Deferred);
            using var check = new SqlCeCommand("SELECT COUNT(*) FROM Journal", db);
            if (check.ExecuteScalar() is not 3) throw new Exception("Commit not visible in worker.");
            Console.WriteLine("committed");
        }
        catch (System.Data.DBConcurrencyException) { Console.WriteLine("rejected"); }
        Console.ReadLine();
    }

    static Process Start(string path, int interval = 60) =>
        StartWorker("--publication-worker", path, interval.ToString());

    internal static Process StartWorker(params string[] args)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(PublicationTests).Assembly.Location);
        foreach (var argument in args) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new Exception("Cannot start publication worker.");
    }

    internal static void Expect(Process worker, string expected)
    {
        string? actual = worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        if (actual != expected) throw new Exception($"Expected worker state {expected}, got {actual ?? "EOF"}.");
    }

    static FileStream WaitForImage(Process worker, string path)
    {
        var timer = Stopwatch.StartNew();
        while (!worker.HasExited && timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            foreach (string temp in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp"))
            {
                try
                {
                    return new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                }
                catch (IOException) { } // The writer is still flushing the temporary file.
            }
            Thread.Sleep(10);
        }
        throw new Exception("No staged database appeared while publication was blocked.");
    }

    static void ChangedImage(string path, long offset)
    {
        byte[] before = File.ReadAllBytes(path);
        using var worker = Start(path);
        try
        {
            Expect(worker, "pending");
            using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                worker.StandardInput.WriteLine("commit");
                using var change = WaitForImage(worker, path);
                if (change.Length <= 128 * 1024 || change.Length % (128 * 1024) == 0)
                    throw new Exception("Expected a partial final comparison block.");
                change.Position = offset;
                int original = change.ReadByte();
                change.Position--;
                change.WriteByte((byte)(original ^ 1));
                change.Flush(true);
            }
            Expect(worker, "rejected");
            worker.StandardInput.WriteLine("exit");
            if (!worker.WaitForExit(10000) || worker.ExitCode != 0) throw new Exception("Worker failed after rejection.");
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill();
                worker.WaitForExit();
            }
        }
        if (!before.SequenceEqual(File.ReadAllBytes(path)))
            throw new Exception("A modified staged image replaced the original database.");
        if (Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp").Any())
            throw new Exception("A rejected staged image was left behind.");
    }

    static void Interrupt(string path, bool commit, bool block, bool deferred = false, bool waitForFlush = false)
    {
        byte[] before = File.ReadAllBytes(path);
        if (waitForFlush) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        var originalTime = File.GetLastWriteTimeUtc(path);
        using var worker = Start(path, waitForFlush ? 1 : 60);
        try
        {
            Expect(worker, "pending");
            using var competitor = new SqlCeConnection(Connection(path) + ";File Access Retry Timeout=0");
            try { competitor.Open(); throw new Exception("Concurrent process acquired a writer."); }
            catch (SqlCeException e) when (e.NativeError == 25035) { }
            using var reader = block ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null;
            if (commit)
            {
                var clock = Stopwatch.StartNew();
                worker.StandardInput.WriteLine(deferred ? "defer" : "commit");
                if (block)
                {
                    WaitForImage(worker, path).Dispose();
                    // A plain writer can now open the original, but the provider
                    // must retain ownership until it has reopened the new image.
                    while (true)
                    {
                        try
                        {
                            using var probe = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                            break;
                        }
                        catch (IOException e) when ((e.HResult & 0xffff) == 32 && clock.ElapsedMilliseconds < 5000)
                        {
                            Thread.Sleep(5);
                        }
                    }
                    using var second = new SqlCeConnection(Connection(path.ToUpperInvariant()) + ";File Access Retry Timeout=0");
                    try { second.Open(); throw new Exception("Second writer entered during file replacement."); }
                    catch (SqlCeException e) when (e.NativeError == 25035) { }
                }
                else Expect(worker, "committed");
                if (waitForFlush)
                {
                    // Observe the replacement without closing the writer, then
                    // kill it so Dispose cannot hide a missing timer publication.
                    while (File.GetLastWriteTimeUtc(path) == originalTime)
                    {
                        if (clock.Elapsed > TimeSpan.FromSeconds(15))
                            throw new Exception("Deferred image never reached disk.");
                        Thread.Sleep(10);
                    }
                    Console.WriteLine($"Deferred publication (1 s interval) observed after {clock.ElapsedMilliseconds} ms.");
                }
            }
            if (worker.HasExited) throw new Exception("Worker exited prematurely.");
            worker.Kill();
            if (!worker.WaitForExit(10000)) throw new Exception("Worker did not terminate.");
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill();
                worker.WaitForExit();
            }
        }

        bool published = commit && !block && (!deferred || waitForFlush);
        if (!published && !before.SequenceEqual(File.ReadAllBytes(path)))
            throw new Exception("Interrupted statement changed the original file.");
        using var engine = new SqlCeEngine(Connection(path));
        if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Interrupted database failed verification.");
        using var db = new SqlCeConnection(Connection(path));
        db.Open();
        using var q = new SqlCeCommand("SELECT Id, Amount FROM Journal ORDER BY Id", db);
        using var rows = q.ExecuteReader();
        for (int i = 1; i <= (published ? 3 : 2); i++)
            if (!rows.Read() || rows.GetInt32(0) != i || rows.GetInt32(1) != (published ? i + 10 : i))
                throw new Exception("Partial publication after process termination.");
        if (rows.Read()) throw new Exception("Unexpected row after process termination.");
    }

    // Check scheduling separately from wall-clock measurements so a slow
    // filesystem or a paused CI worker cannot turn a correct delay into a failure.
    static void CheckSchedule(string path)
    {
        static object Field(object owner, string name) =>
            owner.GetType().GetField(name, System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!.GetValue(owner)!;

        foreach (int seconds in new[] { 4, 10, 1000 })
        {
            using var db = new SqlCeConnection(Connection(path) + ";Flush Interval=" + seconds);
            using var peer = new SqlCeConnection(Connection(path) + ";Flush Interval=1");
            db.Open();
            peer.Open();
            using var first = new SqlCeCommand("UPDATE Journal SET Amount=99 WHERE Id=1", peer);
            using var second = new SqlCeCommand("UPDATE Journal SET Amount=1 WHERE Id=1", db);
            var shared = Field(Field(db, "file"), "Shared");
            first.ExecuteNonQuery();
            var pending = Field(shared, "PendingFlush");
            if ((int)Field(pending, "interval") != seconds * 1000)
                throw new Exception("Deferred timer changed the first connection's requested interval.");
            second.ExecuteNonQuery();
            if (!ReferenceEquals(pending, Field(shared, "PendingFlush")))
                throw new Exception("A later writer replaced the pending flush.");
        }
    }

    static void CheckHandoff(string path, bool deferred)
    {
        using var worker = Start(path);
        try
        {
            Expect(worker, "pending");
            using var next = new SqlCeConnection(Connection(path));
            var opening = Task.Run(next.Open);
            worker.StandardInput.WriteLine(deferred ? "defer" : "commit");
            Expect(worker, "committed");
            if (opening.IsCompletedSuccessfully) throw new Exception("Writer acquired before handoff.");
            worker.StandardInput.WriteLine("exit");
            if (!worker.WaitForExit(30000) || worker.ExitCode != 0) throw new Exception("Writer close failed.");
            opening.GetAwaiter().GetResult();
            using var tx = next.BeginTransaction();
            using var update = new SqlCeCommand("UPDATE Journal SET Amount=14 WHERE Id=3 AND Amount=13", next, tx);
            if (update.ExecuteNonQuery() != 1) throw new Exception("Writer did not inherit committed data.");
            tx.Commit(CommitMode.Immediate);
            next.Close();
            using var engine = new SqlCeEngine(Connection(path));
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid file after writer handoff.");
            next.Open();
            using var check = new SqlCeCommand("SELECT SUM(Amount) FROM Journal", next);
            if (check.ExecuteScalar() is not 37) throw new Exception("Lost update across writer handoff.");
        }
        finally
        {
            if (!worker.HasExited) { worker.Kill(); worker.WaitForExit(); }
        }
    }

    internal static void Run()
    {
        var directory = Directory.CreateTempSubdirectory("ce-publication-");
        string path = Path.Combine(directory.FullName, "journal.sdf");
        try
        {
            using var engine = new SqlCeEngine(Connection(path));
            engine.CreateDatabase();
            using (var db = new SqlCeConnection(Connection(path)))
            {
                db.Open();
                using var q = new SqlCeCommand("CREATE TABLE Journal (Id int PRIMARY KEY, Amount int)", db);
                q.ExecuteNonQuery();
                q.CommandText = "INSERT Journal VALUES (1,1)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT Journal VALUES (2,2)";
                q.ExecuteNonQuery();
            }
            CheckSchedule(path);
            foreach (bool deferred in new[] { false, true })
            {
                string handoff = Path.Combine(directory.FullName, "handoff.sdf");
                File.Copy(path, handoff);
                try { CheckHandoff(handoff, deferred); }
                finally { File.Delete(handoff); }
            }
            // Distinct nonzero inactive extents force multiple batches through
            // the spill file. The middle and final bytes must both be checked.
            const int extent = 65536;
            byte[] tail = new byte[68 * extent];
            new Random(41).NextBytes(tail);
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write))
            {
                file.Position = 3 * extent;
                file.Write(tail);
            }
            Interrupt(path, commit: false, block: false);
            Interrupt(path, commit: true, block: false, deferred: true);
            if (OperatingSystem.IsWindows())
            {
                ChangedImage(path, 24 * extent + 123);
                ChangedImage(path, 71 * extent - 1);
                Interrupt(path, commit: true, block: true);
            }
            string timed = Path.Combine(directory.FullName, "timed.sdf");
            File.Copy(path, timed);
            try { Interrupt(timed, commit: true, block: false, deferred: true, waitForFlush: true); }
            finally
            {
                foreach (var image in directory.EnumerateFiles("timed.sdf.*.tmp")) image.Delete();
                File.Delete(timed);
            }
            Interrupt(path, commit: true, block: false);
            if (!File.ReadAllBytes(path).AsSpan(3 * extent).SequenceEqual(tail))
                throw new Exception("Publication altered inactive extents.");
        }
        finally
        {
            // Only remove this test's images, including a possible orphan after forced exit.
            foreach (var image in directory.EnumerateFiles("journal.sdf.*.tmp")) image.Delete();
            File.Delete(path);
            directory.Delete();
        }
    }
}
