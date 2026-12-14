using System;
using System.Data;
using System.Data.SqlServerCe;

// Compiled against both providers and exercised in both file directions.
public static class AlterConstraintTests
{
    static void Execute(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    static void Count(SqlCeCommand q, string table, string filter, int expected)
    {
        q.CommandText = "SELECT COUNT(*) FROM " + table + " WHERE " + filter;
        if (!Equals(expected, q.ExecuteScalar())) throw new Exception(q.CommandText);
    }

    static void Reject(SqlCeCommand q, string sql, int code, int hresult)
    {
        try { Execute(q, sql); }
        catch (SqlCeException error)
        {
            if (error.NativeError == code && error.HResult == hresult) return;
            throw new Exception(sql + " returned " + error.NativeError + " / " + error.HResult, error);
        }
        throw new Exception("Accepted " + sql);
    }

    static void AddDefaults(SqlCeCommand q)
    {
        const string add = "ALTER TABLE DefaultsTest ADD ";
        Execute(q, "CREATE TABLE DefaultsTest (Id int PRIMARY KEY, Qty int, Label nvarchar(10), Stamp rowversion, " +
            "CONSTRAINT DF_Qty DEFAULT (-7) FOR Qty, CONSTRAINT DF_Label DEFAULT (N'hi') FOR Label)");
        Execute(q, "INSERT INTO DefaultsTest(Id) VALUES(1)");
        Reject(q, add + "DEFAULT 5 FOR Missing", 0, -2147217903);
        Reject(q, add + "DEFAULT 6 FOR Stamp", 25625, -2147467259);
        Reject(q, "ALTER TABLE DefaultsTest ALTER COLUMN Stamp SET DEFAULT 6", 25625, -2147467259);
        Reject(q, add + "DEFAULT 8 FOR Qty", 25158, -2147467259);
        Reject(q, add + "Flag int NOT NULL, DEFAULT 4 FOR Flag", 25582, -2147467259);
        Execute(q, add + "Flag int, CONSTRAINT DF_Flag DEFAULT 4 FOR Flag");
        Reject(q, add + "CONSTRAINT DF_Flag DEFAULT 2 FOR Id", 0, -2147217767);
        Count(q, "DefaultsTest", "Id=1 AND Qty=-7 AND Label='hi' AND Flag IS NULL", 1);
        Execute(q, add + "Extra int CONSTRAINT InlineName DEFAULT 9");
        Reject(q, "ALTER TABLE DefaultsTest DROP CONSTRAINT InlineName", 25060, -2147217781);
        Execute(q, "ALTER TABLE DefaultsTest ALTER COLUMN Extra DROP DEFAULT");
        Execute(q, add + "DEFAULT 11 FOR Extra");
        Count(q, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "TABLE_NAME='DefaultsTest'", 1);
    }

    static void ChangeDefaults(SqlCeConnection db, SqlCeCommand q)
    {
        const string drop = "ALTER TABLE DefaultsTest DROP CONSTRAINT ";
        using (var tx = db.BeginTransaction())
        using (var alter = new SqlCeCommand("", db, tx))
        {
            Execute(alter, drop + "DF_Qty");
            Execute(alter, "INSERT INTO DefaultsTest(Id) VALUES(2)");
            Count(alter, "DefaultsTest", "Id=2 AND Qty IS NULL AND Flag=4 AND Extra=11", 1);
            tx.Rollback();
        }
        Execute(q, "INSERT INTO DefaultsTest(Id) VALUES(2)");
        Count(q, "DefaultsTest", "Id=2 AND Qty=-7 AND Label='hi' AND Flag=4 AND Extra=11", 1);
        Execute(q, drop + "DF_Qty");
        Execute(q, drop + "DF_Label");
        Execute(q, drop + "DF_Flag");
        Reject(q, drop + "DF_Qty", 25060, -2147217781);
        Execute(q, "ALTER TABLE DefaultsTest ADD CONSTRAINT DF_Qty DEFAULT 17 FOR Qty");
        Execute(q, "INSERT INTO DefaultsTest(Id) VALUES(3)");
        CheckDefaults(q);
    }

    static void CheckDefaults(SqlCeCommand q)
    {
        Count(q, "DefaultsTest", "Id=2 AND Qty=-7 AND Label='hi' AND Flag=4 AND Extra=11", 1);
        Count(q, "DefaultsTest", "Id=3 AND Qty=17 AND Label IS NULL AND Flag IS NULL AND Extra=11", 1);
        Count(q, "INFORMATION_SCHEMA.COLUMNS", "TABLE_NAME='DefaultsTest' AND COLUMN_NAME='Qty' AND COLUMN_DEFAULT='17'", 1);
    }

    static void Keys(SqlCeCommand q)
    {
        Execute(q, "ALTER TABLE Parents ADD CONSTRAINT PK_Parents PRIMARY KEY(Id), CONSTRAINT UX_Pair UNIQUE(Grp, Seq)");
        Execute(q, "ALTER TABLE Children ADD CONSTRAINT FK_Ref FOREIGN KEY(RefId) REFERENCES Parents(Id) ON DELETE CASCADE");
    }

    static void Catalog(SqlCeCommand q, int parents, int children)
    {
        Count(q, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "TABLE_NAME='Parents'", parents);
        Count(q, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "TABLE_NAME='Children'", children);
        Count(q, "INFORMATION_SCHEMA.INDEXES", "TABLE_NAME='Parents' AND INDEX_NAME='PK_Parents'", parents == 0 ? 0 : 1);
        Count(q, "INFORMATION_SCHEMA.INDEXES", "TABLE_NAME='Parents' AND INDEX_NAME='UX_Pair'", parents == 0 ? 0 : 2);
    }

    static void LastIdentity(SqlCeCommand q, decimal expected)
    {
        q.CommandText = "SELECT @@IDENTITY";
        if (!Equals(expected, q.ExecuteScalar())) throw new Exception("Expected identity " + expected);
    }

    static void AddGeneratedKeys(SqlCeConnection db, SqlCeCommand q)
    {
        const int failure = -2147467259;
        Reject(q, "CREATE TABLE BadSequence (Id int IDENTITY DEFAULT 7)", 25554, failure);
        Reject(q, "CREATE TABLE BadSequence (Id int IDENTITY, Other bigint IDENTITY)", 25550, failure);
        Execute(q, "CREATE TABLE SourceRows (N int, Label nvarchar(20))");
        const string add = "ALTER TABLE SourceRows ADD ";
        Reject(q, add + "Id int PRIMARY KEY", 25582, failure);
        Reject(q, add + "Id int NOT NULL", 25582, failure);
        Reject(q, add + "Id int NULL PRIMARY KEY", 25072, failure);
        Execute(q, "INSERT INTO SourceRows VALUES(7,'first')");
        Execute(q, "INSERT INTO SourceRows VALUES(3,'second')");
        Execute(q, "INSERT INTO SourceRows VALUES(6,NULL)");
        Execute(q, "CREATE INDEX IX_Source ON SourceRows(N)");
        Reject(q, add + "Id int PRIMARY KEY", 25022, failure);
        Reject(q, add + "Id int UNIQUE", 25016, failure);
        Reject(q, add + "Id int DEFAULT 3 PRIMARY KEY", 25016, failure);
        Reject(q, add + "Id int NOT NULL DEFAULT NULL", 25005, failure);
        Reject(q, add + "Id smallint IDENTITY", 25551, failure);
        Reject(q, add + "Id int IDENTITY DEFAULT 7", 25554, failure);
        Reject(q, add + "Id int IDENTITY, Other bigint IDENTITY", 25550, failure);
        Reject(q, add + "Id int IDENTITY(2147483647,1)", 25081, failure);
        LastIdentity(q, 2147483647m);
        using (var tx = db.BeginTransaction())
        using (var change = new SqlCeCommand("", db, tx))
        {
            Execute(change, add + "Id bigint IDENTITY(100,-3) PRIMARY KEY");
            Count(change, "SourceRows", "N=6 AND Id=94", 1);
            LastIdentity(change, 94m);
            tx.Rollback();
        }
        Count(q, "INFORMATION_SCHEMA.COLUMNS", "TABLE_NAME='SourceRows' AND COLUMN_NAME='Id'", 0);
        Execute(q, add + "Id int IDENTITY(5,3) PRIMARY KEY");
        LastIdentity(q, 11m);
        Reject(q, add + "Other int IDENTITY", 25550, failure);
        Execute(q, "CREATE TABLE ReverseRows (N int)");
        Execute(q, "INSERT INTO ReverseRows VALUES(3)");
        Execute(q, "INSERT INTO ReverseRows VALUES(1)");
        Execute(q, "ALTER TABLE ReverseRows ADD Id bigint IDENTITY(100,-3) UNIQUE, Flag int NOT NULL DEFAULT 7");
        LastIdentity(q, 97m);
        Execute(q, "CREATE TABLE NoRows (N int)");
        Execute(q, "ALTER TABLE NoRows ADD Id int IDENTITY(42,1) PRIMARY KEY");
        LastIdentity(q, 97m);
        Execute(q, "CREATE TABLE SingleRow (N int)");
        Execute(q, "INSERT INTO SingleRow VALUES(1)");
        Execute(q, "ALTER TABLE SingleRow ADD Id int DEFAULT 3 PRIMARY KEY");
        CheckGeneratedKeys(q);
    }

    static void CheckGeneratedKeys(SqlCeCommand q)
    {
        Count(q, "SourceRows", "N=7 AND Id=5 AND Label='first'", 1);
        Count(q, "SourceRows", "N=3 AND Id=8 AND Label='second'", 1);
        Count(q, "SourceRows", "N=6 AND Id=11 AND Label IS NULL", 1);
        Count(q, "ReverseRows", "N=3 AND Id=100 AND Flag=7", 1);
        Count(q, "ReverseRows", "N=1 AND Id=97 AND Flag=7", 1);
        Count(q, "SingleRow", "N=1 AND Id=3", 1);
    }

    static void CheckReferenceTypes(SqlCeConnection db)
    {
        using (var tx = db.BeginTransaction())
        using (var q = new SqlCeCommand("", db, tx))
        {
            string[] parents = { "nvarchar(10)", "nvarchar(5)", "nchar(10)", "binary(8)", "varbinary(4)",
                "numeric(10,3)", "numeric(10,3)", "int", "nchar(5)" };
            string[] invalid = { "nvarchar(5)", "nvarchar(10)", "nchar(5)", "binary(4)", "varbinary(8)",
                "numeric(10,2)", "numeric(9,3)", "smallint", "nvarchar(5)" };
            for (int i = 0; i < parents.Length; i++)
            {
                string parent = "TypeParent" + i, child = "TypeChild" + i;
                string fk = "CONSTRAINT FK_Type" + i + " FOREIGN KEY(RefId) REFERENCES " + parent + "(Id)";
                Execute(q, "CREATE TABLE " + parent + " (Id " + parents[i] + " PRIMARY KEY)");
                string create = "CREATE TABLE " + child + " (RefId ";
                Reject(q, create + invalid[i] + ", " + fk + ")", 25084, -2147467259);
                Execute(q, create + invalid[i] + ")");
                Reject(q, "ALTER TABLE " + child + " ADD " + fk, 25084, -2147467259);
                Count(q, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "TABLE_NAME='" + child + "'", 0);
                Execute(q, "DROP TABLE " + child);
                string valid = create + parents[i].Replace("numeric", "decimal");
                if (i % 2 == 0) Execute(q, valid + ", " + fk + ")");
                else
                {
                    Execute(q, valid + ")");
                    Execute(q, "ALTER TABLE " + child + " ADD " + fk);
                }
                Count(q, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "TABLE_NAME='" + child + "'", 1);
            }
            tx.Rollback();
        }
    }

    static void CheckCycle(SqlCeConnection db, SqlCeCommand q)
    {
        Count(q, "FirstNode", "Id=1 AND RefId=3", 1);
        Count(q, "SecondNode", "Id=2 AND RefId=1", 1);
        Count(q, "ThirdNode", "Id=3 AND RefId=2", 1);
        Reject(q, "DELETE FROM FirstNode WHERE Id=1", 25025, -2147217873);
        Reject(q, "DELETE FROM SecondNode WHERE Id=2", 25025, -2147217873);
        using (var tx = db.BeginTransaction())
        using (var change = new SqlCeCommand("", db, tx))
        {
            Execute(change, "UPDATE ThirdNode SET Id=9 WHERE Id=3");
            Count(change, "FirstNode", "Id=1 AND RefId=9", 1);
            tx.Rollback();
        }
        Count(q, "FirstNode", "Id=1 AND RefId=3", 1);
        Count(q, "LeftSide", "Id=1 AND RefId=2 AND Grp=7", 1);
        Count(q, "RightSide", "Id=2 AND RefId=1 AND Grp=7", 1);
        Count(q, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "CONSTRAINT_NAME='FK_Left'", 1);
        Count(q, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "CONSTRAINT_NAME='FK_Right'", 1);
        Reject(q, "DELETE FROM LeftSide WHERE Id=1", 25025, -2147217873);
        Reject(q, "DELETE FROM RightSide WHERE Id=2", 25025, -2147217873);
        Reject(q, "INSERT INTO LeftSide VALUES(5,2,8)", 25026, -2147217873);
        Reject(q, "INSERT INTO RightSide VALUES(5,1,8)", 25026, -2147217873);
    }

    public static void Compact(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
        {
            engine.Compact(null);
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Cycle verification failed.");
        }
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            CheckCycle(db, q);
        }
    }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            CheckReferenceTypes(db);
            AddGeneratedKeys(db, q);
            AddDefaults(q);
            Execute(q, "CREATE TABLE Parents (Id int NOT NULL, Grp int NOT NULL, Seq int)");
            Execute(q, "CREATE TABLE Children (RefId int)");
            Execute(q, "INSERT INTO Parents VALUES(1,7,10)");
            Execute(q, "INSERT INTO Parents VALUES(2,7,20)");
            Execute(q, "INSERT INTO Children VALUES(3)");
            Reject(q, "ALTER TABLE Parents ADD PRIMARY KEY(Seq)", 25072, -2147467259);
            Reject(q, "ALTER TABLE Parents ADD CONSTRAINT BadKey UNIQUE(Grp)", 25016, -2147467259);
            Reject(q, "ALTER TABLE Children ADD CONSTRAINT BadRef FOREIGN KEY(RefId) REFERENCES Parents(Id)", 28599, -2147467259);
            Catalog(q, 0, 0);
            using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
            using (var alter = new SqlCeCommand("", db, tx))
            {
                Execute(alter, "ALTER TABLE Parents ADD CONSTRAINT PK_Parents PRIMARY KEY(Id)");
                Reject(alter, "ALTER TABLE Children ADD CONSTRAINT BadRef FOREIGN KEY(RefId) REFERENCES Parents(Id)", 25026, -2147217873);
                Count(alter, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "TABLE_NAME='Parents'", 1);
                Count(alter, "INFORMATION_SCHEMA.TABLE_CONSTRAINTS", "TABLE_NAME='Children'", 0);
                tx.Rollback();
            }
            Execute(q, "UPDATE Children SET RefId=1");
            using (var tx = db.BeginTransaction())
            using (var alter = new SqlCeCommand("", db, tx))
            {
                Keys(alter);
                Catalog(alter, 2, 1);
                tx.Rollback();
            }
            Catalog(q, 0, 0);
            Keys(q);
            Reject(q, "ALTER TABLE Parents ADD CONSTRAINT PK_2 PRIMARY KEY(Grp)", 25085, -2147217767);
            Reject(q, "ALTER TABLE Parents ADD CONSTRAINT UX_Pair UNIQUE(Id)", 0, -2147217767);
            Execute(q, "CREATE INDEX IX_Seq ON Parents(Seq)");
            Execute(q, "CREATE TABLE LeftSide (Id int NOT NULL, RefId int, Grp int NOT NULL, PRIMARY KEY(Grp,Id))");
            Execute(q, "CREATE TABLE RightSide (Id int NOT NULL, RefId int, Grp int NOT NULL, PRIMARY KEY(Grp,Id), " +
                "CONSTRAINT FK_Right FOREIGN KEY(Grp,RefId) REFERENCES LeftSide(Grp,Id))");
            Execute(q, "INSERT INTO LeftSide VALUES(1,2,7)");
            Execute(q, "INSERT INTO RightSide VALUES(2,1,7)");
            Execute(q, "ALTER TABLE LeftSide ADD CONSTRAINT FK_Left FOREIGN KEY(Grp,RefId) REFERENCES RightSide(Grp,Id)");
            Execute(q, "CREATE TABLE FirstNode (Id int PRIMARY KEY, RefId int)");
            Execute(q, "CREATE TABLE SecondNode (Id int PRIMARY KEY, RefId int, " +
                "CONSTRAINT FK_Second FOREIGN KEY(RefId) REFERENCES FirstNode(Id))");
            Execute(q, "CREATE TABLE ThirdNode (Id int PRIMARY KEY, RefId int, " +
                "CONSTRAINT FK_Third FOREIGN KEY(RefId) REFERENCES SecondNode(Id))");
            Execute(q, "INSERT INTO FirstNode VALUES(1,3)");
            Execute(q, "INSERT INTO SecondNode VALUES(2,1)");
            Execute(q, "INSERT INTO ThirdNode VALUES(3,2)");
            Execute(q, "ALTER TABLE FirstNode ADD CONSTRAINT FK_First FOREIGN KEY(RefId) REFERENCES ThirdNode(Id) ON UPDATE CASCADE");
            CheckCycle(db, q);
        }
    }

    public static void Change(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Key verification failed.");
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            CheckCycle(db, q);
            CheckGeneratedKeys(q);
            ChangeDefaults(db, q);
            Execute(q, "INSERT INTO SourceRows(N) VALUES(8)");
            LastIdentity(q, 14m);
            Execute(q, "INSERT INTO ReverseRows(N) VALUES(9)");
            LastIdentity(q, 94m);
            Execute(q, "INSERT INTO NoRows(N) VALUES(1)");
            LastIdentity(q, 42m);
            Catalog(q, 2, 1);
            Reject(q, "INSERT INTO Parents VALUES(1,9,10)", 25016, -2147217873);
            Reject(q, "INSERT INTO Parents VALUES(3,7,20)", 25016, -2147217873);
            Reject(q, "INSERT INTO Children VALUES(3)", 25026, -2147217873);
            Reject(q, "ALTER TABLE Parents DROP CONSTRAINT PK_Parents", 25077, -2147467259);
            Reject(q, "ALTER TABLE Parents DROP CONSTRAINT IX_Seq", 25060, -2147217781);
            using (var tx = db.BeginTransaction())
            using (var alter = new SqlCeCommand("", db, tx))
            {
                Execute(alter, "DELETE FROM Parents WHERE Id=1");
                Count(alter, "Children", "RefId=1", 0);
                Execute(alter, "ALTER TABLE Children DROP CONSTRAINT FK_Ref");
                Execute(alter, "ALTER TABLE Parents DROP CONSTRAINT PK_Parents");
                Execute(alter, "ALTER TABLE Parents DROP CONSTRAINT UX_Pair");
                Catalog(alter, 0, 0);
                tx.Rollback();
            }
            Catalog(q, 2, 1);
            Count(q, "Children", "RefId=1", 1);
            Execute(q, "ALTER TABLE Children DROP CONSTRAINT FK_Ref");
            Execute(q, "ALTER TABLE Parents DROP CONSTRAINT PK_Parents");
            Execute(q, "ALTER TABLE Parents DROP CONSTRAINT UX_Pair");
            Execute(q, "INSERT INTO Parents VALUES(1,7,10)");
            Execute(q, "INSERT INTO Children VALUES(3)");
        }
    }

    public static void Verify(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Post-drop verification failed.");
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            CheckCycle(db, q);
            CheckGeneratedKeys(q);
            CheckDefaults(q);
            Count(q, "SourceRows", "N=8 AND Id=14", 1);
            Count(q, "ReverseRows", "N=9 AND Id=94 AND Flag=7", 1);
            Count(q, "NoRows", "N=1 AND Id=42", 1);
            Catalog(q, 0, 0);
            Count(q, "Parents", "Id=1", 2);
            Count(q, "Children", "RefId=3", 1);
            Count(q, "INFORMATION_SCHEMA.INDEXES", "TABLE_NAME='Parents' AND INDEX_NAME='IX_Seq'", 1);
        }
    }
}
