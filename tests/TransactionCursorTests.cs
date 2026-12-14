using System;
using System.Data;
using System.Data.SqlServerCe;

// Compiled against both providers.
public static class TransactionCursorTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void Finish(SqlCeTransaction tx, int operation)
    {
        switch (operation)
        {
            case 0: tx.Commit(); break;
            case 1: tx.Commit(CommitMode.Immediate); break;
            case 2: tx.Rollback(); break;
            default: tx.Dispose(); break;
        }
    }

    static void Reject(SqlCeTransaction tx, int operation)
    {
        try { Finish(tx, operation); }
        catch (InvalidOperationException e)
        {
            Check(e.GetType() == typeof(InvalidOperationException), "Unexpected transaction error.");
            return;
        }
        throw new Exception("Transaction finished with an open cursor.");
    }

    static void Exercise(SqlCeConnection db, int operation, string kind)
    {
        using (var tx = db.BeginTransaction())
        using (var q = new SqlCeCommand("UPDATE Sample SET Val=Val+1", db, tx))
        {
            q.ExecuteNonQuery();
            q.CommandText = kind == "empty" ? "SELECT * FROM Sample WHERE Val=-1" : "SELECT * FROM Sample";
            if (kind == "direct")
            {
                q.CommandType = CommandType.TableDirect;
                q.CommandText = "Sample";
            }
            using (var r = kind == "scroll" ? q.ExecuteResultSet(ResultSetOptions.Scrollable) :
                kind == "update" ? q.ExecuteResultSet(ResultSetOptions.Updatable) :
                q.ExecuteReader(kind == "schema" ? CommandBehavior.SchemaOnly : CommandBehavior.Default))
            {
                if (kind == "done") while (r.Read()) { }
                if (kind == "next") r.NextResult();
                if (kind == "disposed command") q.Dispose();
                Reject(tx, operation);
                Check(!r.IsClosed, "Rejected transaction completion closed the cursor.");
                if (kind == "reader") Check(r.Read(), "Cannot read after rejected transaction completion.");
                using (var other = new SqlCeCommand("SELECT COUNT(*) FROM Sample", db, tx))
                {
                    Check(object.Equals(other.ExecuteScalar(), 1), "Transaction could not execute a second command.");
                    using (var second = other.ExecuteReader())
                    {
                        r.Close();
                        r.Close();
                        Reject(tx, operation);
                    }
                }
            }
            Finish(tx, operation);
        }
    }

    static void CheckEnlistment(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT * FROM Sample", db))
        using (var scope = new System.Transactions.CommittableTransaction())
        {
            using (var prior = q.ExecuteReader())
            {
                try { db.EnlistTransaction(scope); throw new Exception("Enlisted over a pending cursor."); }
                catch (InvalidOperationException) { }
                Check(!prior.IsClosed && prior.Read(), "Rejected enlistment damaged the previous reader.");
            }
            db.EnlistTransaction(scope);
            using (var reader = q.ExecuteReader())
            {
                scope.Rollback();
                Check(reader.IsClosed && db.State == ConnectionState.Open, "Explicit enlistment retained a cursor.");
            }
        }
        using (var tx = db.BeginTransaction())
        using (var q = new SqlCeCommand("SELECT * FROM Sample", db))
        {
            using (var r = q.ExecuteReader())
            {
                q.Transaction = null;
                try { q.Transaction = tx; throw new Exception("Moved active reader into transaction."); }
                catch (InvalidOperationException) { }
                Check(q.Transaction == null && r.Read(), "Failed transaction change moved the cursor.");
            }
            q.Transaction = tx;
            using (var r = q.ExecuteResultSet(ResultSetOptions.Scrollable))
            {
                q.Transaction = tx;
                try { q.Transaction = null; throw new Exception("Detached active result set."); }
                catch (InvalidOperationException) { }
                Check(q.Transaction == tx && r.Read(), "Failed transaction change detached the result set.");
            }
            tx.Rollback();
        }
    }

    static void CheckScopes(SqlCeConnection db, int expected)
    {
        foreach (bool complete in new[] { false, true })
        foreach (bool close in new[] { false, true })
        {
            db.Close();
            using (var q = db.CreateCommand())
            {
                SqlCeDataReader reader;
                SqlCeResultSet cursor;
                using (var scope = new System.Transactions.TransactionScope())
                {
                    db.Open();
                    q.CommandText = "UPDATE Sample SET Val=Val+1";
                    q.ExecuteNonQuery();
                    q.CommandText = "SELECT Val FROM Sample";
                    reader = q.ExecuteReader(close ? CommandBehavior.CloseConnection : CommandBehavior.Default);
                    cursor = q.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable);
                    Check(reader.Read() && reader.GetInt32(0) == expected + 1 && cursor.Read(), "Missing scoped write.");
                    if (complete) scope.Complete();
                }
                using (reader)
                using (cursor)
                {
                    Check(reader.IsClosed && cursor.IsClosed, "Scope completion retained a cursor.");
                    Check(db.State == (close ? ConnectionState.Closed : ConnectionState.Open), "Incorrect connection state.");
                    if (close) db.Open();
                    if (complete) expected++;
                    Check(object.Equals(q.ExecuteScalar(), expected), "Incorrect scoped transaction outcome.");
                }
            }
        }
    }

    public static void Run(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        try
        {
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "CREATE TABLE Sample (Val int)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Sample VALUES (0)";
                q.ExecuteNonQuery();
                int expected = 0;
                foreach (string kind in new[] { "reader", "empty", "done", "schema", "next", "direct", "scroll", "update", "disposed command" })
                for (int op = 0; op < 4; op++)
                {
                    Exercise(db, op, kind);
                    if (op < 2) expected++;
                    q.CommandText = "SELECT Val FROM Sample";
                    Check(object.Equals(q.ExecuteScalar(), expected), "Incorrect transaction outcome for " + kind);
                }
                using (var independent = q.ExecuteReader())
                using (var tx = db.BeginTransaction()) tx.Commit();
                using (var tx = db.BeginTransaction())
                using (var local = new SqlCeCommand("UPDATE Sample SET Val=-1", db, tx))
                {
                    local.ExecuteNonQuery();
                    local.CommandText = "SELECT * FROM Sample";
                    using (var first = local.ExecuteReader())
                    using (var second = local.ExecuteResultSet(ResultSetOptions.Scrollable))
                    {
                        db.Close();
                        Check(first.IsClosed && second.IsClosed, "Connection left transaction cursors open.");
                        try { tx.Commit(); throw new Exception("Closed session committed."); }
                        catch (ObjectDisposedException) { }
                    }
                }
                db.Open();
                Check(object.Equals(q.ExecuteScalar(), expected), "Connection close did not roll back.");
                CheckEnlistment(db);
                CheckScopes(db, expected);
                using (var one = q.ExecuteReader())
                using (var two = q.ExecuteReader(CommandBehavior.CloseConnection))
                {
                    two.Close();
                    Check(one.IsClosed && db.State == ConnectionState.Closed, "CloseConnection left a reader open.");
                }
            }
        }
        finally { System.IO.File.Delete(path); }
    }
}
