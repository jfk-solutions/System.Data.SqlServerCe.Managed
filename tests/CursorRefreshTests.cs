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
