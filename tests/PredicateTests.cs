using System;
using System.Data.SqlServerCe;

// Compiled unchanged by Windows PowerShell for the native comparison.
public static class PredicateTests
{
    static void Check(SqlCeCommand command, string filter, string expected)
    {
        command.CommandText = "SELECT Id FROM Matches WHERE " + filter + " ORDER BY Id";
        string actual = "";
        using (var rows = command.ExecuteReader())
            while (rows.Read()) actual += rows.GetInt32(0) + ",";
        if (actual != expected) throw new Exception(filter + " returned " + actual + " expected " + expected);
    }

    static void Error(SqlCeCommand command, string filter, int code)
    {
        try { Check(command, filter, ""); }
        catch (SqlCeException e) { if (e.NativeError == code) return; throw; }
        throw new Exception("Invalid escape accepted.");
    }

    public static void Run(string connectionString)
    {
        using (var db = new SqlCeConnection(connectionString))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = db.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "CREATE TABLE Matches (Id int, V nvarchar(20), P nvarchar(20))";
                q.ExecuteNonQuery();
                int id = 0;
                foreach (string value in new[] { "'abc'", "'ABC '", "'a_c'", "'a%c'", "'[ab]'", "''", "NULL", "'a!c'" })
                {
                    q.CommandText = "INSERT INTO Matches VALUES (" + (++id) + "," + value + ",'a%')";
                    q.ExecuteNonQuery();
                }
                Check(q, "V LIKE 'A_C'", "1,3,4,8,");
                Check(q, "V LIKE '[ab]%'", "5,");
                Check(q, "V LIKE '% '", "2,");
                Check(q, "V LIKE P", "1,2,3,4,8,");
                Check(q, "V LIKE 'a!!c' ESCAPE '!'", "8,");
                Check(q, "NOT (V LIKE 'a%' OR Id=5)", "6,");
                Check(q, "V NOT LIKE 'a%' AND Id BETWEEN 5 AND 7", "5,6,");
                Check(q, "Id NOT BETWEEN NULL AND 5", "6,7,8,");
                Check(q, "NOT (Id BETWEEN 2 AND 7 AND V IS NOT NULL)", "1,7,8,");
                Check(q, "NOT (V IN ('abc', NULL))", "");
                Check(q, "V NOT IN (SELECT V FROM Matches WHERE Id=10)", "1,2,3,4,5,6,7,8,");
                Check(q, "Id IN (SELECT b.Id FROM Matches b WHERE b.V=Matches.V)", "1,2,3,4,5,6,8,");
                Check(q, "Id NOT IN (SELECT b.Id FROM Matches b WHERE b.Id<Matches.Id)", "1,2,3,4,5,6,7,8,");
                Check(q, "Id IN (SELECT b.Id FROM Matches b WHERE b.Id IN " +
                    "(SELECT c.Id FROM Matches c WHERE c.Id=Matches.Id AND c.Id BETWEEN 4 AND 6))", "4,5,6,");
                Check(q, "V NOT IN (SELECT b.V FROM Matches b WHERE b.Id=7 AND Matches.Id<5)", "5,6,7,8,");
                Check(q, "Id IN (SELECT MAX(b.Id) FROM Matches b WHERE b.V=Matches.V)", "2,3,4,5,6,8,");
                q.Parameters.AddWithValue("@mask", "a!_c");
                Check(q, "V LIKE @mask ESCAPE '!'", "3,");
                q.Parameters.Clear();
                q.CommandText = "UPDATE Matches SET V='updated' WHERE Id BETWEEN 2 AND 4 AND V LIKE 'a!%c' ESCAPE '!'";
                if (q.ExecuteNonQuery() != 1) throw new Exception("Filtered update.");
                Check(q, "V='updated'", "4,");
                q.CommandText = "DELETE FROM Matches WHERE NOT (V LIKE 'a%' OR Id BETWEEN 4 AND 5)";
                if (q.ExecuteNonQuery() != 1) throw new Exception("Filtered delete.");
                Check(q, "V IS NULL OR V=''", "7,");
                Error(q, "V LIKE 'abc!' ESCAPE '!'", 25945);
                Error(q, "V LIKE '%' ESCAPE '!!'", 25539);
                tx.Rollback();
            }
        }
    }
}
