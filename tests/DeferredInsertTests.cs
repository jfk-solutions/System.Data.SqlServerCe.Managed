using System.Data.SqlServerCe;

static class DeferredInsertTests
{
    const string Switch = "System.Data.SqlServerCe.Managed.BatchResultSetInserts";

    internal static void Run(SqlCeConnection db)
    {
        using var q = new SqlCeCommand("CREATE TABLE DeferredRows (Id bigint PRIMARY KEY, Payload image)", db);
        q.ExecuteNonQuery();
        q.CommandText = "SELECT * FROM DeferredRows";
        using var count = new SqlCeCommand("SELECT COUNT(*) FROM DeferredRows", db);

        static void Add(SqlCeResultSet cursor, long id)
        {
            var row = cursor.CreateRecord();
            row.SetValues(new object[] { id, BitConverter.GetBytes(id) });
            cursor.Insert(row);
        }

        void DiskCount(int expected)
        {
            if (!OperatingSystem.IsWindows()) return;
            string copy = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
            File.Copy(db.DataSource, copy);
            try
            {
                using var snapshot = new SqlCeConnection("Data Source=" + copy + ";Password=RoundTrip123");
                snapshot.Open();
                using var check = new SqlCeCommand(count.CommandText, snapshot);
                if ((int)check.ExecuteScalar()! != expected) throw new Exception("Unexpected disk count.");
            }
            finally { File.Delete(copy); }
        }

        AppContext.TryGetSwitch(Switch, out bool original);
        try
        {
            AppContext.SetSwitch(Switch, false);
            using (var normal = q.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                Add(normal, 0);
                using var peer = new SqlCeConnection("Data Source=" + db.DataSource + ";Password=RoundTrip123");
                peer.Open();
                using var visible = new SqlCeCommand(count.CommandText, peer);
                if (visible.ExecuteScalar() is not 1) throw new Exception("Peer missed an ordinary insert.");
            }
            db.Close();
            db.Open();
            DiskCount(1);
            AppContext.SetSwitch(Switch, true);
            using (var cursor = q.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                for (int i = 1; i < 5000; i++) Add(cursor, i);
                DiskCount(1);
                try { Add(cursor, 1); throw new Exception("Duplicate accepted."); }
                catch (SqlCeException e) when (e.NativeError == 25016) { }
                if (!cursor.Read()) throw new Exception("Read lost rows.");
                DiskCount(5000);
                Add(cursor, 5000);
                if ((int)count.ExecuteScalar()! != 5001) throw new Exception("Command lost pending inserts.");
                DiskCount(5001);
                Add(cursor, 5001);
            }
            DiskCount(5002);
            using (var cursor = q.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                Add(cursor, 5002);
                using var tx = db.BeginTransaction();
                tx.Rollback();
                DiskCount(5003);
                Add(cursor, 5003);
                db.Close();
            }
            db.Open();
            if ((int)count.ExecuteScalar()! != 5004) throw new Exception("Connection close lost inserts.");
        }
        finally { AppContext.SetSwitch(Switch, original); }
    }
}
