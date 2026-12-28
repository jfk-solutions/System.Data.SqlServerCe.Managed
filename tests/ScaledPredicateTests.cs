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
                Combined(db);
            }
        }
        finally { File.Delete(path); }
    }

    static void Combined(SqlCeConnection db)
    {
        Execute(db, "CREATE TABLE Bounds (Id int NOT NULL,K numeric(8,2) NOT NULL,M int)");
        int id = 0;
        foreach (var key in new[] { "-1", "1", "1.01", "10.04", "100" })
        {
            id++;
            Execute(db, "INSERT INTO Bounds VALUES (" + id + "," + key + ",0)");
        }
        foreach (var index in new[] { "K", "K DESC", "K,Id", "Id,K" })
        {
            Execute(db, "CREATE INDEX IXBounds ON Bounds(" + index + ")");
            bool leading = index != "Id,K";
            Match(db, "K=@p", leading ? "4" : "");
            Match(db, "Id=4 AND K=@p", "4");
            Match(db, "K=@p AND Id=4", "4");
            Match(db, "Id=4 AND (K=@p)", "4");
            Match(db, "K=@p AND (Id=4)", "4");
            Match(db, "Id=3 AND K<@p", "3");
            Match(db, "K<@p AND Id=3", "3");
            Match(db, "Id>0 AND K=@p", leading ? "4" : "");
            Match(db, "K=@p AND M=0", leading ? "4" : "");
            Match(db, "K=@p OR Id=1", "1");
            Match(db, "Id=1 OR K=@p", "1");
            Match(db, "K=@p OR K=-1", leading ? "14" : "1");
            Match(db, "K=@p OR K>50", "5");
            Match(db, "NOT (K=@p)", "12345");
            Match(db, "NOT K=@p", "12345");
            Match(db, "NOT(K<@p)", "345");
            Match(db, "K=@p AND (Id=4 OR Id=5)", leading ? "4" : "");
            Match(db, "(K=@p OR Id=1) AND Id>0", "1");
            Match(db, "Id=@id AND K=@p", "4");
            Match(db, "K=@p AND Id=@id", "4");
            Match(db, "Id IN (4) AND K=@p", "4");
            Match(db, "4=Id AND K=@p", "4");
            Match(db, "(K=@p) OR (K=-1)", leading ? "14" : "1");
            Match(db, "K=@p OR K IN (-1,1)", leading ? "124" : "12");
            Match(db, "K=@p OR K=Id", "");
            Match(db, "Id=4 AND (K=@p OR K=1)", leading ? "4" : "");
            Match(db, "(Id=4 AND K=@p) OR Id=1", "1");
            Execute(db, "DROP INDEX Bounds.IXBounds");
        }
        foreach (bool numericFirst in new[] { true, false })
        {
            Execute(db, "CREATE INDEX IXFirst ON Bounds(" + (numericFirst ? "K" : "Id") + ")");
            Execute(db, "CREATE INDEX IXSecond ON Bounds(" + (numericFirst ? "Id" : "K") + ")");
            Match(db, "K<@p AND Id=3", "");
            Match(db, "Id=3 AND K<@p", "");
            Match(db, "K=@p AND Id>0", "4");
            Match(db, "Id>0 AND K=@p", "4");
            Match(db, "K<@p AND M=0", "123");
            Match(db, "K=@p OR Id=1", "1");
            Execute(db, "DROP INDEX Bounds.IXFirst");
            Execute(db, "DROP INDEX Bounds.IXSecond");
        }
    }

    static void Match(SqlCeConnection db, string predicate, string expected)
    {
        foreach (string action in new[] { "SELECT Id FROM Bounds", "UPDATE Bounds SET M=1", "DELETE FROM Bounds" })
        using (var tx = db.BeginTransaction())
        using (var c = new SqlCeCommand(action + " WHERE " + predicate, db, tx))
        {
            if (predicate.Contains("@id")) c.Parameters.Add("@id", SqlDbType.Int).Value = 4;
            c.Parameters.Add("@p", SqlDbType.Decimal).Value = 1.004m;
            bool delete = action.StartsWith("DELETE");
            if (!action.StartsWith("SELECT"))
            {
                if (c.ExecuteNonQuery() != expected.Length) throw new Exception(action + " count for " + predicate);
                c.Parameters.Clear();
                c.CommandText = delete ? "SELECT Id FROM Bounds" : "SELECT Id FROM Bounds WHERE M=1";
            }
            c.CommandText += " ORDER BY Id";
            string actual = "";
            using (var r = c.ExecuteReader()) while (r.Read()) actual += r.GetInt32(0);
            string wanted = expected;
            if (delete)
            {
                wanted = "12345";
                foreach (char key in expected) wanted = wanted.Replace(key.ToString(), "");
            }
            if (actual != wanted) throw new Exception(action + " " + predicate + " got [" + actual + "] expected [" + wanted + "]");
            tx.Rollback();
        }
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
