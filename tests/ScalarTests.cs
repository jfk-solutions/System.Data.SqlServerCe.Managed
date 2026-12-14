using System;
using System.Data.SqlServerCe;

public static class ScalarTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Row(SqlCeCommand command, string sql, params object[] expected)
    {
        command.CommandText = sql;
        using (var reader = command.ExecuteReader())
        {
            Check(reader.Read() && reader.FieldCount == expected.Length, sql);
            for (int i = 0; i < expected.Length; i++)
                Check(object.Equals(reader.GetValue(i), expected[i]), sql + " field " + i + " got " + reader.GetValue(i));
            Check(!reader.Read(), "Extra row for " + sql);
        }
    }

    public static void Run(string cs)
    {
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = db.CreateCommand())
            {
                q.Transaction = tx;
                Row(q, "SELECT 1, LEN(N' abc  '), DATALENGTH('abc'), DATALENGTH(12), ISNULL(NULL), ISNULL(42)",
                    1, 4, 6, 4, true, false);
                Row(q, "SELECT COALESCE(NULL, 12), COALESCE('a','bbbb'), LOWER(UPPER('aBc')), LEN(NULL)",
                    12, "a", "abc", DBNull.Value);
                Row(q, "SELECT SUBSTRING('abc',0,2), SUBSTRING('abc',4,1), CHARINDEX('B','abc'), CHARINDEX('a','abc',2)",
                    "a", "", 2, 0);
                Row(q, "SELECT REPLACE('aA','A','x'), LEN(REPLICATE('xyz',2000)), REPLICATE('x',-1)", "ax", 3999, DBNull.Value);
                Row(q, "SELECT REPLACE(REPLICATE('a',100), 'a',REPLICATE('x',100))", DBNull.Value);
                q.CommandText = "SELECT GETDATE(), NEWID(), NEWID()";
                using (var reader = q.ExecuteReader())
                    Check(reader.Read() && reader.GetValue(0) is DateTime && reader.GetGuid(1) != reader.GetGuid(2), "Generated scalars.");
                q.CommandText = "CREATE TABLE Labels (Id int PRIMARY KEY, Label nvarchar(32))";
                q.ExecuteNonQuery();
                foreach (string values in new[] { "1, '  Test  '", "2, 'Foo'", "3, NULL" })
                {
                    q.CommandText = "INSERT INTO Labels VALUES (" + values + ")";
                    q.ExecuteNonQuery();
                }
                q.CommandText = "SELECT Id, UPPER(LTRIM(RTRIM(Label))) AS Caption, LEN(Label) AS Width FROM Labels WHERE Id = 1";
                using (var reader = q.ExecuteReader())
                {
                    var schema = reader.GetSchemaTable();
                    Check(!(bool)schema.Rows[0]["IsExpression"] && (bool)schema.Rows[1]["IsExpression"] &&
                        (int)schema.Rows[1]["ColumnSize"] == 4000 && (int)schema.Rows[2]["ColumnSize"] == 4,
                        "Mixed expression metadata.");
                    Check(reader.Read() && reader.GetString(1) == "TEST" && reader.GetInt32(2) == 6, "Nested expressions.");
                }
                q.Parameters.AddWithValue("@needle", "FOO");
                Row(q, "SELECT Id FROM Labels WHERE LOWER(Label) = LOWER(@needle)", 2);
                q.Parameters.Clear();
                Row(q, "SELECT TOP (1) Id, LEN(Label) AS Width FROM Labels ORDER BY Width DESC", 1, 6);
                Row(q, "SELECT TOP (1) Id FROM Labels ORDER BY LEN(Label) DESC", 1);
                Row(q, "SELECT COUNT(*) FROM Labels WHERE LEN(Label) BETWEEN 1 AND 4", 1);
                Row(q, "SELECT Id FROM Labels WHERE LOWER(Label) IN ('foo','bar')", 2);
                Row(q, "SELECT COALESCE(Label,'missing') FROM Labels WHERE LEN(Label) IS NULL", "missing");
                Row(q, "SELECT Id FROM Labels WHERE Label IN (SELECT LOWER(Label) FROM Labels WHERE Id = 2)", 2);
                q.CommandText = "UPDATE Labels SET Label = 'Updated' WHERE UPPER(Label) LIKE 'FO%'";
                Check(q.ExecuteNonQuery() == 1, "Filtered update.");
                q.CommandText = "DELETE FROM Labels WHERE LEN(Label) = 6";
                Check(q.ExecuteNonQuery() == 1, "Filtered delete.");
                Row(q, "SELECT Id FROM Labels WHERE Label = 'Updated'", 2);
                Row(q, "SELECT Id FROM Labels WHERE Label IS NULL", 3);
                q.CommandText = "SELECT ISNULL(Label,'x') FROM Labels";
                try { q.ExecuteScalar(); throw new Exception("Accepted invalid ISNULL arity."); }
                catch (SqlCeException e)
                {
                    Check(e.NativeError == 25946 && e.HResult == -2147217900 && e.Errors[0].ErrorParameters[0] == "ISNULL"
                        && e.Errors[0].NumericErrorParameters[0] == 1 && e.Errors[0].NumericErrorParameters[1] == 1, "Function arity.");
                }
                q.CommandText = "SELECT Id, UPPER(Label) AS Caption, Label FROM Labels WHERE Id = 2";
                using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable))
                {
                    Check(rs.Read(), "Missing mixed cursor row.");
                    rs.SetString(2, "Changed");
                    rs.Update();
                    Check(rs.GetString(1) == "CHANGED", "Recomputed cursor expression.");
                    rs.SetString(1, "invalid");
                    try { rs.Update(); throw new Exception("Updated a computed column."); }
                    catch (SqlCeException e)
                    {
                        Check(e.NativeError == 25588 && e.Errors[0].ErrorParameters[0] == "Caption", "Computed column error.");
                    }
                }
                Row(q, "SELECT Label FROM Labels WHERE Id = 2", "Changed");
                q.CommandText = "SELECT LEN(Label) FROM Labels";
                try { q.ExecuteResultSet(ResultSetOptions.Updatable).Dispose(); throw new Exception("Writable expression."); }
                catch (SqlCeException e) { Check(e.NativeError == 25612, "Expression cursor error."); }
                tx.Rollback();
            }
        }
    }
}
