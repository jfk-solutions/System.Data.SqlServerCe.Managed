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
            PreparedValues(db);
            IntegerRanges(db);
            ExistingKeys(db);
            PackedSuffix(db);
            PackedHeaders(db);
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

    static void PreparedValues(SqlCeConnection db)
    {
        using var ddl = db.CreateCommand();
        using var insert = new SqlCeCommand("INSERT INTO [Bindings] ([B], A) VALUES (@b, @a);", db);
        foreach (bool reversed in new[] { false, true })
        {
            if (reversed)
            {
                ddl.CommandText = "DROP TABLE Bindings";
                ddl.ExecuteNonQuery();
            }
            ddl.CommandText = reversed
                ? "CREATE TABLE Bindings(B int, A int, C int DEFAULT 7)"
                : "CREATE TABLE Bindings(A int, B int, C int DEFAULT 7)";
            ddl.ExecuteNonQuery();
            using var tx = db.BeginTransaction();
            insert.Transaction = tx;
            for (int i = 1; i <= 3; i++)
            {
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("@a", i);
                insert.Parameters.AddWithValue("@b", i * 10);
                if (insert.ExecuteNonQuery() != 1) throw new Exception("Repeated INSERT failed.");
            }
            tx.Commit();
            insert.Transaction = null;
            ddl.CommandText = "SELECT A, B, C FROM Bindings ORDER BY A";
            using var result = ddl.ExecuteReader();
            for (int i = 1; i <= 3; i++)
                if (!result.Read() || result.GetInt32(0) != i || result.GetInt32(1) != i * 10 || result.GetInt32(2) != 7)
                    throw new Exception("Stale parameter, column ordinal or default.");
        }
        using var last = db.BeginTransaction();
        insert.Transaction = last;
        insert.CommandText = "INSERT INTO Bindings (A, B) VALUES (?, ?)";
        for (int i = 4; i <= 5; i++)
        {
            insert.Parameters[0].Value = i;
            insert.Parameters[1].Value = i * 10;
            insert.ExecuteNonQuery();
        }
        ddl.Transaction = last;
        ddl.CommandText = "SAVEPOINT pending";
        ddl.ExecuteNonQuery();
        insert.Parameters[0].Value = 99;
        insert.ExecuteNonQuery();
        ddl.CommandText = "ROLLBACK TO pending";
        ddl.ExecuteNonQuery();
        insert.Parameters[0].Value = 7;
        insert.Parameters[1].Value = 70;
        insert.ExecuteNonQuery();
        insert.CommandText = "INSERT INTO Bindings (A, B) VALUES (?, 60)";
        insert.Parameters[0].Value = 6;
        insert.Parameters.RemoveAt(1);
        insert.ExecuteNonQuery();
        last.Commit();
        ddl.Transaction = null;
        ddl.CommandText = "SELECT COUNT(*) FROM Bindings";
        if (Convert.ToInt32(ddl.ExecuteScalar()) != 7) throw new Exception("Stale batch after rollback.");
        ddl.CommandText = "SELECT COUNT(*) FROM Bindings WHERE B = A * 10";
        if (Convert.ToInt32(ddl.ExecuteScalar()) != 7) throw new Exception("Incorrect positional INSERT binding.");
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

    static void PackedHeaders(SqlCeConnection db)
    {
        // Cross multiple packed blocks with varying NULL masks, same-length
        // payloads, and both compressed and wide Unicode fields.
        const int count = 12000;
        static object Value(int i) => (i % 31) switch
        {
            0 => DBNull.Value,
            1 => "",
            2 => "界" + i,
            _ => i.ToString("D8")
        };
        using var q = db.CreateCommand();
        q.CommandText = "CREATE TABLE Headers(Id int PRIMARY KEY, Payload nvarchar(32))";
        q.ExecuteNonQuery();
        using (var tx = db.BeginTransaction())
        {
            q.Transaction = tx;
            q.CommandText = "INSERT Headers VALUES(@id,@payload)";
            var id = q.Parameters.AddWithValue("@id", 0);
            var text = q.Parameters.AddWithValue("@payload", "");
            q.Prepare();
            for (int i = 0; i < count; i++)
            {
                id.Value = i;
                text.Value = Value(i);
                q.ExecuteNonQuery();
            }
            text.Value = "rejected";
            try { q.ExecuteNonQuery(); throw new Exception("Duplicate packed header accepted."); }
            catch (SqlCeException e) when (e.NativeError == 25016) { }
            tx.Commit(CommitMode.Immediate);
            q.Transaction = null;
        }
        db.Close();
        db.Open();
        q.Parameters.Clear();
        q.CommandText = "SELECT Id, Payload FROM Headers ORDER BY Id";
        using var rows = q.ExecuteReader();
        for (int i = 0; i < count; i++)
            if (!rows.Read() || rows.GetInt32(0) != i || !Equals(rows.GetValue(1), Value(i)))
                throw new Exception("Packed record changed at row " + i);
        if (rows.Read()) throw new Exception("Extra packed header row.");
    }

    static void ExistingKeys(SqlCeConnection db)
    {
        using var q = db.CreateCommand();
        q.CommandText = "CREATE TABLE ExistingKeys(Id bigint PRIMARY KEY)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO ExistingKeys VALUES(@id)";
        var id = q.Parameters.AddWithValue("@id", 0L);
        void Add(long key)
        {
            id.Value = key;
            if (q.ExecuteNonQuery() != 1) throw new Exception("Missing insert.");
        }
        void Duplicate(long key)
        {
            try { Add(key); throw new Exception("Duplicate key accepted."); }
            catch (SqlCeException e) when (e.NativeError == 25016) { }
        }
        using (var tx = db.BeginTransaction())
        {
            q.Transaction = tx;
            for (int i = 0; i < 2500; i++) Add(2L * i);
            tx.Commit();
        }
        // Change direction after extending the sorted end of the leaf.
        using (var tx = db.BeginTransaction())
        {
            q.Transaction = tx;
            Add(5001);
            Add(5003);
            Add(5002);
            Add(5000);
            q.CommandText = "SELECT Id FROM ExistingKeys WHERE Id >= 5000 ORDER BY Id";
            using (var reader = q.ExecuteReader())
            {
                for (int i = 5000; i <= 5003; i++)
                    if (!reader.Read() || reader.GetInt64(0) != i) throw new Exception("Incorrect mixed append.");
                if (reader.Read()) throw new Exception("Unexpected mixed append.");
            }
            tx.Rollback();
            q.CommandText = "INSERT INTO ExistingKeys VALUES(@id)";
        }
        foreach (bool rollback in new[] { true, false })
        {
            using var tx = db.BeginTransaction();
            q.Transaction = tx;
            Add(long.MaxValue);
            Duplicate(long.MaxValue);
            Duplicate(0);
            Duplicate(2500);
            Duplicate(4998);
            Add(2499);
            Duplicate(2499);
            Add(long.MinValue);
            // Force a rewrite with both uncompressed and packed pending rows.
            for (int i = 0; i < 3000; i++) Add(5000L + i);
            if (rollback) tx.Rollback();
            else tx.Commit(CommitMode.Immediate);
        }
        q.Transaction = null;
        db.Close();
        db.Open();
        q.CommandText = "SELECT Id FROM ExistingKeys ORDER BY Id";
        using var result = q.ExecuteReader();
        var expected = Enumerable.Range(0, 2500).Select(i => 2L * i)
            .Concat(Enumerable.Range(5000, 3000).Select(i => (long)i))
            .Concat(new[] { long.MinValue, 2499L, long.MaxValue }).OrderBy(i => i);
        foreach (long key in expected)
            if (!result.Read() || result.GetInt64(0) != key) throw new Exception("Incorrect batch key.");
        if (result.Read()) throw new Exception("Unexpected batch key.");
    }

    static void PackedSuffix(SqlCeConnection db)
    {
        using var q = db.CreateCommand();
        q.CommandText = "CREATE TABLE Packed(Id int PRIMARY KEY, Code bigint NOT NULL, Payload nvarchar(300))";
        q.ExecuteNonQuery();
        q.CommandText = "CREATE UNIQUE INDEX ByCode ON Packed(Code DESC)";
        q.ExecuteNonQuery();
        const int count = 5000;
        static long Code(int i) => i == 0 ? long.MaxValue : i == count - 1 ? long.MinValue : 2500L - i;
        static string Text(int i) => new(i % 2 == 0 ? 'a' : '界', i % 301);
        foreach (bool rollback in new[] { true, false })
        {
            using var tx = db.BeginTransaction();
            q.Transaction = tx;
            q.CommandText = "INSERT Packed VALUES(@id,@code,@text)";
            var id = q.Parameters.AddWithValue("@id", 0);
            var code = q.Parameters.AddWithValue("@code", 0L);
            var text = q.Parameters.AddWithValue("@text", "");
            for (int i = 0; i < count; i++)
            {
                id.Value = i - 2500;
                code.Value = Code(i);
                text.Value = Text(i);
                q.ExecuteNonQuery();
            }
            try { q.ExecuteNonQuery(); throw new Exception("Duplicate packed row accepted."); }
            catch (SqlCeException e) when (e.NativeError == 25016) { }
            q.Parameters.Clear();
            if (rollback)
            {
                q.CommandText = "SELECT Payload FROM Packed WHERE Id = 2499";
                if (!Equals(q.ExecuteScalar(), Text(count - 1))) throw new Exception("Missing pending row.");
                tx.Rollback();
            }
            else tx.Commit(CommitMode.Immediate);
            q.Transaction = null;
        }
        db.Close();
        db.Open();
        q.CommandText = "SELECT Id, Code, Payload FROM Packed ORDER BY Code DESC";
        using var rows = q.ExecuteReader();
        for (int i = 0; i < count; i++)
            if (!rows.Read() || rows.GetInt32(0) != i - 2500 || rows.GetInt64(1) != Code(i) || rows.GetString(2) != Text(i))
                throw new Exception("Incorrect packed row or key.");
        if (rows.Read()) throw new Exception("Unexpected packed row.");
    }
}
