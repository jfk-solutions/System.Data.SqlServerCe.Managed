using System.Data;
using System.Data.SqlServerCe;

internal static class IndexAllocationTests
{
    internal static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            q.CommandText = "CREATE TABLE Payloads (Id int, Label nvarchar(3500))";
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO Payloads VALUES (1,@label)";
            string label = new('界', 3000);
            q.Parameters.AddWithValue("@label", label);
            q.ExecuteNonQuery();
            q.Parameters.Clear();
            for (int n = 1; n < 128; n *= 2)
            {
                q.CommandText = $"INSERT INTO Payloads SELECT Id+{n},Label FROM Payloads";
                if (q.ExecuteNonQuery() != n) throw new Exception("Could not grow indexed test table.");
            }
            // A filtered TOP can stop before copying the rest of the
            // fragmented records. No index exists on this table yet.
            q.CommandText = "SELECT TOP (1) Label FROM Payloads WHERE Id=1";
            if ((string?)q.ExecuteScalar() != label) throw new Exception("Missing first scan row.");
            long scanStart = GC.GetAllocatedBytesForCurrentThread();
            if ((string?)q.ExecuteScalar() != label) throw new Exception("Missing first fragmented row.");
            long scanBytes = GC.GetAllocatedBytesForCurrentThread() - scanStart;
            if (scanBytes >= 384000) throw new Exception($"Filtered TOP copied later rows: {scanBytes} bytes.");
            q.CommandText = "SELECT Id, Label FROM Payloads WHERE Id IN (1,64,127) ORDER BY Id DESC";
            using (var rows = q.ExecuteReader())
            {
                foreach (int id in new[] { 127, 64, 1 })
                    if (!rows.Read() || rows.GetInt32(0) != id || rows.GetString(1) != label)
                        throw new Exception("Filtered sort did not retain the expected row.");
                if (rows.Read()) throw new Exception("Unexpected filtered row.");
            }
            q.CommandText = "CREATE UNIQUE INDEX IX ON Payloads(Id)";
            q.ExecuteNonQuery();
            q.CommandText = "SELECT p.Label FROM Payloads p WHERE (p.Id=@key) AND p.Id > 0";
            var parameter = q.Parameters.AddWithValue("@key", 127);
            if ((string?)q.ExecuteScalar() != label) throw new Exception("Missing point query row.");
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 1; i <= 5; i++)
            {
                parameter.Value = i;
                if ((string?)q.ExecuteScalar() != label) throw new Exception("Missing rebound point query row.");
            }
            long average = (GC.GetAllocatedBytesForCurrentThread() - before) / 5;
            if (average >= 384000) throw new Exception($"SQL point lookup allocated {average} bytes.");
            parameter.Value = 129;
            if (q.ExecuteScalar() != null) throw new Exception("Missing key returned data.");
            parameter.Value = DBNull.Value;
            if (q.ExecuteScalar() != null) throw new Exception("NULL key returned data.");
            q.Parameters.Clear();
            foreach (var (filter, expected) in new[] {
                ("Id=1 OR Id=2", 2), ("NOT Id=1", 127), ("(Id=1 OR Id=2) AND Id>1", 1),
                ("Id=1 AND Id=2", 0), ("Id=1 AND (Id=2 OR Id=1)", 1), ("Id=Id", 128),
                ("Id=4+2", 1), ("Id=1 OR Id>126", 3) })
            {
                q.CommandText = "SELECT COUNT(*) FROM Payloads WHERE " + filter;
                if ((int)q.ExecuteScalar()! != expected) throw new Exception("Incorrect filter " + filter);
            }
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Payloads VALUES (129,'pending')";
                q.ExecuteNonQuery();
                q.CommandText = "SELECT Label FROM Payloads WHERE Id=129";
                if ((string?)q.ExecuteScalar() != "pending") throw new Exception("Point lookup missed staged row.");
                tx.Rollback();
                q.Transaction = null;
                if (q.ExecuteScalar() != null) throw new Exception("Point lookup saw rolled back row.");
            }
            using var direct = new SqlCeCommand("Payloads", db) { CommandType = CommandType.TableDirect, IndexName = "IX" };
            using (var reader = direct.ExecuteReader())
            {
                object[] missing = [129];
                if (reader.Seek(DbSeekOptions.FirstEqual, missing)) throw new Exception("Found missing key.");
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 500; i++)
                    if (reader.Seek(DbSeekOptions.FirstEqual, missing)) throw new Exception("Found missing key.");
                long bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / 500;
                if (bytes >= 256) throw new Exception($"Index seek allocated {bytes} bytes per miss.");
            }
            foreach (bool transactional in new[] { false, true })
            using (var tx = transactional ? db.BeginTransaction() : null)
            foreach (bool bounded in new[] { false, true })
            foreach (bool scroll in new[] { false, true })
            {
                if (scroll && !bounded) continue;
                direct.Transaction = tx;
                if (bounded) direct.SetRange(DbRangeOptions.Match, [127], null);
                else direct.SetRange(DbRangeOptions.ExcludeNulls, null, null);
                void ReadOne()
                {
                    using var reader = scroll ? direct.ExecuteResultSet(ResultSetOptions.Scrollable) : direct.ExecuteReader();
                    if (!bounded && !reader.Seek(DbSeekOptions.FirstEqual, 127)) throw new Exception("Missing indexed key.");
                    if (!reader.Read() || reader.GetInt32(0) != 127 || reader.GetString(1) != label || bounded && reader.Read())
                        throw new Exception("Wrong indexed payload.");
                }
                ReadOne();
                // Reassembling all 128 payloads alone would require 768,000 bytes.
                // Exclude database creation, opening and the first call from the budget.
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 5; i++) ReadOne();
                long allocated = (GC.GetAllocatedBytesForCurrentThread() - start) / 5;
                if (allocated >= 384000) throw new Exception($"Indexed lookup allocated {allocated} bytes.");
            }
        }
        finally { File.Delete(path); }
    }
}
