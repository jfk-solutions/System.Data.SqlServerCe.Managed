using System.Data;
using System.Data.SqlServerCe;

static class MoreWindowTests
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
            void Check(string sql, params object[] expected)
            {
                q.CommandText = sql;
                using var rows = q.ExecuteReader();
                int n = 0;
                while (rows.Read())
                    for (int i = 0; i < rows.FieldCount; i++, n++)
                        if (n >= expected.Length || !Equals(expected[n], rows[i]))
                            throw new Exception($"Unexpected value {rows[i]} at {n} in {sql}");
                if (n != expected.Length) throw new Exception("Missing rows in " + sql);
            }
            Execute("CREATE TABLE Ranks(Id int PRIMARY KEY, Team int, V int)");
            Execute("INSERT INTO Ranks VALUES (1,1,1),(2,1,2),(3,1,2),(4,1,4),(5,2,NULL)");
            const string order = " FROM Ranks WINDOW w AS (PARTITION BY Team ORDER BY V) ORDER BY Id";
            Check("SELECT PERCENT_RANK() OVER w, CUME_DIST() OVER W" + order,
                0d, .25, 1d / 3, .75, 1d / 3, .75, 1d, 1d, 0d, 1d);
            Check("SELECT PERCENT_RANK() OVER (PARTITION BY Team), CUME_DIST() OVER () FROM Ranks ORDER BY Id",
                0d, 1d, 0d, 1d, 0d, 1d, 0d, 1d, 0d, 1d);
            Check("SELECT NTH_VALUE(Id,3) OVER w" + order, DBNull.Value, 3, 3, 3, DBNull.Value);
            Check("SELECT SUM(V) OVER (w RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING)" + order,
                9, 8, 8, 4, DBNull.Value);
            Check("SELECT COUNT(*) OVER (w RANGE BETWEEN CURRENT ROW AND CURRENT ROW)" + order, 1, 2, 2, 1, 1);
            Check("SELECT SUM(V) OVER s, NTH_VALUE(Id,2) OVER s FROM Ranks " +
                "WINDOW p AS (PARTITION BY Team), o AS (p ORDER BY Id), s AS (o ROWS BETWEEN CURRENT ROW AND 1 FOLLOWING) ORDER BY Id",
                3, 2, 4, 3, 6, 4, 4, DBNull.Value, DBNull.Value, DBNull.Value);
            Check("SELECT COUNT(*) OVER z, MIN(Id) OVER z, MAX(Id) OVER z, AVG(Id) OVER z FROM Ranks " +
                "WINDOW z AS (ORDER BY Id ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) ORDER BY Id",
                2, 3, 4, 3, 2, 4, 5, 4, 1, 5, 5, 5, 0, DBNull.Value, DBNull.Value, DBNull.Value,
                0, DBNull.Value, DBNull.Value, DBNull.Value);
            Check("SELECT FIRST_VALUE(Id) OVER z, LAST_VALUE(Id) OVER z FROM Ranks " +
                "WINDOW z AS (ORDER BY Id DESC ROWS BETWEEN 1 FOLLOWING AND UNBOUNDED FOLLOWING) ORDER BY Id",
                DBNull.Value, DBNull.Value, 1, 1, 2, 1, 3, 1, 4, 1);
            Check("SELECT SUM(Id) OVER (ORDER BY Id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM Ranks ORDER BY Id",
                3, 6, 9, 12, 9);
            Check("SELECT SUM(Id) OVER (ORDER BY Id ROWS BETWEEN 2 PRECEDING AND 1 PRECEDING) FROM Ranks ORDER BY Id",
                DBNull.Value, 1, 3, 5, 7);
            Check("SELECT COUNT(*) OVER (ORDER BY Id ROWS BETWEEN 2147483647 FOLLOWING AND UNBOUNDED FOLLOWING) " +
                "FROM Ranks ORDER BY Id", 0, 0, 0, 0, 0);
            Check("SELECT Team, RANK() OVER z FROM Ranks GROUP BY Team HAVING COUNT(*)>0 " +
                "WINDOW z AS (ORDER BY COUNT(*) DESC) ORDER BY Team", 1, 1L, 2, 2L);
            Check("SELECT r.Id FROM (SELECT Id, ROW_NUMBER() OVER z AS rn FROM Ranks " +
                "WINDOW z AS (PARTITION BY Team ORDER BY Id)) r WHERE r.rn=1 ORDER BY r.Id", 1, 5);
            q.Parameters.AddWithValue("@n", 2);
            q.Parameters.AddWithValue("@id", 1);
            q.Parameters.AddWithValue("@distance", 1);
            Check("SELECT NTH_VALUE(Id,?) OVER z FROM Ranks WHERE Id>? WINDOW z AS " +
                "(ORDER BY Id ROWS BETWEEN CURRENT ROW AND ? FOLLOWING) ORDER BY Id", 3, 4, 5, DBNull.Value);
            q.Parameters.Clear();
            q.CommandText = "SELECT PERCENT_RANK() OVER w, CUME_DIST() OVER w, NTH_VALUE(Id,2) OVER w" + order;
            using (var schema = q.ExecuteReader(CommandBehavior.SchemaOnly))
                if (schema.Read() || schema.GetFieldType(0) != typeof(double) || schema.GetFieldType(1) != typeof(double) ||
                    schema.GetFieldType(2) != typeof(int)) throw new Exception("Window schema mismatch");
            foreach (var sql in new[] {
                "SELECT NTH_VALUE(Id,0) OVER () FROM Ranks",
                "SELECT SUM(Id) OVER w FROM Ranks",
                "SELECT SUM(Id) OVER w FROM Ranks WINDOW w AS (v), v AS (w)",
                "SELECT SUM(Id) OVER w FROM Ranks WINDOW w AS (), W AS ()",
                "SELECT SUM(Id) OVER (w ORDER BY V) FROM Ranks WINDOW w AS (ORDER BY Id)",
                "SELECT SUM(Id) OVER (ORDER BY Id ROWS BETWEEN UNBOUNDED FOLLOWING AND CURRENT ROW) FROM Ranks",
                "SELECT SUM(Id) OVER (ORDER BY Id ROWS BETWEEN 1 FOLLOWING AND CURRENT ROW) FROM Ranks",
                "SELECT SUM(Id) OVER (ORDER BY Id RANGE BETWEEN CURRENT ROW AND 1 FOLLOWING) FROM Ranks" })
            {
                q.CommandText = sql;
                try { q.ExecuteScalar(); throw new Exception("Unexpected success for " + sql); }
                catch (NotSupportedException) { }
                catch (SqlCeException e) when (e.NativeError == 25501) { }
            }
        }
        finally { File.Delete(path); }
    }
}
