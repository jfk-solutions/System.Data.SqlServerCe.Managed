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
        catch (System.Data.DBConcurrencyException) { }
        survivor.SetInt32(0, 8);
        survivor.Update();
        Check(q.ExecuteScalar() is 8, "Cursor lost a surviving row after deletion.");
        q.CommandText = "DELETE FROM Copies";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO Copies VALUES(8)";
        q.ExecuteNonQuery();
        try { survivor.Delete(); throw new Exception("Deleted a replacement row."); }
        catch (System.Data.DBConcurrencyException) { }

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
                    catch (System.Data.DBConcurrencyException) { }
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

    internal static void Run()
    {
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
                using var read = new SqlCeCommand("SELECT Payload FROM Events WHERE Id=2", second);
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
            Check((int)check.ExecuteScalar()! == 42, "Persisted identity sequence mismatch.");
        }
        finally { File.Delete(path); }
    }
}
