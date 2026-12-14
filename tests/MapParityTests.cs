using System;
using System.Data.SqlServerCe;
using System.IO;

// The same transactions run on native and managed copies of one CE 4 file.
public static class MapParityTests
{
    public const int Rows = 6400;
    public static readonly string Original = new string('\u754c', 980);
    public enum Operation { Middle, Reverse, Deferred, Revisit, Delete, Append, BelowLimit, AtLimit, TailShrink, Collapse, SplitDelete }

    public static string Connection(string path, bool encrypted)
    {
        return "Data Source=" + path + (encrypted ? ";Password=Pages123;Encrypt Database=True" : "");
    }

    public static void Prepare(string path, bool encrypted, bool engineDefault)
    {
        string cs = Connection(path, encrypted) + (engineDefault ? ";Encryption Mode=Engine Default" : "");
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Label nvarchar(1000))";
            q.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Entries VALUES (@id,@label)";
                var id = q.Parameters.AddWithValue("@id", 1);
                q.Parameters.AddWithValue("@label", Original);
                for (int i = 1; i <= Rows; i++)
                {
                    id.Value = i;
                    if (q.ExecuteNonQuery() != 1) throw new Exception("Missing seed row.");
                }
                tx.Commit(CommitMode.Immediate);
            }
            using (var query = new SqlCeCommand("SELECT Id FROM Entries WHERE Id=6299", db))
                if (!object.Equals(query.ExecuteScalar(), 6299)) throw new Exception("Missing last map.");
        }
        foreach (Operation operation in Enum.GetValues(typeof(Operation)))
        {
            string target = path + "." + operation + ".sdf";
            File.Copy(path, target);
            Write(target, encrypted, operation);
        }
    }

    public static void Write(string path, bool encrypted, Operation operation)
    {
        using (var db = new SqlCeConnection(Connection(path, encrypted)))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = new SqlCeCommand("", db, tx))
            {
                if (operation == Operation.BelowLimit || operation == Operation.AtLimit)
                {
                    q.CommandText = "UPDATE Entries SET Label='" + new string('\u754d', 965) + "' WHERE Id=3399";
                    if (q.ExecuteNonQuery() != 1) throw new Exception("Missing first shrink.");
                    int width = operation == Operation.AtLimit ? 948 : 949;
                    q.CommandText = "UPDATE Entries SET Label='" + new string('\u754e', width) + "' WHERE Id=3399";
                }
                else if (operation == Operation.TailShrink)
                    q.CommandText = "UPDATE Entries SET Label='" + new string('\u754e', 850) + "' WHERE Id=3400";
                else if (operation == Operation.Collapse) q.CommandText = "UPDATE Entries SET Label='abc' WHERE Id=3400";
                else if (operation == Operation.SplitDelete) q.CommandText = "DELETE FROM Entries WHERE Id=6300";
                else if (operation == Operation.Delete) q.CommandText = "DELETE FROM Entries WHERE Id=6299";
                else if (operation == Operation.Append) q.CommandText = "INSERT INTO Entries VALUES (6401,'new')";
                else
                {
                    if (operation != Operation.Middle)
                    {
                        q.CommandText = "UPDATE Entries SET Label='" + new string('\u754d', 980) + "' WHERE Id=6299";
                        if (q.ExecuteNonQuery() != 1) throw new Exception("Missing last update.");
                        q.CommandText = "UPDATE Entries SET Label='" + new string('\u754e', 980) + "' WHERE Id=4";
                        if (q.ExecuteNonQuery() != 1) throw new Exception("Missing first update.");
                    }
                    q.CommandText = "UPDATE Entries SET Label='" + new string('\u754f', 980) + "' WHERE Id=3399";
                }
                if (q.ExecuteNonQuery() != 1) throw new Exception("Missing map write.");
                if (operation == Operation.Revisit)
                {
                    q.CommandText = "UPDATE Entries SET Label='" + new string('\u7550', 980) + "' WHERE Id=6299";
                    if (q.ExecuteNonQuery() != 1) throw new Exception("Missing repeated update.");
                }
                tx.Commit(operation == Operation.Deferred ? CommitMode.Deferred : CommitMode.Immediate);
            }
        }
    }
}
