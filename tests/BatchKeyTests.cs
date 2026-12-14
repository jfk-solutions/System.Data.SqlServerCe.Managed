using System.Data.SqlServerCe;

static class BatchKeyTests
{
    internal static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = "Data Source=" + path;
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            IntegerRanges(db);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE Nodes(Id int PRIMARY KEY, Code int UNIQUE, Parent int, " +
                "Label nvarchar(32), CONSTRAINT FK_Node FOREIGN KEY(Parent) REFERENCES Nodes(Id))";
            cmd.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO Nodes VALUES(@Id,@code,@parent,@label)";
                var id = cmd.Parameters.AddWithValue("id", 1);
                var code = cmd.Parameters.AddWithValue("@CODE", 10);
                var parent = cmd.Parameters.AddWithValue("Parent", 1);
                var label = cmd.Parameters.AddWithValue("Label", "café");
                cmd.Prepare();
                if (cmd.ExecuteNonQuery() != 1) throw new Exception("Self-reference failed.");
                id.Value = 3;
                try { cmd.ExecuteNonQuery(); throw new Exception("Duplicate secondary key accepted."); }
                catch (SqlCeException e) when (e.NativeError == 25016) { }
                code.Value = 30;
                parent.Value = 9;
                try { cmd.ExecuteNonQuery(); throw new Exception("Missing reference accepted."); }
                catch (SqlCeException e) when (e.NativeError == 25026) { }
                // Failed rows must not reserve either key. The out-of-order
                // insert also exercises the index sort fallback.
                parent.Value = 1;
                label.Value = "東京";
                if (cmd.ExecuteNonQuery() != 1) throw new Exception("Retry failed.");
                id.Value = 2;
                code.Value = 20;
                label.Value = "";
                using (var result = cmd.ExecuteReader())
                    if (result.FieldCount != 0 || result.Read() || result.RecordsAffected != 1)
                        throw new Exception("Unexpected DML reader shape.");
                id.Value = 4;
                code.Value = 40;
                label.Value = DBNull.Value;
                if (cmd.ExecuteNonQuery() != 1) throw new Exception("NULL insert failed.");
                tx.Commit(CommitMode.Immediate);
            }
            db.Close();
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid batch index.");
            db.Open();
            using var select = new SqlCeCommand("SELECT Label FROM Nodes ORDER BY Id", db);
            using var rows = select.ExecuteReader();
            foreach (object expected in new object[] { "café", "", "東京", DBNull.Value })
                if (!rows.Read() || !Equals(expected, rows[0])) throw new Exception("Wrong text encoding.");
            if (rows.Read()) throw new Exception("Failed statement persisted.");
        }
        finally { File.Delete(path); }
    }

    static void IntegerRanges(SqlCeConnection db)
    {
        using var q = db.CreateCommand();
        q.CommandText = "CREATE TABLE Ranges(Id bigint PRIMARY KEY, Parent bigint, " +
            "CONSTRAINT FK_Ranges FOREIGN KEY(Parent) REFERENCES Ranges(Id))";
        q.ExecuteNonQuery();
        q.CommandText = "CREATE TABLE Links(Id int PRIMARY KEY, Target bigint, " +
            "CONSTRAINT FK_Links FOREIGN KEY(Target) REFERENCES Ranges(Id))";
        q.ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        q.Transaction = tx;
        var id = q.Parameters.AddWithValue("@id", 0L);
        var parent = q.Parameters.AddWithValue("@parent", 0L);
        void Insert(long key, long target, int error = 0)
        {
            id.Value = key;
            parent.Value = target;
            try
            {
                if (q.ExecuteNonQuery() != 1 || error != 0) throw new Exception("Unexpected range insert.");
            }
            catch (SqlCeException e) when (error != 0 && e.NativeError == error) { }
        }
        q.CommandText = "INSERT INTO Ranges VALUES(@id,@parent)";
        Insert(0, 0);
        Insert(-1, 0);
        Insert(1, -1);
        Insert(0, 0, 25016);
        Insert(3, 2, 25026);
        Insert(3, 3);
        Insert(3, 3, 25016);
        Insert(long.MinValue, 3);
        Insert(long.MaxValue, long.MinValue);
        Insert(long.MaxValue, 0, 25016);
        Insert(2, 1);
        q.CommandText = "INSERT INTO Links VALUES(@id,@parent)";
        Insert(1, 4, 25026);
        Insert(1, long.MaxValue);
        Insert(2, -1);
        Insert(1, 0, 25016);
        tx.Commit(CommitMode.Immediate);
        using var next = db.BeginTransaction();
        q.Transaction = next;
        q.CommandText = "INSERT INTO Ranges VALUES(@id,@parent)";
        Insert(2, 1, 25016);
        Insert(4, long.MinValue);
        next.Rollback();
    }
}
