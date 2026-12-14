using System.Data.SqlServerCe;

static class InsertBatchTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    internal static void Run(SqlCeConnection db)
    {
        using var q = db.CreateCommand();
        q.CommandText = "CREATE TABLE Owners (Id bigint PRIMARY KEY)";
        q.ExecuteNonQuery();
        q.CommandText = "CREATE TABLE Entries (Id bigint PRIMARY KEY, OwnerId bigint NOT NULL, Payload image, " +
            "FOREIGN KEY(OwnerId) REFERENCES Owners(Id))";
        q.ExecuteNonQuery();
        using (var tx = db.BeginTransaction())
        {
            q.Transaction = tx;
            q.CommandText = "INSERT INTO Owners VALUES(1)";
            q.ExecuteNonQuery();
            q.CommandText = "SELECT * FROM Entries";
            using (var cursor = q.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                var record = cursor.CreateRecord();
                record.SetValues(new object[] { 1L, 2L, new byte[9000] });
                try { cursor.Insert(record); throw new Exception("Missing parent accepted."); }
                catch (SqlCeException e) when (e.NativeError == 25026) { }

                for (long i = 1; i < 5000; i++)
                {
                    record.SetValues(new object[] { i, 1L, BitConverter.GetBytes(i) });
                    cursor.Insert(record);
                }
                record.SetValue(2, new byte[9500]);
                try { cursor.Insert(record); throw new Exception("Duplicate accepted."); }
                catch (SqlCeException e) when (e.NativeError == 25016) { }

                q.CommandText = "INSERT INTO Owners VALUES(2)";
                q.ExecuteNonQuery();
                record.SetValues(new object[] { 5000L, 2L, new byte[9500] });
                cursor.Insert(record);
            }
            q.CommandText = "SELECT MAX(Id) FROM Entries";
            Check((long)q.ExecuteScalar()! == 5000, "Staged row visibility.");
            q.CommandText = "SELECT CARDINALITY FROM INFORMATION_SCHEMA.INDEXES WHERE TABLE_NAME = 'Entries'";
            Check((long)q.ExecuteScalar()! == 5000, "Staged cardinality.");
            tx.Commit(CommitMode.Immediate);
        }
        db.Close();
        db.Open();
        using (var tx = db.BeginTransaction())
        {
            q.Transaction = tx;
            q.CommandText = "INSERT INTO Entries VALUES(5001, 1, NULL)";
            q.ExecuteNonQuery();
            q.CommandText = "UPDATE Entries SET OwnerId = 2 WHERE Id = 5001";
            Check(q.ExecuteNonQuery() == 1, "Update after staged insert.");
            tx.Rollback();
        }
        q.Transaction = null;
        q.CommandText = "SELECT COUNT(*) FROM Entries";
        Check((int)q.ExecuteScalar()! == 5000, "Batch rollback.");
        q.CommandText = "SELECT Payload FROM Entries WHERE Id = 4999";
        Check(BitConverter.ToInt64((byte[])q.ExecuteScalar()!) == 4999, "Rejected insert altered existing data.");
    }
}
