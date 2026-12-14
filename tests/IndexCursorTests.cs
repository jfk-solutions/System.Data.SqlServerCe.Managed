using System.Data;
using System.Data.SqlServerCe;

static class IndexCursorTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    internal static void Run(SqlCeConnection db)
    {
        using var ddl = db.CreateCommand();
        ddl.CommandText = "CREATE TABLE Codes (Id int, Label nvarchar(32), Value1 int, CONSTRAINT PK_Codes PRIMARY KEY(Id,Label))";
        ddl.ExecuteNonQuery();
        foreach (var pair in new[] { "3,'ab'", "1,'zz'", "3,'aa'", "5,'bbb'", "7,'ccc'" })
        {
            ddl.CommandText = $"INSERT INTO Codes VALUES ({pair},0)";
            ddl.ExecuteNonQuery();
        }
        using var cmd = new SqlCeCommand("Codes", db) { CommandType = CommandType.TableDirect, IndexName = "PK_Codes" };
        using (var reader = cmd.ExecuteReader())
        {
            foreach (var (mode, expected) in new[]
            {
                (DbSeekOptions.FirstEqual, "aa"), (DbSeekOptions.LastEqual, "ab"),
                (DbSeekOptions.AfterEqual, "ab"), (DbSeekOptions.After, "bbb"),
                (DbSeekOptions.BeforeEqual, "aa"), (DbSeekOptions.Before, "zz")
            })
            {
                Check(reader.Seek(mode, 3) && reader.Read() && reader.GetString(1) == expected, mode.ToString());
            }
            Check(!reader.Seek(DbSeekOptions.FirstEqual, 4) && reader.GetString(1) == "zz" &&
                reader.Read() && reader.GetString(1) == "aa", "Miss preserves cursor.");
            Check(reader.Seek(DbSeekOptions.BeforeEqual, 4) && reader.Read() && reader.GetString(1) == "ab",
                "Nearest lower key.");
            Check(reader.Seek(DbSeekOptions.AfterEqual, 4) && reader.Read() && reader.GetString(1) == "bbb",
                "Nearest higher key.");
        }
        void Range(DbRangeOptions flags, object[]? start, object[]? end, string expected)
        {
            cmd.SetRange(flags, start, end);
            using var reader = cmd.ExecuteReader();
            var labels = new List<string>();
            while (reader.Read()) labels.Add(reader.GetString(1));
            Check(string.Join(",", labels) == expected, "Range " + flags);
        }
        Range(DbRangeOptions.Default, [3], [5], "aa,ab,bbb");
        Range(DbRangeOptions.ExclusiveStart, [3], [5], "bbb");
        Range(DbRangeOptions.ExclusiveEnd, [3], [5], "aa,ab");
        Range(DbRangeOptions.Match, [3], null, "aa,ab");
        Range(DbRangeOptions.Match, [3, "a"], null, "");
        Range(DbRangeOptions.Prefix, [3, "a"], null, "aa,ab");
        Range(DbRangeOptions.Default, null, null, "zz,aa,ab,bbb,ccc");
        using (var cursor = cmd.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable))
        {
            Check(cursor.Seek(DbSeekOptions.FirstEqual, 3, "AB") && cursor.Read(), "Composite seek.");
            cursor.SetInt32(2, 15);
            cursor.Update();
            Check(cursor.ReadPrevious() && cursor.GetString(1) == "aa", "Scroll after seek.");
        }
        using (var tx = db.BeginTransaction())
        {
            cmd.Transaction = tx;
            cmd.SetRange(DbRangeOptions.Default, [3], [5]);
            using var cursor = cmd.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable);
            Check(cursor.ReadLast(), "Range end.");
            var record = cursor.CreateRecord();
            record.SetValues(new object[] { 4, "test", 0 });
            cursor.Insert(record);
            Check(cursor.GetInt32(0) == 5 && cursor.ReadPrevious() && cursor.GetInt32(0) == 4,
                "Insert preserves position and ordering.");
            record.SetInt32(0, 6);
            try { cursor.Insert(record, DbInsertOptions.PositionOnInsertedRow); throw new Exception("Outside range."); }
            catch (SqlCeException e) when (e.NativeError == 25001) { }
            cursor.Insert(record);
            Check(cursor.ReadLast() && cursor.GetInt32(0) == 5, "Out-of-range insert remains hidden.");
            cursor.SetInt32(0, 3);
            cursor.Update();
            Check(cursor.Seek(DbSeekOptions.FirstEqual, 3, "bbb") && cursor.Read() && cursor.GetInt32(0) == 3 &&
                cursor.ReadLast() && cursor.GetInt32(0) == 4, "Reposition after key change.");
            cursor.Close();
            tx.Rollback();
        }
        using (var pending = db.BeginTransaction())
        using (var add = new SqlCeCommand("INSERT INTO Codes VALUES(2,'pending',0)", db, pending))
        using (var scan = new SqlCeCommand("Codes", db, pending) { CommandType = CommandType.TableDirect, IndexName = "PK_Codes" })
        {
            add.ExecuteNonQuery();
            using (var reader = scan.ExecuteReader())
                Check(reader.Seek(DbSeekOptions.FirstEqual, 2) && reader.Read() && reader.GetString(1) == "pending",
                    "Unflushed row is absent from transaction index.");
            pending.Rollback();
        }
        using (var live = new SqlCeCommand("Codes", db) { CommandType = CommandType.TableDirect, IndexName = "PK_Codes" })
        {
            live.SetRange(DbRangeOptions.Default, [3], [5]);
            using var cursor = live.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Sensitive);
            Check(cursor.ReadFirst() && cursor.GetString(1) == "aa", "Initial indexed cursor.");
            ddl.CommandText = "UPDATE Codes SET Id=4 WHERE Id=5";
            ddl.ExecuteNonQuery();
            Check(cursor.Seek(DbSeekOptions.FirstEqual, 4) && cursor.Read() && cursor.GetString(1) == "bbb",
                "Refreshed cursor kept a stale index key.");
            ddl.CommandText = "UPDATE Codes SET Id=5 WHERE Id=4";
            ddl.ExecuteNonQuery();
        }
        ddl.CommandText = "SELECT Label FROM Codes WHERE Value1 = 15";
        Check((string)ddl.ExecuteScalar()! == "ab", "Seek updated the wrong row.");
    }
}
