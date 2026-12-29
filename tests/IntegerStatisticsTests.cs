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
        "ordered-asc", "ordered-desc", "ordered-asc-gaps", "ordered-desc-gaps", "clusters",
        "TinyInt:NULL,0,1,1,2,127,254,255", "TinyInt:0,3,7,9,11,13,16,128,255",
        "SmallInt:NULL,-32768,-1,0,0,1,32767", "SmallInt:-32768,-299,-238,-128,-3,0,2,4,32767",
        "BigInt:NULL,-9223372036854775808,-1,0,0,1,9223372036854775807",
        "BigInt:-9223372036854775808,-4294967296,-2147483649,0,3,7,2147483648,4294967296,9223372036854775807",
        "BigInt:ordered-asc", "BigInt:ordered-desc",
        "BigInt:low-201", "BigInt:high-202", "BigInt:high-285", "BigInt:low-397",
        "BigInt:4503599627370497,4503599627370498,4503599627370499,4503599627370500,4503599627370501,4503599627370502",
        "BigInt:9007199254740993,9007199254740994,9007199254740995,9007199254740996,9007199254740997,9007199254740998",
        "Bit:NULL,NULL", "Bit:NULL,0,0,1", "Bit:1,1",
        "Money:NULL,-922337203685477.5808,-0.0001,0,0.0001,922337203685477.5807",
        "Money:-4,-3,-2,-1,0,0,1,2,3,4",
        "DateTime:NULL,17530101,18991231,19000101,19000102,99991231",
        "DateTime:20000101,20000101,20000101 01:00:00.003,20000101 01:00:00.007,20000102,20000103,20000104",
        "Real:NULL,-3.5,-1,0,0,1,2,3,4,5,6",
        "Float:NULL,-10000000000.125,-3.5,0,0,1,2,3,4,5,6",
        "sparse-626", "sparse-627", "sparse-632", "sparse-751", "sparse-798", "sparse-876", "sparse-1024",
        "Decimal:NULL,-1.23,-1.23,0,6.79",
        "Decimal:-9999999999999999999999999999,-0.0000000001,0.0000000001,9999999999999999999999999999",
        "UniqueIdentifier:NULL,NULL",
        "UniqueIdentifier:NULL,98765432-1122-3344-5566-778899aabbcc,00112233-4455-6677-8899-aabbccddeeff,00112233-4455-6677-8899-aabbccddeeff",
        "UniqueIdentifier:00000000-0000-0000-0000-000000000000,01000000-0000-0000-0000-000000000000,00000000-0000-0000-0001-000000000000,00000000-0000-0000-0000-000000000001,ffffffff-ffff-ffff-ffff-ffffffffffff"
    };

    internal static int HistogramCount { get { return Cases.Length * 2; } }

    static SqlDbType KeyType(int i)
    {
        int split = Cases[i].IndexOf(':');
        return split < 0 ? SqlDbType.Int : (SqlDbType)Enum.Parse(typeof(SqlDbType), Cases[i].Substring(0, split));
    }

    static object Value(SqlDbType type, string text)
    {
        if (text == "NULL") return DBNull.Value;
        switch (type)
        {
            case SqlDbType.TinyInt: return byte.Parse(text, CultureInfo.InvariantCulture);
            case SqlDbType.SmallInt: return short.Parse(text, CultureInfo.InvariantCulture);
            case SqlDbType.BigInt: return long.Parse(text, CultureInfo.InvariantCulture);
            case SqlDbType.UniqueIdentifier: return new Guid(text);
            case SqlDbType.Bit: return text != "0";
            case SqlDbType.Decimal:
            case SqlDbType.Money: return decimal.Parse(text, CultureInfo.InvariantCulture);
            case SqlDbType.Real: return float.Parse(text, CultureInfo.InvariantCulture);
            case SqlDbType.Float: return double.Parse(text, CultureInfo.InvariantCulture);
            case SqlDbType.DateTime: return DateTime.ParseExact(text, text.Length == 8 ? "yyyyMMdd" : "yyyyMMdd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            default: return int.Parse(text, CultureInfo.InvariantCulture);
        }
    }

    internal static bool IsSampled(int i) { return Cases[i].EndsWith("-gaps") || Cases[i] == "clusters" || Cases[i].StartsWith("BigInt:ordered-"); }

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
        if (Cases[i].StartsWith("BigInt:low-") || Cases[i].StartsWith("BigInt:high-"))
        {
            var keys = new string[int.Parse(Cases[i].Split('-')[1], CultureInfo.InvariantCulture)];
            long first = Cases[i].StartsWith("BigInt:low-") ? long.MinValue : long.MaxValue - (keys.Length - 1);
            for (int j = 0; j < keys.Length; j++) keys[j] = (first + j).ToString(CultureInfo.InvariantCulture);
            return keys;
        }
        if (Cases[i].Contains("ordered-"))
        {
            bool gaps = Cases[i].EndsWith("-gaps");
            var keys = new string[gaps ? 1025 : 1024];
            for (int j = 0; j < keys.Length; j++)
            {
                long value = gaps ? j - 512 + 17 * (j / 117) : KeyType(i) == SqlDbType.BigInt ? long.MinValue + j : int.MinValue + j;
                keys[j] = value.ToString(CultureInfo.InvariantCulture);
            }
            return keys;
        }
        if (!Cases[i].StartsWith("sparse-")) return Cases[i].Substring(Cases[i].IndexOf(':') + 1).Split(',');
        var values = new string[int.Parse(Cases[i].Substring(7), CultureInfo.InvariantCulture)];
        for (int j = 0; j < values.Length; j++) values[j] = (j * 3 - 10).ToString(CultureInfo.InvariantCulture);
        return values;
    }

    static void Execute(SqlCeConnection db, string sql)
    {
        using (var command = new SqlCeCommand(sql, db)) command.ExecuteNonQuery();
    }

    static readonly SqlDbType[] OtherTypes = { SqlDbType.TinyInt, SqlDbType.SmallInt, SqlDbType.BigInt,
        SqlDbType.Bit, SqlDbType.Money, SqlDbType.DateTime, SqlDbType.Real, SqlDbType.Float, SqlDbType.UniqueIdentifier, SqlDbType.Decimal };
    static readonly int[] InitialRows = { 0, 5, 100, 200 };
    internal static int ThresholdCount { get { return (InitialRows.Length + OtherTypes.Length) * 2; } }

    static readonly SqlDbType[] WriteTypes = { SqlDbType.Bit, SqlDbType.Money, SqlDbType.DateTime, SqlDbType.Real, SqlDbType.Float, SqlDbType.UniqueIdentifier, SqlDbType.Decimal };
    internal static int RefreshCount { get { return ThresholdCount + WriteTypes.Length * 2; } }

    internal static SqlDbType RefreshType(int i)
    {
        if (i >= ThresholdCount) return WriteTypes[(i - ThresholdCount) / 2];
        int other = i / 2 - InitialRows.Length;
        return other < 0 ? SqlDbType.Int : OtherTypes[other];
    }

    static int Initial(int i) { return i / 2 < InitialRows.Length ? InitialRows[i / 2] : 0; }
    static int Inserted(int i) { return i >= ThresholdCount ? 626 : 625 + Initial(i) / 4 + i % 2; }
    internal static int ExpectedChanges(int i) { return i < ThresholdCount && i % 2 == 0 ? 0 : Inserted(i); }
    internal static int ExpectedRows(int i) { return Initial(i) + ExpectedChanges(i); }

    static string Declaration(SqlDbType type) { return type == SqlDbType.Decimal ? "numeric(38,10)" : type.ToString(); }

    static object Input(SqlDbType type, int j)
    {
        if (type == SqlDbType.Decimal) return (j % 80 - 40) / 100m;
        if (type == SqlDbType.Int) return j * 3;
        if (type == SqlDbType.DateTime) return new DateTime(1899, 12, 1).AddDays(j % 80);
        if (type == SqlDbType.UniqueIdentifier)
            return new Guid(j % 80, 0x1234, 0x5678, 1, 2, 3, 4, 5, 6, 7, (byte)(j % 80));
        if (type == SqlDbType.Bit) return j % 2 == 0;
        return Value(type, ((j % 80) * 3).ToString(CultureInfo.InvariantCulture));
    }

    internal static void Populate(SqlCeConnection db, string table, int start, int count, string values = "(@v)", SqlDbType type = SqlDbType.Int)
    {
        if (count == 0) return;
        using (var tx = db.BeginTransaction())
        using (var c = new SqlCeCommand("INSERT INTO " + table + " VALUES " + values, db, tx))
        {
            var p = c.Parameters.Add("@v", type);
            for (int j = start; j < start + count; j++)
            {
                p.Value = Input(type, j);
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
        for (int i = 0; i < ThresholdCount; i++)
            using (var c = new SqlCeCommand("SELECT K FROM Refresh" + i + " WHERE K=@p", db))
            {
                var type = RefreshType(i);
                object value = Input(type, 6);
                c.Parameters.Add("@p", type).Value = value;
                if (!object.Equals(c.ExecuteScalar(), value)) throw new Exception("Missing indexed key for " + type);
            }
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
                bool ordered = Cases[i].Contains("ordered-");
                var type = KeyType(i);
                Execute(db, "CREATE TABLE " + table + " (K " + Declaration(type) + (ordered ? " NOT NULL)" : ")"));
                using (var tx = db.BeginTransaction())
                using (var c = new SqlCeCommand("INSERT INTO " + table + " VALUES (@v)", db, tx))
                {
                    var p = c.Parameters.Add("@v", type);
                    var values = Values(i);
                    if (Cases[i].Contains("ordered-asc")) Array.Reverse(values);
                    for (int j = values.Length - 1; j >= 0; j--)
                    {
                        p.Value = Value(type, values[j]);
                        c.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                string create = ordered ? "CREATE UNIQUE INDEX " : "CREATE INDEX ";
                Execute(db, create + "IXAsc ON " + table + "(K)");
                Execute(db, create + "IXDesc ON " + table + "(K DESC)");
            }
            for (int i = 0; i < RefreshCount; i++)
            {
                string table = "Refresh" + i;
                Execute(db, "CREATE TABLE " + table + " (K " + Declaration(RefreshType(i)) + " NOT NULL)");
                Populate(db, table, 0, Initial(i));
                Execute(db, "CREATE INDEX IX ON " + table + (i >= 4 ? "(K DESC)" : "(K)"));
                Populate(db, table, Initial(i), Inserted(i), type: RefreshType(i));
            }
            db.Close();
            db.Open();
            QueryThresholds(db);
            for (int i = ThresholdCount; i < RefreshCount; i++)
            {
                var type = RefreshType(i);
                bool update = i % 2 == 0;
                string sql = update ? "UPDATE Refresh" + i + " SET K=@next" : "DELETE FROM Refresh" + i;
                using (var c = new SqlCeCommand(sql + " WHERE K=@p", db))
                {
                    if (update) c.Parameters.Add("@next", type).Value = Input(type, 7);
                    c.Parameters.Add("@p", type).Value = Input(type, 6);
                    if (c.ExecuteNonQuery() != (type == SqlDbType.Bit ? 313 : 8))
                        throw new Exception("Wrong affected row count for " + sql);
                }
            }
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
            for (int i = ThresholdCount; i < RefreshCount; i++)
            {
                var type = RefreshType(i);
                var expected = new System.Collections.Generic.Dictionary<object, int>();
                for (int j = 0; j < Inserted(i); j++)
                {
                    object key = Input(type, j);
                    if (object.Equals(key, Input(type, 6)))
                    {
                        if (i % 2 != 0) continue;
                        key = Input(type, 7);
                    }
                    int prior;
                    expected.TryGetValue(key, out prior);
                    expected[key] = prior + 1;
                }
                using (var c = new SqlCeCommand("SELECT K FROM Refresh" + i, db))
                using (var reader = c.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        object key = reader.GetValue(0);
                        if (!expected.ContainsKey(key)) throw new Exception("Unexpected persisted key for " + type);
                        if (--expected[key] == 0) expected.Remove(key);
                    }
                }
                if (expected.Count != 0) throw new Exception("Missing persisted keys for " + type);
            }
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
                    if (!r.Read()) throw new Exception("Missing histogram row in " + Table(i));
                    bool matches = value == "NULL" ? r.IsDBNull(0) : KeyType(i) == SqlDbType.Decimal
                        ? r.GetSqlDecimal(0).CompareTo(System.Data.SqlTypes.SqlDecimal.Parse(value)) == 0
                        : object.Equals(r.GetValue(0), Value(KeyType(i), value));
                    if (!matches)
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
                    var type = KeyType(i);
                    var low = c.Parameters.Add("@low", type);
                    var high = c.Parameters.Add("@high", type);
                    var values = Values(i);
                    foreach (int bound in new[] { -513, -396, 0, 542, 885, 1999, 2001 })
                    {
                        long start = type == SqlDbType.BigInt ? long.MinValue + 513 + bound : bound;
                        low.Value = Value(type, start.ToString(CultureInfo.InvariantCulture));
                        high.Value = Value(type, (start + 18).ToString(CultureInfo.InvariantCulture));
                        int expected = 0;
                        foreach (var value in values)
                        {
                            if (value == "NULL") continue;
                            long key = long.Parse(value, CultureInfo.InvariantCulture);
                            if (key >= start && key <= start + 18) expected++;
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
                for (int i = 0; i < RefreshCount; i++)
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
