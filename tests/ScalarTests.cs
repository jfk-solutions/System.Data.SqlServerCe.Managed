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

    static void ScalarError(SqlCeCommand command, string expression, int code, int hresult, string detail, int number)
    {
        command.CommandText = "SELECT " + expression;
        try { command.ExecuteScalar(); throw new Exception("Accepted " + expression); }
        catch (SqlCeException e)
        {
            Check(e.NativeError == code && e.HResult == hresult && e.Errors[0].ErrorParameters[0] == detail &&
                e.Errors[0].NumericErrorParameters[0] == number, "Unexpected error for " + expression + " " + e.Message);
        }
    }

    static void Mathematics(SqlCeCommand q)
    {
        Row(q, "SELECT ABS(-9),SIGN(-1.25),CEILING(1.25),FLOOR(-1.25),SQRT(9),POWER(2,-1),POWER(2.0,-2)",
            9, -1m, 2m, -2m, 3d, 0, 0.3m);
        Row(q, "SELECT ROUND(-1.25,1),ROUND(-1.25,1,1),ROUND(125,-1),ROUND(-15,-1),ROUND(1.25e0,1,2)," +
            "ROUND(123.4,-50),ROUND(123.456,1.9),ROUND(999,-3)", -1.3m, -1.2m, 130, -20, 1.2d, 0m, 123.5m, 1000);
        Row(q, "SELECT EXP(0),LOG(1),LOG10(100),DEGREES(1),RADIANS(180),SIN(0),COS(0),TAN(0),ABS('-2')",
            1d, 0d, 2d, 57, 3, 0d, 1d, 0d, 2d);
        q.CommandText = "SELECT PI(),ATN2(1,0),ACOS(0),ASIN(1),ATAN(1),COT(1),RADIANS(180E0),DEGREES(PI())," +
            "RAND(1),RAND(),RAND(),RAND(0),RAND(-42),RAND(1),RAND()";
        double[] expected = { Math.PI, Math.PI/2, Math.PI/2, Math.PI/2, Math.PI/4, 1/Math.Tan(1), Math.PI, 180,
            0.71359199321292352, 0.47224141500963576, 0.94399611291226928, 0.94359739042414432,
            0.71435594503451, 0.71359199321292352, 0.47224141500963576 };
        using (var r = q.ExecuteReader())
        {
            Check(r.Read(), "Missing math results");
            for (int i = 0; i < expected.Length; i++)
                Check(Math.Abs(r.GetDouble(i) - expected[i]) < 1e-13, "Unexpected math result at " + i + " " + r.GetValue(i));
        }
        q.Parameters.AddWithValue("@p", -2);
        Row(q, "SELECT ABS(@p),POWER(@p,2),RAND(NULL)", 2d, 4d, DBNull.Value);
        q.Parameters.Clear();
        q.CommandText = "CREATE TABLE MathInputs (T tinyint,S smallint,B bigint,D numeric(10,3),M money,R real,X bit)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO MathInputs VALUES (3,-3,-9007199254740993,-3.123,-3.1234,-3.125,1)";
        q.ExecuteNonQuery();
        Row(q, "SELECT FLOOR(T),CEILING(S),ABS(S),ABS(B),SIGN(B),POWER(D,2),ROUND(M,2),ABS(R),ABS(X) FROM MathInputs",
            (byte)3, (short)-3, 3, 9007199254740993L, -1L, 9.753m, -3.12m, 3.125d, 1d);
        q.CommandText = "SELECT ABS(D),FLOOR(D),ROUND(D,2) FROM MathInputs";
        using (var r = q.ExecuteReader())
        {
            var schema = r.GetSchemaTable();
            for (int i = 0; i < 3; i++)
                Check(Convert.ToInt32(schema.Rows[i]["NumericPrecision"]) == (i == 1 ? 8 : 38) &&
                    Convert.ToInt32(schema.Rows[i]["NumericScale"]) == (i == 1 ? 0 : 3), "Math metadata " + i);
        }
        q.CommandText = "UPDATE MathInputs SET D=ABS(D) WHERE SIGN(S)=-1";
        Check(q.ExecuteNonQuery() == 1, "Math update");
        q.CommandText = "INSERT INTO MathInputs(T) VALUES (4)";
        q.ExecuteNonQuery();
        Row(q, "SELECT SUM(ABS(S)),MAX(D),MIN(SQRT(T)) FROM MathInputs WHERE T=3", 3, 3.123m, Math.Sqrt(3));
        Row(q, "SELECT SIGN(S),ROUND(D,1),SQRT(R) FROM MathInputs WHERE T=4", DBNull.Value, DBNull.Value, DBNull.Value);
        q.CommandText = "SELECT RAND(),RAND(T) FROM MathInputs";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read(), "Missing first random value");
            double x = r.GetDouble(0), y = r.GetDouble(1);
            Check(x >= 0 && x < 1 && r.Read() && x == r.GetDouble(0) && y != r.GetDouble(1), "RAND row scope");
        }
        foreach (var expr in new[] { "LOG(0)", "LOG10(-1)", "SQRT(-1)", "ASIN(2)", "ACOS(-2)" })
            ScalarError(q, expr, 25948, -2147467259, "", 0);
        foreach (var expr in new[] { "COT(0)", "ATN2(0,0)", "POWER(0,-1)" })
            ScalarError(q, expr, 25935, -2147467259, "", 0);
        foreach (var expr in new[] { "POWER(-2,0.5)", "POWER(2,31)", "EXP(1000)" })
            ScalarError(q, expr, 25901, -2147467259, "", 0);
        ScalarError(q, "abs(NULL)", 25922, -2147217900, "abs", 1);
        ScalarError(q, "ROUND(1,'2')", 25922, -2147217900, "ROUND", 2);
        ScalarError(q, "round(1)", 25946, -2147217900, "round", 2);
        ScalarError(q, "PI(1)", 25946, -2147217900, "PI", 0);
        ScalarError(q, "ABS('bad')", 26306, -2147467259, "", 0);
        ScalarError(q, "SQUARE(1)", 25921, -2147217900, "SQUARE", 0);
    }

    static void Numbers(SqlCeCommand q)
    {
        Row(q, "SELECT 1e2,1.25e-3,-2E+2,1.5E0+1,1E-400,.5e2,3.e2,1e,1e+,1e-,.25,-.5,2.",
            100d, 0.00125d, -200d, 2.5d, 0d, 50d, 300d, 1d, 1d, 1d, 0.25m, -0.5m, 2m);
        Row(q, "SELECT 1e2-1e-1,2*1E-2,DATEADD(day,0,-0.25E0),DATALENGTH(1e3)",
            99.9d, 0.02d, new DateTime(1899,12,31,17,59,59,997), 8);
        ScalarError(q, "-1e309", 25509, -2147217900, "1e309", 0);
        q.CommandText = "CREATE TABLE Samples (Id int, V float default 1e-2, A int, B numeric(10,4))";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO Samples(Id,A,B) VALUES (1,1.9e0,1.34e-2)";
        Check(q.ExecuteNonQuery() == 1, "Exponent insert");
        Row(q, "SELECT V,A,B FROM Samples WHERE V=.1e-1 AND Id IN (1.9e0)", 0.01d, 1, 0.0134m);
        q.CommandText = "UPDATE Samples SET V=V+2e-2,A=-1.9E+0 WHERE Id=1.9";
        Check(q.ExecuteNonQuery() == 1, "Exponent update");
        Row(q, "SELECT V,A FROM Samples WHERE V BETWEEN 1e-2 AND 4e-2", 0.03d, -1);
        ScalarError(q, "Id FROM Samples ORDER BY Id,-1e2", 25637, -2147217900, "", 2);
        ScalarError(q, "Id FROM Samples ORDER BY 1", 25547, -2147217900, "", 0);
    }

    static void Dates(SqlCeCommand q)
    {
        const string stamp = "'2024-02-29 03:04:05.007'";
        int[] parts = { 2024, 1, 2, 60, 29, 9, 5, 3, 4, 5, 7 };
        int partIndex = 0;
        foreach (var group in new[] { "year yy yyyy", "quarter q qq", "month m mm", "dayofyear y dy",
            "day d dd", "week wk ww", "weekday dw w", "hour hh", "minute mi n", "second s ss", "millisecond ms" })
        {
            foreach (var part in group.Split(' '))
                Row(q, "SELECT DATEPART(" + part + "," + stamp + ")", parts[partIndex]);
            partIndex++;
        }
        Row(q, "SELECT DATENAME(month," + stamp + "),DATENAME(dw," + stamp + "),DATENAME(hh," + stamp +
            "),DATEPART(week,'2022-01-02'),DATEPART(year,'12:34:56')", "February", "Thursday", "3", 2, 1900);
        Row(q, "SELECT DATEADD(month,1,'20240131'),DATEADD(yy,1,'2024-02-29'),DATEADD(q,1,'2024-01-31')," +
            "DATEADD(dw,1,'2024-01-05'),DATEADD(d,-1.9,0)", new DateTime(2024,2,29), new DateTime(2025,2,28),
            new DateTime(2024,4,30), new DateTime(2024,1,6), new DateTime(1899,12,31));
        Row(q, "SELECT DATEADD(day,0,-0.25),DATEADD(day,0,0.75),DATEADD(day,0,-1.25),DATEADD(day,0,-0.5)," +
            "DATEPART(hour,0.75),DATEDIFF(second,0,0.75),DATENAME(day,-0.25)",
            new DateTime(1899,12,31,17,59,59,997), new DateTime(1900,1,1,17,59,59,997),
            new DateTime(1899,12,30,17,59,59,997), new DateTime(1899,12,31,12,0,0), 17, 64799, "31");
        Row(q, "SELECT DATEADD(d,0,-53690.0),DATEADD(d,0,-53688),DATEADD(d,0,2958463),DATEADD(d,0,0.99999999),DATEADD(d,0,0.00000002)",
            new DateTime(1753,1,1), new DateTime(1753,1,3), new DateTime(9999,12,31), new DateTime(1900,1,1,23,59,59,997),
            new DateTime(1900,1,1,0,0,0,3));
        ScalarError(q, "DATEPART(year,-657435)", 25901, -2147467259, "", 0);
        ScalarError(q, "DATEPART(year,-657434)", 25933, -2147467259, "", 0);
        ScalarError(q, "DATEPART(year,-53689)", 25933, -2147467259, "", 0);
        ScalarError(q, "DATEPART(year,-53690.1)", 25925, -2147467259, "", 0);
        ScalarError(q, "DATEPART(year,2958464.0)", 25925, -2147467259, "", 0);
        ScalarError(q, "DATEPART(year,2958464)", 25901, -2147467259, "", 0);
        q.Parameters.AddWithValue("@days", -0.25d);
        q.CommandText = "SELECT DATEADD(day,0,@days)";
        try { q.ExecuteScalar(); throw new Exception("Accepted a numeric datetime parameter"); }
        catch (InvalidCastException) { }
        q.Parameters.Clear();
        q.Parameters.AddWithValue("@days", 1.9d);
        q.Parameters.AddWithValue("@stamp", "2024-01-02");
        Row(q, "SELECT DATEADD(day,@days,@stamp)", new DateTime(2024,1,4));
        q.Parameters.Clear();
        q.Parameters.AddWithValue("@days", DBNull.Value);
        Row(q, "SELECT DATEADD(day,@days,0)", DBNull.Value);
        q.Parameters.Clear();
        Row(q, "SELECT DATEADD(ms,-5,0),DATEADD(ms,5,'2024-01-01 10:00:00.003'),DATEDIFF(ms,0,DATEADD(ms,7,0))," +
            "DATEDIFF(ms,'2024-01-01 23:59:59.997','2024-01-02')", new DateTime(1899,12,31,23,59,59,993),
            new DateTime(2024,1,1,10,0,0,10), 6, 4);
        Row(q, "SELECT DATEDIFF(ww,'2023-12-31','2024-01-01'),DATEDIFF(week,'2024-01-06','2024-01-07')," +
            "DATEDIFF(hour,'2024-01-01 02:01','2024-01-01 01:59'),DATEDIFF(dy,'2024-02-28','2024-03-01')," +
            "DATEDIFF(qq,'2023-12-31','2024-01-01')", 0, 1, -1, 2, 1);
        Row(q, "SELECT DATEPART(month,NULL),DATENAME(day,NULL),DATEADD(d,1,NULL),DATEDIFF(day,NULL,0)",
            DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
        ScalarError(q, "year(0)", 25921, -2147217900, "year", 0);
        ScalarError(q, "DATEPART(year)", 25922, -2147467259, "", 0);
        ScalarError(q, "DATEPART(unknown,0)", 25540, -2147217900, "unknown", 0);
        ScalarError(q, "DATEADD(day,'2',0)", 25922, -2147217900, "DATEADD", 2);
        ScalarError(q, "DATEADD(day,1)", 25946, -2147217900, "DATEADD", 3);
        ScalarError(q, "DATEPART(yy,'oops')", 25905, -2147467259, "", 0);
        ScalarError(q, "DATEPART(day,'2024-02-30')", 25903, -2147467259, "", 0);
        ScalarError(q, "DATEADD(dd,1,'9999-12-31')", 25901, -2147467259, "", 0);
        ScalarError(q, "DATEDIFF(ms,'2024-01-01','2024-02-01')", 25901, -2147467259, "", 0);

        q.Parameters.AddWithValue("@t", new DateTime(2024,2,29,6,7,8));
        q.Parameters.AddWithValue("@n", 1);
        Row(q, "SELECT DATEADD(month,@n,@t),DATEDIFF(day,@t,DATEADD(year,1,@t))", new DateTime(2024,3,29,6,7,8), 365);
        q.Parameters.Clear();
        q.CommandText = "CREATE TABLE CalendarRows (Id int, Stamp datetime)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO CalendarRows VALUES (1,DATEADD(day,1,'2024-02-28'))";
        q.ExecuteNonQuery();
        q.CommandText = "UPDATE CalendarRows SET Stamp=DATEADD(hour,3,Stamp) WHERE DATEPART(dy,Stamp)=60";
        Check(q.ExecuteNonQuery() == 1, "Date expression update.");
        Row(q, "SELECT Stamp, DATENAME(month,Stamp) FROM CalendarRows", new DateTime(2024,2,29,3,0,0), "February");
        Row(q, "SELECT DATEPART(year,Stamp), COUNT(*) FROM CalendarRows GROUP BY DATEPART(yyyy,Stamp)", 2024, 1);
        q.CommandText = "SELECT DATEADD(d,1,Stamp), DATEPART(yy,Stamp), DATENAME(mm,Stamp) FROM CalendarRows";
        using (var reader = q.ExecuteReader())
        {
            var schema = reader.GetSchemaTable();
            Check(schema != null && schema.Rows.Count == 3 && reader.GetFieldType(0) == typeof(DateTime) &&
                reader.GetFieldType(1) == typeof(int) && reader.GetFieldType(2) == typeof(string) &&
                object.Equals(schema.Rows[2]["ColumnSize"], 4000), "Date function metadata.");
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
                Mathematics(q);
                Numbers(q);
                Dates(q);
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
