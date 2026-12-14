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
        throw new Exception("Expected error " + code + " for " + filter);
    }

    static void NameError(SqlCeCommand command, string sql, int code, string first, string second = "",
        int result = -2147217900)
    {
        command.CommandText = sql;
        try { command.ExecuteNonQuery(); }
        catch (SqlCeException e)
        {
            var parameters = e.Errors[0].ErrorParameters;
            if (e.NativeError == code && e.HResult == result && parameters[0] == first &&
                parameters[1] == second && parameters[2] == "") return;
            throw new Exception(sql + " returned " + e.NativeError + " " + e.HResult + " " +
                string.Join("|", parameters), e);
        }
        throw new Exception("Invalid name accepted in " + sql);
    }

    static void CheckCursor(SqlCeCommand command, string sql, int forwardError, int scrollError)
    {
        command.CommandText = sql;
        foreach (int flags in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 10 })
        {
            bool scroll = (flags & 2) != 0;
            int code = (flags & 5) == 0 ? 0 : scroll ? scrollError : forwardError;
            var sensitivity = scroll || (flags & 8) != 0
                ? ResultSetSensitivity.Insensitive : ResultSetSensitivity.Sensitive;
            try
            {
                using (var cursor = command.ExecuteResultSet((ResultSetOptions)flags))
                    if (code != 0 || cursor.Sensitivity != sensitivity || cursor.Updatable != ((flags & 1) != 0)
                        || cursor.Scrollable != scroll || !cursor.Read())
                        throw new Exception("Unexpected cursor for " + sql + " flags " + flags);
            }
            catch (SqlCeException e)
            {
                if (code == 0 || e.NativeError != code || e.HResult != -2147217900 ||
                    e.Errors[0].NumericErrorParameters[0] != flags) throw;
            }
        }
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
                q.CommandText = "CREATE TABLE Matches (Id int PRIMARY KEY, V nvarchar(20), P nvarchar(20))";
                q.ExecuteNonQuery();
                q.CommandText = "CREATE TABLE Pairs (Id int, Seq int, Payload int, PRIMARY KEY(Id,Seq))";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Pairs VALUES(1,1,7)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Pairs VALUES(1,2,8)";
                q.ExecuteNonQuery();
                NameError(q, "SELECT x.Missing FROM Pairs x", 25503, "x", "Missing");
                NameError(q, "SELECT q.* FROM Pairs x", 25503, "q", "*");
                NameError(q, "SELECT * FROM Pairs x GROUP BY x.Id", 25503, "x", "*");
                NameError(q, "SELECT Id FROM Pairs a JOIN Pairs b ON a.Id=b.Id", 25531, "Id");
                NameError(q, "SELECT Id FROM Pairs GROUP BY Id ORDER BY UnknownKey", 25518, "");
                NameError(q, "DELETE FROM Pairs WHERE Missing=3", 25503, "", "Missing");
                NameError(q, "UPDATE Pairs SET Missing=1", 25503, "", "Missing");
                NameError(q, "UPDATE Pairs SET Payload=2,payload=3", 25530, "payload");
                NameError(q, "INSERT INTO Pairs (Id,id) VALUES(3,4)", 25530, "id");
                NameError(q, "INSERT INTO Pairs (Id,Missing) VALUES(3,4)", 25503, "", "Missing", -2147467259);
                foreach (string sql in new[] { "SELECT * FROM MissingTable", "INSERT INTO MissingTable VALUES(1)",
                    "UPDATE MissingTable SET Id=1", "DELETE MissingTable", "DROP TABLE MissingTable" })
                    NameError(q, sql, 0, "MissingTable", "", -2147217865);
                q.CommandText = "SELECT SUM(Payload) FROM Pairs";
                if (!object.Equals(q.ExecuteScalar(), 15)) throw new Exception("Invalid names changed rows.");
                CheckCursor(q, "SELECT DISTINCT Id FROM Pairs", 25586, 25595);
                CheckCursor(q, "SELECT DISTINCT Seq,Id FROM Pairs", 0, 25595);
                using (var cursor = q.ExecuteResultSet(ResultSetOptions.Updatable))
                {
                    while (cursor.Read())
                    {
                        if (cursor.GetInt32(0) != 2) continue;
                        cursor.SetInt32(0, 3);
                        cursor.Update();
                        break;
                    }
                }
                q.CommandText = "SELECT Payload FROM Pairs WHERE Id=1 AND Seq=3";
                if (!object.Equals(q.ExecuteScalar(), 8)) throw new Exception("Distinct key update.");
                int id = 0;
                foreach (string value in new[] { "'abc'", "'ABC '", "'a_c'", "'a%c'", "'[ab]'", "''", "NULL", "'a!c'" })
                {
                    q.CommandText = "INSERT INTO Matches VALUES (" + (++id) + "," + value + ",'a%')";
                    q.ExecuteNonQuery();
                }
                CheckCursor(q, "SELECT COUNT(*) FROM Matches", 25600, 25596);
                CheckCursor(q, "SELECT MAX(Id) FROM Matches", 25600, 25596);
                CheckCursor(q, "SELECT DISTINCT V FROM Matches", 25586, 25595);
                CheckCursor(q, "SELECT DISTINCT Id FROM Matches", 0, 25595);
                CheckCursor(q, "SELECT DISTINCT V,Id FROM Matches", 25586, 25595);
                CheckCursor(q, "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES", 25612, 25612);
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
                Check(q, "EXISTS (SELECT 1 WHERE Matches.Id=5)", "5,");
                Check(q, "EXISTS (SELECT 1/0 AS Ignored FROM Pairs p WHERE p.Seq=Matches.Id)", "1,3,");
                Check(q, "EXISTS (SELECT TOP (0) NULL FROM Pairs)", "");
                Check(q, "NOT EXISTS (SELECT TOP (1) NULL FROM Pairs p WHERE p.Seq=Matches.Id)", "2,4,5,6,7,8,");
                Check(q, "EXISTS (SELECT 1 FROM Pairs p WHERE p.Seq<=Matches.Id ORDER BY p.Seq OFFSET 1 ROWS)",
                    "3,4,5,6,7,8,");
                Check(q, "EXISTS (SELECT COUNT(*) FROM Pairs p WHERE p.Seq=Matches.Id)", "1,2,3,4,5,6,7,8,");
                Check(q, "EXISTS (SELECT COUNT(*) FROM Pairs p WHERE p.Seq=Matches.Id HAVING COUNT(*)=0)", "2,4,5,6,7,8,");
                Check(q, "EXISTS (SELECT 1 FROM Pairs p WHERE p.Seq<=Matches.Id GROUP BY p.Id HAVING COUNT(*)>1)",
                    "3,4,5,6,7,8,");
                Error(q, "EXISTS (SELECT DISTINCT Seq FROM Pairs ORDER BY Seq OFFSET 1 ROWS)", 25571);
                Error(q, "EXISTS (SELECT 1 FROM Pairs ORDER BY Seq)", 25628);
                Error(q, "Id IN (SELECT Id FROM Pairs ORDER BY Seq)", 25628);
                Error(q, "EXISTS (SELECT 1 FROM Pairs HAVING COUNT(*)=0)", 25524);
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
                q.CommandText = "UPDATE Matches SET P='two' WHERE EXISTS " +
                    "(SELECT 1 FROM Pairs p WHERE p.Seq<=Matches.Id GROUP BY p.Id HAVING COUNT(*)=2)";
                if (q.ExecuteNonQuery() != 5) throw new Exception("Grouped EXISTS update.");
                Check(q, "P='two'", "3,4,5,7,8,");
                q.CommandText = "DELETE FROM Matches WHERE NOT EXISTS " +
                    "(SELECT 1 FROM Pairs p WHERE p.Seq<=Matches.Id ORDER BY p.Seq OFFSET 1 ROWS)";
                if (q.ExecuteNonQuery() != 2) throw new Exception("Paged NOT EXISTS delete.");
                Check(q, "Id>0", "3,4,5,7,8,");
                Check(q, "V LIKE 'abc!' ESCAPE '!'", "");
                Check(q, "V LIKE '%c!' ESCAPE '!'", "");
                Error(q, "V LIKE 'a_c!' ESCAPE '!'", 25945);
                Error(q, "'' LIKE '!' ESCAPE '!'", 25945);
                tx.Rollback();
            }
        }
    }
}
