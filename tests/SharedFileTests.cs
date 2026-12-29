using System.Data.SqlServerCe;

static class SharedFileTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void CheckBookmarks(SqlCeConnection first, SqlCeConnection second)
    {
        using var q = new SqlCeCommand("CREATE TABLE Copies (V int)", second);
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO Copies VALUES(7)";
        q.ExecuteNonQuery();
        q.ExecuteNonQuery();
        q.CommandText = "SELECT * FROM Copies";
        using var other = new SqlCeCommand(q.CommandText, first);
        using var stale = other.ExecuteResultSet(ResultSetOptions.Updatable);
        using var survivor = other.ExecuteResultSet(ResultSetOptions.Updatable);
        Check(stale.Read() && survivor.Read() && survivor.Read(), "Missing duplicate rows.");
        using (var deleting = q.ExecuteResultSet(ResultSetOptions.Updatable))
        {
            Check(deleting.Read(), "Missing first row.");
            deleting.Delete();
        }
        stale.SetInt32(0, 9);
        try { stale.Update(); throw new Exception("Stale cursor changed an identical row."); }
        catch (SqlCeException e) when (e.NativeError == 0 && e.Errors[0].HResult == -2147217885) { }
        survivor.SetInt32(0, 8);
        survivor.Update();
        Check(q.ExecuteScalar() is 8, "Cursor lost a surviving row after deletion.");
        q.CommandText = "DELETE FROM Copies";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO Copies VALUES(8)";
        q.ExecuteNonQuery();
        try { survivor.Delete(); throw new Exception("Deleted a replacement row."); }
        catch (SqlCeException e) when (e.NativeError == 0 && e.Errors[0].HResult == -2147217885) { }

        // A cursor keeps insertion identities while peers create, merge and
        // extend gaps, including a deletion at the old end of the table.
        q.CommandText = "DELETE FROM Copies";
        q.ExecuteNonQuery();
        for (int i = 0; i < 12; i++)
        {
            q.CommandText = $"INSERT INTO Copies VALUES({i})";
            q.ExecuteNonQuery();
        }
        var cursors = new List<SqlCeResultSet>();
        try
        {
            for (int i = 0; i < 12; i++)
            {
                other.CommandText = $"SELECT * FROM Copies WHERE V={i}";
                var cursor = other.ExecuteResultSet(ResultSetOptions.Updatable);
                cursors.Add(cursor);
                Check(cursor.Read() && cursor.GetInt32(0) == i, "Missing original cursor row.");
            }
            foreach (var filter in new[] { "V=2 OR V=5 OR V=11", "V=3 OR V=4 OR V=8", "V=0 OR V=9" })
            {
                q.CommandText = "DELETE FROM Copies WHERE " + filter;
                q.ExecuteNonQuery();
            }
            q.CommandText = "INSERT INTO Copies VALUES(11)";
            q.ExecuteNonQuery();
            for (int i = 0; i < cursors.Count; i++)
            {
                var cursor = cursors[i];
                cursor.SetInt32(0, i + 100);
                if (i is 1 or 6 or 7 or 10) cursor.Update();
                else
                {
                    try { cursor.Update(); throw new Exception("Stale bookmark accepted."); }
                    catch (SqlCeException e) when (e.NativeError == 0 && e.Errors[0].HResult == -2147217885) { }
                }
            }
        }
        finally { foreach (var cursor in cursors) cursor.Dispose(); }
        q.CommandText = "SELECT V FROM Copies ORDER BY V";
        using var check = q.ExecuteReader();
        foreach (int value in new[] { 11, 101, 106, 107, 110 })
            Check(check.Read() && check.GetInt32(0) == value, "Incorrect survivor after merged deletions.");
        Check(!check.Read(), "Unexpected row after merged deletions.");
    }

    delegate int HeadCounter(ReadOnlySpan<byte> page, int count);

    static void CheckHeadCounts()
    {
        var count = typeof(SqlCeConnection).Assembly.GetType("System.Data.SqlServerCe.Sdf", true)!
            .GetMethod("CountHeads", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<HeadCounter>();
        var random = new Random(847);
        var page = new byte[4096];
        random.NextBytes(page);
        int expected = 0;
        for (int slots = 0; slots <= (4096 - 24) / 4; slots++)
        {
            if (slots != 0)
            {
                byte flag = (byte)random.Next(5);
                page[4096 - 4 * slots + 3] = flag;
                if (flag == 2) expected++;
            }
            Check(count(page, slots) == expected, $"Wrong row head count for {slots} slots.");
        }
    }

    static void CheckIndexedBookmarks(string mode)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + mode;
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using (var seed = new SqlCeConnection(cs))
            {
                seed.Open();
                using var tx = seed.BeginTransaction();
                using var q = new SqlCeCommand("CREATE TABLE Marks (Id int PRIMARY KEY, V int, Pad nvarchar(3000))", seed, tx);
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Marks VALUES (@id,0,@pad)";
                var id = q.Parameters.AddWithValue("@id", 1);
                var pad = q.Parameters.Add("@pad", System.Data.SqlDbType.NVarChar, 3000);
                for (int i = 1; i <= 600; i++)
                {
                    id.Value = i;
                    pad.Value = new string('x', i == 150 ? 2600 : 13);
                    q.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
                using var gap = new SqlCeCommand("DELETE FROM Marks WHERE Id=31", seed);
                Check(gap.ExecuteNonQuery() == 1, "Missing initial gap.");
            }

            // Reopen with a gap and a continuation slot before the target.
            using var reader = new SqlCeConnection(cs);
            using var writer = new SqlCeConnection(cs);
            reader.Open();
            writer.Open();
            using var query = new SqlCeCommand("SELECT Id,V FROM Marks WHERE Id=499", reader);
            using var survivor = query.ExecuteResultSet(ResultSetOptions.Updatable);
            Check(survivor.Read() && survivor.GetInt32(0) == 499, "Missing indexed survivor.");
            using (var tx = writer.BeginTransaction())
            {
                using var q = new SqlCeCommand("", writer, tx);
                void Delete(int key)
                {
                    q.CommandText = $"DELETE FROM Marks WHERE Id={key}";
                    Check(q.ExecuteNonQuery() == 1, "Missing indexed delete.");
                }
                Delete(35);
                q.CommandText = "SAVEPOINT keep";
                q.ExecuteNonQuery();
                Delete(499);
                q.CommandText = "ROLLBACK TO keep";
                q.ExecuteNonQuery();
                Delete(498);
                Delete(500);
                tx.Commit(CommitMode.Immediate);
            }
            survivor.SetInt32(1, 42);
            survivor.Update();
            using var verify = new SqlCeCommand("SELECT V FROM Marks WHERE Id=499", writer);
            Check(verify.ExecuteScalar() is 42, "Wrong survivor after indexed deletes.");
        }
        finally { File.Delete(path); }
    }

    internal static void Run()
    {
        CheckHeadCounts();
        CheckIndexedBookmarks("");
        CheckIndexedBookmarks(";Password=SharedFixture");
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = $"Data Source={path};Password=SharedFixture";
        string readOnly = cs + ";Mode=Read Only;Temp File Directory=" + Path.GetTempPath();
        void Reject(string options, int code)
        {
            using var invalid = new SqlCeConnection(options);
            try { invalid.Open(); throw new Exception("Incompatible connection accepted."); }
            catch (SqlCeException e) when (e.NativeError == code) { }
        }
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var observer = new SqlCeConnection(readOnly);
            observer.Open();
            using var first = new SqlCeConnection(cs);
            first.Open();
            using var second = new SqlCeConnection(cs + ";Default Lock Timeout=25");
            second.Open();
            Check(first.DatabaseIdentifier == observer.DatabaseIdentifier &&
                first.DatabaseIdentifier == second.DatabaseIdentifier, "Sessions disagree about database identity.");
            Reject($"Data Source={path};Password=Wrong", 25028);
            Reject(cs + ";Mode=Shared Read", 25035);
            Reject(cs + ";Mode=Exclusive", 25035);

            using var write = new SqlCeCommand("CREATE TABLE Events (Id int IDENTITY PRIMARY KEY, Payload int UNIQUE)", first);
            write.ExecuteNonQuery();
            using var count = new SqlCeCommand("SELECT COUNT(*) FROM Events", observer);
            using var other = new SqlCeCommand("INSERT INTO Events(Payload) VALUES(20)", second);
            using (var tx = first.BeginTransaction())
            {
                write.Transaction = tx;
                write.CommandText = "INSERT INTO Events(Payload) VALUES(10)";
                write.ExecuteNonQuery();
                Check((int)count.ExecuteScalar()! == 0, "Dirty read.");
                try { other.ExecuteNonQuery(); throw new Exception("Overwrote uncommitted changes."); }
                catch (SqlCeLockTimeoutException e) when (e.NativeError == 25090 &&
                    e.Errors[0].ErrorParameters[0] == "Events") { }
                using var identity = new SqlCeCommand("SELECT @@IDENTITY", second);
                Check(identity.ExecuteScalar() is 2m, "Timed-out insert did not reserve the second identity.");
                Task.Run(() => tx.Commit()).GetAwaiter().GetResult();
            }
            write.Transaction = null;
            Check((int)count.ExecuteScalar()! == 1, "Commit not visible.");
            other.ExecuteNonQuery();
            Check((int)count.ExecuteScalar()! == 2, "Second connection overwrote the first.");
            using (var tx = first.BeginTransaction())
            {
                write.Transaction = tx;
                write.CommandText = "UPDATE Events SET Payload=30 WHERE Payload=20";
                Check(write.ExecuteNonQuery() == 1, "Stale writer snapshot.");
                using var read = new SqlCeCommand("SELECT Payload FROM Events WHERE Id=3", second);
                Check((int)read.ExecuteScalar()! == 20, "Uncommitted change visible.");
                tx.Rollback();
                Check((int)read.ExecuteScalar()! == 20, "Rollback changed committed image.");
            }
            CheckBookmarks(first, second);
            first.Close();
            second.Close();
            using (var shared = new SqlCeConnection(cs + ";Mode=Shared Read"))
            {
                shared.Open();
                Reject(cs, 25035);
                Reject(cs + ";Mode=Shared Read", 25035);
            }

            // Concurrent commits from independent sessions must retain every key.
            Parallel.For(0, 4, worker =>
            {
                using var db = new SqlCeConnection(cs + ";Default Lock Timeout=15000");
                db.Open();
                for (int i = 0; i < 10; i++)
                {
                    using var insert = new SqlCeCommand("INSERT INTO Events(Payload) VALUES(@p)", db);
                    insert.Parameters.AddWithValue("@p", 100 + worker * 10 + i);
                    insert.ExecuteNonQuery();
                }
            });
            Check((int)count.ExecuteScalar()! == 42, "Concurrent insert lost rows.");
            observer.Close();
            using var exclusive = new SqlCeConnection(cs + ";Mode=Exclusive");
            exclusive.Open();
            Reject(cs, 25035);
            Reject(readOnly, 25035);
            using var check = new SqlCeCommand("SELECT MAX(Id) FROM Events", exclusive);
            Check((int)check.ExecuteScalar()! == 43, "Persisted identity sequence mismatch.");
        }
        finally { File.Delete(path); }
    }
}
