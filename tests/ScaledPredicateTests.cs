using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

public static class ScaledPredicateTests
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
                foreach (string layout in new[] { "Heap", "PrimaryKey", "Secondary" })
                {
                    bool indexed = layout != "Heap";
                    Execute(db, "CREATE TABLE T (K numeric(8,2) NOT NULL" +
                        (layout == "PrimaryKey" ? " PRIMARY KEY" : "") + ", Marker int)");
                    if (layout == "Secondary") Execute(db, "CREATE INDEX IX ON T(K)");
                    Populate(db);
                    Check(db, SqlDbType.Decimal, 1.004m, indexed ? 10.04m : (decimal?)null);
                    Check(db, SqlDbType.Decimal, -1.004m, indexed ? -10.04m : (decimal?)null);
                    Check(db, SqlDbType.Decimal, 1.000m, indexed ? 10m : 1m);
                    Check(db, SqlDbType.Decimal, 1.00m, 1m);
                    Check(db, SqlDbType.Money, 1m, indexed ? 100m : 1m);
                    Check(db, SqlDbType.Int, 1m, indexed ? 0.01m : 1m);
                    Check(db, SqlDbType.Float, 1.004m, null);
                    Check(db, SqlDbType.Real, 1.004m, null);
                    Check(db, null, 1.004m, 1m);
                    Predicate(db, "K<>@p", 1.004m, 6);
                    Predicate(db, "K<@p", 1.004m, indexed ? 4 : 3);
                    Predicate(db, "K IN (@p)", 1.004m, indexed ? 1 : 0);
                    Predicate(db, "K BETWEEN @p AND 100", 1.004m, indexed ? 2 : 3);
                    Predicate(db, "K NOT IN (@p)", 1.004m, 6);
                    Predicate(db, "K NOT BETWEEN @p AND 100", 1.004m, 3);
                    Predicate(db, "K IN (@p, 1)", 1.004m, indexed ? 2 : 1);
                    Predicate(db, "K<=@p", 1.004m, indexed ? 5 : 3);
                    Predicate(db, "K>@p", 1.004m, indexed ? 1 : 3);
                    Execute(db, "DROP TABLE T");
                }
                Execute(db, "CREATE TABLE T (K numeric(14,6) NOT NULL PRIMARY KEY, Marker int)");
                Populate(db);
                Execute(db, "INSERT INTO T VALUES (0.000001,0)");
                Check(db, SqlDbType.Int, 1m, 0.000001m);
                Check(db, SqlDbType.Money, 1m, 0.01m);
                Check(db, SqlDbType.Decimal, 1m, 1m);
                Execute(db, "DROP TABLE T");
                Execute(db, "CREATE TABLE T (K money NOT NULL PRIMARY KEY, Marker int)");
                Populate(db);
                Check(db, SqlDbType.Decimal, 1.00001m, null);
                Check(db, SqlDbType.Money, 1.00001m, 1m);
                Predicate(db, "K<@p", 1.00001m, 3);
            }
        }
        finally { File.Delete(path); }
    }

    static void Populate(SqlCeConnection db)
    {
        foreach (var key in new[] { "-10.04", "0.01", "1.00", "10.00", "10.04", "100.00" })
            Execute(db, "INSERT INTO T VALUES (" + key + ",0)");
    }

    static void Execute(SqlCeConnection db, string sql)
    {
        using (var c = new SqlCeCommand(sql, db)) c.ExecuteNonQuery();
    }

    static void Predicate(SqlCeConnection db, string where, decimal value, int expected)
    {
        using (var c = new SqlCeCommand("SELECT K FROM T WHERE " + where, db))
        {
            c.Parameters.Add("@p", SqlDbType.Decimal).Value = value;
            int count = 0;
            using (var r = c.ExecuteReader()) while (r.Read()) count++;
            if (count != expected) throw new Exception(where + " returned " + count + " instead of " + expected);
        }
    }

    static void Check(SqlCeConnection db, SqlDbType? type, decimal value, decimal? expected)
    {
        foreach (string action in new[] { "SELECT K FROM", "UPDATE T SET Marker=1", "DELETE FROM" })
        using (var tx = db.BeginTransaction())
        using (var c = new SqlCeCommand(action + (action.StartsWith("UPDATE") ? "" : " T") + " WHERE K=@p", db, tx))
        {
            if (type.HasValue) c.Parameters.Add("@p", type.Value).Value = value;
            else c.Parameters.AddWithValue("@p", value);
            string context = action + " " + type + " " + value;
            if (action.StartsWith("SELECT"))
            {
                for (int i = 0; i < 2; i++)
                    if (!Equals(c.ExecuteScalar(), expected)) throw new Exception("Unexpected key for " + context);
            }
            else
            {
                if (c.ExecuteNonQuery() != (expected.HasValue ? 1 : 0))
                    throw new Exception("Unexpected affected rows for " + context);
                c.Parameters.Clear();
                c.CommandText = "SELECT K, Marker FROM T";
                bool found = false;
                using (var r = c.ExecuteReader())
                {
                    while (r.Read())
                    {
                        bool match = r.GetDecimal(0) == expected;
                        if (match) found = true;
                        if (r.GetInt32(1) != (match && action.StartsWith("UPDATE") ? 1 : 0))
                            throw new Exception("Unexpected updated key for " + context);
                    }
                }
                if (found != (expected.HasValue && action.StartsWith("UPDATE")))
                    throw new Exception("Unexpected remaining key for " + context);
            }
            tx.Rollback();
        }
    }
}
