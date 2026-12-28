using System.Data.SqlServerCe;

static class ExtendedAggregateTests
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
                using var reader = q.ExecuteReader();
                int n = 0;
                while (reader.Read())
                    for (int i = 0; i < reader.FieldCount; i++, n++)
                        if (n >= expected.Length || !Equals(reader[i], expected[n]))
                            throw new Exception($"{sql} at {n} returned {reader[i]} ({reader.GetFieldType(i)})");
                if (n != expected.Length) throw new Exception("Wrong result size for " + sql);
            }
            Execute("CREATE TABLE Samples (Id int PRIMARY KEY, G int NOT NULL, V int, Label nvarchar(10))");
            Execute("INSERT INTO Samples VALUES(1,1,10,'Red')");
            Execute("INSERT INTO Samples VALUES(2,1,20,'Blue')");
            Execute("INSERT INTO Samples VALUES(3,1,10,'RED')");
            Execute("INSERT INTO Samples VALUES(4,1,NULL,NULL)");
            Execute("INSERT INTO Samples VALUES(5,2,20,'Gold')");
            Execute("INSERT INTO Samples VALUES(6,3,NULL,NULL)");
            Execute("CREATE INDEX ByValue ON Samples(V)");
            Check("SELECT STRING_AGG(Label, '|') FROM Samples WHERE Id=2", "Blue");
            Check("SELECT STRING_AGG(Label, ',') FROM Samples WHERE G=3", DBNull.Value);
            Check("SELECT STRING_AGG(Label, ',') FROM Samples WHERE Id=8", DBNull.Value);
            q.Parameters.AddWithValue("@sep", " / ");
            Check("SELECT G, STRING_AGG(Label, @sep) WITHIN GROUP (ORDER BY V ASC, Id DESC) AS Names " +
                "FROM Samples GROUP BY G ORDER BY G", 1, "RED / Red / Blue", 2, "Gold", 3, DBNull.Value);
            q.Parameters.Clear();
            Check("SELECT STRING_AGG(V+1, ':') WITHIN GROUP (ORDER BY Id DESC), " +
                "STRING_AGG(Id, '') WITHIN GROUP (ORDER BY Id ASC) FROM Samples", "21:11:21:11", "123456");
            Check("SELECT COUNT(DISTINCT G) FROM Samples", 3);
            Check("SELECT COUNT(DISTINCT V) FROM Samples WHERE V>=10", 2);
            Check("SELECT COUNT(DISTINCT V) FROM Samples WHERE V IS NOT NULL", 2);
            Check("SELECT COUNT(DISTINCT Label), COUNT_BIG(DISTINCT V), SUM(DISTINCT V), AVG(DISTINCT V), " +
                "SUM(V), COUNT(*) FROM Samples", 3, 2L, 30, 15, 60, 6);
            Check("SELECT G, COUNT(DISTINCT V) FROM Samples GROUP BY G ORDER BY G", 1, 2, 2, 1, 3, 0);
            Check("SELECT G, SUM(DISTINCT V+1), AVG(DISTINCT V) FROM Samples GROUP BY G " +
                "HAVING COUNT(DISTINCT V)>1", 1, 32, 15);
            Check("SELECT COUNT(DISTINCT V), SUM(DISTINCT V), AVG(DISTINCT V) FROM Samples WHERE G=3",
                0, DBNull.Value, DBNull.Value);
            foreach (string expression in new[] { "COUNT(DISTINCT *)", "SUM(DISTINCT V, Id)",
                "STRING_AGG(Label)", "STRING_AGG(Label, Label)", "STRING_AGG(Label, ',') WITHIN GROUP (ORDER BY SUM(V))" })
            {
                q.CommandText = "SELECT " + expression + " FROM Samples";
                try { q.ExecuteScalar(); throw new Exception("Unexpected success for " + expression); }
                catch (SqlCeException) { }
                catch (NotSupportedException) { }
            }
        }
        finally { File.Delete(path); }
    }
}
