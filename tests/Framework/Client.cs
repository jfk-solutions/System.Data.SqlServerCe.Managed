using System;
using System.Data;
using System.Data.SqlServerCe;

// Compiled with the .NET Framework compiler and the original CE 4 reference only.
public static class Client
{
    sealed class Cursor : SqlCeResultSet
    {
        int moves;
        int current;
        protected override void OnMove()
        {
            base.OnMove();
            moves++;
            try { current = GetInt32(0); }
            catch (InvalidOperationException) { current = -1; }
        }

        public void Check(SqlCeCommand query)
        {
            if (IsClosed || FieldCount != 0 || RecordsAffected != 0 || Scrollable || Updatable ||
                Sensitivity != ResultSetSensitivity.Asensitive || ContainsListCollection ||
                !IsCommandBehavior(CommandBehavior.Default) || IsCommandBehavior(CommandBehavior.SingleRow) ||
                Read() || moves != 0) throw new Exception("Unbound derived cursor.");
            if (query.ExecuteResultSet(ResultSetOptions.Scrollable, this) != this ||
                RecordsAffected != -1 || FieldCount != 1 || !HasRows || moves != 0)
                throw new Exception("Derived cursor binding.");
            using (var view = (ResultSetView)GetList())
                if (view == null) throw new Exception("Missing cursor list.");
            if (!Read() || moves != 1 || current != 1 ||
                !Read() || moves != 2 || current != 2 ||
                !ReadLast() || moves != 3 || current != 2 ||
                Read() || moves != 4 || current != -1 ||
                Read() || moves != 4 ||
                !ReadFirst() || moves != 5 || current != 1 ||
                !ReadRelative(0) || moves != 5 ||
                !ReadFirst() || moves != 6 ||
                ReadPrevious() || moves != 7 ||
                ReadPrevious() || moves != 7 ||
                !Read() || moves != 8 || current != 1)
                throw new Exception("Unexpected movement callback " + moves + " at " + current);
            if (ReadAbsolute(20) || moves != 8) throw new Exception("Invalid absolute movement.");
            try { GetInt32(0); throw new Exception("Stale value after failed absolute read."); }
            catch (InvalidOperationException) { }
            if (!Read() || current != 2 || moves != 9 || ReadAbsolute(-10) || moves != 9 ||
                !ReadPrevious() || current != 1 || moves != 10 ||
                ReadRelative(-1) || moves != 11 || ReadRelative(-1) || moves != 12)
                throw new Exception("Lost navigation bookmark.");
            Close();
            if (moves != 12 || !IsClosed || Depth != 0) throw new Exception("Derived cursor close.");
            try { var ignored = Scrollable; throw new Exception("Closed cursor reported scrollability."); }
            catch (InvalidOperationException) { }
        }
    }

    // Run unchanged against both the native provider and the managed assembly.
    public static void CheckLocalTransactions(string cs)
    {
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = new SqlCeCommand("CREATE TABLE LocalWrites (Id int PRIMARY KEY)", c))
                q.ExecuteNonQuery();
            const string count = "SELECT COUNT(*) FROM LocalWrites";
            using (var a = c.BeginTransaction())
            using (var b = c.BeginTransaction(IsolationLevel.ReadCommitted))
            using (var outside = new SqlCeCommand(count, c))
            using (var reader = new SqlCeCommand(count, c, a))
            using (var writer = new SqlCeCommand("INSERT INTO LocalWrites VALUES(1)", c, b))
            {
                if (a.Connection != c || b.Connection != c) throw new Exception("Transaction connection changed.");
                writer.ExecuteNonQuery();
                writer.CommandText = count;
                if ((int)writer.ExecuteScalar() != 1 || (int)reader.ExecuteScalar() != 0 ||
                    (int)outside.ExecuteScalar() != 0) throw new Exception("Private changes escaped.");
                b.Commit(CommitMode.Immediate);
                if (writer.Transaction != null || b.Connection != c || (int)reader.ExecuteScalar() != 1 ||
                    (int)writer.ExecuteScalar() != 1) throw new Exception("Commit visibility.");
                try { writer.Transaction = b; throw new Exception("Completed transaction accepted."); }
                catch (InvalidOperationException) { }
                reader.CommandText = "INSERT INTO LocalWrites VALUES(2)";
                reader.ExecuteNonQuery();
                a.Rollback();
                if (reader.Transaction != null || (int)outside.ExecuteScalar() != 1)
                    throw new Exception("Independent rollback.");
            }
            using (var tx = c.BeginTransaction())
            using (var rows = new SqlCeCommand("INSERT INTO LocalWrites VALUES(2)", c, tx))
            {
                rows.ExecuteNonQuery();
                rows.CommandText = "SELECT Id FROM LocalWrites ORDER BY Id";
                using (var cursor = new Cursor()) cursor.Check(rows);
                tx.Rollback();
            }
            using (var duplicate = new SqlCeCommand("INSERT INTO LocalWrites VALUES(1)", c))
            {
                try { duplicate.ExecuteNonQuery(); throw new Exception("Duplicate accepted."); }
                catch (SqlCeTransactionInProgressException) { throw new Exception("Wrong error type."); }
                catch (SqlCeException e)
                {
                    var info = new System.Runtime.Serialization.SerializationInfo(e.GetType(),
                        new System.Runtime.Serialization.FormatterConverter());
                    e.GetObjectData(info, new System.Runtime.Serialization.StreamingContext());
                    var errors = (SqlCeErrorCollection)info.GetValue("__Errors__", typeof(SqlCeErrorCollection));
                    if (errors[0].NativeError != 25016) throw new Exception("Serialized error code.");
                }
            }
            using (var a = c.BeginTransaction())
            using (var b = c.BeginTransaction())
            using (var change = new SqlCeCommand("CREATE TABLE LocalSchema (Id int)", c, a))
            {
                change.ExecuteNonQuery();
                if (c.GetSchema("Tables", new string[] { null, null, "LocalSchema" }).Rows.Count != 0)
                    throw new Exception("Uncommitted schema exposed.");
                c.Close();
                if (change.Transaction != null) throw new Exception("Command retained closed transaction.");
                try { b.Commit(); throw new Exception("Committed after close."); }
                catch (ObjectDisposedException) { }
            }
            c.Open();
            if (c.GetSchema("Tables", new string[] { null, null, "LocalSchema" }).Rows.Count != 0)
                throw new Exception("Close did not roll back.");
        }
    }

    public static void CheckScopes(string cs)
    {
        using (var setup = new SqlCeConnection(cs))
        {
            setup.Open();
            using (var create = new SqlCeCommand("CREATE TABLE ScopeWrites (Id int PRIMARY KEY)", setup))
                create.ExecuteNonQuery();
        }
        foreach (bool complete in new[] { false, true })
        {
            using (var scope = new System.Transactions.TransactionScope())
            {
                using (var enlisted = new SqlCeConnection(cs))
                {
                    enlisted.Open();
                    enlisted.EnlistTransaction(System.Transactions.Transaction.Current);
                    using (var insert = new SqlCeCommand("INSERT INTO ScopeWrites VALUES(5)", enlisted))
                    {
                        if (insert.Transaction != null || insert.ExecuteNonQuery() != 1)
                            throw new Exception("Scope insert failed.");
                    }
                }
                if (complete) scope.Complete();
            }
        }
        foreach (bool enlist in new[] { true, false })
        using (var explicitTx = new System.Transactions.CommittableTransaction())
        using (var independent = new SqlCeConnection(cs + ";Enlist=" + enlist))
        {
            independent.Open();
            independent.EnlistTransaction(explicitTx);
            using (var insert = new SqlCeCommand("INSERT INTO ScopeWrites VALUES(6)", independent))
                insert.ExecuteNonQuery();
            explicitTx.Rollback();
            using (var count = new SqlCeCommand("SELECT COUNT(*) FROM ScopeWrites", independent))
                if ((int)count.ExecuteScalar() != (enlist ? 1 : 2)) throw new Exception("Scope completion mismatch.");
        }
    }

    static int Main(string[] args)
    {
        if (Environment.Version.Major != int.Parse(args[2])) throw new Exception("Unexpected .NET runtime.");
        ReplicationTests.Run();
        using (var command = new SqlCeCommand(commandText: "SELECT @id"))
        {
            command.Parameters.AddWithValue(parameterName: "@id", value: 1);
            using (var copy = (SqlCeCommand)((ICloneable)command).Clone())
                if (copy.Parameters[0] == command.Parameters[0]) throw new Exception("Shared parameter.");
        }
        var services = (IServiceProvider)SqlCeProviderFactory.Instance;
        if (services.GetService(typeof(Client)) != null) throw new Exception("Unexpected service.");
        string source = "Data Source=" + args[0];
        using (var old = new SqlCeConnection(source))
        {
            try { old.Open(); throw new Exception("Expected legacy database."); }
            catch (SqlCeInvalidDatabaseFormatException ex)
            {
                if (ex.NativeError != 25138) throw;
            }
        }
        using (var upgrade = new SqlCeEngine(source)) upgrade.Upgrade();

        string connectionString = "Data Source=" + args[1] + ";Password=ExampleOnly;Max Database Size=512";
        using (var engine = new SqlCeEngine(connectionString)) engine.CreateDatabase();
        var db = (SqlCeConnection)new SqlCeProviderFactory().CreateConnection();
        db.ConnectionString = connectionString;
        int transitions = 0;
        StateChangeEventHandler handler = delegate { transitions++; };
        int diagnostics = 0;
        SqlCeInfoMessageEventHandler info = delegate(object sender, SqlCeInfoMessageEventArgs e) { diagnostics++; };
        SqlCeFlushFailureEventHandler failure = delegate(object sender, SqlCeFlushFailureEventArgs e) { diagnostics++; };
        db.InfoMessage += info;
        db.FlushFailure += failure;
        db.StateChange += handler;
        try
        {
            db.Open();
            using (var create = db.CreateCommand())
            {
                create.CommandText = "CREATE TABLE Books (Id bigint PRIMARY KEY, Title nvarchar(60), Cover image)";
                create.ExecuteNonQuery();
            }
            using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
            using (var cmd = new SqlCeCommand("SELECT * FROM Books", db))
            {
                cmd.Transaction = tx;
                using (var rs = cmd.ExecuteResultSet(ResultSetOptions.Updatable))
                {
                    var item = rs.CreateRecord();
                    if (item.FieldCount != 3) throw new Exception("Record shape.");
                    item.SetValue(0, 7L);
                    item.SetValue(1, "first");
                    item.SetValue(2, new byte[8192]);
                    rs.Insert(item);
                }
                cmd.CommandText = "SELECT Title FROM Books WHERE Id = @id";
                cmd.Parameters.Add(new SqlCeParameter("@id", SqlDbType.BigInt));
                cmd.Parameters["@id"].Value = 7L;
                using (var rs = cmd.ExecuteResultSet(ResultSetOptions.Updatable))
                {
                    if (!rs.Read()) throw new Exception("Missing inserted record.");
                    rs.SetValue(0, "second");
                    rs.Update();
                }
                var cursor = cmd.ExecuteResultSet(ResultSetOptions.Scrollable, null);
                if (!cursor.Read() || cursor.GetString(0) != "second") throw new Exception("Initial cursor.");
                using (var view = cursor.ResultSetView)
                {
                    var list = (System.ComponentModel.IBindingList)view;
                    var row = (RowView)list[0];
                    if (list.Count != 1 || list.AllowEdit || row.UpdatableRecord.GetString(0) != "second")
                        throw new Exception("View binding.");
                }
                cmd.CommandText = "SELECT Id, Title FROM Books";
                var rebound = cmd.ExecuteResultSet(ResultSetOptions.Updatable, cursor);
                if (!Object.ReferenceEquals(cursor, rebound) || !cursor.Read() || cursor.GetInt64(0) != 7L ||
                    cursor.Scrollable || !cursor.Updatable) throw new Exception("Cursor reuse.");
                cursor.Dispose();
                var reader = cmd.ExecuteReader();
                if (reader.HiddenFieldCount != 0) throw new Exception("Hidden fields.");
                reader.Dispose();
                tx.Commit(CommitMode.Immediate);
                tx.Dispose();
            }
            using (var adapter = new SqlCeDataAdapter("SELECT Title, Cover FROM Books", db))
            {
                var result = new DataTable();
                if (adapter.Fill(result) != 1 || (string)result.Rows[0][0] != "second" ||
                    ((byte[])result.Rows[0][1]).Length != 8192) throw new Exception("Readback mismatch.");
            }
        }
        finally { db.Dispose(); }
        db.StateChange -= handler;
        db.InfoMessage -= info;
        db.FlushFailure -= failure;
        if (diagnostics != 0) throw new Exception("Unexpected connection diagnostic.");
        if (transitions != 2) throw new Exception("State notifications.");
        CheckScopes(connectionString);
        CheckLocalTransactions(connectionString);
        Console.WriteLine("Framework client passed on .NET " + Environment.Version + " with " +
            typeof(SqlCeConnection).Assembly.FullName);
        return 0;
    }
}
