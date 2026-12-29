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

    static void CheckDeletedPosition(SqlCeConnection db)
    {
        foreach (bool direct in new[] { false, true })
        foreach (int id in new[] { 1, 3, 5 })
        foreach (int offset in new[] { -2, -1, 1, 2 })
        using (var tx = db.BeginTransaction())
        using (var q = new SqlCeCommand(direct ? "Steps" : "SELECT * FROM Steps", db, tx))
        {
            if (direct) q.CommandType = CommandType.TableDirect;
            using (var r = q.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable))
            {
                Check(r.ReadAbsolute(id - 1) && r.GetInt32(0) == id, "Unexpected delete target.");
                r.Delete();
                try { r.GetInt32(0); throw new Exception("Delete exposed an adjacent row."); }
                catch (InvalidOperationException) { }
                try { r.Delete(); throw new Exception("Deleted a second row without moving."); }
                catch (InvalidOperationException) { }
                r.SetInt32(1, 99);
                Check(r.GetInt32(1) == 99, "Lost buffered value after delete.");
                try { r.Update(); throw new Exception("Updated a row without moving."); }
                catch (InvalidOperationException) { }
                Check(!r.ReadRelative(0), "Deleted row remained current.");
                bool found = offset == 1 ? r.Read() : offset == -1 ? r.ReadPrevious() : r.ReadRelative(offset);
                int expected = id + offset - (offset < 0 && !direct ? 1 : 0);
                Check(found == (expected >= 1 && expected <= 5) &&
                    (!found || (r.GetInt32(0) == expected && r.GetInt32(1) == expected * 10)),
                    "Incorrect navigation after delete.");
            }
            using (var verify = new SqlCeCommand("SELECT SUM(K) FROM Steps", db, tx))
                Check(Convert.ToInt32(verify.ExecuteScalar()) == 150 - id * 10, "Adjacent data changed.");
            tx.Rollback();
        }
    }

    static void CheckCompetingWrites(SqlCeConnection a, SqlCeConnection b)
    {
        using (var read = a.CreateCommand())
        using (var write = b.CreateCommand())
        {
            write.CommandText = "CREATE TABLE Edits (Id int PRIMARY KEY,A int,B int,R rowversion)";
            write.ExecuteNonQuery();
            foreach (bool direct in new[] { false, true })
            foreach (bool scroll in new[] { false, true })
            foreach (int kind in new[] { 0, 1, 2, 3, 4 })
            {
                write.CommandText = "DELETE FROM Edits";
                write.ExecuteNonQuery();
                write.CommandText = "INSERT INTO Edits (Id,A,B) VALUES (1,10,20)";
                write.ExecuteNonQuery();
                read.CommandType = direct ? CommandType.TableDirect : CommandType.Text;
                read.CommandText = direct ? "Edits" : "SELECT * FROM Edits";
                var options = ResultSetOptions.Updatable | (scroll ? ResultSetOptions.Scrollable : ResultSetOptions.None);
                bool deleted = kind == 2 || kind == 4;
                bool delete = kind >= 3;
                using (var first = read.ExecuteResultSet(options))
                {
                    Check(first.Read() && first.GetInt32(1) == 10, "Missing first edit row.");
                    first.SetInt32(2, 30);
                    write.CommandText = "SELECT * FROM Edits";
                    using (var second = write.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
                    {
                        Check(second.Read(), "Missing second edit row.");
                        if (deleted) second.Delete();
                        else
                        {
                            second.SetInt32(kind == 1 ? 2 : 1, kind == 1 ? 40 : 50);
                            second.Update();
                        }
                    }
                    Check(first.GetInt32(1) == 10 && first.GetInt32(2) == 30, "Pending values changed.");
                    try
                    {
                        if (delete) first.Delete();
                        else first.Update();
                        Check(!deleted, "Stale cursor wrote a deleted row.");
                    }
                    catch (SqlCeException error)
                    {
                        if (!deleted || error.NativeError != 0 || error.Errors[0].HResult != -2147217885) throw;
                    }
                    if (!delete)
                        Check(first.GetInt32(1) == (kind == 0 ? 50 : 10) && first.GetInt32(2) == 30,
                            "Incorrect cursor values after competing edit.");
                }
                write.CommandText = "SELECT A*100+B FROM Edits";
                var result = write.ExecuteScalar();
                Check(delete || deleted ? result == null : Convert.ToInt32(result) == (kind == 0 ? 5030 : 1030),
                    "Competing cursor write " + direct + "/" + scroll + "/" + kind);
            }
#if NET8_0_OR_GREATER
            // A deleted bookmark must never be redirected to a later insert.
            write.CommandText = "INSERT INTO Edits (Id,A,B) VALUES (1,10,20)";
            write.ExecuteNonQuery();
            read.CommandType = CommandType.Text;
            read.CommandText = "SELECT * FROM Edits";
            using (var old = read.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                Check(old.Read(), "Missing bookmarked row.");
                old.SetInt32(2, 30);
                write.CommandText = "DELETE FROM Edits";
                write.ExecuteNonQuery();
                write.CommandText = "INSERT INTO Edits (Id,A,B) VALUES (2,70,80)";
                write.ExecuteNonQuery();
                try { old.Update(); throw new Exception("Retargeted deleted bookmark."); }
                catch (SqlCeException error) when (error.Errors[0].HResult == -2147217885) { }
                write.CommandText = "SELECT B FROM Edits WHERE Id=2";
                Check(Convert.ToInt32(write.ExecuteScalar()) == 80, "Changed replacement row.");
            }
#endif
        }
    }

    static void CheckMergedPayload(SqlCeConnection a, SqlCeConnection b)
    {
        using (var write = b.CreateCommand())
        {
            write.CommandText = "CREATE TABLE PayloadEdit (Id int PRIMARY KEY, V int, Notes ntext)";
            write.ExecuteNonQuery();
            write.CommandText = "INSERT INTO PayloadEdit VALUES(1,10,'initial')";
            write.ExecuteNonQuery();
            foreach (bool commit in new[] { false, true })
            {
                string payload = new string(commit ? 'C' : 'R', 9000);
                using (var tx = a.BeginTransaction(IsolationLevel.ReadCommitted))
                using (var q = new SqlCeCommand("SELECT * FROM PayloadEdit", a, tx))
                {
                    using (var row = q.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
                    {
                        Check(row.Read(), "Missing long value row.");
                        row.SetInt32(1, 25);
                        write.CommandText = "UPDATE PayloadEdit SET Notes=@text WHERE Id=1";
                        write.Parameters.Add("@text", SqlDbType.NText).Value = payload;
                        write.ExecuteNonQuery();
                        write.Parameters.Clear();
                        row.Update();
                        Check(row.GetInt32(1) == 25 && row.GetString(2) == payload, "Stale long value after update.");
                    }
                    if (commit) tx.Commit();
                    else tx.Rollback();
                }
                write.CommandText = "SELECT V,Notes FROM PayloadEdit";
                using (var r = write.ExecuteReader())
                    Check(r.Read() && r.GetInt32(0) == (commit ? 25 : 10) && r.GetString(1) == payload,
                        "Transaction overwrote another connection's long value.");
            }
        }
    }

    static void CheckGeneratedWrites(SqlCeConnection db)
    {
        using (var q = db.CreateCommand())
        using (var check = db.CreateCommand())
        {
            check.CommandText = "CREATE TABLE GeneratedEdits (Id int IDENTITY PRIMARY KEY,V int DEFAULT 10,R rowversion)";
            check.ExecuteNonQuery();
            check.CommandText = "INSERT INTO GeneratedEdits (V) VALUES(10)";
            check.ExecuteNonQuery();
            foreach (bool direct in new[] { false, true })
            foreach (bool insert in new[] { false, true })
            foreach (int ordinal in new[] { 0, 2 })
            foreach (string assignment in new[] { "same", "other", "default", "dbnull", "null" })
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = check.Transaction = tx;
                q.CommandType = direct ? CommandType.TableDirect : CommandType.Text;
                q.CommandText = direct ? "GeneratedEdits" : "SELECT Id AS KeyId,V,R AS Stamp FROM GeneratedEdits";
                using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
                {
                    Check(rs.Read(), "Missing generated row.");
                    object initial = rs.GetValue(ordinal);
                    string version = BitConverter.ToString((byte[])rs.GetValue(2));
                    var record = rs.CreateRecord();
                    var value = assignment == "same" ? initial : assignment == "dbnull" ? DBNull.Value :
                        assignment == "null" ? null : ordinal == 0 ? (object)99 : new byte[8];
                    if (insert)
                    {
                        record.SetInt32(1, 25);
                        if (assignment == "default") record.SetDefault(ordinal);
                        else record.SetValue(ordinal, value);
                    }
                    else
                    {
                        rs.SetInt32(1, 25);
                        if (assignment == "default") rs.SetDefault(ordinal);
                        else rs.SetValue(ordinal, value);
                    }
                    bool allowed = assignment == "null" || direct && ordinal == 2 && assignment == "dbnull";
                    string label = direct ? (ordinal == 0 ? "Id" : "R") : (ordinal == 0 ? "KeyId" : "Stamp");
                    try
                    {
                        if (insert) rs.Insert(record);
                        else rs.Update();
                        Check(allowed, "Unexpected assignment to " + label + " " + assignment);
                    }
                    catch (SqlCeException e)
                    {
                        if (allowed || e.NativeError != (direct ? 25004 : 25588) ||
                            e.Errors[0].HResult != -2147467259 || e.Errors[0].ErrorParameters[0] != label) throw;
                    }
                    check.CommandText = "SELECT COUNT(*) FROM GeneratedEdits WHERE V=25";
                    Check(Convert.ToInt32(check.ExecuteScalar()) == (allowed ? 1 : 0), "Generated write count.");
                    check.CommandText = "SELECT R FROM GeneratedEdits WHERE Id=1";
                    var current = check.ExecuteScalar() as byte[];
                    Check(current != null && (BitConverter.ToString(current) != version) == (allowed && !insert),
                        "Generated write changed original rowversion unexpectedly.");
                }
                tx.Rollback();
                q.Transaction = check.Transaction = null;
            }
        }
    }

    static void CheckRepeatedUpdate(SqlCeConnection a, SqlCeConnection b)
    {
        using (var q = a.CreateCommand())
        using (var check = b.CreateCommand())
        {
            check.CommandText = "CREATE TABLE RepeatEdit (V int DEFAULT 10,N numeric(8,2),R rowversion)";
            check.ExecuteNonQuery();
            q.CommandText = "SELECT * FROM RepeatEdit";
            using (var readOnly = q.ExecuteResultSet(ResultSetOptions.Scrollable))
            {
                try { readOnly.IsSetAsDefault(0); throw new Exception("Inspected a read-only default."); }
                catch (InvalidOperationException) { }
            }
            using (var empty = q.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                Check(!empty.IsSetAsDefault(0), "Default before Read.");
                foreach (int i in new[] { -1, empty.FieldCount })
                {
                    try { empty.IsSetAsDefault(i); throw new Exception("Invalid default ordinal."); }
                    catch (IndexOutOfRangeException) { }
                }
                empty.Close();
                try { empty.IsSetAsDefault(0); throw new Exception("Inspected a closed cursor."); }
                catch (InvalidOperationException) { }
            }
            foreach (bool direct in new[] { false, true })
            foreach (string action in new[] { "read", "failed", "set", "default", "null", "inspect" })
            {
                check.CommandText = "DELETE FROM RepeatEdit";
                check.ExecuteNonQuery();
                check.CommandText = "INSERT INTO RepeatEdit (V,N) VALUES(10,1.00)";
                check.ExecuteNonQuery();
                q.CommandType = direct ? CommandType.TableDirect : CommandType.Text;
                q.CommandText = direct ? "RepeatEdit" : "SELECT * FROM RepeatEdit";
                using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
                {
                    Check(rs.Read() && rs.GetInt32(0) == 10, "Missing repeat edit row.");
                    check.CommandText = "SELECT R FROM RepeatEdit";
                    Func<string> version = () => BitConverter.ToString((byte[])(check.ExecuteScalar() ?? DBNull.Value));
                    string before = version();
                    if (action == "failed")
                    {
                        try { rs.SetString(0, "x"); throw new Exception("Invalid setter accepted."); }
                        catch (ArgumentException) { }
                    }
                    if (action == "inspect") Check(!rs.IsSetAsDefault(0), "Unexpected default.");
                    if (action == "default") rs.SetDefault(0);
                    if (action == "set") { rs.SetInt32(0, 12); rs.SetValue(1, 1.235m); }
                    if (action == "null") rs.SetValue(0, null);
                    rs.Update();
                    Check((version() != before) == (action != "read"), "Initial version " + action);
                    if (action == "set") Check(rs.GetDecimal(1) == 1.235m, "Pending scale lost.");
                    check.CommandText = "UPDATE RepeatEdit SET V=55";
                    check.ExecuteNonQuery();
                    check.CommandText = "SELECT R FROM RepeatEdit";
                    before = version();
                    rs.Update();
                    Check((version() != before) == (action != "read"), "Repeated version " + action);
                    check.CommandText = "SELECT V FROM RepeatEdit";
                    Check(Convert.ToInt32(check.ExecuteScalar()) == (action == "set" ? 12 : action == "default" ? 10 : 55),
                        "Repeated cursor update " + action);
                    Check(rs.ReadFirst(), "Lost repeat edit row.");
                    if (action == "set") Check(rs.GetDecimal(1) == 1.24m, "Stored scale.");
                    check.CommandText = "UPDATE RepeatEdit SET V=66";
                    check.ExecuteNonQuery();
                    check.CommandText = "SELECT R FROM RepeatEdit";
                    before = version();
                    rs.Update();
                    Check((version() != before) == (action != "read"), "Version after moving " + action);
                    check.CommandText = "SELECT V FROM RepeatEdit";
                    Check(Convert.ToInt32(check.ExecuteScalar()) == 66, "Navigation retained pending edits.");
                }
            }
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
                CheckDeletedPosition(a);
                b.Open();
                CheckGeneratedWrites(a);
                CheckRepeatedUpdate(a, b);
                CheckCompetingWrites(a, b);
                CheckMergedPayload(a, b);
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
