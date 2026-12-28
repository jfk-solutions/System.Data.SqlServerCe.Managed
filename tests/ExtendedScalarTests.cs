using System.Data.SqlServerCe;

public static class ExtendedScalarTests
{
    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            void Expect(string sql, object expected)
            {
                q.CommandText = sql;
                var actual = q.ExecuteScalar();
                if (!Equals(expected, actual)) throw new Exception($"{sql} expected {expected}, got {actual}");
            }
            Expect("SELECT NULLIF(1, 1.0)", DBNull.Value);
            Expect("SELECT NULLIF(1, 1.5)", 1);
            Expect("SELECT NULLIF(2, NULL)", 2);
            Expect("SELECT NULLIF(NULL, 2)", DBNull.Value);
            Expect("SELECT NULLIF('Abc', 'abc')", DBNull.Value);
            Expect("SELECT NULLIF('02', 3)", "02");
            Expect("SELECT NULLIF('02', 2)", DBNull.Value);
            Expect("SELECT NULLIF(0x0102, 0x0102)", DBNull.Value);
            Expect("SELECT CONCAT(NULL, NULL)", "");
            Expect("SELECT CONCAT(N'茶', NULL, 42, CAST(1 AS bit), '!')", "茶421!");
            Expect("SELECT TRIM('  text  ')", "text");
            Expect("SELECT TRIM(' \ttext\t ')", "\ttext\t");
            Expect("SELECT TRIM(' .' FROM ' .a.b. ')", "a.b");
            Expect("SELECT TRIM(LEADING '.' FROM '...x.')", "x.");
            Expect("SELECT TRIM(TRAILING FROM ' a ')", " a");
            Expect("SELECT TRIM(NULL)", DBNull.Value);
            Expect("SELECT TRIM(NULL FROM 'abc')", DBNull.Value);
            Expect("SELECT IIF(1=1, 7, 1/0)", 7);
            Expect("SELECT IIF(NULL=1, 10, 11)", 11);
            Expect("SELECT IIF(0=1, CAST('bad' AS int), 2)", 2);
            Expect("SELECT IIF(CHARINDEX('x','ax')=2, IIF(1=0, 3, 5), 7)", 5);
            q.CommandText = "CREATE TABLE T(Id int PRIMARY KEY, Label nvarchar(20), Stamp datetime)";
            q.ExecuteNonQuery();
            foreach (string values in new[] { "1,'  one  '", "2,NULL" })
            {
                q.CommandText = "INSERT T VALUES(" + values + ",GETUTCDATE())";
                q.ExecuteNonQuery();
            }
            Expect("SELECT CONCAT(Id, ':', TRIM(Label)) FROM T WHERE Id=1", "1:one");
            Expect("SELECT IIF(Label IS NULL, 'none', TRIM(Label)) FROM T WHERE Id=2", "none");
            Expect("SELECT COUNT(NULLIF(Id, 2)) FROM T", 1);
            Expect("SELECT COUNT(*) FROM T WHERE TRIM(Label)='one'", 1);
            Expect("SELECT IIF(COUNT(*)>1, 1, 0) FROM T", 1);
            Expect("SELECT IIF(Id IN (1, 3) AND Label IS NOT NULL, 'hit', 'miss') FROM T WHERE Id=1", "hit");
            q.CommandText = "UPDATE T SET Label=IIF(Label IS NULL, CONCAT('row',Id), TRIM(Label))";
            if (q.ExecuteNonQuery() != 2) throw new Exception("Missing UPDATE rows.");
            Expect("SELECT Label FROM T WHERE Id=2", "row2");
            q.Parameters.AddWithValue("@a", 1);
            q.Parameters.AddWithValue("@b", "yes");
            q.Parameters.AddWithValue("@c", "no");
            Expect("SELECT IIF(Id=?, ?, ?) FROM T WHERE Id=1", "yes");
            q.Parameters.Clear();
            var start = DateTime.UtcNow.AddMilliseconds(-5);
            q.CommandText = "SELECT GETUTCDATE(),GETUTCDATE() FROM T ORDER BY Id";
            using (var reader = q.ExecuteReader())
            {
                if (!reader.Read()) throw new Exception("Missing first row.");
                var utc = reader.GetDateTime(0);
                if (utc < start || utc > DateTime.UtcNow.AddMilliseconds(5) || utc != reader.GetDateTime(1) ||
                    !reader.Read() || utc != reader.GetDateTime(0)) throw new Exception("Inconsistent UTC timestamp.");
            }
            foreach (string invalid in new[] { "NULLIF(1)", "CONCAT('x')", "GETUTCDATE(1)", "TRIM('a','b')", "IIF(1=1,2)" })
            {
                q.CommandText = "SELECT " + invalid;
                try { q.ExecuteScalar(); throw new Exception("Accepted " + invalid); }
                catch (SqlCeException) { }
                catch (NotSupportedException) { }
            }
        }
        finally { File.Delete(path); }
    }
}
