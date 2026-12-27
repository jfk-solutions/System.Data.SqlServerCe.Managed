using System;
using System.Data;
using System.Data.Common;
using System.Data.SqlServerCe;
using System.Diagnostics;
using System.Globalization;
using System.IO;

public static partial class Program
{
    // Both SQLite clients share one seed. Every CE client reads the same CE 4 seed.
    static void QuerySeed(string path)
    {
        if (Ce)
            using (var engine = new SqlCeEngine(new SqlCeConnectionStringBuilder { DataSource = path }.ConnectionString))
                engine.CreateDatabase();
        using (var db = Connect(path))
        {
            db.Open();
            using (var q = Query(db, "CREATE TABLE Items (Id int NOT NULL, V int NOT NULL, D int, Bucket int NOT NULL, ShortText nvarchar(10) NOT NULL, LongText nvarchar(64) NOT NULL)"))
                q.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            using (var q = Query(db, "INSERT INTO Items VALUES (@i,@v,@d,@b,@s,@l)", tx))
            {
                var id = Parameter(q, "@i", DbType.Int32);
                var v = Parameter(q, "@v", DbType.Int32);
                var d = Parameter(q, "@d", DbType.Int32);
                var b = Parameter(q, "@b", DbType.Int32);
                var brief = Parameter(q, "@s", DbType.String);
                var full = Parameter(q, "@l", DbType.String);
                brief.Size = 10;
                full.Size = 64;
                q.Prepare();
                for (int i = 0; i < 100000; i++)
                {
                    id.Value = v.Value = i;
                    d.Value = i < 50000 ? (object)DBNull.Value : i;
                    b.Value = i % 10;
                    brief.Value = Value(i);
                    full.Value = LabelPrefix + Value(i);
                    Check(q.ExecuteNonQuery() == 1);
                }
                Commit(tx);
            }
            using (var q = Query(db, "CREATE INDEX IXV ON Items(V)")) q.ExecuteNonQuery();
            using (var q = Query(db, "CREATE INDEX IXD ON Items(D DESC, Id)")) q.ExecuteNonQuery();
            using (var q = Query(db, "CREATE TABLE Labels (Id int NOT NULL, ShortText nvarchar(10) NOT NULL, LongText nvarchar(64) NOT NULL)"))
                q.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            using (var q = Query(db, "INSERT INTO Labels VALUES (@i,@s,@l)", tx))
            {
                var id = Parameter(q, "@i", DbType.Int32);
                var brief = Parameter(q, "@s", DbType.String);
                var full = Parameter(q, "@l", DbType.String);
                brief.Size = 10;
                full.Size = 64;
                q.Prepare();
                for (int i = 0; i < 100000; i++)
                {
                    id.Value = i;
                    brief.Value = Value(i);
                    full.Value = LabelPrefix + Value(i);
                    Check(q.ExecuteNonQuery() == 1);
                }
                Commit(tx);
            }
        }
    }

    static void QueryProbe(string path)
    {
        if (!File.Exists(path)) QuerySeed(path);
        using (var db = Connect(path))
        {
            db.Open();
            using (var q = Query(db, "SELECT COUNT(*) FROM Items")) Check(Convert.ToInt32(q.ExecuteScalar()) == 100000);
            const string outer = "SELECT COUNT(*) FROM Items x WHERE x.V BETWEEN 75000 AND 75003 AND EXISTS " +
                "(SELECT 1 FROM Items y WHERE y.D BETWEEN 70000 AND 90000 AND y.Id=";
            CompareProjection(db, "Membership", "SELECT COUNT(*) FROM Items x WHERE x.V IN " +
                "(SELECT y.V FROM Items y WHERE y.V BETWEEN 50000 AND 50255)", 256, 50000);
            CompareProjection(db, "Correlated", "SELECT COUNT(*) FROM Items x WHERE x.V BETWEEN 75000 AND 75127 AND EXISTS " +
                "(SELECT 1 FROM Items y WHERE y.D=x.V AND y.Id>=75064)", 64, 75064);
            CompareProjection(db, "Anti", "SELECT COUNT(*) FROM Items x WHERE x.V BETWEEN 49936 AND 50063 AND NOT EXISTS " +
                "(SELECT 1 FROM Items y WHERE y.D=x.V)", 64, 49936);
            CompareProjection(db, "Hit", outer + "90000)", 4, 75000);
            CompareProjection(db, "Miss", outer + "65000)", 0, 75000);
            QueryCase(db, "Groups", "SELECT Bucket, COUNT(*), MIN(Id), MAX(Id) FROM Items " +
                "WHERE V BETWEEN 50000 AND 70003 GROUP BY Bucket HAVING COUNT(*)>2000 ORDER BY Bucket", 4);
            Materialize(db, "Ids", "SELECT Id FROM Labels", null);
            Materialize(db, "Ascii", "SELECT Id, ShortText FROM Labels", "");
            Materialize(db, "Unicode", "SELECT Id, LongText FROM Labels", LabelPrefix);
            LoadLabels(db, "Ordered", "SELECT Id, ShortText, LongText FROM Labels WHERE Id BETWEEN 25000 AND 74999 ORDER BY Id DESC", 50000, 25000, true);
        }
    }

    static readonly string LabelPrefix = "M\u00fcnchen / \u6771\u4eac / \u0391\u03b8\u03ae\u03bd\u03b1 / ".PadRight(54, '\u754c');

    sealed class LabelRow
    {
        public int Id;
        public string Text;
    }

    static void Materialize(DbConnection db, string name, string sql, string prefix)
    {
        const int count = 100000;
        var expected = new string[count];
        if (prefix != null)
            for (int i = 0; i < count; i++) expected[i] = prefix + Value(i);
        Console.Write(name + "|" + count + "|" + sql);
        for (int sample = -2; sample < 3; sample++)
        {
            var clock = Stopwatch.StartNew();
            var result = new LabelRow[count];
            int n = 0;
            using (var q = Query(db, sql))
            using (var r = q.ExecuteReader())
                while (r.Read())
                    result[n++] = new LabelRow { Id = r.GetInt32(0), Text = prefix == null ? null : r.GetString(1) };
            clock.Stop();
            Check(n == count);
            var seen = new System.Collections.BitArray(count);
            foreach (var row in result)
            {
                Check(!seen[row.Id] && row.Text == expected[row.Id]);
                seen[row.Id] = true;
            }
            if (sample >= 0) Console.Write("|" + clock.Elapsed.TotalMilliseconds.ToString("F6", CultureInfo.InvariantCulture));
        }
        Console.WriteLine();
    }

    sealed class FullLabel
    {
        public int Id;
        public string ShortText, LongText;
    }

    static void CompareProjection(DbConnection db, string name, string sql, int count, int first)
    {
        QueryCase(db, name, sql, count);
        LoadLabels(db, name + "Rows", sql.Replace("SELECT COUNT(*)", "SELECT x.Id, x.ShortText, x.LongText"), count, first, false);
    }

    static void LoadLabels(DbConnection db, string name, string sql, int count, int first, bool descending)
    {
        Console.Write(name + "|" + count + "|" + sql);
        for (int sample = -2; sample < 3; sample++)
        {
            var clock = Stopwatch.StartNew();
            var result = new FullLabel[count];
            int n = 0;
            using (var q = Query(db, sql))
            using (var r = q.ExecuteReader())
                while (r.Read())
                    result[n++] = new FullLabel { Id = r.GetInt32(0), ShortText = r.GetString(1), LongText = r.GetString(2) };
            clock.Stop();
            Check(n == count);
            var seen = new System.Collections.BitArray(count);
            for (int i = 0; i < count; i++)
            {
                var row = result[i];
                int offset = row.Id - first;
                Check(offset >= 0 && offset < count && !seen[offset]);
                seen[offset] = true;
                if (descending) Check(offset == count - 1 - i);
                string text = Value(row.Id);
                Check(row.ShortText == text && row.LongText == LabelPrefix + text);
            }
            if (sample >= 0) Console.Write("|" + clock.Elapsed.TotalMilliseconds.ToString("F6", CultureInfo.InvariantCulture));
        }
        Console.WriteLine();
    }

    sealed class GroupRow
    {
        public int Bucket, Count, Min, Max;
    }

    static void QueryCase(DbConnection db, string name, string sql, int expected)
    {
        var clock = new Stopwatch();
        Console.Write(name + "|" + expected + "|" + sql);
        for (int sample = -2; sample < 3; sample++)
        {
            clock.Restart();
            var groups = name == "Groups" ? new GroupRow[expected] : null;
            int scalar = 0;
            using (var q = Query(db, sql))
            using (var r = q.ExecuteReader())
            {
                if (name == "Groups")
                {
                    for (int i = 0; i < expected; i++)
                    {
                        if (!r.Read()) throw new InvalidDataException();
                        groups[i] = new GroupRow { Bucket = r.GetInt32(0), Count = Convert.ToInt32(r[1]),
                            Min = Convert.ToInt32(r[2]), Max = Convert.ToInt32(r[3]) };
                    }
                }
                else
                {
                    if (!r.Read()) throw new InvalidDataException();
                    scalar = Convert.ToInt32(r[0]);
                }
                Check(!r.Read());
            }
            clock.Stop();
            if (groups == null) Check(scalar == expected);
            else for (int i = 0; i < expected; i++)
                Check(groups[i].Bucket == i && groups[i].Count == 2001 &&
                    groups[i].Min == 50000 + i && groups[i].Max == 70000 + i);
            if (sample >= 0) Console.Write("|" + clock.Elapsed.TotalMilliseconds.ToString("F6", CultureInfo.InvariantCulture));
        }
        Console.WriteLine();
    }
}
