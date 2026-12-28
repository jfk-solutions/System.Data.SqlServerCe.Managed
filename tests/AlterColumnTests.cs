using System;
using System.Data.SqlServerCe;

public static class AlterColumnTests
{
    static void Execute(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    static void Check(SqlCeCommand q, string sql, object expected)
    {
        q.CommandText = sql;
        if (!Equals(expected, q.ExecuteScalar())) throw new Exception(sql);
    }

    static void CheckBytes(SqlCeCommand q, string column, string expected)
    {
        q.CommandText = "SELECT " + column + " FROM Widths";
        var bytes = q.ExecuteScalar() as byte[];
        if (bytes == null) throw new Exception(column + " is not binary.");
        var value = BitConverter.ToString(bytes);
        if (value != expected) throw new Exception(column + " returned " + value);
    }

    static void Reject(SqlCeCommand q, string sql, int code, int result = -2147467259)
    {
        try { Execute(q, sql); }
        catch (SqlCeException e)
        {
            if (e.NativeError == code && e.HResult == result) return;
            throw new Exception(sql + " returned " + e.NativeError + " / " + e.HResult, e);
        }
        throw new Exception("Accepted " + sql);
    }

    static void Exhausted(SqlCeCommand q, string table, int generated)
    {
        try { Execute(q, "INSERT INTO " + table + "(V) VALUES(2)"); }
        catch (SqlCeException e)
        {
            if (e.NativeError == 25081 && e.HResult == -2147467259 &&
                e.Errors[0].NumericErrorParameters[0] == generated) return;
            throw new Exception("Wrong identity error for " + table, e);
        }
        throw new Exception("Generated an identity after exhaustion in " + table);
    }

    static void Next(SqlCeCommand q, string table, long expected)
    {
        Check(q, "SELECT AUTOINC_NEXT FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='" +
            table + "' AND COLUMN_NAME='Id'", expected);
    }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Execute(q, "CREATE TABLE Reseeded (Id int IDENTITY(5,2) PRIMARY KEY, V int)");
            Reject(q, "INSERT INTO Reseeded DEFAULT VALUES", 25501, -2147217900);
            Reject(q, "ALTER TABLE Reseeded ALTER COLUMN V IDENTITY(3,1)", 27004);
            Reject(q, "ALTER TABLE Reseeded ALTER COLUMN Id IDENTITY(3,0)", 25086);
            using (var tx = db.BeginTransaction())
            using (var insert = new SqlCeCommand("", db, tx))
            {
                Execute(insert, "INSERT INTO Reseeded(V) VALUES(1)");
                Execute(insert, "ALTER TABLE Reseeded ALTER COLUMN Id IDENTITY(19,3)");
                Execute(insert, "INSERT INTO Reseeded(V) VALUES(2)");
                Next(insert, "Reseeded", 22);
                tx.Rollback();
            }
            Next(q, "Reseeded", 7);
            Execute(q, "INSERT INTO Reseeded(V) VALUES(3)");
            Execute(q, "ALTER TABLE Reseeded ALTER COLUMN Id IDENTITY");
            Next(q, "Reseeded", 1);
            Execute(q, "ALTER TABLE Reseeded ALTER COLUMN Id IDENTITY(31,-3)");
            Execute(q, "INSERT INTO Reseeded(V) VALUES(4)");
            Execute(q, "CREATE TABLE Entries (Id int PRIMARY KEY, V nvarchar(10) NOT NULL, Qty int DEFAULT 7, " +
                "Flag bit, Label nvarchar(10), Code int NOT NULL, Body nvarchar(20))");
            Execute(q, "CREATE INDEX IX_Code ON Entries(Code)");
            Execute(q, "INSERT INTO Entries(Id,V,Code,Body) VALUES(1,'42',9,'Test')");
            Execute(q, "INSERT INTO Entries(Id,V,Code,Flag,Label) VALUES(2,'12345',8,1,'bad')");
            Execute(q, "CREATE TABLE Child (Seq int IDENTITY(5,2), RefId int, " +
                "CONSTRAINT FK_Ref FOREIGN KEY(RefId) REFERENCES Entries(Id))");
            Execute(q, "INSERT INTO Child(RefId) VALUES(1)");
            Reject(q, "CREATE TABLE InvalidId(Id int IDENTITY(1,1) NULL,V int)", 25075);
            Reject(q, "CREATE TABLE InvalidId(Id smallint IDENTITY(1,1),V int)", 25551);
            Reject(q, "CREATE TABLE InvalidId(Id int IDENTITY(1.0,1),V int)", 25580, -2147217900);
            Reject(q, "CREATE TABLE InvalidId(Id bigint IDENTITY(-9223372036854775809,1),V int)", 25901, -2147217900);
            Reject(q, "CREATE TABLE BadStep(Id int IDENTITY(1,0),V int)", 25086);
            Reject(q, "CREATE TABLE BadStep(Id int IDENTITY(1,2147483648),V int)", 25901);
            Reject(q, "CREATE TABLE BadSeed(Id int IDENTITY(-2147483649,1),V int)", 25901);
            Execute(q, "CREATE TABLE UpperId(Id int IDENTITY(2147483647,3),V int)");
            Execute(q, "CREATE TABLE LowerId(Id int IDENTITY(-2147483648,-2),V int)");
            Execute(q, "CREATE TABLE NarrowId(Id bigint IDENTITY(2147483647,3),V int)");
            Execute(q, "CREATE TABLE HugeId(Id bigint IDENTITY(9223372036854775806,5),V int)");
            Execute(q, "CREATE TABLE TinyId(Id bigint IDENTITY(-9223372036854775808,-1),V int)");
            Execute(q, "CREATE TABLE WideStep(Id bigint IDENTITY(1,2147483648),V int)");
            Execute(q, "INSERT INTO UpperId(V) VALUES(1)");
            Exhausted(q, "UpperId", -2147483646);
            Check(q, "SELECT @@IDENTITY", 2147483647m);
            using (var tx = db.BeginTransaction())
            using (var insert = new SqlCeCommand("", db, tx))
            {
                Execute(insert, "INSERT INTO LowerId(V) VALUES(1)");
                tx.Rollback();
            }
            Execute(q, "INSERT INTO NarrowId(V) VALUES(1)");
            Execute(q, "INSERT INTO HugeId(V) VALUES(1)");
            Execute(q, "INSERT INTO TinyId(V) VALUES(1)");
            Execute(q, "CREATE TABLE Digits (Id int CONSTRAINT PK_Digits PRIMARY KEY, V nvarchar(50), T nvarchar(3), B varbinary(4))");
            Execute(q, "INSERT INTO Digits VALUES(1,'12345678.123456789012345678901234567890','abc',0x01020304)");
            Execute(q, "INSERT INTO Digits VALUES(2,'-0.000000000000000000000000000001','abc',0x01020304)");
            Execute(q, "INSERT INTO Digits VALUES(3,'0','abc',NULL)");
            Execute(q, "CREATE TABLE WideVal(Id int PRIMARY KEY,A numeric(10,4),B money,C int)");
            Execute(q, "INSERT INTO WideVal VALUES(1,-123.4550,123.4550,2)");
            Execute(q, "INSERT INTO WideVal VALUES(2,123.4550,-123.4550,3)");
            Execute(q, "INSERT INTO WideVal VALUES(3,NULL,NULL,4)");
            Execute(q, "CREATE TABLE Widths (A binary(6), B varbinary(8), I int, T nchar(8), " +
                "V nvarchar(10), G uniqueidentifier, D numeric(6,1))");
            Execute(q, "INSERT INTO Widths VALUES(0x1234,0x120000,305419896,'ab','abc  '," +
                "'11223344-5566-7788-9900-aabbccddeeff',123.4)");
        }
    }

    static void Alter(SqlCeCommand q)
    {
        Execute(q, "ALTER TABLE Entries ALTER COLUMN V nvarchar(20)");
        Check(q, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='Entries' AND COLUMN_NAME='V'", "YES");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN V int NOT NULL");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Qty DROP DEFAULT");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Qty DROP DEFAULT");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Qty bigint");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Qty SET DEFAULT (19)");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Flag int");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Body ntext");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Label nvarchar(80)");
        Execute(q, "ALTER TABLE Child ALTER COLUMN Seq bigint");
        Check(q, "SELECT V FROM Entries WHERE Id=2", 12345);
        Check(q, "SELECT Qty FROM Entries WHERE Id=1", 7L);
        Check(q, "SELECT Flag FROM Entries WHERE Id=2", 1);
        Check(q, "SELECT Body FROM Entries WHERE Id=1", "Test");
        Check(q, "SELECT Seq FROM Child WHERE RefId=1", 5L);
    }

    const string Wide = "12345678.123456789012345678901234567890";
    const string Adjacent = "12345678.123456789012345678901234567891";

    static void WriteWide(SqlCeConnection db, SqlCeCommand q)
    {
        Execute(q, "CREATE TABLE Amounts (Id int PRIMARY KEY, V numeric(38,30), Marker int)");
        Execute(q, "CREATE INDEX IX_Amounts ON Amounts(V)");
        Execute(q, "INSERT INTO Amounts VALUES(1," + Wide + ",1)");
        q.Parameters.AddWithValue("@amount", System.Data.SqlTypes.SqlDecimal.Parse(Adjacent));
        Execute(q, "INSERT INTO Amounts VALUES(2,@amount,2)");
        Check(q, "SELECT Id FROM Amounts WHERE V=@amount", 2);
        q.Parameters.Clear();
        Execute(q, "UPDATE Amounts SET Marker=8 WHERE Id=1");
        Execute(q, "INSERT INTO Amounts VALUES(3,'-" + Wide + "',3)");
        using (var tx = db.BeginTransaction())
        using (var alter = new SqlCeCommand("", db, tx))
        {
            alter.Parameters.AddWithValue("@n", System.Data.SqlTypes.SqlDecimal.Parse(Adjacent));
            Execute(alter, "UPDATE Amounts SET V=@n WHERE Id=1");
            Check(alter, "SELECT COUNT(*) FROM Amounts WHERE V=@n", 2);
            tx.Rollback();
        }
        q.CommandText = "SELECT Id,V,Marker FROM Amounts";
        using (var cursor = q.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable))
        {
            if (!cursor.Read()) throw new Exception("Missing amount.");
            cursor.SetInt32(2, 8);
            cursor.Update();
            var rec = cursor.CreateRecord();
            rec.SetInt32(0, 4);
            rec.SetSqlDecimal(1, System.Data.SqlTypes.SqlDecimal.Parse(Wide));
            if (rec.GetSqlDecimal(1).ToString() != Wide) throw new Exception("Lost record digits.");
            cursor.Insert(rec);
        }
        Execute(q, "DELETE FROM Amounts WHERE Id=4");
    }

    static void CheckNumbers(SqlCeCommand q, string sql, params string[] expected)
    {
        q.CommandText = sql;
        using (var reader = q.ExecuteReader())
        {
            int seen = 0;
            while (reader.Read())
            {
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    var number = reader.GetSqlDecimal(i);
                    if (reader.GetFieldType(i) != typeof(decimal) || number.ToString() != expected[seen++])
                        throw new Exception(sql + " returned " + number);
                    if (number.Scale > 28)
                    {
                        try { reader.GetValue(i); throw new Exception("Expected CLR decimal overflow."); }
                        catch (OverflowException) { }
                    }
                }
            }
            if (seen != expected.Length) throw new Exception("Row count for " + sql);
        }
    }

    static void CheckWide(SqlCeCommand q)
    {
        Check(q, "SELECT COUNT(*) FROM Amounts WHERE V=" + Wide, 1);
        Check(q, "SELECT Marker FROM Amounts WHERE Id=1", 8);
        Check(q, "SELECT CONVERT(nvarchar(60), V) FROM Amounts WHERE Id=2", Adjacent);
        CheckNumbers(q, "SELECT V FROM Amounts ORDER BY V", "-" + Wide, Wide, Adjacent);
        CheckNumbers(q, "SELECT SUM(V),MIN(V),MAX(V) FROM Amounts", Adjacent, "-" + Wide, Adjacent);
        CheckNumbers(q, "SELECT ABS(V), SIGN(V), FLOOR(V), CEILING(V) FROM Amounts WHERE Id=3",
            Wide, "-1.000000000000000000000000000000", "-12345679", "-12345678");
        CheckNumbers(q, "SELECT ROUND(V,25),ROUND(V,25,1) FROM Amounts WHERE Id=1",
            "12345678.123456789012345678901234600000", "12345678.123456789012345678901234500000");
        Check(q, "SELECT CAST(V AS money) FROM Amounts WHERE Id=1", 12345678.1235m);
        Check(q, "SELECT CAST(V AS bigint) FROM Amounts WHERE Id=3", -12345678L);
        Reject(q, "INSERT INTO Amounts VALUES(5,999999999,0)", 25901, -2147217900);
        CheckNumbers(q, "SELECT AVG(V) FROM Amounts WHERE Id=1", "12345678.1234567890123456789");
        CheckNumbers(q, "SELECT V+CAST(2 AS bigint),V*CAST(2 AS bigint),V*CAST(2 AS money),V+CAST(1 AS bit) FROM Amounts WHERE Id=1",
            "12345680.123456789012345678901234567890", "24691356.2469135780246913578024691358",
            "24691356.24691357802469", "12345679.123456789012345678901234567890");
        q.CommandText = "SELECT V+CAST(2 AS bigint),V*CAST(2 AS bigint),V*CAST(2 AS money) FROM Amounts WHERE Id=1";
        using (var reader = q.ExecuteReader())
        {
            var schema = reader.GetSchemaTable();
            int[] scales = { 18, 9, 14 };
            for (int i = 0; i < scales.Length; i++)
                if (Convert.ToInt32(schema.Rows[i]["NumericScale"]) != scales[i] ||
                    Convert.ToInt32(schema.Rows[i]["NumericPrecision"]) != 38)
                    throw new Exception("Mixed arithmetic metadata at " + i);
        }
        CheckNumbers(q, "SELECT CAST(1.23 AS numeric(12,2))/2,CAST(1.23 AS numeric(12,2))+CAST(0.125 AS money) FROM Amounts WHERE Id=1",
            "0.615000000000000", "1.3550");
        CheckNumbers(q, "SELECT V*'2',V/2.00,3/V,V*V,V*CAST(1 AS numeric(38,0)) FROM Amounts WHERE Id=1",
            "24691356.2469135780246913578024691358", "6172839.0617283945061728394506172839",
            "0.000000", "152415768327999.543362294306050908306", "12345678.123457");
        CheckNumbers(q, "SELECT CAST(123456789012345678901234567890.9876 AS numeric(38,4))*2.00," +
            "CAST(123456789012345678901234567890.9876 AS numeric(38,4))/3 FROM Amounts WHERE Id=1",
            "246913578024691357802469135781.975200", "41152263004115226300411522630.329200");
        CheckNumbers(q, "SELECT CAST(CAST(V AS varbinary(19)) AS numeric(38,30))," +
            "CAST(CAST(V AS varbinary(19)) AS numeric(8,2)) FROM Amounts WHERE Id=1",
            "382626.161392546156211415358711466706", "382626.16");
        CheckNumbers(q, "SELECT CAST(CAST(1.23 AS real) AS numeric(38,30)), " +
            "CAST(CAST(1.1 AS float) AS numeric(38,30)) FROM Amounts WHERE Id=1",
            "1.230000019073486300000000000000", "1.100000000000000100000000000000");
        Check(q, "SELECT CAST(CAST(1.25 AS numeric(38,30)) AS datetime) FROM Amounts WHERE Id=1",
            new DateTime(1900, 1, 2, 6, 0, 0));
        Check(q, "SELECT CAST(V AS bit) FROM Amounts WHERE Id=1", true);
        Check(q, "SELECT CAST(V AS int) FROM Amounts WHERE Id=3", -12345678);
        CheckNumbers(q, "SELECT V+1,V-1,V*2,V/2 FROM Amounts WHERE Id=1",
            "12345679.1234567890123456789012345679", "12345677.1234567890123456789012345679",
            "24691356.2469135780246913578", "6172839.061728394506172839450617283945");
    }

    static void CheckNullability(SqlCeCommand q, string column, bool nullable)
    {
        Check(q, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='NullRules' AND COLUMN_NAME='" +
            column + "'", nullable ? "YES" : "NO");
    }

    public static void ChangeNullability(SqlCeConnection db, SqlCeCommand q)
    {
        Execute(q, "CREATE TABLE NullRules (Id int PRIMARY KEY, Label nvarchar(10) NOT NULL, " +
            "Amount numeric(10,2) NOT NULL, Payload binary(8) NOT NULL, OptionalValue int NULL)");
        Execute(q, "INSERT INTO NullRules VALUES (1, 'ok', 12.34, 0x1234, 5)");
        foreach (var declaration in new[] { "Id int", "Label nvarchar(10)", "Amount numeric(10,2)", "Payload binary(8)", "OptionalValue int" })
        {
            Execute(q, "ALTER TABLE NullRules ALTER COLUMN " + declaration);
            string column = declaration.Split(' ')[0];
            CheckNullability(q, column, column == "OptionalValue");
        }
        Reject(q, "ALTER TABLE NullRules ALTER COLUMN Id int NULL", 25584);
        using (var tx = db.BeginTransaction())
        using (var alter = new SqlCeCommand("", db, tx))
        {
            Execute(alter, "ALTER TABLE NullRules ALTER COLUMN Label nvarchar(10) NULL");
            Execute(alter, "ALTER TABLE NullRules ALTER COLUMN OptionalValue int NOT NULL");
            Execute(alter, "ALTER TABLE NullRules ALTER COLUMN Amount numeric(10,3)");
            CheckNullability(alter, "Label", true);
            CheckNullability(alter, "OptionalValue", false);
            CheckNullability(alter, "Amount", true);
            tx.Rollback();
        }
        CheckNullability(q, "Label", false);
        CheckNullability(q, "OptionalValue", true);
        CheckNullability(q, "Amount", false);
        Execute(q, "ALTER TABLE NullRules ALTER COLUMN Label nvarchar(12)");
        Execute(q, "ALTER TABLE NullRules ALTER COLUMN Amount numeric(11,2)");
        Execute(q, "ALTER TABLE NullRules ALTER COLUMN Payload binary(9)");
        Execute(q, "ALTER TABLE NullRules ALTER COLUMN OptionalValue int NOT NULL");
    }

    public static void Change(string path)
    {
        using (var db = new SqlCeConnection("Data Source=" + path))
        using (var q = db.CreateCommand())
        {
            db.Open();
            ChangeNullability(db, q);
            WriteWide(db, q);
            Execute(q, "ALTER TABLE Digits ALTER COLUMN V numeric(38,30)");
            Execute(q, "CREATE INDEX IX_Digits ON Digits(V)");
            Execute(q, "ALTER TABLE WideVal ALTER COLUMN A numeric(38,30)");
            Execute(q, "ALTER TABLE WideVal ALTER COLUMN C bigint");
            Execute(q, "ALTER TABLE WideVal ALTER COLUMN B numeric(5,2)");
            Reject(q, "ALTER TABLE Widths ALTER COLUMN T binary(32)", 25947);
            Reject(q, "ALTER TABLE Widths ALTER COLUMN V varbinary(32)", 25947);
            Reject(q, "ALTER TABLE Widths ALTER COLUMN V nvarchar(2)", 25920);
            Reject(q, "ALTER TABLE Widths ALTER COLUMN A binary(1)", 25920);
            CheckBytes(q, "A", "12-34-00-00-00-00");
            Execute(q, "ALTER TABLE Widths ALTER COLUMN A binary(3)");
            Execute(q, "ALTER TABLE Widths ALTER COLUMN B varbinary(2)");
            Execute(q, "ALTER TABLE Widths ALTER COLUMN I varbinary(2)");
            Execute(q, "ALTER TABLE Widths ALTER COLUMN T nvarchar(3)");
            Execute(q, "ALTER TABLE Widths ALTER COLUMN V nchar(3)");
            Execute(q, "ALTER TABLE Widths ALTER COLUMN G varbinary(3)");
            Execute(q, "ALTER TABLE Widths ALTER COLUMN D binary(6)");
            Next(q, "UpperId", -2147483646);
            Next(q, "LowerId", 2147483646);
            Check(q, "SELECT COUNT(*) FROM LowerId", 0);
            Exhausted(q, "UpperId", -2147483646);
            Exhausted(q, "LowerId", 2147483646);
            Exhausted(q, "HugeId", 3);
            Exhausted(q, "TinyId", -1);
            Reject(q, "ALTER TABLE WideStep ALTER COLUMN Id int", 25901);
            Execute(q, "ALTER TABLE NarrowId ALTER COLUMN Id int");
            Execute(q, "ALTER TABLE UpperId ALTER COLUMN Id bigint");
            Execute(q, "ALTER TABLE LowerId ALTER COLUMN Id bigint");
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Id int NULL", 25584);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Code bigint", 25119);
            Reject(q, "ALTER TABLE Child ALTER COLUMN RefId bigint", 25119);
            Reject(q, "ALTER TABLE Child ALTER COLUMN Seq SET DEFAULT 5", 25554);
            Reject(q, "ALTER TABLE Child ALTER COLUMN Seq int NULL", 25075);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Qty bigint", 25954);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Qty SET DEFAULT 9", 25158);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Flag bit NOT NULL", 25005);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Label int", 26306, -2147217900);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN V tinyint", 25901, -2147217900);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN V image", 25947);
            using (var tx = db.BeginTransaction())
            using (var alter = new SqlCeCommand("", db, tx))
            {
                Reject(alter, "ALTER TABLE Entries ALTER COLUMN V nvarchar(3)", 25920);
                Check(alter, "SELECT V FROM Entries WHERE Id=2", "12345");
                Alter(alter);
                tx.Rollback();
            }
            Check(q, "SELECT V FROM Entries WHERE Id=2", "12345");
            Check(q, "SELECT Qty FROM Entries WHERE Id=1", 7);
            Check(q, "SELECT Seq FROM Child WHERE RefId=1", 5);
            using (var tx = db.BeginTransaction())
            using (var alter = new SqlCeCommand("", db, tx))
            {
                Alter(alter);
                tx.Commit(CommitMode.Immediate);
            }
        }
    }

    static void CheckPrecision(SqlCeConnection db, bool indexed)
    {
        using (var q = db.CreateCommand())
        {
            q.CommandText = indexed ? "Digits" : "SELECT Id,V,T,B FROM Digits";
            if (indexed)
            {
                q.CommandType = System.Data.CommandType.TableDirect;
                q.IndexName = "PK_Digits";
            }
            using (var reader = q.ExecuteReader())
            {
                int seen = 0;
                while (reader.Read())
                {
                    int id = reader.GetInt32(0);
                    var number = reader.GetSqlDecimal(1);
                    if (reader.IsDBNull(1) || number.Precision != 38 || number.Scale != 30)
                        throw new Exception("Lost numeric metadata.");
                    if (id == 1 && number.ToString() != "12345678.123456789012345678901234567890")
                        throw new Exception("Lost numeric digits.");
                    try { reader.GetValue(1); throw new Exception("Expected decimal overflow."); }
                    catch (OverflowException) { }
                    try { reader.GetDecimal(1); throw new Exception("Expected decimal overflow."); }
                    catch (OverflowException) { }
                    var text = new char[3];
                    if (reader.GetChars(2, 0, text, 0, 3) != 3 || new string(text) != "abc")
                        throw new Exception("Partial read after decimal overflow.");
                    if (reader.GetChars(2, 1, null, 0, 0) != 3 ||
                        reader.GetChars(2, 2, text, 1, 10) != 1 || text[1] != 'c' ||
                        reader.GetChars(2, 4, text, 0, 2) != 0) throw new Exception("Text bounds.");
                    try { reader.GetChars(2, 0, text, 1, 3); throw new Exception("Small text buffer."); }
                    catch (ArgumentOutOfRangeException) { }
                    if (id == 3)
                    {
                        try { reader.GetBytes(3, 0, null, 0, 0); throw new Exception("Missing binary null."); }
                        catch (System.Data.SqlTypes.SqlNullValueException) { }
                    }
                    else
                    {
                        var bytes = new byte[3];
                        if (reader.GetBytes(3, 2, null, 0, 0) != 4 ||
                            reader.GetBytes(3, 2, bytes, 1, 8) != 2 || bytes[1] != 3 || bytes[2] != 4 ||
                            reader.GetBytes(3, 5, bytes, 0, 2) != 0) throw new Exception("Binary bounds.");
                    }
                    seen++;
                }
                if (seen != 3) throw new Exception("Missing high precision rows.");
            }
        }
    }

    public static void Verify(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid altered file.");
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            CheckNullability(q, "Id", false);
            CheckNullability(q, "Label", true);
            CheckNullability(q, "Amount", true);
            CheckNullability(q, "Payload", true);
            CheckNullability(q, "OptionalValue", false);
            Check(q, "SELECT Amount FROM NullRules WHERE Id=1", 12.34m);
            Next(q, "Reseeded", 28);
            Check(q, "SELECT Id FROM Reseeded WHERE V=3", 7);
            Check(q, "SELECT Id FROM Reseeded WHERE V=4", 31);
            CheckWide(q);
            CheckPrecision(db, false);
            CheckPrecision(db, true);
            CheckBytes(q, "A", "12-34-00");
            CheckBytes(q, "B", "12-00");
            CheckBytes(q, "I", "56-78");
            CheckBytes(q, "G", "DD-EE-FF");
            CheckBytes(q, "D", "06-01-00-01-D2-04");
            Check(q, "SELECT T FROM Widths", "ab ");
            Check(q, "SELECT V FROM Widths", "abc");
            Reject(q, "ALTER TABLE Widths ALTER COLUMN I varbinary(1)", 25920);
            CheckBytes(q, "I", "56-78");
            Next(q, "NarrowId", 2147483650L);
            Exhausted(q, "NarrowId", -2147483646);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Body nvarchar(20)", 25594);
            Check(q, "SELECT V FROM Entries WHERE Code=8", 12345);
            Check(q, "SELECT Body FROM Entries WHERE Code=9", "Test");
            Execute(q, "INSERT INTO Entries(Id,V,Code,Label,Body) VALUES(3,10,7,'longer than ten','after')");
            Check(q, "SELECT Label FROM Entries WHERE Id=3", "longer than ten");
            Check(q, "SELECT Body FROM Entries WHERE Id=3", "after");
            Check(q, "SELECT Qty FROM Entries WHERE Id=3", 19L);
            Execute(q, "INSERT INTO Child(RefId) VALUES(3)");
            Check(q, "SELECT Seq FROM Child WHERE RefId=3", 7L);
            Execute(q, "ALTER TABLE Entries DROP COLUMN V");
            Check(q, "SELECT Flag FROM Entries WHERE Id=2", 1);
            Check(q, "SELECT Code FROM Entries WHERE Id=1", 9);
            Check(q, "SELECT Qty FROM Entries WHERE Id=3", 19L);
            Execute(q, "ALTER TABLE Entries DROP COLUMN Body");
            Check(q, "SELECT Label FROM Entries WHERE Id=3", "longer than ten");
        }
        using (var engine = new SqlCeEngine(cs)) engine.Compact(null);
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Execute(q, "DROP INDEX Digits.IX_Digits");
            Execute(q, "ALTER TABLE Digits ALTER COLUMN V nvarchar(50)");
            Check(q, "SELECT V FROM Digits WHERE Id=1", "12345678.123456789012345678901234567890");
            Check(q, "SELECT V FROM Digits WHERE Id=2", "-.000000000000000000000000000001");
            Check(q, "SELECT V FROM Digits WHERE Id=3", ".000000000000000000000000000000");
            Execute(q, "ALTER TABLE WideVal ALTER COLUMN A numeric(5,2)");
            Reject(q, "ALTER TABLE WideVal ALTER COLUMN A numeric(4,2)", 25901, -2147217900);
            Check(q, "SELECT A FROM WideVal WHERE Id=1", -123.46m);
            Check(q, "SELECT A FROM WideVal WHERE Id=2", 123.46m);
            Check(q, "SELECT A FROM WideVal WHERE Id=3", DBNull.Value);
            Check(q, "SELECT B FROM WideVal WHERE Id=1", 123.45m);
            Check(q, "SELECT B FROM WideVal WHERE Id=2", -123.45m);
            Check(q, "SELECT C FROM WideVal WHERE Id=1", 2L);
            Next(q, "NarrowId", -2147483646);
            Exhausted(q, "NarrowId", -2147483646);
            Execute(q, "ALTER TABLE NarrowId ALTER COLUMN Id bigint");
            foreach (string table in new[] { "UpperId", "LowerId", "NarrowId" })
            {
                Execute(q, "INSERT INTO " + table + "(V) VALUES(2)");
                Check(q, "SELECT Id FROM " + table + " WHERE V=2", table == "LowerId" ? -2147483650L : 2147483650L);
            }
            Exhausted(q, "HugeId", 3);
            Exhausted(q, "TinyId", -1);
        }
    }
}
