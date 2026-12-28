using System.Data;
using System.Data.SqlServerCe;

static class TopTiesTests
{
    internal static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            void Execute(string sql)
            {
                q.CommandText = sql;
                q.ExecuteNonQuery();
            }
            void Check(string sql, params int[] expected)
            {
                q.CommandText = sql;
                using var rows = q.ExecuteReader();
                foreach (int value in expected)
                    if (!rows.Read() || rows.GetInt32(0) != value)
                        throw new Exception($"Missing or incorrect value {value} for {sql}");
                if (rows.Read()) throw new Exception("Extra row for " + sql);
            }
            Execute("CREATE TABLE Ranks(Id int PRIMARY KEY, Score int, Label nvarchar(10))");
            Execute("INSERT INTO Ranks VALUES (1,9,'A'),(2,9,'a'),(3,9,'b'),(4,7,'b'),(5,7,'c'),(6,NULL,'x'),(7,NULL,'y')");
            Execute("CREATE INDEX ByScore ON Ranks(Score)");
            Check("SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Score DESC", 1, 2, 3);
            Check("SELECT TOP 4 WITH TIES Id FROM Ranks ORDER BY Score DESC", 1, 2, 3, 4, 5);
            Check("SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Score", 6, 7);
            Check("SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Score DESC, Label ASC", 1, 2);
            Check("SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Score DESC, Id DESC", 3);
            Check("SELECT TOP (1) WITH TIES Id, Score+1 AS K FROM Ranks ORDER BY K DESC", 1, 2, 3);
            Check("SELECT TOP (1) WITH TIES Id FROM Ranks WHERE Id<=5 ORDER BY Score+1 ASC", 4, 5);
            Check("SELECT TOP (0) WITH TIES Id FROM Ranks ORDER BY Score");
            Check("SELECT TOP (50) WITH TIES Id FROM Ranks ORDER BY Id", 1, 2, 3, 4, 5, 6, 7);
            Check("SELECT TOP (2) WITH TIES Id FROM Ranks WHERE Id<0 ORDER BY Id");
            Check("SELECT DISTINCT TOP (3) WITH TIES Score, Label FROM Ranks ORDER BY Score DESC", 9, 9, 7, 7);
            Check("SELECT TOP (1) WITH TIES COUNT(*) AS N FROM Ranks GROUP BY Score ORDER BY N", 2, 2);
            Check("SELECT Id FROM Ranks WHERE Id IN (SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Score DESC) ORDER BY Id", 1, 2, 3);
            Check("SELECT r.Id FROM Ranks r WHERE r.Id IN (SELECT TOP (1) WITH TIES t.Id FROM Ranks t WHERE t.Id<=r.Id ORDER BY t.Score DESC) ORDER BY r.Id", 1, 2, 3);
            Check("SELECT Id FROM (SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Score DESC) s ORDER BY Id", 1, 2, 3);
            Execute("CREATE TABLE Winners (Id int)");
            Execute("INSERT INTO Winners SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Score DESC");
            Check("SELECT Id FROM Winners ORDER BY Id", 1, 2, 3);
            q.Parameters.AddWithValue("@n", 1);
            const string page = "SELECT TOP (@n) WITH TIES Id FROM Ranks ORDER BY Score DESC";
            Check(page, 1, 2, 3);
            q.Parameters[0].Value = 4;
            Check(page, 1, 2, 3, 4, 5);
            q.Parameters.Clear();
            q.CommandText = "SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Score DESC";
            using (var one = q.ExecuteReader(CommandBehavior.SingleRow))
                if (!one.Read() || one.Read()) throw new Exception("SingleRow with ties");
            using (var rs = q.ExecuteResultSet(ResultSetOptions.Scrollable))
                if (!rs.ReadLast() || rs.GetInt32(0) != 3 || !rs.ReadFirst() || rs.GetInt32(0) != 1)
                    throw new Exception("Scrollable result set with ties");
            foreach (string invalid in new[] {
                "SELECT TOP (1) WITH TIES Id FROM Ranks",
                "SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Id OFFSET 1 ROWS",
                "SELECT TOP (1) WITH TIES Id FROM Ranks ORDER BY Id LIMIT 2" })
            {
                q.CommandText = invalid;
                try { q.ExecuteScalar(); throw new Exception("Unexpected success for " + invalid); }
                catch (NotSupportedException) { }
                catch (SqlCeException e) when (e.NativeError == 25651) { }
            }
        }
        finally { File.Delete(path); }
    }
}
