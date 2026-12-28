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
        PopulateBounds(db);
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
        Execute(db, "DROP TABLE Bounds");
        CompetingEqualities(db);
    }

    static void CompetingEqualities(SqlCeConnection db)
    {
        foreach (bool empty in new[] { false, true })
        foreach (bool primary in new[] { false, true })
        foreach (bool numericFirst in new[] { false, true })
        {
            Execute(db, "CREATE TABLE Bounds (Id int NOT NULL,K numeric(8,2) NOT NULL,M int)");
            if (!empty) PopulateBounds(db);
            string byId = primary ? "ALTER TABLE Bounds ADD CONSTRAINT PKBounds PRIMARY KEY(Id)" :
                "CREATE INDEX IXA ON Bounds(Id)";
            const string byNumber = "CREATE INDEX IXZ ON Bounds(K)";
            Execute(db, numericFirst ? byNumber : byId);
            Execute(db, numericFirst ? byId : byNumber);
            if (empty) PopulateBounds(db);
            db.Close();
            db.Open();
            CheckEqualities(db, numericFirst, empty);
            Execute(db, "DROP TABLE Bounds");
        }
    }

    static string ConnectionString(string path, bool empty, bool numericFirst)
    {
        return "Data Source=" + path + (empty ? ".empty" : ".populated") + (numericFirst ? ".k.sdf" : ".id.sdf");
    }

    public static void Create(string path)
    {
        foreach (bool empty in new[] { false, true })
        foreach (bool numericFirst in new[] { false, true })
        {
            string cs = ConnectionString(path, empty, numericFirst);
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                Execute(db, "CREATE TABLE Bounds (Id int NOT NULL,K numeric(8,2) NOT NULL,M int)");
                if (!empty) PopulateBounds(db);
                Execute(db, "CREATE INDEX IXFirst ON Bounds(" + (numericFirst ? "K" : "Id") + ")");
                Execute(db, "CREATE INDEX IXSecond ON Bounds(" + (numericFirst ? "Id" : "K") + ")");
                if (empty) PopulateBounds(db);
                if (numericFirst && !empty)
                {
                    Execute(db, "CREATE TABLE DenseKeys (Id int NOT NULL)");
                    using (var tx = db.BeginTransaction())
                    using (var insert = new SqlCeCommand("INSERT INTO DenseKeys VALUES (@id)", db, tx))
                    {
                        var id = insert.Parameters.Add("@id", SqlDbType.Int);
                        for (int n = -512; n < 512; n++)
                        {
                            id.Value = n;
                            insert.ExecuteNonQuery();
                        }
                        tx.Commit();
                    }
                    Execute(db, "CREATE UNIQUE INDEX IXDense ON DenseKeys(Id)");
                }
            }
        }
    }

    public static void Verify(string path)
    {
        foreach (bool empty in new[] { false, true })
        foreach (bool numericFirst in new[] { false, true })
        {
            string cs = ConnectionString(path, empty, numericFirst);
            using (var engine = new SqlCeEngine(cs))
                if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Index verification failed.");
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                CheckEqualities(db, numericFirst, empty);
                if (numericFirst && !empty)
                using (var q = new SqlCeCommand("SELECT Id FROM DenseKeys ORDER BY Id", db))
                using (var r = q.ExecuteReader())
                {
                    for (int n = -512; n < 512; n++)
                        if (!r.Read() || r.GetInt32(0) != n) throw new Exception("Dense index mismatch.");
                    if (r.Read()) throw new Exception("Unexpected dense index entry.");
                }
            }
        }
    }

    static void CheckEqualities(SqlCeConnection db, bool numericFirst, bool empty)
    {
        foreach (string id in new[] { "@id", "4" })
        foreach (string predicate in new[] { "K=@p AND Id=" + id, "Id=" + id + " AND K=@p" })
        {
            bool literalWithoutStats = empty && id == "4";
            foreach (string order in new[] { "", "Id", "K", "M", "Id DESC", "K DESC" })
            {
                bool useNumber = order.StartsWith("K") || (!order.StartsWith("Id") && numericFirst);
                CheckAction(db, predicate, "SELECT Id FROM Bounds", useNumber && !literalWithoutStats ? "4" : "",
                    order == "" ? "" : " ORDER BY " + order);
            }
            CheckAction(db, predicate, "UPDATE Bounds SET M=1", numericFirst || literalWithoutStats ? "" : "4", " ORDER BY Id");
            CheckAction(db, predicate, "DELETE FROM Bounds", numericFirst || literalWithoutStats ? "" : "4", " ORDER BY Id");
        }
    }

    static void PopulateBounds(SqlCeConnection db)
    {
        int id = 0;
        foreach (var key in new[] { "-1", "1", "1.01", "10.04", "100" })
        {
            id++;
            Execute(db, "INSERT INTO Bounds VALUES (" + id + "," + key + ",0)");
        }
    }

    static void Match(SqlCeConnection db, string predicate, string expected)
    {
        foreach (string action in new[] { "SELECT Id FROM Bounds", "UPDATE Bounds SET M=1", "DELETE FROM Bounds" })
            CheckAction(db, predicate, action, expected, " ORDER BY Id");
    }

    static void CheckAction(SqlCeConnection db, string predicate, string action, string expected, string order)
    {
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
            c.CommandText += order;
            string actual = "";
            using (var r = c.ExecuteReader()) while (r.Read()) actual += r.GetInt32(0);
            string wanted = expected;
            if (delete)
            {
                wanted = "12345";
                foreach (char key in expected) wanted = wanted.Replace(key.ToString(), "");
            }
            if (actual != wanted) throw new Exception(action + " " + predicate + order + " got [" + actual + "] expected [" + wanted + "]");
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
