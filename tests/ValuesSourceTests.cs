using System.Data;
using System.Data.SqlServerCe;

static class ValuesSourceTests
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
                            throw new Exception($"{sql} field {n} returned {reader[i]} ({reader.GetFieldType(i)})");
                if (n != expected.Length) throw new Exception("Wrong result size for " + sql);
            }
            Execute("CREATE TABLE Prices(Id int PRIMARY KEY, Amount int)");
            Execute("INSERT INTO Prices VALUES (1,10),(2,20)");
            Check("SELECT p.Id, x.Label, p.Amount*x.Multiplier FROM Prices p " +
                "CROSS JOIN (VALUES ('a',1),('double',2)) AS x(Label,Multiplier) ORDER BY p.Id,x.Multiplier",
                1,"a",10,1,"double",20,2,"a",20,2,"double",40);
            Check("SELECT p.Id,x.Name FROM Prices p LEFT JOIN (VALUES (1,'one'),(3,'three')) x(K,Name) " +
                "ON x.K=p.Id ORDER BY p.Id", 1,"one",2,DBNull.Value);
            Check("SELECT x.A,x.B FROM (VALUES (NULL, NULL),(3, 5.25),(CAST(4 AS bigint),12345)) x(A,B) " +
                "WHERE x.A IS NOT NULL ORDER BY x.A", 3L,5.25m,4L,12345m);
            Check("SELECT COUNT(*),COUNT(V),SUM(V) FROM (VALUES (NULL),(2),(2)) AS x(V)", 3,2,4);
            Check("SELECT x.V FROM (VALUES (NULL),(NULL)) x(V)", DBNull.Value,DBNull.Value);
            Check("SELECT * FROM (VALUES (1+2,UPPER('new'))) AS [data]([k],[v])", 3,"NEW");
            q.Parameters.AddWithValue("@id", 1);
            q.Parameters.AddWithValue("@other", 2);
            const string query = "SELECT x.K FROM (VALUES (?), (?)) x(K) ORDER BY x.K";
            Check(query, 1,2);
            q.Parameters[0].Value = 5;
            Check(query, 2,5);
            Check("SELECT K FROM (VALUES (@id), (7)) AS x(K) ORDER BY K", 5,7);
            q.Parameters.Clear();
            q.Parameters.AddWithValue("@amount", 123.456m);
            Check("SELECT K FROM (VALUES (@amount), (7)) AS x(K) ORDER BY K", 7m,123.456m);
            q.Parameters.Clear();
            q.CommandText = "SELECT * FROM (VALUES (CAST('bad' AS int), NULL), (2,'x')) v(K,V)";
            using (var reader = q.ExecuteReader(CommandBehavior.SchemaOnly))
                if (reader.GetFieldType(0) != typeof(int) || reader.GetFieldType(1) != typeof(string) ||
                    reader.GetName(1) != "V" || reader.Read()) throw new Exception("Invalid VALUES schema.");
            Execute("INSERT INTO Prices SELECT K,V FROM (VALUES (3,30),(4,40)) v(K,V)");
            Check("SELECT SUM(Amount) FROM Prices", 100);
            foreach (var invalid in new[] { "(VALUES (1),(2,3)) x(A)", "(VALUES (1)) x(A,B)",
                "(VALUES (1,2)) x(A,a)", "(VALUES (1))", "(VALUES ()) x(A)", "(VALUES (1),('bad')) x(A)" })
            {
                try
                {
                    q.CommandText = "SELECT * FROM " + invalid;
                    using var reader = q.ExecuteReader();
                    while (reader.Read()) reader.GetValue(0);
                    throw new Exception("Invalid VALUES accepted " + invalid);
                }
                catch (NotSupportedException) { }
                catch (SqlCeException) { }
            }
        }
        finally { File.Delete(path); }
    }
}
