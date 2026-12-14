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
