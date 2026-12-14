using System;
using System.Data.SqlServerCe;
using System.IO;

// Compiled against each provider. Both transactions start from the same
// native bytes, including encryption salt, page counters and free space.
public static class PageParityTests
{
    static string Connection(string path, bool encrypted)
    {
        return "Data Source=" + path + (encrypted ? ";Password=Pages123;Encrypt Database=True" : "");
    }

    public enum Operation { Delete, Update, Shrink, Grow, Clear, Compact, Split, MoveTwice, Append, DuplicateKey, InsertFirst, AppendPair, AutoInsert, Extend, Compress, Recompress, CompressOne, RootSplit, RightSplit, AutoRootSplit, AutoRightSplit }

    public static void Prepare(string path, bool encrypted)
    {
        Create(path, encrypted, 8);
        foreach (Operation operation in Enum.GetValues(typeof(Operation)))
        {
            string target = path + "." + operation + ".sdf";
            string source = Source(path, operation);
            if (!File.Exists(source)) Create(source, encrypted, InitialRows(operation));
            File.Copy(source, target);
            Write(target, encrypted, CommitMode.Immediate, operation);
        }
        File.Copy(path, path + ".deferred.sdf");
        Write(path + ".deferred.sdf", encrypted, CommitMode.Deferred, Operation.Delete);
    }

    public static string Source(string path, Operation operation)
    {
        int count = InitialRows(operation);
        return count == 8 ? path : path + "." + count;
    }

    public static bool IsAuto(Operation operation)
    {
        return operation == Operation.AutoInsert || operation == Operation.AutoRootSplit || operation == Operation.AutoRightSplit;
    }

    public static int AddedPages(Operation operation)
    {
        switch (operation)
        {
            case Operation.AutoRootSplit:
            case Operation.RootSplit: return 2;
            case Operation.AutoRightSplit:
            case Operation.RightSplit:
            case Operation.Extend: return 1;
            default: return 0;
        }
    }

    public static bool IsAppend(Operation operation)
    {
        return AddedPages(operation) != 0 || operation == Operation.Append ||
            operation == Operation.Compress || operation == Operation.Recompress || operation == Operation.CompressOne;
    }

    public static int InitialRows(Operation operation)
    {
        switch (operation)
        {
            case Operation.AutoRootSplit:
            case Operation.RootSplit: return 501;
            case Operation.AutoRightSplit:
            case Operation.RightSplit: return 1001;
            case Operation.Compress: return 369;
            case Operation.Recompress: return 466;
            case Operation.CompressOne: return 500;
            case Operation.Extend: return 155;
            default: return IsDense(operation) ? 156 : 8;
        }
    }

    static bool IsDense(Operation operation)
    {
        return operation == Operation.Compact || operation == Operation.Split || operation == Operation.MoveTwice;
    }

    static void Create(string path, bool encrypted, int count)
    {
        string cs = Connection(path, encrypted);
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var command = db.CreateCommand())
        {
            db.Open();
            command.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Code int NOT NULL, Label nvarchar(80))";
            command.ExecuteNonQuery();
            if (count != InitialRows(Operation.RightSplit) && count != InitialRows(Operation.RootSplit))
            {
                command.CommandText = "CREATE INDEX IXCode ON Entries(Code)";
                command.ExecuteNonQuery();
            }
            for (int i = 1; i <= count; i++)
            {
                command.CommandText = "INSERT INTO Entries VALUES (" + i + "," + (i == 3 ? 2 : i) + ",'ABC')";
                command.ExecuteNonQuery();
            }
        }
    }

    public static void Write(string path, bool encrypted, CommitMode mode, Operation operation)
    {
        using (var db = new SqlCeConnection(Connection(path, encrypted)))
        {
            db.Open();
            if (IsAuto(operation))
            {
                int id = InitialRows(operation) + 1;
                using (var insert = new SqlCeCommand("INSERT INTO Entries VALUES (" + id + "," + id + ",'ok')", db))
                    if (insert.ExecuteNonQuery() != 1) throw new Exception("Missing autocommit insert.");
                return;
            }
            using (var tx = db.BeginTransaction())
            using (var command = new SqlCeCommand("", db, tx))
            {
                if (IsAppend(operation))
                {
                    int id = InitialRows(operation) + 1;
                    command.CommandText = "INSERT INTO Entries VALUES (" + id + "," + id + ",'ok')";
                }
                else if (operation == Operation.DuplicateKey) command.CommandText = "INSERT INTO Entries VALUES (9,2,'ok')";
                else if (operation == Operation.InsertFirst) command.CommandText = "INSERT INTO Entries VALUES (0,3,'ok')";
                else if (operation == Operation.AppendPair)
                {
                    command.CommandText = "INSERT INTO Entries VALUES (9,9,'ok')";
                    if (command.ExecuteNonQuery() != 1) throw new Exception("Missing first insert.");
                    command.CommandText = "INSERT INTO Entries VALUES (10,10,'ok')";
                }
                else if (operation == Operation.Delete)
                {
                    command.CommandText = "DELETE FROM Entries WHERE Id=3";
                    if (command.ExecuteNonQuery() != 1) throw new Exception("Missing duplicate.");
                    command.CommandText = "DELETE FROM Entries WHERE Id=4";
                }
                else
                {
                    string value;
                    int id = 5;
                    switch (operation)
                    {
                        case Operation.Update: value = "'DEF'"; break;
                        case Operation.Shrink: value = "'Q'"; break;
                        case Operation.Clear: value = "NULL"; break;
                        case Operation.Compact: value = "'" + new string('Z', 24) + "'"; break;
                        case Operation.Split: value = "'" + new string('Z', 60) + "'"; break;
                        case Operation.MoveTwice:
                            command.CommandText = "UPDATE Entries SET Label='LONGER' WHERE Id=5";
                            if (command.ExecuteNonQuery() != 1) throw new Exception("Missing initial update.");
                            id = 7;
                            value = "'LONGERRRRRR'";
                            break;
                        default: value = "'LONGER'"; break;
                    }
                    command.CommandText = "UPDATE Entries SET Label=" + value + " WHERE Id=" + id;
                }
                if (command.ExecuteNonQuery() != 1) throw new Exception("Missing row.");
                tx.Commit(mode);
            }
        }
    }
}
