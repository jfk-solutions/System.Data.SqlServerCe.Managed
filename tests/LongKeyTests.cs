using System;
using System.Data;
using System.Data.SqlServerCe;

public static class LongKeyTests
{
    static readonly string Prefix = new string('a', 300);

    static readonly string Table = new string('A', 128);
    static readonly string Column = new string('B', 128);

    static void Run(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Run(q, "CREATE TABLE " + Table + " (" + Column + " int)");
            Run(q, "INSERT INTO " + Table + " VALUES (73)");
            Run(q, "CREATE TABLE Labels (Id int, Label nvarchar(500))");
            Run(q, "CREATE INDEX IX ON Labels(Label)");
            Run(q, "CREATE INDEX PairKey ON Labels(Label,Id DESC)");
            Run(q, "CREATE INDEX ReverseKey ON Labels(Label DESC)");
            int i = 0;
            foreach (string suffix in new[] { "323", "242", "223", "323" })
                Run(q, "INSERT INTO Labels VALUES (" + (++i) + ",N'" + Prefix + suffix + "')");
            Run(q, "CREATE TABLE Sizes (Id int, Label nvarchar(500))");
            Run(q, "CREATE INDEX BoundaryKey ON Sizes(Label,Id)");
            for (int n = 249; n <= 253; n++)
                Run(q, "INSERT INTO Sizes VALUES (" + n + ",N'" + new string('a', n) + "')");
            Run(q, "CREATE TABLE ParentKeys (Label nvarchar(500) PRIMARY KEY)");
            Run(q, "CREATE TABLE ChildKeys (Label nvarchar(500), FOREIGN KEY(Label) REFERENCES ParentKeys(Label))");
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Run(q, "INSERT INTO ParentKeys VALUES (N'" + Prefix + "323')");
                Run(q, "INSERT INTO ParentKeys VALUES (N'" + Prefix + "223')");
                Run(q, "INSERT INTO ChildKeys VALUES (N'" + Prefix + "242')");
                tx.Commit();
            }
        }
        Check(path);
    }

    static void Seek(SqlCeDataReader r, DbSeekOptions option, int expected, params object[] key)
    {
        if (!r.Seek(option, key) || !r.Read() || r.GetInt32(0) != expected)
            throw new Exception("Long key seek failed for row " + expected);
    }

    public static void Check(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Long key verification failed.");
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var q = new SqlCeCommand("SELECT " + Column + " FROM " + Table, db))
            {
                if (!object.Equals(q.ExecuteScalar(), 73)) throw new Exception("Long catalog key lookup failed.");
                Run(q, "CREATE TABLE ExtraTable (Id int)");
                Run(q, "DROP TABLE ExtraTable");
            }
            using (var q = new SqlCeCommand("Sizes", db) { CommandType = CommandType.TableDirect, IndexName = "BoundaryKey" })
            using (var r = q.ExecuteReader())
                for (int n = 249; n <= 253; n++)
                {
                    Seek(r, DbSeekOptions.FirstEqual, n, new string('a', n), n);
                    Seek(r, DbSeekOptions.FirstEqual, n, new string('a', n));
                }
            using (var q = new SqlCeCommand("Labels", db) { CommandType = CommandType.TableDirect, IndexName = "PairKey" })
            using (var r = q.ExecuteReader())
                Seek(r, DbSeekOptions.FirstEqual, 2, Prefix + "242", 2);
            using (var q = new SqlCeCommand("Labels", db) { CommandType = CommandType.TableDirect, IndexName = "IX" })
            {
                using (var r = q.ExecuteReader())
                {
                    Seek(r, DbSeekOptions.FirstEqual, 1, Prefix + "242");
                    Seek(r, DbSeekOptions.LastEqual, 4, Prefix + "323");
                    Seek(r, DbSeekOptions.FirstEqual, 3, Prefix + "223");
                }
                q.SetRange(DbRangeOptions.Match, new object[] { Prefix + "242" }, null);
                using (var r = q.ExecuteReader())
                {
                    foreach (int i in new[] { 1, 2, 4 })
                        if (!r.Read() || r.GetInt32(0) != i) throw new Exception("Wrong checksum match.");
                    if (r.Read()) throw new Exception("Extra checksum match.");
                }
                q.SetRange(DbRangeOptions.Prefix, new object[] { Prefix.Substring(0, 254) }, null);
                using (var r = q.ExecuteReader())
                {
                    int count = 0;
                    while (r.Read()) count++;
                    if (count != 4) throw new Exception("Missing prefix match.");
                }
                try
                {
                    q.SetRange(DbRangeOptions.Prefix, new object[] { Prefix.Substring(0, 255) }, null);
                    using (var r = q.ExecuteReader()) r.Read();
                    throw new Exception("Oversized prefix accepted.");
                }
                catch (SqlCeException e) { if (e.NativeError != 25129) throw; }
            }
            using (var q = db.CreateCommand())
            {
                try
                {
                    Run(q, "INSERT INTO ParentKeys VALUES (N'" + Prefix + "242')");
                    throw new Exception("Accepted a CE key collision.");
                }
                catch (SqlCeException e) { if (e.NativeError != 25016) throw; }
            }
        }
    }
}
