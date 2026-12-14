using System.Data.SqlServerCe;
using System.Transactions;

static class EnlistmentTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Rejected(Action operation)
    {
        try { operation(); throw new Exception("Invalid enlistment allowed."); }
        catch (InvalidOperationException) { }
    }

    internal static async Task Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = $"Data Source={path};Password=ScopeFixture";
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var observer = new SqlCeConnection(cs);
            observer.Open();
            using var check = observer.CreateCommand();
            check.CommandText = "CREATE TABLE Entries (Id int IDENTITY PRIMARY KEY, Payload int)";
            check.ExecuteNonQuery();
            check.CommandText = "SELECT COUNT(*) FROM Entries";
            int Count() => (int)check.ExecuteScalar()!;

            using var db = new SqlCeConnection(cs);
            using var insert = new SqlCeCommand("INSERT INTO Entries(Payload) VALUES(10)", db);
            using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            {
                db.Open();
                await Task.Yield();
                insert.ExecuteNonQuery();
                Check(insert.Transaction == null && Count() == 0, "Ambient write was published early.");
                using var query = new SqlCeCommand(check.CommandText, db);
                Check(query.ExecuteScalar() is 1, "Ambient read missed its own insert.");
                db.EnlistTransaction(Transaction.Current);
                Rejected(() => db.BeginTransaction());
                using var second = new SqlCeConnection(cs);
                Rejected(second.Open);
                Check(second.State == System.Data.ConnectionState.Closed, "Failed enlistment left connection open.");
                db.Close();
                Check(Count() == 0, "Close committed a pending scope.");
                using (new TransactionScope(TransactionScopeOption.Suppress))
                {
                    db.Open();
                    using var read = new SqlCeCommand(check.CommandText, db);
                    Check(read.ExecuteScalar() is 0, "Reopen inherited the pending image.");
                    db.Close();
                }
                scope.Complete();
            }
            Check(Count() == 1, "Closed session lost scope commit.");

            using (var scope = new TransactionScope())
            {
                db.Open();
                insert.ExecuteNonQuery();
                db.Close();
            }
            Check(Count() == 1, "Closed session escaped rollback.");

            using (var scope = new TransactionScope())
            {
                db.Open();
                using var query = new SqlCeCommand("SELECT * FROM Entries", db);
                using var cursor = query.ExecuteResultSet(ResultSetOptions.Updatable);
                var record = cursor.CreateRecord();
                record.SetInt32(1, 11);
                cursor.Insert(record);
                Check(Count() == 1, "Cursor insert escaped scope.");
                scope.Complete();
            }
            Check(Count() == 2, "Cursor commit missing.");
            insert.ExecuteNonQuery();
            Check(Count() == 3, "Connection unusable after completion.");

            using (var explicitTx = new CommittableTransaction())
            {
                db.EnlistTransaction(explicitTx);
                insert.ExecuteNonQuery();
                Check(Count() == 3, "Explicit enlistment committed early.");
                using var pendingQuery = new SqlCeCommand("SELECT * FROM Entries", db);
                using var pendingReader = pendingQuery.ExecuteReader();
                Check(pendingReader.Read(), "Missing row before coordinator rollback.");
                await Task.Run(explicitTx.Rollback);
                Check(pendingReader.IsClosed, "Coordinator rollback retained a reader on another thread.");
            }
            Check(Count() == 3, "Explicit rollback failed.");
            using (var local = db.BeginTransaction())
            using (var scope = new CommittableTransaction())
            {
                Rejected(() => db.EnlistTransaction(scope));
                local.Rollback();
            }
            db.Close();

            using (var scope = new TransactionScope())
            using (var independent = new SqlCeConnection(cs + ";Enlist=false"))
            {
                independent.Open();
                using var own = new SqlCeCommand(insert.CommandText, independent);
                own.ExecuteNonQuery();
                Check(Count() == 4, "Automatic enlistment opt-out ignored.");
                independent.EnlistTransaction(Transaction.Current);
                own.ExecuteNonQuery();
            }
            Check(Count() == 5, "Explicit enlistment bypassed opt-out.");
            check.CommandText = "SELECT MAX(Id) FROM Entries";
            Check(check.ExecuteScalar() is 7, "Rollback reused a reserved identity.");
        }
        finally { File.Delete(path); }
    }
}
