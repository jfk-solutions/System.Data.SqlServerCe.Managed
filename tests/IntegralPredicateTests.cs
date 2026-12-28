using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

public static class IntegralPredicateTests
{
    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                Execute(db, "CREATE TABLE T (Id int NOT NULL PRIMARY KEY, V int)");
                Execute(db, "INSERT INTO T VALUES (-1,-1)");
                Execute(db, "INSERT INTO T VALUES (1,1)");
                Execute(db, "INSERT INTO T VALUES (2,2)");
                foreach (var type in new[] { SqlDbType.Decimal, SqlDbType.Money, SqlDbType.Float, SqlDbType.Real })
                {
                    Read(db, type, "Id=@p", 1.4m, "");
                    Read(db, type, "V=@p", 1.6m, "");
                    Read(db, type, "Id IN (@p)", 1.4m, "");
                    Read(db, type, "Id<>@p", 1.4m, "-1,1,2,");
                    Read(db, type, "Id BETWEEN @p AND 2", 1.4m, "2,");
                    Read(db, type, "Id < @p", -1.4m, "");
                    Read(db, type, "Id >= @p", -1.6m, "-1,1,2,");
                    Read(db, type, "Id < @p", 2147483648m, "-1,1,2,");
                    Repeat(db, type, "SELECT V FROM T WHERE Id=@p", DBNull.Value);
                    Repeat(db, type, "SELECT V FROM T WHERE Id>=@p AND Id<3", 2);
                    Change(db, type, "UPDATE T SET V=0 WHERE Id=@p", 1.4m, 0);
                    Change(db, type, "DELETE FROM T WHERE Id=@p", 1.6m, 0);
                }
                Read(db, SqlDbType.BigInt, "Id < @p", 2147483648m, "-1,1,2,");
                Read(db, SqlDbType.Int, "Id=@p", 1.4m, "1,");
                using (var c = new SqlCeCommand("SELECT V FROM T WHERE Id=@p", db))
                {
                    c.Parameters.AddWithValue("@p", 1.4m);
                    if (!Equals(c.ExecuteScalar(), 1)) throw new Exception("Inferred integral binding.");
                }
                Execute(db, "INSERT INTO T VALUES (16777216,16777216)");
                Execute(db, "INSERT INTO T VALUES (16777217,16777217)");
                Read(db, SqlDbType.Real, "Id=@p", 16777216m, "16777216,16777217,");
                Read(db, SqlDbType.Float, "Id=@p", 16777216m, "16777216,");
                Change(db, SqlDbType.Real, "UPDATE T SET V=0 WHERE Id=@p", 16777216m, 2);
                Change(db, SqlDbType.Real, "DELETE FROM T WHERE Id=@p", 16777216m, 2);

                Execute(db, "CREATE TABLE WideKeys (Id bigint NOT NULL PRIMARY KEY)");
                Execute(db, "INSERT INTO WideKeys VALUES (9007199254740992)");
                Execute(db, "INSERT INTO WideKeys VALUES (9007199254740993)");
                Execute(db, "INSERT INTO WideKeys VALUES (9007199254740994)");
                foreach (var type in new[] { SqlDbType.Float, SqlDbType.Decimal, SqlDbType.BigInt })
                {
                    using (var c = new SqlCeCommand("SELECT Id FROM WideKeys WHERE Id=@p ORDER BY Id", db))
                    {
                        c.Parameters.Add("@p", type).Value = 9007199254740992L;
                        using (var r = c.ExecuteReader())
                        {
                            if (!r.Read() || r.GetInt64(0) != 9007199254740992L ||
                                (type == SqlDbType.Float && (!r.Read() || r.GetInt64(0) != 9007199254740993L)) ||
                                r.Read()) throw new Exception("Bigint key comparison with " + type);
                        }
                    }
                    Change(db, type, "DELETE FROM WideKeys WHERE Id=@p", 9007199254740992m,
                        type == SqlDbType.Float ? 2 : 1);
                }

                Execute(db, "CREATE TABLE NarrowKeys (Id tinyint NOT NULL PRIMARY KEY, V smallint)");
                Execute(db, "INSERT INTO NarrowKeys VALUES (255,32767)");
                Change(db, SqlDbType.Int, "DELETE FROM NarrowKeys WHERE Id<@p", 256m, 1);
                Change(db, SqlDbType.Decimal, "DELETE FROM NarrowKeys WHERE Id=@p", 255.1m, 0);
                Change(db, SqlDbType.Int, "UPDATE NarrowKeys SET V=0 WHERE V<@p", 32768m, 1);
                Change(db, SqlDbType.Money, "UPDATE NarrowKeys SET V=0 WHERE V=@p", 32767.2m, 0);
            }
        }
        finally { File.Delete(path); }
    }

    static void Execute(SqlCeConnection db, string sql)
    {
        using (var c = new SqlCeCommand(sql, db)) c.ExecuteNonQuery();
    }

    static void Read(SqlCeConnection db, SqlDbType type, string predicate, decimal value, string expected)
    {
        using (var c = new SqlCeCommand("SELECT Id FROM T WHERE " + predicate + " ORDER BY Id", db))
        {
            c.Parameters.Add("@p", type).Value = value;
            string actual = "";
            using (var r = c.ExecuteReader()) while (r.Read()) actual += r.GetInt32(0) + ",";
            if (actual != expected) throw new Exception(type + " " + predicate + " got " + actual);
        }
    }

    static void Repeat(SqlCeConnection db, SqlDbType type, string sql, object expected)
    {
        using (var c = new SqlCeCommand(sql, db))
        {
            var p = c.Parameters.Add("@p", type);
            if (type == SqlDbType.Decimal) { p.Precision = 8; p.Scale = 2; }
            p.Value = 1m;
            c.Prepare();
            if (!Equals(c.ExecuteScalar(), 1)) throw new Exception("Initial lookup " + sql);
            p.Value = 1.4m;
            if (!Equals(c.ExecuteScalar() ?? DBNull.Value, expected)) throw new Exception(type + " repeated " + sql);
        }
    }

    static void Change(SqlCeConnection db, SqlDbType type, string sql, decimal value, int expected)
    {
        using (var tx = db.BeginTransaction())
        using (var c = new SqlCeCommand(sql, db, tx))
        {
            c.Parameters.Add("@p", type).Value = value;
            int count = c.ExecuteNonQuery();
            if (count != expected) throw new Exception(type + " " + sql + " affected " + count);
            tx.Rollback();
        }
    }
}
