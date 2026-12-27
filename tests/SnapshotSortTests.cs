using System.Data;
using System.Data.SqlServerCe;

internal static class SnapshotSortTests
{
    internal static void Run(bool encrypted)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + (encrypted ? ";Password=Scan123" : "");
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            q.CommandText = "CREATE TABLE Labels(Id int PRIMARY KEY, K bigint, Label nvarchar(3000))";
            q.ExecuteNonQuery();
            static long? Key(int i) => (i % 5) switch { 0 => null, 1 => long.MinValue, 2 => long.MaxValue, _ => 0 };
            static string Label(int i) => new string((char)('界' + i), 2700 + i);
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Labels VALUES (@id,@key,@text)";
                var id = q.Parameters.Add("@id", SqlDbType.Int);
                var key = q.Parameters.Add("@key", SqlDbType.BigInt);
                var text = q.Parameters.Add("@text", SqlDbType.NVarChar, 3000);
                for (int i = 0; i < 256; i++)
                {
                    id.Value = i;
                    key.Value = (object?)Key(i) ?? DBNull.Value;
                    text.Value = Label(i);
                    q.ExecuteNonQuery();
                }
                tx.Commit();
                q.Transaction = null;
                q.Parameters.Clear();
            }
            db.Close();
            db.Open();
            int[] ReadIds(string clause)
            {
                q.CommandText = "SELECT Id FROM Labels " + clause;
                using var reader = q.ExecuteReader();
                var ids = new List<int>();
                while (reader.Read()) ids.Add(reader.GetInt32(0));
                return ids.ToArray();
            }
            var input = ReadIds("");
            if (input.Length != 256 || !ReadIds("ORDER BY K").SequenceEqual(input.OrderBy(Key)) ||
                !ReadIds("ORDER BY K DESC OFFSET 8 ROWS FETCH NEXT 78 ROWS ONLY")
                    .SequenceEqual(input.OrderByDescending(Key).Skip(8).Take(78)))
                throw new Exception("Nullable bigint sort lost rows or changed ties.");
            long start = GC.GetAllocatedBytesForCurrentThread();
            var selected = ReadIds("WHERE K IS NOT NULL ORDER BY Id DESC");
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"Filtered spanning rows encrypted={encrypted}, allocated={bytes}.");
            if (bytes >= 1000000 || !selected.SequenceEqual(input.Where(i => Key(i) != null).OrderDescending()))
                throw new Exception("Projected scan loaded unused strings or lost rows.");
            q.CommandText = "SELECT Id, Label FROM Labels WHERE Id BETWEEN 40 AND 63 ORDER BY Id DESC";
            using var rows = q.ExecuteReader();
            for (int i = 63; i >= 40; i--)
                if (!rows.Read() || rows.GetInt32(0) != i || rows.GetString(1) != Label(i))
                    throw new Exception("Index range lost spanning text.");
            if (rows.Read()) throw new Exception("Extra range row.");
        }
        finally { File.Delete(path); }
    }
}
