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

    // Compare each provider to the same explicit byte vectors, independently
    // of the provider's inverse conversions or the SDF page representation.
    static void BinaryLayout(SqlCeCommand q, string expression, string hex, string layout)
    {
        foreach (string type in new[] { "binary", "varbinary" })
        {
            string sql = "SELECT ";
            for (int size = 1; size <= 24; size++)
                sql += (size == 1 ? "" : ",") + "CAST(" + expression + " AS " + type + "(" + size + "))";
            q.CommandText = sql;
            using (var r = q.ExecuteReader())
            {
                Check(r.Read(), expression);
                for (int size = 1; size <= 24; size++)
                {
                    int digits = size * 2;
                    string expected = hex;
                    if (hex.Length > digits)
                    {
                        if (layout == "unicode") digits -= digits % 4;
                        expected = layout == "right" || layout == "guid" ? hex.Substring(hex.Length - digits) : hex.Substring(0, digits);
                    }
                    else if (type == "binary")
                        expected = layout == "right" || layout == "numeric" ? hex.PadLeft(digits, '0') : hex.PadRight(digits, '0');
                    string actual = BitConverter.ToString((byte[])r.GetValue(size - 1)).Replace("-", "");
                    Check(actual == expected, expression + " as " + type + "(" + size + ") expected " + expected + " got " + actual);
                }
            }
        }
    }

    static void BinaryLiterals(SqlCeCommand q)
    {
        q.CommandText = "SELECT 0x,0xF,0Xabc,0xDEad,0xF+0x1,0x+0x01,SUBSTRING(0xAABBCC,2,2),SUBSTRING(0xAA,3,1)";
        using (var r = q.ExecuteReader())
        {
            string[] expected = { "", "0F", "0A-BC", "DE-AD", "0F-01", "01", "BB-CC", "" };
            var schema = r.GetSchemaTable();
            Check(r.Read(), "Missing hex literals");
            for (int i = 0; i < expected.Length; i++)
            {
                var value = (byte[])r.GetValue(i);
                Check(BitConverter.ToString(value) == expected[i], "Hex literal " + i);
                Check((int)schema.Rows[i]["ColumnSize"] == (i >= 6 ? 8000 : value.Length), "Hex size " + i);
            }
        }
        Row(q, "SELECT LEN(0x010000),DATALENGTH(0x),ISNULL(0x),DATALENGTH(COALESCE(0x,0xDEAD))," +
            "0xFF+1,1-0x02,0x12*2,0x10%3,0x01+NULL", 3, 0, false, 0, 256, -1, 36, 1, DBNull.Value);
        Row(q, "SELECT CAST(0x0100 AS bit), CAST(0xFF AS bit),CAST(0xFFFE AS smallint),CAST(0xFFFE AS int)," +
            "CAST(0xFFFFFFFF AS int),CAST(0xFFFFFFFF AS bigint),CAST(0x010203040506070809 AS int)," +
            "CAST(0xFF AS money),CAST(0x AS int)", false, true, (short)-2, 65534, -1, 4294967295L, 101124105, 0.0255m, 0);
        Row(q, "SELECT CAST(0x410042 AS nvarchar(10)),CAST(0x410000004200 AS nvarchar(10))," +
            "CONVERT(uniqueidentifier,0x33221100554477668899AABBCCDDEEFF),CAST(0x0000B10B0043519A AS datetime)," +
            "CAST(0xFFFFFFFF00000000 AS datetime)", "AB", "A", new Guid("00112233-4455-6677-8899-aabbccddeeff"),
            new DateTime(2024,2,3,4,5,6,7), new DateTime(1899,12,31));
        Row(q, "SELECT CAST(0x0802000140E201 AS numeric(8,2)),CONVERT(numeric(8,2),0x0802000240E201)," +
            "CAST(0x0802000040E201 AS numeric(6,1))", 1234.56m, -1234.56m, -1234.6m);
        ScalarError(q, "CAST(0xFFFFFFFF AS datetime)", 25924, -2147467259, "", 0);
        ScalarError(q, "CAST(0x08020001 AS numeric(8,2))", 26306, -2147467259, "", 0);
        ScalarError(q, "CAST(0x AS float)", 25947, -2147217900, "varbinary", 0);
        ScalarError(q, "0x01-0x02", 25918, -2147467259, "varbinary", 0);
        ScalarError(q, "-0x02", 25929, -2147467259, "", 0);
        q.CommandText = "CREATE TABLE HexRows (Id int, V varbinary(8) DEFAULT 0xDEAD, B binary(4))";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO HexRows (Id,B) VALUES (0x01,0x1234)";
        Check(q.ExecuteNonQuery() == 1, "Hex insert");
        q.CommandText = "INSERT INTO HexRows VALUES (2,0xDEAD00,0x)";
        Check(q.ExecuteNonQuery() == 1, "Second hex insert");
        Row(q, "SELECT Id,DATALENGTH(V),DATALENGTH(B) FROM HexRows WHERE B=0x1234 AND Id=0x01", 1, 2, 4);
        Row(q, "SELECT COUNT(*) FROM HexRows WHERE V=0xDEAD", 2);
        Row(q, "SELECT COUNT(*) FROM HexRows WHERE V IN (0xDEAD)", 2);
        q.CommandText = "CREATE INDEX IXHex ON HexRows(V)";
        q.ExecuteNonQuery();
        Row(q, "SELECT COUNT(*) FROM HexRows WHERE V=0xDEAD", 1);
        Row(q, "SELECT COUNT(*) FROM HexRows WHERE V IN (0xDEAD)", 1);
        Row(q, "SELECT COUNT(*) FROM HexRows WHERE V<>0xDEAD", 0);
        q.CommandText = "UPDATE HexRows SET V=0xFF+V WHERE Id=1";
        Check(q.ExecuteNonQuery() == 1, "Hex update");
        Row(q, "SELECT CAST(V AS int) FROM HexRows WHERE V=0xFFDEAD", 16768685);
        q.CommandText = "INSERT INTO HexRows VALUES (3,0x001122334455667788,0x)";
        try { q.ExecuteNonQuery(); throw new Exception("Oversized hex insert accepted"); }
        catch (SqlCeException e) { Check(e.NativeError == 25920, "Binary truncation error"); }
        Row(q, "SELECT COUNT(*) FROM HexRows", 2);
    }

    static void BinaryConversions(SqlCeCommand q)
    {
        BinaryLayout(q, "CAST(254 AS tinyint)", "FE", "right");
        BinaryLayout(q, "CAST(-300 AS smallint)", "FED4", "right");
        BinaryLayout(q, "16909060", "01020304", "right");
        BinaryLayout(q, "CAST(72623859790382856 AS bigint)", "0102030405060708", "right");
        BinaryLayout(q, "CAST(1 AS bit)", "01", "right");
        BinaryLayout(q, "CAST(1.75 AS real)", "3FE00000", "right");
        BinaryLayout(q, "1.75E0", "3FFC000000000000", "right");
        BinaryLayout(q, "CAST(-1.25 AS money)", "FFFFFFFFFFFFCF2C", "right");
        BinaryLayout(q, "CAST(-1234.56 AS numeric(8,2))", "0802000040E201000000000000000000000000", "numeric");
        BinaryLayout(q, "CAST(1234.56 AS numeric(8,2))", "0802000140E201000000000000000000000000", "numeric");
        BinaryLayout(q, "CAST('2024-02-03 04:05:06.007' AS datetime)", "0000B10B0043519A", "right");
        BinaryLayout(q, "CAST('00112233-4455-6677-8899-aabbccddeeff' AS uniqueidentifier)",
            "33221100554477668899AABBCCDDEEFF", "guid");
        BinaryLayout(q, "N'A\u03A9\u4E2D'", "4100A9032D4E", "unicode");
        BinaryLayout(q, "CAST('Ab' AS nchar(3))", "410062002000", "unicode");
        BinaryLayout(q, "CAST('abc' AS varbinary(8))", "610062006300", "left");
        BinaryLayout(q, "CAST('abc' AS binary(8))", "6100620063000000", "left");
        BinaryLayout(q, "CAST(CAST('abc' AS varbinary(8)) AS image)", "610062006300", "left");

        // Supply raw bytes through a column to check decoding independently.
        q.CommandText = "CREATE TABLE RawBytes (N varbinary(8), Label varbinary(8), Amount varbinary(19))";
        q.ExecuteNonQuery();
        q.Parameters.AddWithValue("@n", new byte[] { 1, 2, 3, 4 });
        q.Parameters.AddWithValue("@text", new byte[] { 65, 0, 169, 3, 45, 78 });
        q.Parameters.AddWithValue("@amount", new byte[] { 8, 2, 0, 0, 64, 226, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        q.CommandText = "INSERT INTO RawBytes VALUES (@n,@text,@amount)";
        Check(q.ExecuteNonQuery() == 1, "Raw byte insert");
        q.Parameters.Clear();
        Row(q, "SELECT CONVERT(int,N),CAST(Label AS nvarchar(8)),CONVERT(numeric(8,2),Amount) FROM RawBytes",
            16909060, "A\u03A9\u4E2D", -1234.56m);
    }

    static void Conversions(SqlCeCommand q)
    {
        Row(q, "SELECT CAST('12' AS integer), CONVERT(smallint,-1.99),CAST('9' AS tinyint),CAST(1 AS bigint)," +
            "CAST(2 AS bit),CAST('false' AS bit),CAST(1 AS real),CAST(3 AS float),CAST(NULL AS uniqueidentifier)",
            12, (short)-1, (byte)9, 1L, true, false, 1f, 3d, DBNull.Value);
        Row(q, "SELECT CAST(1.235 AS dec(4,2)),CONVERT(decimal(6,2),-1.235),CAST(1.23456 AS money)," +
            "CAST(CAST(1.99 AS money) AS int),CAST(CAST(1.99 AS money) AS numeric(6,1)),CAST(-1.9e0 AS int)",
            1.24m, -1.24m, 1.2346m, 2, 1.9m, -1);
        Row(q, "SELECT CAST(12345 AS nvarchar(3)),CAST('ab' AS nchar(4)),CONVERT(nvarchar,123.450)," +
            "CONVERT(nvarchar,CAST(12345.6789 AS money),1),CAST(1.23456789E0 AS nvarchar),CAST(1e-5 AS nvarchar)," +
            "CONVERT(nvarchar,1.25E0,1),CAST(CAST(1 AS bit) AS nvarchar)", "123", "ab  ", "123.450", "12,345.68",
            "1.23457", "1e-005", "1.2500000e+000", "1");
        const string id = "00112233-4455-6677-8899-aabbccddeeff";
        Row(q, "SELECT CAST('" + id + "' AS uniqueidentifier),CAST(CAST('" + id + "' AS uniqueidentifier) AS nvarchar(36))",
            new Guid(id), id.ToUpperInvariant());
        q.CommandText = "SELECT CAST(-2 AS binary(6)),CAST('Ab' AS varbinary(8)),CONVERT(varbinary,1.75E0)," +
            "CAST(CAST('" + id + "' AS uniqueidentifier) AS binary(16))";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read(), "Binary conversions");
            var expected = new[] { "00-00-FF-FF-FF-FE", "41-00-62-00", "3F-FC-00-00-00-00-00-00",
                "33-22-11-00-55-44-77-66-88-99-AA-BB-CC-DD-EE-FF" };
            for (int i = 0; i < expected.Length; i++)
                Check(BitConverter.ToString((byte[])r.GetValue(i)) == expected[i], "Binary conversion " + i);
        }
        Row(q, "SELECT CAST(CAST(-2 AS binary(4)) AS int),CONVERT(nvarchar,CAST('Ab' AS varbinary(8)))," +
            "CAST(CAST(1.75 AS varbinary) AS numeric(5,2)),CAST(CAST(-1234.56 AS varbinary) AS numeric(8,2))",
            -2, "Ab", 1.75m, -1234.56m);
        const string d = "CAST('2024-02-03 04:05:06.007' AS datetime)";
        Row(q, "SELECT CAST(" + d + " AS nvarchar), CONVERT(nvarchar," + d + ",103),CONVERT(nvarchar," + d +
            ",112),CONVERT(nvarchar," + d + ",121),CONVERT(nvarchar," + d + ",126),CONVERT(nvarchar," + d + ",109)",
            "Feb  3 2024  4:05AM", "03/02/2024", "20240203", "2024-02-03 04:05:06.007",
            "2024-02-03T04:05:06.007", "Feb  3 2024  4:05:06:007AM");
        Row(q, "SELECT CONVERT(datetime,'03/02/2024',103),CONVERT(datetime,'31.12.2024',104)," +
            "CAST(-0.25 AS datetime),CAST(" + d + " AS int)", new DateTime(2024,2,3), new DateTime(2024,12,31),
            new DateTime(1899,12,31,17,59,59,997), 45323);
        q.Parameters.AddWithValue("@p", 1.9d);
        Row(q, "SELECT CAST(@p AS int)", 2);
        q.Parameters.Clear();
        q.CommandText = "SELECT CAST(NULL AS numeric(9,3)),CAST(NULL AS nvarchar),CAST(NULL AS binary)," +
            "CAST(NULL AS nvarchar(11)),CAST(NULL AS decimal)";
        using (var r = q.ExecuteReader())
        {
            var schema = r.GetSchemaTable();
            Check(Convert.ToInt32(schema.Rows[0]["NumericPrecision"]) == 9 &&
                Convert.ToInt32(schema.Rows[0]["NumericScale"]) == 3 &&
                Convert.ToInt32(schema.Rows[4]["NumericPrecision"]) == 18, "Conversion precision");
            int[] sizes = { 19, 4000, 8000, 11, 19 };
            for (int i = 0; i < sizes.Length; i++)
                Check((int)schema.Rows[i]["ColumnSize"] == sizes[i], "Conversion size " + i);
        }
        q.CommandText = "CREATE TABLE Converted (Id int, Label nvarchar(8))";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO Converted VALUES(CAST('42' AS int),CONVERT(nvarchar(8)," + d + ",112))";
        Check(q.ExecuteNonQuery() == 1, "Conversion insert");
        q.CommandText = "UPDATE Converted SET Id=CAST(Label AS int) WHERE CONVERT(int,Id)=42";
        Check(q.ExecuteNonQuery() == 1, "Conversion update");
        Row(q, "SELECT CAST(Id AS nvarchar(4)),COUNT(*) FROM Converted GROUP BY CAST(Id AS nvarchar(4))", "2024", 1);
        ScalarError(q, "CAST(1 AS varchar(5))", 26302, -2147217900, "varchar", 0);
        ScalarError(q, "CAST(1 AS uniqueidentifier)", 25947, -2147217900, "int", 0);
        ScalarError(q, "CAST(1 AS nvarchar(4001))", 25922, -2147467259, "", 0);
        ScalarError(q, "CAST(1 AS numeric(39,0))", 25930, -2147467259, "", 0);
        ScalarError(q, "CAST(1 AS numeric(3,4))", 25931, -2147467259, "", 0);
        ScalarError(q, "CAST('abc' AS int)", 26306, -2147467259, "", 0);
        ScalarError(q, "CAST(CAST(-0.2 AS numeric(38,30)) AS tinyint)", 25953, -2147467259, "", 0);
        ScalarError(q, "CAST(256 AS tinyint)", 25901, -2147467259, "", 0);
        ScalarError(q, "CAST(123.456 AS numeric(4,2))", 25901, -2147467259, "", 0);
    }

    static void Mathematics(SqlCeCommand q)
    {
        Row(q, "SELECT ABS(-9),SIGN(-1.25),CEILING(1.25),FLOOR(-1.25),SQRT(9),POWER(2,-1),POWER(2.0,-2)",
            9, -1m, 2m, -2m, 3d, 0, 0.3m);
        Row(q, "SELECT ROUND(-1.25,1),ROUND(-1.25,1,1),ROUND(125,-1),ROUND(-15,-1),ROUND(1.25e0,1,2)," +
            "ROUND(123.4,-50),ROUND(123.456,1.9),ROUND(999,-3)", -1.3m, -1.2m, 130, -20, 1.2d, 0m, 123.5m, 1000);
        Row(q, "SELECT ROUND(123.456,CAST(1.9 AS numeric(38,30)))," +
            "ROUND(123.456,2,CAST(1 AS numeric(38,0))),ROUND(123.456,2,CAST(0.9 AS numeric(38,30)))",
            123.5m, 123.45m, 123.46m);
        q.CommandText = "SELECT RAND(CAST(1.9 AS numeric(38,30))),POWER(CAST(2 AS numeric(38,0)),100)," +
            "POWER(CAST(3 AS numeric(38,30)),-1)";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && Math.Abs(r.GetDouble(0) - 0.71359199321292352) < 1e-13, "Wide RAND seed");
            Check(r.GetSqlDecimal(1).ToString() == "1267650600228229400000000000000", "Wide POWER magnitude");
            Check(r.GetSqlDecimal(2).ToString() == "0.333333333333333310000000000000", "Wide POWER scale");
        }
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
        foreach (var expr in new[] { "POWER(-2,0.5)", "POWER(2,31)", "EXP(1000)",
            "POWER(CAST(2 AS numeric(38,0)),127)", "ROUND(123.456,CAST(123456789012345678901234567890 AS numeric(38,0)))" })
            ScalarError(q, expr, 25901, -2147467259, "", 0);
        ScalarError(q, "abs(NULL)", 25922, -2147217900, "abs", 1);
        ScalarError(q, "ROUND(1,'2')", 25922, -2147217900, "ROUND", 2);
        ScalarError(q, "round(1)", 25946, -2147217900, "round", 2);
        ScalarError(q, "PI(1)", 25946, -2147217900, "PI", 0);
        ScalarError(q, "ABS('bad')", 26306, -2147467259, "", 0);
        ScalarError(q, "SQUARE(1)", 25921, -2147217900, "SQUARE", 0);
    }

    static void StringArguments(SqlCeCommand q)
    {
        const string wide = "CAST(2.99 AS numeric(38,30))";
        const string negative = "CAST(-1.9 AS numeric(38,30))";
        const string large = "CAST(99999999999999999999999999999999999999 AS numeric(38,0))";
        const string fraction = "CAST(0.9 AS numeric(38,30))";
        Row(q, "SELECT SPACE(" + wide + "), REPLICATE('xy'," + wide + "), STUFF('abc'," + wide + ",1,'Y')," +
            "STUFF('abc',2," + wide + ",'Y')", "  ", "xyxy", "aYc", "aY");
        Row(q, "SELECT SPACE(" + negative + "), REPLICATE('x'," + negative + "), STUFF('abc',1," + negative + ",'Y')",
            DBNull.Value, DBNull.Value, DBNull.Value);
        Row(q, "SELECT SPACE(" + large + "), REPLICATE('x'," + large + "), STUFF('abc'," + large + ",1,'Y')", "", "", "");
        Row(q, "SELECT LEN(" + fraction + "), CHARINDEX('.'," + fraction + "), REPLICATE(" + fraction + ",1)," +
            "STUFF('abc',2,1," + fraction + ")", 31, 1, ".9" + new string('0', 29), "a.9" + new string('0', 29) + "c");
        Row(q, "SELECT REPLICATE('a',2.99), REPLICATE('a',2.9e0), REPLICATE('a',0x02), REPLICATE('a','xyz')," +
            "SPACE(CAST(2.5 AS money)), SPACE(CAST(3.5 AS money)), REPLICATE(CAST(2 AS money),1)," +
            "REPLICATE(CAST(1 AS bit),1)", "aa", "aa", "aa", "", "  ", "    ", "2.00", "1");
        Row(q, "SELECT CHARINDEX('b','abbc',CAST(NULL AS int)), CHARINDEX('b','abbc',CAST(3 AS bigint))", 2, 3);
        Row(q, "SELECT SPACE('1e1'), REPLICATE('x','1,2'), STUFF('abc','2+',1,'Y'), STUFF('abc','1.0',1,'Y')",
            new string(' ', 10), new string('x', 12), "aYc", "");
        ScalarError(q, "CHARINDEX('b','abbc',CAST(2147483648 AS bigint))", 25901, -2147467259, "", 0);
        ScalarError(q, "CHARINDEX(" + wide + ",'abc')", 25922, -2147217900, "CHARINDEX", 1);
        ScalarError(q, "CHARINDEX('b','abbc'," + wide + ")", 25922, -2147217900, "CHARINDEX", 3);
        ScalarError(q, "CHARINDEX('b','abbc',NULL)", 25922, -2147217900, "CHARINDEX", 3);
        ScalarError(q, "SUBSTRING('abc'," + wide + ",1)", 25922, -2147217900, "SUBSTRING", 2);
        ScalarError(q, "SUBSTRING('abc',1," + wide + ")", 25922, -2147217900, "SUBSTRING", 3);
        ScalarError(q, "LEFT('abc'," + wide + ")", 25501, -2147217900, "LEFT", 1);
        ScalarError(q, "RIGHT('abc'," + wide + ")", 25501, -2147217900, "RIGHT", 1);
        ScalarError(q, "LEN(CAST(2 AS money))", 25922, -2147217900, "LEN", 1);
        ScalarError(q, "SPACE(CAST('2020-01-01' AS datetime))", 25922, -2147217900, "SPACE", 1);
        ScalarError(q, "REPLICATE('a',NEWID())", 25922, -2147217900, "REPLICATE", 2);
        ScalarError(q, "STUFF('abc',1,CAST('1' AS ntext),'y')", 25922, -2147217900, "STUFF", 3);

        var p = q.Parameters.Add("@p", System.Data.SqlDbType.Decimal);
        p.Precision = 38;
        p.Scale = 10;
        p.Value = 2.99m;
        Row(q, "SELECT CHARINDEX('b','abbc',@p), REPLICATE('x',@p), SPACE(@p), STUFF('abc',@p,1,'X')",
            2, "xx", "  ", "aXc");
        ScalarError(q, "SUBSTRING('abc',@p,1)", 25922, -2147217900, "SUBSTRING", 2);
        q.Parameters.Clear();
        q.Parameters.Add("@p", System.Data.SqlDbType.NVarChar, 3).Value = "abc";
        ScalarError(q, "CHARINDEX('b','abbc',@p)", 26306, -2147467259, "", 0);
        q.Parameters.Clear();
        q.Parameters.AddWithValue("@p", 2.99m);
        Row(q, "SELECT CHARINDEX('b','abbc',@p), REPLICATE('x',@p), SPACE(@p), STUFF('abc',@p,1,'X')",
            3, "xxx", "   ", "abX");
        q.Parameters.Clear();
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

    static void ProviderExpressions(SqlCeCommand q)
    {
        q.Parameters.Add("@n", System.Data.SqlDbType.BigInt).Value = long.MaxValue;
        Row(q, "SELECT @n, @n + 0", long.MaxValue, long.MaxValue);
        q.Parameters.Clear();
        q.Parameters.AddWithValue("@n", 12);
        Row(q, "SELECT @n + 0", 12d);
        q.Parameters.Clear();

        q.CommandText = "CREATE TABLE TextValues (Id int NOT NULL CONSTRAINT PK_Text PRIMARY KEY, Payload ntext)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO TextValues SELECT 1, NULL";
        try { q.ExecuteNonQuery(); throw new Exception("Accepted untyped NULL as NTEXT."); }
        catch (SqlCeException e) { Check(e.NativeError == 25947, "Unexpected NTEXT error."); }
        q.CommandText = "INSERT INTO TextValues VALUES (1,@p)";
        string text = new string('x', 5000);
        q.Parameters.Add("@p", System.Data.SqlDbType.NVarChar).Value = text;
        try { q.ExecuteNonQuery(); throw new Exception("Oversized NVARCHAR accepted."); }
        catch (InvalidOperationException e) { Check(e.Message.Contains("4000"), "Unexpected length limit."); }
        q.Parameters.Clear();
        q.CommandText = "INSERT INTO TextValues(Id,Payload) VALUES (1,@p)";
        q.Parameters.Add("@p", System.Data.SqlDbType.NText, text.Length).Value = text;
        q.ExecuteNonQuery();
        q.Parameters.Clear();
        Row(q, "SELECT a.Id FROM TextValues a WITH (INDEX(PK_Text), NOLOCK) CROSS JOIN TextValues b", 1);
        Row(q, "SELECT CASE WHEN Id IN (2,3) THEN 0 WHEN Id = 1 THEN 7 ELSE 2 END FROM TextValues", 7);
        Row(q, "SELECT CASE WHEN Id = 3 THEN Id END FROM TextValues", DBNull.Value);
        Row(q, "SELECT a.Id, b.K FROM TextValues a OUTER APPLY " +
            "(SELECT t.Id AS K FROM TextValues t WHERE t.Id = a.Id + 1) b", 1, DBNull.Value);
        Row(q, "SELECT b.K FROM TextValues a CROSS APPLY " +
            "(SELECT t.Id + 1 AS K FROM TextValues t WHERE t.Id = a.Id) b", 2);
        q.CommandText = "SELECT Id FROM TextValues WITH (NOLOCK, PAGLOCK)";
        try { q.ExecuteScalar(); throw new Exception("Conflicting hints accepted."); }
        catch (SqlCeException e) { Check(e.NativeError == 25578, "Unexpected lock hint error."); }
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
                ProviderExpressions(q);
                BinaryLiterals(q);
                BinaryConversions(q);
                Conversions(q);
                StringArguments(q);
                Mathematics(q);
                Numbers(q);
                Dates(q);
                Row(q, "SELECT 1, LEN(N' abc  '), DATALENGTH('abc'), DATALENGTH(12), ISNULL(NULL), ISNULL(42)",
                    1, 4, 6, 4, true, false);
                Row(q, "SELECT COALESCE(NULL, 12), COALESCE('a','bbbb'), LOWER(UPPER('aBc')), LEN(NULL)",
                    12, "a", "abc", DBNull.Value);
                Row(q, "SELECT SUBSTRING('abc',0,2), SUBSTRING('abc',4,1), CHARINDEX('B','abc'), CHARINDEX('a','abc',2)",
                    "a", "", 2, 0);
                Row(q, "SELECT CHARINDEX(0x6100,0x42004100), CHARINDEX('A',0x42006100)", 2, 2);
                Row(q, "SELECT CAST('10:20:30:123' AS datetime), CAST('10:20:30:12' AS datetime)",
                    new DateTime(1900, 1, 1, 10, 20, 30, 123), new DateTime(1900, 1, 1, 10, 20, 30, 13));
                Row(q, "SELECT CASE WHEN '2026-06-01 10:00:00.500' > CAST('2026-06-01' AS datetime) THEN 1 ELSE 0 END", 1);
                const string guid = "ab8c8210-89a8-4cae-9ef5-b4550c9df01f";
                Row(q, "SELECT CASE WHEN '" + guid + "'=CAST('" + guid + "' AS uniqueidentifier) THEN 1 ELSE 0 END", 1);
                try { new SqlCeParameter().DbType = System.Data.DbType.Time; throw new Exception("Accepted DbType.Time"); }
                catch (ArgumentException e)
                {
                    Check(e.Message == "No mapping exists from DbType Time to a known SqlDbType.", e.Message);
                }
                Row(q, "SELECT SPACE(-1), SPACE(0), SPACE(2.8), SPACE(4001), SPACE(NULL), SPACE('x')",
                    DBNull.Value, "", "  ", new string(' ', 4000), DBNull.Value, "");
                Row(q, "SELECT SPACE(2147483648), STUFF('abc',2,'x','y'), STUFF(SPACE(4000),2,0,'a')", "", "", "");
                Row(q, "SELECT STUFF('abc',2,1,'X'), STUFF('abc',2,0,'X'), STUFF('abc',2,2147483647,'X')",
                    "aXc", "aXbc", "aX");
                Row(q, "SELECT STUFF('abc',0,1,'X'), STUFF('abc',4,0,'X'), STUFF('abc',1,-1,'X'), STUFF('abc',1,1,NULL)",
                    DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
                ScalarError(q, "STUFF('abc',1,1)", 25946, -2147217900, "STUFF", 4);
                ScalarError(q, "SPACE()", 25946, -2147217900, "SPACE", 1);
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
