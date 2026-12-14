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

    public static void Prepare(string path, bool encrypted)
    {
        string cs = Connection(path, encrypted);
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var command = db.CreateCommand())
        {
            db.Open();
            command.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Code int NOT NULL, Label nvarchar(10))";
            command.ExecuteNonQuery();
            command.CommandText = "CREATE INDEX IXCode ON Entries(Code)";
            command.ExecuteNonQuery();
            for (int i = 1; i <= 8; i++)
            {
                command.CommandText = "INSERT INTO Entries VALUES (" + i + "," + (i == 3 ? 2 : i) + ",'ABC')";
                command.ExecuteNonQuery();
            }
        }
        File.Copy(path, path + ".copy.sdf");
        File.Copy(path, path + ".deferred.sdf");
        File.Copy(path, path + ".update.sdf");
        Write(path, encrypted, CommitMode.Immediate, false);
        Write(path + ".deferred.sdf", encrypted, CommitMode.Deferred, false);
        Write(path + ".update.sdf", encrypted, CommitMode.Immediate, true);
    }

    public static void Write(string path, bool encrypted, CommitMode mode, bool update)
    {
        using (var db = new SqlCeConnection(Connection(path, encrypted)))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var command = new SqlCeCommand("DELETE FROM Entries WHERE Id=3", db, tx))
            {
                if (update)
                {
                    command.CommandText = "UPDATE Entries SET Label='DEF' WHERE Id=5";
                    if (command.ExecuteNonQuery() != 1) throw new Exception("Missing update.");
                    tx.Commit(mode);
                    return;
                }
                if (command.ExecuteNonQuery() != 1) throw new Exception("Missing duplicate.");
                command.CommandText = "DELETE FROM Entries WHERE Id=4";
                if (command.ExecuteNonQuery() != 1) throw new Exception("Missing distinct value.");
                tx.Commit(mode);
            }
        }
    }
}
