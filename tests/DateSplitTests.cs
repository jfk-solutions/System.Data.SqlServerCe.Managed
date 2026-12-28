using System.Data;
using System.Data.SqlServerCe;

static class DateSplitTests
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
            Check("SELECT DATEFROMPARTS(2024,2,29),EOMONTH('20240202'),EOMONTH('2024-01-31 13:15',1)",
                new DateTime(2024,2,29),new DateTime(2024,2,29),new DateTime(2024,2,29));
            Check("SELECT EOMONTH(DATEFROMPARTS(2023,3,31),-1),EOMONTH('9999-12-31'),DATEFROMPARTS(1753,1,1)",
                new DateTime(2023,2,28),new DateTime(9999,12,31),new DateTime(1753,1,1));
            Check("SELECT DATEFROMPARTS(NULL,1,1),EOMONTH(NULL),EOMONTH('2024-01-01',NULL)",
                DBNull.Value,DBNull.Value,DBNull.Value);
            Check("SELECT value FROM STRING_SPLIT('one,two',',') ORDER BY value", "one","two");
            Check("SELECT * FROM STRING_SPLIT('a,,b,',',',1) s ORDER BY ordinal", "a",1L,"",2L,"b",3L,"",4L);
            Check("SELECT COUNT(*) FROM STRING_SPLIT(NULL,',',0)", 0);
            Check("SELECT COUNT(*) FROM STRING_SPLIT('',',')", 0);
            Check("SELECT x.pos,x.item FROM STRING_SPLIT('€漢€',N'€',1) AS x(item,pos) ORDER BY x.pos", 1L,"",2L,"漢",3L,"");
            q.CommandText = "CREATE TABLE Jobs(Id int PRIMARY KEY,Tags nvarchar(50))";
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO Jobs VALUES(1,'one/two'),(2,NULL),(3,'three')";
            q.ExecuteNonQuery();
            Check("SELECT j.Id,s.value,s.ordinal FROM Jobs j CROSS APPLY STRING_SPLIT(j.Tags,'/',1) s ORDER BY j.Id,s.ordinal",
                1,"one",1L,1,"two",2L,3,"three",1L);
            Check("SELECT j.Id,s.value,s.ordinal FROM Jobs j OUTER APPLY STRING_SPLIT(j.Tags,'/',1) s ORDER BY j.Id,s.ordinal",
                1,"one",1L,1,"two",2L,2,DBNull.Value,DBNull.Value,3,"three",1L);
            Check("SELECT DATEFROMPARTS(2024,Id,1) FROM Jobs ORDER BY Id",
                new DateTime(2024,1,1),new DateTime(2024,2,1),new DateTime(2024,3,1));
            q.Parameters.AddWithValue("@text","1;2");
            q.Parameters.AddWithValue("@delimiter",";");
            Check("SELECT SUM(CAST(value AS int)) FROM STRING_SPLIT(?,?)", 3);
            q.Parameters[0].Value = "7;8";
            Check("SELECT SUM(CAST(value AS int)) FROM STRING_SPLIT(@text,@delimiter)", 15);
            q.Parameters.Clear();
            q.CommandText = "SELECT * FROM STRING_SPLIT('a,b',',',1)";
            using (var r = q.ExecuteReader(CommandBehavior.SchemaOnly))
                if (r.GetFieldType(0) != typeof(string) || r.GetFieldType(1) != typeof(long) || r.Read())
                    throw new Exception("Invalid STRING_SPLIT schema.");
            foreach (string sql in new[] { "SELECT DATEFROMPARTS(2023,2,29)", "SELECT DATEFROMPARTS(1752,1,1)",
                "SELECT EOMONTH('1753-01-01',-1)", "SELECT EOMONTH('9999-12-31',1)",
                "SELECT * FROM STRING_SPLIT('a','xy')", "SELECT * FROM STRING_SPLIT('a',',',2)",
                "SELECT * FROM STRING_SPLIT('a','')" })
            {
                q.CommandText = sql;
                try { q.ExecuteScalar(); throw new Exception("Accepted invalid expression " + sql); }
                catch (NotSupportedException) { }
                catch (SqlCeException) { }
            }
        }
        finally { File.Delete(path); }
    }
}
