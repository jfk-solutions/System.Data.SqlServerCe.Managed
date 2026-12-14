using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

// Shared between the .NET Framework CE 4 and managed test clients.
public static class UnionTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Rows(SqlCeCommand q, string sql, params object[] expected)
    {
        q.CommandText = sql;
        using (var r = q.ExecuteReader())
        {
            int i = 0;
            while (r.Read())
                for (int j = 0; j < r.FieldCount; j++, i++)
                    Check(i < expected.Length && Equals(expected[i], r[j]), sql + " at " + i + " got " + r[j]);
            Check(i == expected.Length, "Row count for " + sql);
        }
    }

    static void Reject(SqlCeCommand q, string sql, int code)
    {
        q.CommandText = sql;
        try { q.ExecuteScalar(); throw new Exception("Accepted " + sql); }
        catch (SqlCeException e) { Check(e.NativeError == code, sql + " error " + e.NativeError); }
    }

    public static void Run(string path)
    {
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Qty int)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Entries VALUES(1, NULL)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Entries VALUES(2, 1)";
                q.ExecuteNonQuery();
                Rows(q, "SELECT 3 UNION SELECT 1 UNION ALL SELECT 1", 1, 3, 1);
                Rows(q, "SELECT 3 UNION ALL SELECT 1 UNION SELECT 3", 1, 3);
                Rows(q, "SELECT 'UNION' UNION ALL SELECT 'ok'", "UNION", "ok");
                Rows(q, "SELECT 'A' UNION SELECT 'a'", "A");
                Rows(q, "SELECT NULL UNION SELECT 1 UNION SELECT NULL", DBNull.Value, 1);
                Rows(q, "SELECT 1 UNION SELECT '01'", 1);
                Rows(q, "SELECT 1 UNION ALL SELECT CAST(2 AS bigint)", 1L, 2L);
                Rows(q, "SELECT 1.234 UNION ALL SELECT 23.45", 1.234m, 23.45m);
                Rows(q, "SELECT Id AS z FROM Entries UNION SELECT Qty FROM Entries ORDER BY z DESC", 2, 1, DBNull.Value);
                Rows(q, "SELECT Id AS z FROM Entries UNION ALL SELECT Qty FROM Entries ORDER BY z OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", 1, 1);
                Rows(q, "SELECT Id FROM Entries WHERE Id<0 UNION ALL SELECT MAX(Qty) FROM Entries WHERE Id<0", DBNull.Value);
                Rows(q, "SELECT Id, Qty FROM Entries UNION SELECT 2, 1 UNION ALL SELECT 2, 4 ORDER BY Id DESC, Qty", 2, 1, 2, 4, 1, DBNull.Value);
                Rows(q, "SELECT Id FROM Entries WHERE Id IN (SELECT 2 UNION SELECT 3)", 2);
                Rows(q, "SELECT a.Id FROM Entries a WHERE EXISTS (SELECT b.Id FROM Entries b WHERE b.Qty=a.Id UNION ALL SELECT 3 WHERE 1=0)", 1);
                q.CommandText = "SELECT Id AS k FROM Entries UNION ALL SELECT 3 ORDER BY k DESC";
                using (var reader = q.ExecuteReader(CommandBehavior.SingleRow))
                    Check(reader.Read() && reader.GetInt32(0) == 3 && !reader.Read(), "SingleRow.");
                using (var reader = q.ExecuteReader(CommandBehavior.SchemaOnly))
                    Check(reader.GetName(0) == "k" && reader.GetFieldType(0) == typeof(int) && !reader.Read(), "SchemaOnly.");
                q.CommandText = "SELECT Id FROM Entries UNION ALL SELECT Id FROM Entries";
                try { q.ExecuteResultSet(ResultSetOptions.Updatable).Dispose(); throw new Exception("Writable union."); }
                catch (SqlCeException e) { Check(e.NativeError == 25609, "Cursor error."); }
                Reject(q, "SELECT 1 UNION SELECT 1, 2", 25557);
                Reject(q, "SELECT 1 UNION SELECT 'A'", 26306);
                Reject(q, "SELECT 1 UNION SELECT 2 ORDER BY 1", 25547);
                Reject(q, "SELECT 1 UNION SELECT 2 ORDER BY Column1", 25503);
                Rows(q, "SELECT 1 AS Column1 UNION SELECT 2 ORDER BY Column1 DESC", 2, 1);
                Reject(q, "SELECT Id FROM Entries UNION SELECT Qty FROM Entries ORDER BY Qty", 25503);
                Reject(q, "SELECT 1 AS x UNION SELECT 2 ORDER BY x+1", 25638);
                q.CommandText = "INSERT INTO Entries(Id) SELECT 3 UNION ALL SELECT 4";
                Check(q.ExecuteNonQuery() == 2, "Inserted count.");
                q.CommandText = "INSERT INTO Entries(Id) SELECT 5 UNION ALL SELECT 'bad'";
                try { q.ExecuteNonQuery(); throw new Exception("Invalid conversion."); }
                catch (SqlCeException) { }
                Rows(q, "SELECT COUNT(*) FROM Entries", 4);
            }
        }
        finally { File.Delete(path); }
    }
}
