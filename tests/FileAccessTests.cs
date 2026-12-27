using System.Data.SqlServerCe;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

static class FileAccessTests
{
    internal static void Run()
    {
        CheckStagedPermissions(false);
        CheckStagedPermissions(true);
        CheckPermissions();
        ShadowCommitTests.WithReplacement(CheckReplacement);
    }

    static void CheckReplacement()
    {
        const string synchronous = "System.Data.SqlServerCe.Managed.SynchronousWrites";
        AppContext.TryGetSwitch(synchronous, out bool original);
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string copy = file + ".copy";
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf"), file);
        try
        {
            string cs = "Data Source=" + file;
            using var invalid = new SqlCeConnection(cs + ";Mode=Read Only");
            try { invalid.Open(); throw new Exception("Missing temp path accepted."); }
            catch (SqlCeException e) when (e.NativeError == 25120) { }

            var before = File.ReadAllBytes(file);
            using (var read = new SqlCeConnection(cs + ";Mode=read only;Temp File Directory=" + Path.GetTempPath()))
            {
                read.Open();
                using var q = new SqlCeCommand("SELECT COUNT(*) FROM Items", read);
                if ((int)q.ExecuteScalar()! != 2) throw new Exception("Read-only row count.");
                q.CommandText = "DELETE FROM Items";
                try { q.ExecuteNonQuery(); throw new Exception("Read-only write accepted."); }
                catch (SqlCeException e) when (e.HResult == -2147217911) { }
                using var tx = read.BeginTransaction();
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Items (Id) VALUES (9)";
                try { q.ExecuteNonQuery(); throw new Exception("Read-only insert accepted."); }
                catch (SqlCeException e) when (e.HResult == -2147217911) { }
                tx.Rollback();
            }
            if (!before.SequenceEqual(File.ReadAllBytes(file))) throw new Exception("Read-only file changed.");
            if (!OperatingSystem.IsWindows()) return;
            CheckFlushRetry(file);
            CheckBackgroundRetry(file);
            AppContext.SetSwitch(synchronous, true);
            using (var blocked = new SqlCeConnection(cs))
            {
                blocked.Open();
                int failures = 0;
                SqlCeFlushFailureEventArgs? failure = null;
                blocked.FlushFailure += (sender, e) =>
                {
                    if (sender == blocked) failure = e;
                    failures++;
                    throw new InvalidOperationException("Diagnostic callback failure.");
                };
                using (var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var edit = new SqlCeCommand("DELETE FROM Items", blocked))
                {
                    try { edit.ExecuteNonQuery(); throw new Exception("Replaced a locked database."); }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { }
                }
                if (failures != 1 || failure == null || failure.Errors.Count != 1 ||
                    failure.Errors[0].HResult >= 0 || failure.Message != failure.Errors[0].Message ||
                    failure.ToString() != failure.Message) throw new Exception("Missing flush error.");
                using var count = new SqlCeCommand("SELECT COUNT(*) FROM Items", blocked);
                if (count.ExecuteScalar() is not 2) throw new Exception("Failed replacement published changes.");
            }
            if (!before.SequenceEqual(File.ReadAllBytes(file))) throw new Exception("Locked database changed.");
            if (Directory.EnumerateFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + ".*.tmp").Any())
                throw new Exception("Failed replacement left a temporary file.");
            using var writer = new SqlCeConnection(cs);
            writer.Open();
            File.Copy(file, copy);
            if (!before.SequenceEqual(File.ReadAllBytes(copy))) throw new Exception("Open database copy mismatch.");
            using var conflict = new SqlCeConnection(cs + ";Mode=Exclusive");
            try { conflict.Open(); throw new Exception("Exclusive connection accepted while open."); }
            catch (SqlCeException e) when (e.NativeError == 25035) { }
            int warnings = 0;
            SqlCeInfoMessageEventArgs? warning = null;
            writer.InfoMessage += (sender, e) =>
            {
                if (sender == writer) warning = e;
                warnings++;
            };
            using var blockingCopy = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var release = Task.Run(async () => { await Task.Delay(850); blockingCopy.Dispose(); });
            using var update = new SqlCeCommand("UPDATE Items SET Qty = 71 WHERE Id = 42", writer);
            if (update.ExecuteNonQuery() != 1) throw new Exception("Update after reader release.");
            release.GetAwaiter().GetResult();
            if (warnings != 1 || warning == null || warning.Errors.Count != 1 ||
                warning.Errors[0].HResult >= 0 || warning.Message != warning.Errors[0].Message ||
                warning.ToString() != warning.Message) throw new Exception("Missing retry diagnostic.");
            File.Copy(file, copy, true);
            using var check = new SqlCeConnection("Data Source=" + copy);
            check.Open();
            using var verify = new SqlCeCommand("SELECT Qty FROM Items WHERE Id = 42", check);
            if ((int)verify.ExecuteScalar()! != 71) throw new Exception("Copied commit missing.");
            check.Close();
            CheckConcurrentChange(copy, before);
            CheckConcurrentChange(copy, before, changePermissions: true);
        }
        finally
        {
            AppContext.SetSwitch(synchronous, original);
            File.Delete(copy);
            File.Delete(file);
        }
    }

    static void CheckBackgroundRetry(string source)
    {
        string path = source + ".background.sdf";
        string copy = path + ".copy";
        File.Copy(source, path);
        try
        {
            string cs = "Data Source=" + path + ";Flush Interval=1;File Access Retry Timeout=1";
            using var db = new SqlCeConnection(cs);
            using var peer = new SqlCeConnection(cs);
            db.Open();
            peer.Open();
            using var edit = new SqlCeCommand("UPDATE Items SET Qty=35 WHERE Id=42", db);
            using var read = new SqlCeCommand("SELECT Qty FROM Items WHERE Id=42", peer);
            using var failed = new ManualResetEventSlim();
            int failures = 0;
            db.FlushFailure += (sender, args) =>
            {
                if (sender != db || args.Errors.Count != 1) return;
                Interlocked.Increment(ref failures);
                failed.Set();
            };
            var original = File.GetLastWriteTimeUtc(path);
            using (var block = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                edit.ExecuteNonQuery();
                if (!failed.Wait(TimeSpan.FromSeconds(15))) throw new Exception("No timer failure notification.");
                if (read.ExecuteScalar() is not 35 || File.GetLastWriteTimeUtc(path) != original)
                    throw new Exception("A failed flush changed the visible or durable state.");
                // The retry must publish the latest version, including work
                // committed by a different session after the failed attempt.
                using var change = new SqlCeCommand("UPDATE Items SET Qty=36 WHERE Id=42", peer);
                change.ExecuteNonQuery();
            }
            if (!SpinWait.SpinUntil(() => File.GetLastWriteTimeUtc(path) != original, 15000))
                throw new Exception("Background flush was not retried.");
            File.Copy(path, copy);
            using var check = new SqlCeConnection("Data Source=" + copy);
            check.Open();
            using var verify = new SqlCeCommand(read.CommandText, check);
            if (verify.ExecuteScalar() is not 36 || failures != 1)
                throw new Exception("Retry failed to persist the latest committed version.");
        }
        finally
        {
            File.Delete(copy);
            File.Delete(path);
        }
    }

    static void CheckFlushRetry(string source)
    {
        string path = source + ".flush.sdf";
        File.Copy(source, path);
        try
        {
            using var db = new SqlCeConnection("Data Source=" + path + ";Flush Interval=60;File Access Retry Timeout=1");
            db.Open();
            using var q = new SqlCeCommand("UPDATE Items SET Qty=93 WHERE Id=42", db);
            q.ExecuteNonQuery();
            using (var block = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                try { db.Close(); throw new Exception("Closed without persisting the deferred write."); }
                catch (UnauthorizedAccessException) { }
                catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { }
            }
            if (db.State != System.Data.ConnectionState.Open) throw new Exception("Lost retryable session.");
            db.Close();
            db.Open();
            q.CommandText = "SELECT Qty FROM Items WHERE Id=42";
            if (q.ExecuteScalar() is not 93) throw new Exception("Close retry lost deferred changes.");
        }
        finally { File.Delete(path); }
    }

    // Pause between staging and publication even on systems where open readers allow rename.
    static void CheckStagedPermissions(bool replace)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic;
        object Create(string type, params object?[] args) => Activator.CreateInstance(
            typeof(SqlCeConnection).Assembly.GetType("System.Data.SqlServerCe." + type, true)!,
            flags, null, args, null)!;
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            var version = Create("FileVersion", Create("PageImage", 4096L));
            if (replace) File.WriteAllBytes(path, new byte[4096]);
            string temp;
            using (var source = replace ? File.OpenRead(path) : null)
            using (var stage = (IDisposable)Create("DatabaseImageFile", path, version, source))
            {
                source?.Dispose();
                temp = Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp").Single();
                if (OperatingSystem.IsWindows()) Restrict(temp);
                else File.SetUnixFileMode(temp, File.GetUnixFileMode(temp) ^ UnixFileMode.GroupRead);
                try
                {
                    stage.GetType().GetMethod("Publish", flags)!.Invoke(stage, new[] { replace ? version : null });
                    throw new Exception("Published an image with changed permissions.");
                }
                catch (System.Reflection.TargetInvocationException e) when (e.InnerException is System.Data.DBConcurrencyException) { }
            }
            if (File.Exists(path) != replace || File.Exists(temp))
                throw new Exception("Unexpected files after staged permission change.");
        }
        finally { File.Delete(path); }
    }

    static void CheckPermissions()
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string copy = file + ".copy";
        string cs = "Data Source=" + file;
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (OperatingSystem.IsWindows()) Restrict(file);
            else if (File.GetUnixFileMode(file) != ownerOnly)
                throw new Exception("New database is not private.");
            using (var connection = new SqlCeConnection(cs))
            {
                connection.Open();
                using var q = new SqlCeCommand("CREATE TABLE AccessTest (Id int PRIMARY KEY)", connection);
                q.ExecuteNonQuery();
                CheckAccess(file);
                using var tx = connection.BeginTransaction();
                q.Transaction = tx;
                q.CommandText = "INSERT AccessTest VALUES (1)";
                q.ExecuteNonQuery();
                tx.Commit(CommitMode.Immediate);
                CheckAccess(file);
            }
            engine.Compact(null);
            CheckAccess(file);
            engine.Shrink();
            CheckAccess(file);
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode shared = ownerOnly | UnixFileMode.GroupRead;
                File.SetUnixFileMode(file, shared);
                engine.Compact(null);
                if (File.GetUnixFileMode(file) != shared) throw new Exception("In-place compact lost group read access.");
                using var connection = new SqlCeConnection(cs);
                connection.Open();
                using var q = new SqlCeCommand("INSERT AccessTest VALUES (2)", connection);
                q.ExecuteNonQuery();
                if (File.GetUnixFileMode(file) != shared) throw new Exception("Commit lost group read access.");
            }
            engine.Compact("Data Source=" + copy);
            if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(copy) != ownerOnly)
                throw new Exception("A separate database copy is not private.");
            if (!engine.Verify()) throw new Exception("Rewritten database failed verification.");
        }
        finally
        {
            File.Delete(copy);
            File.Delete(file);
        }
    }

    [SupportedOSPlatform("windows")]
    static void Restrict(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(acl);
    }

    static void CheckAccess(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
                throw new Exception("Unix database permissions changed.");
            return;
        }
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (!acl.AreAccessRulesProtected || rules.Count != 1 || rules[0] is not FileSystemAccessRule rule ||
            !rule.IdentityReference.Equals(identity.User) || rule.FileSystemRights != FileSystemRights.FullControl ||
            rule.AccessControlType != AccessControlType.Allow)
            throw new Exception("Protected database access rules were lost.");
    }

    [SupportedOSPlatform("windows")]
    static void CheckConcurrentChange(string path, byte[] otherImage, bool changePermissions = false)
    {
        using var writer = new SqlCeConnection("Data Source=" + path + ";File Access Retry Timeout=3");
        writer.Open();
        // Keep the rename blocked until the provider has released its writer.
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var update = new SqlCeCommand("UPDATE Items SET Qty = 99 WHERE Id = 42", writer);
        var attempt = Task.Run(() => update.ExecuteNonQuery());
        try
        {
            long until = Environment.TickCount64 + 5000;
            while (true)
            {
                FileStream competitor;
                try { competitor = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
                catch (IOException e) when ((e.HResult & 0xffff) == 32 && !attempt.IsCompleted && Environment.TickCount64 < until)
                {
                    Thread.Sleep(5);
                    continue;
                }
                using (competitor)
                {
                    if (changePermissions) Restrict(path);
                    else
                    {
                        competitor.Write(otherImage);
                        competitor.SetLength(otherImage.Length);
                        competitor.Flush(true);
                    }
                }
                break;
            }
        }
        finally { reader.Dispose(); }
        try { attempt.GetAwaiter().GetResult(); throw new Exception("Overwrote concurrent update."); }
        catch (System.Data.DBConcurrencyException) { }
        if (changePermissions)
        {
            using var count = new SqlCeCommand("SELECT COUNT(*) FROM Items", writer);
            if (count.ExecuteScalar() is not 2) throw new Exception("Permission conflict invalidated the previous snapshot.");
            CheckAccess(path);
            if (Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp").Any())
                throw new Exception("Permission conflict left a staged image.");
        }
        writer.Close();
        if (!otherImage.SequenceEqual(File.ReadAllBytes(path))) throw new Exception("Lost concurrent image.");
    }
}
