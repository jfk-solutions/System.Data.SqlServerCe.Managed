using System.Data;
using System.Data.SqlServerCe;

static class IsolationTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Timeout(Action operation, string table)
    {
        try { operation(); throw new Exception("Conflicting operation succeeded."); }
        catch (SqlCeLockTimeoutException e) when (e.NativeError == 25090 &&
            e.Errors[0].ErrorParameters[0] == table) { }
    }

    internal static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = $"Data Source={path};Default Lock Timeout=30";
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var a = new SqlCeConnection(cs);
            using var b = new SqlCeConnection(cs);
            a.Open();
            b.Open();
            using var q = a.CreateCommand();
            using var other = b.CreateCommand();
            void Execute(string sql)
            {
                other.CommandText = sql;
                other.ExecuteNonQuery();
            }

            Execute("CREATE TABLE Markers (Id int IDENTITY PRIMARY KEY, V int)");
            using (var tx = a.BeginTransaction())
            {
                using var change = new SqlCeCommand("", a, tx);
                void Run(string sql) { change.CommandText = sql; change.ExecuteNonQuery(); }
                object? Get(string sql) { change.CommandText = sql; return change.ExecuteScalar(); }
                Run("SAVEPOINT initial");
                Execute("INSERT INTO Markers(V) VALUES(5)");
                Run("INSERT INTO Markers(V) VALUES(6)");
                Run("SAVEPOINT [Before Change]");
                Run("UPDATE Markers SET V=30 WHERE Id=2");
                Run("SAVEPOINT [Before Change]");
                Run("DROP TABLE Markers");
                Run("ROLLBACK TO SAVEPOINT [before change]");
                Check(Get("SELECT V FROM Markers WHERE Id=2") is 30, "Savepoint DDL rollback.");
                Run("RELEASE SAVEPOINT [Before Change]");
                Run("ROLLBACK TO [Before Change]");
                Check(Get("SELECT V FROM Markers WHERE Id=2") is 6, "Outer savepoint.");
                Run("INSERT INTO Markers(V) VALUES(7)");
                Run("ROLLBACK TO [Before Change]");
                Check(Get("SELECT @@IDENTITY") is 2m, "Restored identity.");
                Run("ROLLBACK TO initial");
                Check(Get("SELECT COUNT(*) FROM Markers") is 1, "Savepoint lost a peer commit.");
                try { Run("RELEASE [Before Change]"); throw new Exception("Stale savepoint."); }
                catch (InvalidOperationException) { }
                Run("INSERT INTO Markers(V) VALUES(9)");
                Run("RELEASE initial");
                tx.Commit(CommitMode.Immediate);
            }
            other.CommandText = "SELECT V FROM Markers WHERE Id=2";
            Check(other.ExecuteScalar() is 9, "Commit after savepoint rollback.");

            Execute("CREATE TABLE LockRows (Id int PRIMARY KEY, V int)");
            Execute("INSERT INTO LockRows VALUES(1,7),(2,7)");
            foreach (var level in new[] { IsolationLevel.RepeatableRead, IsolationLevel.Serializable })
            {
                using (var read = a.BeginTransaction(level))
                using (var get = new SqlCeCommand("SELECT V FROM LockRows WHERE Id=@key", a, read))
                {
                    get.Parameters.AddWithValue("@key", 1);
                    Check(get.ExecuteScalar() is 7, "Initial point lock.");
                    const string different = "UPDATE LockRows SET V=9 WHERE Id=2";
                    if (level == IsolationLevel.Serializable) Timeout(() => Execute(different), "LockRows");
                    else Execute(different);
                    Timeout(() => Execute("UPDATE LockRows SET V=8 WHERE Id=1"), "LockRows");
                    Timeout(() => Execute("UPDATE LockRows SET Id=3 WHERE Id=2"), "LockRows");
                    Timeout(() => Execute("DELETE FROM LockRows WHERE Id=1 OR Id=2"), "LockRows");
                    read.Rollback();
                }
                using (var writer = b.BeginTransaction())
                using (var change = new SqlCeCommand("UPDATE LockRows SET V=8 WHERE Id=1", b, writer))
                using (var read = a.BeginTransaction(level))
                using (var get = new SqlCeCommand("SELECT V FROM LockRows WHERE Id=2", a, read))
                {
                    change.ExecuteNonQuery();
                    if (level == IsolationLevel.Serializable) Timeout(() => get.ExecuteScalar(), "LockRows");
                    else Check(get.ExecuteScalar() is 9, "Disjoint read was blocked.");
                    get.CommandText = "SELECT V FROM LockRows WHERE Id=1";
                    Timeout(() => get.ExecuteScalar(), "LockRows");
                    writer.Rollback();
                    read.Rollback();
                }
            }

            Execute("CREATE TABLE Parents (Id int PRIMARY KEY, V int)");
            Execute("CREATE TABLE Children (Id int PRIMARY KEY, P int, FOREIGN KEY(P) REFERENCES Parents(Id) ON DELETE CASCADE ON UPDATE CASCADE)");
            Execute("INSERT INTO Parents VALUES(1,10)");
            Execute("INSERT INTO Children VALUES(1,1)");
            using (var a1 = a.BeginTransaction())
            using (var a2 = a.BeginTransaction())
            using (var edit = new SqlCeCommand("UPDATE Parents SET V=12 WHERE Id=1", a, a1))
            using (var observe = new SqlCeCommand("SELECT V FROM Parents WHERE Id=1", a, a2))
            {
                edit.ExecuteNonQuery();
                Check(observe.ExecuteScalar() is 10, "Sibling transaction saw a pending update.");
                using var independent = new SqlCeCommand(observe.CommandText, a);
                Check(independent.ExecuteScalar() is 10, "Autocommit saw a pending update.");
                using var conflicting = new SqlCeCommand(edit.CommandText, a, a2);
                Timeout(() => conflicting.ExecuteNonQuery(), "Parents");
                a1.Commit();
                Check(edit.Transaction == null && observe.ExecuteScalar() is 12, "Sibling commit not visible.");
                using var cursor = observe.ExecuteResultSet(ResultSetOptions.Updatable);
                Check(cursor.Read(), "Missing sibling cursor row.");
                cursor.SetInt32(0, 13);
                cursor.Update();
                Check(independent.ExecuteScalar() is 12, "Cursor update escaped transaction.");
                cursor.Close();
                a2.Rollback();
                Check(independent.ExecuteScalar() is 12, "Rollback damaged sibling commit.");
            }
            Execute("UPDATE Parents SET V=10 WHERE Id=1");
            foreach (var level in new[] { IsolationLevel.ReadUncommitted, IsolationLevel.Chaos, IsolationLevel.Snapshot })
            {
                try { using var invalid = a.BeginTransaction(level); throw new Exception("Invalid isolation accepted."); }
                catch (ArgumentException) { }
            }

            foreach (var level in new[] { IsolationLevel.Unspecified, IsolationLevel.ReadCommitted,
                                          IsolationLevel.RepeatableRead, IsolationLevel.Serializable })
            {
                using var tx = a.BeginTransaction(level);
                Check(tx.IsolationLevel == level, "Transaction level.");
                q.Transaction = tx;
                q.CommandText = "SELECT COUNT(*) FROM Parents";
                Check(q.ExecuteScalar() is 1, "Initial transaction read.");
                const string update = "UPDATE Parents SET V=12 WHERE Id=1";
                const string insert = "INSERT INTO Parents VALUES(2,20)";
                if (level is IsolationLevel.Serializable or IsolationLevel.RepeatableRead)
                    Timeout(() => Execute(update), "Parents");
                else Execute(update);
                if (level == IsolationLevel.Serializable) Timeout(() => Execute(insert), "Parents");
                else Execute(insert);
                Check((int)q.ExecuteScalar()! == (level == IsolationLevel.Serializable ? 1 : 2),
                    "Unexpected phantom visibility.");
                Execute("UPDATE Children SET P=1 WHERE Id=1");
                q.CommandText = "UPDATE Parents SET V=30 WHERE Id=1";
                Check(q.ExecuteNonQuery() == 1, "Read-to-write upgrade.");
                tx.Rollback();
                Execute("DELETE FROM Parents WHERE Id=2");
            }

            using (var tx = a.BeginTransaction(IsolationLevel.Serializable))
            {
                q.Transaction = tx;
                q.CommandText = "SELECT P FROM Children WHERE Id=1";
                Check(q.ExecuteScalar() is 1, "Child missing.");
                Timeout(() => Execute("DELETE FROM Parents WHERE Id=1"), "Children");
                Timeout(() => Execute("UPDATE Parents SET Id=3 WHERE Id=1"), "Children");
                tx.Commit();
            }

            using (var tx = b.BeginTransaction())
            {
                other.Transaction = tx;
                Execute("UPDATE Parents SET V=55 WHERE Id=1");
                using var read = a.BeginTransaction(IsolationLevel.RepeatableRead);
                q.Transaction = read;
                q.CommandText = "SELECT V FROM Parents WHERE Id=1";
                Timeout(() => q.ExecuteScalar(), "Parents");
                tx.Commit();
                Check(q.ExecuteScalar() is 55, "Committed writer not visible after timeout.");
                read.Commit();
            }

            using var waiter = new SqlCeConnection("Data Source=" + path);
            waiter.Open();
            using (var tx = b.BeginTransaction())
            {
                other.Transaction = tx;
                Execute("UPDATE Parents SET V=66 WHERE Id=1");
                using var read = waiter.BeginTransaction(IsolationLevel.Serializable);
                using var select = new SqlCeCommand("SELECT V FROM Parents WHERE Id=?", waiter, read);
                select.Parameters.AddWithValue("@id", 1);
                var result = Task.Run(() => select.ExecuteScalar());
                try { Check(!result.Wait(100), "Reader passed an uncommitted writer."); }
                finally { tx.Commit(); }
                Check(result.GetAwaiter().GetResult() is 66, "Reader retained a stale snapshot.");
                read.Rollback();
            }
            other.Transaction = null;
            Execute("DELETE FROM Parents WHERE Id=1");
            other.CommandText = "SELECT COUNT(*) FROM Children";
            Check(other.ExecuteScalar() is 0, "Cascading delete after read lock release.");

            Execute("CREATE TABLE MiddleKeys (Id int DEFAULT 0 PRIMARY KEY, " +
                "FOREIGN KEY(Id) REFERENCES Parents(Id) ON DELETE SET DEFAULT)");
            Execute("CREATE TABLE EndKeys (Id int, FOREIGN KEY(Id) REFERENCES MiddleKeys(Id) ON UPDATE CASCADE)");
            Execute("INSERT INTO Parents VALUES(0,0)");
            Execute("INSERT INTO Parents VALUES(1,1)");
            Execute("INSERT INTO MiddleKeys VALUES(1)");
            Execute("INSERT INTO EndKeys VALUES(1)");
            using (var tx = a.BeginTransaction(IsolationLevel.RepeatableRead))
            {
                q.Transaction = tx;
                q.CommandText = "SELECT Id FROM EndKeys";
                Check(q.ExecuteScalar() is 1, "Initial descendant key.");
                Timeout(() => Execute("DELETE FROM Parents WHERE Id=1"), "EndKeys");
                tx.Commit();
            }
            Execute("DELETE FROM Parents WHERE Id=1");
            other.CommandText = "SELECT Id FROM EndKeys";
            Check(other.ExecuteScalar() is 0, "SET DEFAULT did not propagate through ON UPDATE CASCADE.");
        }
        finally { File.Delete(path); }
    }
}
