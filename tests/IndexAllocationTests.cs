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
            q.CommandText = "CREATE UNIQUE INDEX IX ON Payloads(Id)";
            q.ExecuteNonQuery();
            using var direct = new SqlCeCommand("Payloads", db) { CommandType = CommandType.TableDirect, IndexName = "IX" };
            direct.SetRange(DbRangeOptions.Match, [127], null);
            foreach (bool scroll in new[] { false, true })
            {
                void ReadOne()
                {
                    using var reader = scroll ? direct.ExecuteResultSet(ResultSetOptions.Scrollable) : direct.ExecuteReader();
                    if (!reader.Read() || reader.GetInt32(0) != 127 || reader.GetString(1) != label || reader.Read())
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
