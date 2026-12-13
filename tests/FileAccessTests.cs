using System.Data.SqlServerCe;

static class FileAccessTests
{
    internal static void Run()
    {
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
            using var writer = new SqlCeConnection(cs + ";File Access Retry Timeout=2");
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
            var release = Task.Run(async () => { await Task.Delay(300); blockingCopy.Dispose(); });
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
        }
        finally
        {
            File.Delete(copy);
            File.Delete(file);
        }
    }
}
