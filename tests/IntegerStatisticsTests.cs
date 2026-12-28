using System;
using System.Data;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;

public static class IntegerStatisticsTests
{
    static readonly string[] Cases = {
        "1", "1,2", "1,2,3,4,5", "1,2,3,4,5,6",
        "-2147483648,-2,-1,0,1,2147483647", "1,3,7", "1,2,4,5", "1,2,3,5,6,7",
        "1,1,1", "1,1,2,3", "1,2,2,3", "1,2,3,3", "1,1,2,2,3,3",
        "1,1,3,3,3,7", "1,2,3,4,5,6,6,7,7", "1,2,3,4,4,5,5",
        "NULL", "NULL,NULL", "NULL,1", "NULL,NULL,1,1,3", "NULL,-5,-5,-2,7",
        "NULL,1,2,3,4,5", "1,3,5,7,9,11,13", "1,3,5,7,9,11,13,15",
        "sparse-168", "sparse-169", "sparse-170", "sparse-175", "sparse-180", "sparse-185", "sparse-190", "sparse-200",
        "ordered-asc", "ordered-desc", "ordered-asc-gaps", "ordered-desc-gaps", "clusters"
    };

    internal static bool IsSampled(int i) { return Cases[i].EndsWith("-gaps") || Cases[i] == "clusters"; }

    static string Table(int i) { return "Histogram" + i.ToString(CultureInfo.InvariantCulture); }

    internal static string[] Values(int i)
    {
        if (Cases[i] == "clusters")
        {
            var groups = new System.Collections.Generic.List<string> { "NULL", "NULL" };
            for (int j = 0; j < 401; j++)
                for (int k = 0; k < (j == 177 ? 100 : 1 + j % 4); k++)
                    groups.Add((j * 5).ToString(CultureInfo.InvariantCulture));
            return groups.ToArray();
        }
        if (Cases[i].StartsWith("ordered-"))
        {
            bool gaps = Cases[i].EndsWith("-gaps");
            var keys = new string[gaps ? 1025 : 1024];
            for (int j = 0; j < keys.Length; j++)
            {
                int value = gaps ? j - 512 + 17 * (j / 117) : int.MinValue + j;
                keys[j] = value.ToString(CultureInfo.InvariantCulture);
            }
            return keys;
        }
        if (!Cases[i].StartsWith("sparse-")) return Cases[i].Split(',');
        var values = new string[int.Parse(Cases[i].Substring(7), CultureInfo.InvariantCulture)];
        for (int j = 0; j < values.Length; j++) values[j] = (j * 3 - 10).ToString(CultureInfo.InvariantCulture);
        return values;
    }

    static void Execute(SqlCeConnection db, string sql)
    {
        using (var command = new SqlCeCommand(sql, db)) command.ExecuteNonQuery();
    }

    static readonly int[] Initial = { 0, 0, 5, 5, 100, 100, 200, 200 };
    static readonly int[] Inserted = { 625, 626, 626, 627, 650, 651, 675, 676 };
    internal static readonly bool[] Refreshed = { false, true, false, true, false, true, false, true };

    internal static int ExpectedChanges(int i) { return Refreshed[i] ? Inserted[i] : 0; }
    internal static int ExpectedRows(int i) { return Initial[i] + ExpectedChanges(i); }

    internal static void Populate(SqlCeConnection db, string table, int start, int count, string values = "(@v)")
    {
        if (count == 0) return;
        using (var tx = db.BeginTransaction())
        using (var c = new SqlCeCommand("INSERT INTO " + table + " VALUES " + values, db, tx))
        {
            var p = c.Parameters.Add("@v", SqlDbType.Int);
            for (int j = start; j < start + count; j++)
            {
                p.Value = j * 3;
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    // Bit 0 is IXId, bit 1 is IXM. Each query starts with two stale histograms.
    internal sealed class Plan
    {
        internal readonly string Sql;
        internal readonly int Mask;
        internal readonly bool? Commit;
        internal readonly int? Affected;
        internal readonly bool Unique;
        internal readonly int ExpectedK;
        internal readonly bool ChangesM;

        internal Plan(string sql, int mask, bool? commit = null, int? affected = null, bool unique = false, int expectedK = 0, bool changesM = false)
        {
            Sql = sql;
            Mask = mask;
            Commit = commit;
            Affected = affected;
            Unique = unique;
            ExpectedK = expectedK;
            ChangesM = changesM;
        }
    }

    internal static readonly Plan[] Plans = {
        new Plan("COUNT(*)", 3), new Plan("1", 3),
        new Plan("MAX(Id)", 1), new Plan("MIN(M)", 2),
        new Plan("Id", 1), new Plan("M", 2),
        new Plan("*", 0), new Plan("Id, M", 0),
        new Plan("MAX(Id), MIN(M)", 0), new Plan("Id + 1", 1),
        new Plan("COUNT(M)", 2), new Plan("COUNT(1)", 3),
        new Plan("COUNT(*)", 3, true), new Plan("COUNT(*)", 0, false),
        new Plan("Id FROM {0} WHERE Id=18", 1, true), new Plan("Id FROM {0} WHERE Id=18", 0, false),
        new Plan("UPDATE {0} SET K=1 WHERE Id=18", 1, affected: 1, expectedK: 1),
        new Plan("DELETE FROM {0} WHERE M=18", 2, affected: 1),
        new Plan("UPDATE {0} SET M=2 WHERE Id=99999", 1, affected: 0),
        new Plan("DELETE FROM {0} WHERE K=1", 0, affected: 0),
        new Plan("UPDATE {0} SET K=4", 0, affected: 710, expectedK: 4),
        new Plan("UPDATE {0} SET M=1 WHERE Id<6", 1, true, 2, changesM: true),
        new Plan("UPDATE {0} SET M=1 WHERE Id<6", 0, false, 2),
        new Plan("DELETE FROM {0} WHERE M>=2124", 2, true, 2),
        new Plan("DELETE FROM {0} WHERE M>=2124", 0, false, 2),
        new Plan("UPDATE {0} SET K=4 WHERE Id=18", 1, affected: 1, unique: true, expectedK: 4),
        new Plan("DELETE FROM {0} WHERE Id=18", 1, affected: 1, unique: true),
        new Plan("DELETE FROM {0} WHERE Id=99999", 1, affected: 0, unique: true),
        new Plan("K FROM {0} WHERE Id=18 AND M=18", 3),
        new Plan("K FROM {0} WHERE Id=18 AND M=18", 3, unique: true),
        new Plan("K FROM {0} WHERE Id=18 OR M=18", 0),
        new Plan("K FROM {0} WHERE K=0 AND M=18", 2),
        new Plan("UPDATE {0} SET K=1 WHERE Id=18 AND M=18", 3, affected: 1, expectedK: 1),
        new Plan("UPDATE {0} SET K=1 WHERE M=18 AND Id=19", 3, affected: 0),
        new Plan("DELETE FROM {0} WHERE Id<21 AND M>=18", 3, affected: 1),
        new Plan("DELETE FROM {0} WHERE K=0 AND M=18", 2, affected: 1),
        new Plan("DELETE FROM {0} WHERE Id=18 OR M=18", 0, affected: 1),
        new Plan("UPDATE {0} SET K=1 WHERE Id=18 AND Id=18", 1, affected: 1, expectedK: 1)
    };

    static void QueryPlans(SqlCeConnection db)
    {
        for (int i = 0; i < Plans.Length; i++)
        {
            string table = "Metric" + i;
            Execute(db, "CREATE TABLE " + table + " (Id int NOT NULL, K int, M int)");
            Populate(db, table, 0, 10, "(@v,0,@v)");
            Execute(db, (Plans[i].Unique ? "CREATE UNIQUE" : "CREATE") + " INDEX IXId ON " + table + "(Id)");
            Execute(db, "CREATE INDEX IXM ON " + table + "(M)");
            Populate(db, table, 10, 700, "(@v,0,@v)");
        }
        db.Close();
        db.Open();
        for (int i = 0; i < Plans.Length; i++)
        {
            var plan = Plans[i];
            string text = plan.Sql.Contains("{0}") ? plan.Sql : plan.Sql + " FROM {0}";
            string sql = (plan.Affected.HasValue ? "" : "SELECT ") + string.Format(CultureInfo.InvariantCulture, text, "Metric" + i);
            using (var tx = plan.Commit.HasValue ? db.BeginTransaction() : null)
            {
                using (var c = new SqlCeCommand(sql, db, tx))
                {
                    if (plan.Affected.HasValue)
                    {
                        if (c.ExecuteNonQuery() != plan.Affected.Value) throw new Exception("Unexpected row count for " + sql);
                    }
                    else using (var reader = c.ExecuteReader())
                        if (!reader.Read()) throw new Exception("Missing result for " + sql);
                }
                if (tx == null) continue;
                if (plan.Commit == true) tx.Commit();
                else tx.Rollback();
            }
        }
    }

    static void VerifyWrites(SqlCeConnection db)
    {
        for (int i = 0; i < Plans.Length; i++)
        {
            var plan = Plans[i];
            if (!plan.Affected.HasValue) continue;
            // No single index covers all three columns. Avoid refreshing a
            // previously untouched histogram during the exchange check.
            var seen = new bool[710];
            using (var c = new SqlCeCommand("SELECT Id, K, M FROM Metric" + i, db))
            using (var reader = c.ExecuteReader())
            {
                while (reader.Read())
                {
                    int id = reader.GetInt32(0);
                    int k = plan.Affected == 710 || id == 18 ? plan.ExpectedK : 0;
                    int m = plan.ChangesM && id < 6 ? 1 : id;
                    if (id < 0 || id >= 2130 || id % 3 != 0 || seen[id / 3] ||
                        reader.GetInt32(1) != k || reader.GetInt32(2) != m)
                        throw new Exception("Unexpected row after " + plan.Sql);
                    seen[id / 3] = true;
                }
            }
            for (int j = 0; j < seen.Length; j++)
            {
                bool deleted = plan.Commit != false && plan.Sql.StartsWith("DELETE", StringComparison.Ordinal) &&
                    (plan.Affected == 1 && j == 6 || plan.Affected == 2 && j >= 708);
                if (seen[j] == deleted) throw new Exception("Unexpected key set after " + plan.Sql);
            }
        }
    }

    static void QueryThresholds(SqlCeConnection db)
    {
        for (int i = 0; i < Initial.Length; i++)
            using (var c = new SqlCeCommand("SELECT K FROM Refresh" + i + " WHERE K=18", db))
                if (!object.Equals(c.ExecuteScalar(), 18)) throw new Exception("Missing indexed key.");
    }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            for (int i = 0; i < Cases.Length; i++)
            {
                string table = Table(i);
                bool ordered = Cases[i].StartsWith("ordered-");
                Execute(db, "CREATE TABLE " + table + (ordered ? " (K int NOT NULL)" : " (K int)"));
                using (var tx = db.BeginTransaction())
                using (var c = new SqlCeCommand("INSERT INTO " + table + " VALUES (@v)", db, tx))
                {
                    var p = c.Parameters.Add("@v", SqlDbType.Int);
                    var values = Values(i);
                    if (Cases[i].StartsWith("ordered-asc")) Array.Reverse(values);
                    for (int j = values.Length - 1; j >= 0; j--)
                    {
                        p.Value = values[j] == "NULL" ? (object)DBNull.Value : int.Parse(values[j], CultureInfo.InvariantCulture);
                        c.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                string create = ordered ? "CREATE UNIQUE INDEX " : "CREATE INDEX ";
                Execute(db, create + "IXAsc ON " + table + "(K)");
                Execute(db, create + "IXDesc ON " + table + "(K DESC)");
            }
            for (int i = 0; i < Initial.Length; i++)
            {
                string table = "Refresh" + i;
                Execute(db, "CREATE TABLE " + table + " (K int NOT NULL)");
                Populate(db, table, 0, Initial[i]);
                Execute(db, "CREATE INDEX IX ON " + table + (i >= 4 ? "(K DESC)" : "(K)"));
                Populate(db, table, Initial[i], Inserted[i]);
            }
            db.Close();
            db.Open();
            QueryThresholds(db);
            QueryPlans(db);
            Execute(db, "CREATE TABLE Counters (Id int NOT NULL, A int, B int, V int)");
            Execute(db, "CREATE UNIQUE INDEX IXId ON Counters(Id)");
            for (int i = 1; i <= 10; i++)
                Execute(db, "INSERT INTO Counters VALUES (" + i + ", " + i + ", 0, 0)");
            Execute(db, "CREATE INDEX IXA ON Counters(A)");
            Execute(db, "CREATE INDEX IXB ON Counters(B)");
            Execute(db, "UPDATE Counters SET V=12");
            Execute(db, "UPDATE Counters SET A=A, B=B");
            Execute(db, "UPDATE Counters SET A=4");
            Execute(db, "UPDATE Counters SET A=5, B=1 WHERE Id=2");
            using (var tx = db.BeginTransaction())
            {
                using (var c = new SqlCeCommand("UPDATE Counters SET A=90", db, tx)) c.ExecuteNonQuery();
                tx.Rollback();
            }
            using (var tx = db.BeginTransaction())
            {
                using (var c = new SqlCeCommand("UPDATE Counters SET A=7, B=2 WHERE Id<=3", db, tx)) c.ExecuteNonQuery();
                using (var c = new SqlCeCommand("UPDATE Counters SET B=4 WHERE Id=9", db, tx)) c.ExecuteNonQuery();
                tx.Commit();
            }
        }
    }

    public static void Verify(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Histogram database verification failed.");
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            QueryThresholds(db);
            VerifyWrites(db);
            using (var c = new SqlCeCommand("SELECT COUNT(*) FROM Counters WHERE A=7 AND B=2", db))
                if (!object.Equals(c.ExecuteScalar(), 3)) throw new Exception("Changed index keys did not survive reopen.");
            for (int i = 0; i < Cases.Length; i++)
            foreach (bool descending in new[] { false, true })
            using (var c = new SqlCeCommand("SELECT K FROM " + Table(i) + " ORDER BY K" + (descending ? " DESC" : ""), db))
            using (var r = c.ExecuteReader())
            {
                var values = Values(i);
                for (int j = 0; j < values.Length; j++)
                {
                    string value = values[descending ? values.Length - j - 1 : j];
                    if (!r.Read() || (value == "NULL" ? !r.IsDBNull(0) : r.GetInt32(0).ToString(CultureInfo.InvariantCulture) != value))
                        throw new Exception("Histogram row mismatch in " + Table(i));
                }
                if (r.Read()) throw new Exception("Unexpected row in " + Table(i));
            }
            for (int i = 0; i < Cases.Length; i++)
            {
                if (!IsSampled(i)) continue;
                using (var c = new SqlCeCommand("SELECT COUNT(*) FROM " + Table(i) +
                    " WHERE K >= @low AND K <= @high", db))
                {
                    var low = c.Parameters.Add("@low", SqlDbType.Int);
                    var high = c.Parameters.Add("@high", SqlDbType.Int);
                    var values = Values(i);
                    foreach (int bound in new[] { -513, -396, 0, 542, 885, 1999, 2001 })
                    {
                        low.Value = bound;
                        high.Value = bound + 18;
                        int expected = 0;
                        foreach (var value in values)
                        {
                            if (value == "NULL") continue;
                            int key = int.Parse(value, CultureInfo.InvariantCulture);
                            if (key >= bound && key <= bound + 18) expected++;
                        }
                        if (!object.Equals(c.ExecuteScalar(), expected))
                            throw new Exception("Range mismatch in " + Table(i) + " at " + bound);
                    }
                }
            }
        }
    }

    public static void Drop(string path, bool rollback)
    {
        using (var db = new SqlCeConnection("Data Source=" + path))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            {
                for (int i = 0; i < Initial.Length; i++)
                    using (var c = new SqlCeCommand("DROP TABLE Refresh" + i, db, tx)) c.ExecuteNonQuery();
                for (int i = 0; i < Plans.Length; i++)
                    using (var c = new SqlCeCommand("DROP TABLE Metric" + i, db, tx)) c.ExecuteNonQuery();
                using (var c = new SqlCeCommand("DROP TABLE Counters", db, tx)) c.ExecuteNonQuery();
                for (int i = Cases.Length - 1; i >= 0; i--)
                {
                    using (var c = new SqlCeCommand("DROP INDEX " + Table(i) + ".IXAsc", db, tx)) c.ExecuteNonQuery();
                    using (var c = new SqlCeCommand("DROP TABLE " + Table(i), db, tx)) c.ExecuteNonQuery();
                }
                if (rollback) tx.Rollback();
                else tx.Commit();
            }
        }
    }
}
