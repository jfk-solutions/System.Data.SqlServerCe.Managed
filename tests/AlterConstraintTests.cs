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

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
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
            Catalog(q, 0, 0);
            Count(q, "Parents", "Id=1", 2);
            Count(q, "Children", "RefId=3", 1);
            Count(q, "INFORMATION_SCHEMA.INDEXES", "TABLE_NAME='Parents' AND INDEX_NAME='IX_Seq'", 1);
        }
    }
}
