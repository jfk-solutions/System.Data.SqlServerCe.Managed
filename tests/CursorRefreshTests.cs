using System;
using System.Data;
using System.Data.SqlServerCe;

// Run against both providers on independent temporary databases.
public static class CursorRefreshTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void CheckMovement(SqlCeConnection db)
    {
        using (var setup = db.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE Steps (Id int PRIMARY KEY, K int)";
            setup.ExecuteNonQuery();
            setup.CommandText = "CREATE INDEX IX ON Steps(K)";
            setup.ExecuteNonQuery();
            for (int i = 1; i <= 5; i++)
            {
                setup.CommandText = "INSERT INTO Steps VALUES (" + i + "," + (10 * i) + ")";
                setup.ExecuteNonQuery();
            }
        }
        foreach (bool other in new[] { false, true })
        foreach (int key in new[] { 15, 45, 29, 31, 5, 55, -1 })
        foreach (int offset in new[] { 1, -1, 2, -2, 0 })
        using (var tx = db.BeginTransaction())
        using (var q = new SqlCeCommand("Steps", db, tx) { CommandType = CommandType.TableDirect, IndexName = "IX" })
        {
            q.SetRange(DbRangeOptions.Default, new object[] { 10 }, new object[] { 50 });
            using (var r = q.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable))
            {
                Check(r.ReadAbsolute(2) && r.GetInt32(0) == 3, "Missing middle key.");
                if (other)
                {
                    string sql = key < 0 ? "DELETE FROM Steps WHERE Id=3" : "UPDATE Steps SET K=" + key + " WHERE Id=3";
                    using (var update = new SqlCeCommand(sql, db, tx)) update.ExecuteNonQuery();
                }
                else if (key < 0)
                {
                    r.Delete();
                    try { r.GetInt32(0); throw new Exception("Deleted row remained readable."); }
                    catch (InvalidOperationException) { }
                    Check(!r.ReadRelative(0), "Deleted row remained current.");
                }
                else
                {
                    r.SetInt32(1, key);
                    r.Update();
                    Check(r.GetInt32(1) == key && r.ReadRelative(0) && r.GetInt32(0) == 3, "Lost updated row.");
                }
                if (Math.Abs(offset) == 2)
                {
                    Check(!r.Seek(DbSeekOptions.FirstEqual, 38), "Seek unexpectedly found a key.");
                    if (!other && key >= 0) Check(r.GetInt32(1) == key, "Failed seek changed the current row.");
                }
                string expected = offset == 0 ?
                    (key == 15 ? "13245" : key == 45 ? "12435" : key == 29 || key == 31 ? "12345" : "1245") :
                    offset > 0 ? (key == 45 ? "435" : "45") : (key == 15 ? "231" : "21");
                if (Math.Abs(offset) == 2) expected = expected.Substring(1);
                string seen = "";
                bool found = offset == 0 ? r.ReadFirst() : offset == 1 ? r.Read() : r.ReadRelative(offset);
                while (found)
                {
                    seen += r.GetInt32(0);
                    found = offset < 0 ? r.ReadPrevious() : r.Read();
                }
                Check(seen == expected, "Movement " + other + "/" + key + "/" + offset + " got " + seen + " expected " + expected);
            }
            tx.Rollback();
        }
    }

    public static void Run(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        try
        {
            using (var a = new SqlCeConnection(cs))
            using (var b = new SqlCeConnection(cs))
            {
                a.Open();
                CheckMovement(a);
                b.Open();
                using (var w = b.CreateCommand())
                using (var q = a.CreateCommand())
                {
                    w.CommandText = "CREATE TABLE Samples (Id int PRIMARY KEY, V int)";
                    w.ExecuteNonQuery();
                    foreach (bool direct in new[] { false, true })
                    foreach (bool frozen in new[] { false, true })
                    {
                        w.CommandText = "DELETE FROM Samples";
                        w.ExecuteNonQuery();
                        for (int i = 1; i <= 4; i++)
                        {
                            w.CommandText = "INSERT INTO Samples VALUES(" + i + "," + i + ")";
                            w.ExecuteNonQuery();
                        }
                        q.CommandType = direct ? CommandType.TableDirect : CommandType.Text;
                        q.CommandText = direct ? "Samples" : "SELECT Id,V FROM Samples WHERE V>0 ORDER BY V";
                        var options = ResultSetOptions.Scrollable |
                            (frozen ? ResultSetOptions.Insensitive : ResultSetOptions.Sensitive);
                        if (direct && frozen)
                        {
                            try
                            {
                                using (q.ExecuteResultSet(options))
                                    throw new Exception("Insensitive table cursor accepted.");
                            }
                            catch (InvalidOperationException) { }
                            continue;
                        }
                        using (var r = q.ExecuteResultSet(options))
                        {
                            Check(r.Read() && r.GetInt32(1) == 1, "Initial cursor row.");
                            foreach (string sql in new[] { "UPDATE Samples SET V=6 WHERE Id=1",
                                "UPDATE Samples SET V=-1 WHERE Id=2", "INSERT INTO Samples VALUES(5,5)" })
                            {
                                w.CommandText = sql;
                                w.ExecuteNonQuery();
                            }
                            Check(r.GetInt32(1) == 1, "Current row lost buffered value.");
                            Check(r.Read() && r.GetInt32(1) == (frozen ? 2 : -1), "Next row value.");
                            Check(r.ReadLast() && r.GetInt32(0) == (direct ? 5 : 4), "Insert visibility.");
                            Check(r.ReadFirst() && r.GetInt32(1) == (frozen ? 1 : 6), "First row revisit.");
                            w.CommandText = "DELETE FROM Samples WHERE Id=3";
                            w.ExecuteNonQuery();
                            string ids = "";
                            while (r.Read()) ids += r.GetInt32(0);
                            Check(ids == (frozen ? "234" : direct ? "245" : "24"), "Deleted row visibility " + ids);
                        }
                    }
                    q.CommandType = CommandType.Text;
                    q.CommandText = "SELECT Id FROM Samples WHERE V>0";
                    using (var scan = q.ExecuteResultSet(ResultSetOptions.Sensitive))
                    {
                        Check(scan.Read() && scan.GetInt32(0) == 1, "Forward scan start.");
                        w.CommandText = "UPDATE Samples SET V=-1 WHERE Id=2";
                        w.ExecuteNonQuery();
                        w.CommandText = "INSERT INTO Samples VALUES(5,5)";
                        w.ExecuteNonQuery();
                        string ids = "";
                        while (scan.Read()) ids += scan.GetInt32(0);
                        Check(ids == "345", "Forward filter refresh " + ids);
                    }
                }
            }
        }
        finally { System.IO.File.Delete(path); }
    }
}
