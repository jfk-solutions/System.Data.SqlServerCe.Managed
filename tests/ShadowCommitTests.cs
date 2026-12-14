using System.Data.SqlServerCe;
using System.Reflection;

internal static class ShadowCommitTests
{
    const string Switch = "System.Data.SqlServerCe.Managed.InPlaceShadowCommits";

    // A staged replacement closes the original stream. Check the handle so
    // this test cannot silently pass by falling back on every transaction.
    static FileStream Handle(SqlCeConnection db)
    {
        static object Get(object owner, string name) =>
            owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
        return (FileStream)Get(Get(Get(db, "file"), "Shared"), "Stream");
    }

    internal static void Run(string? output)
    {
        string prefix = output ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        AppContext.TryGetSwitch(Switch, out bool original);
        try
        {
            foreach (var mode in new[] { "", ";Password=Shadow123", ";Password=Shadow123;Encryption Mode=Engine Default" })
            {
                string path = prefix + ".shadow" + (mode == "" ? 0 : mode.Contains("Default") ? 4 : 3) + ".sdf";
                string control = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
                if (File.Exists(path)) throw new IOException("Shadow test requires a fresh file.");
                try
                {
                    string Options(string file) => "Data Source=" + file + ";Mode=Exclusive" + mode;
                    using var engine = new SqlCeEngine(Options(path));
                    engine.CreateDatabase();
                    using (var seed = new SqlCeConnection(Options(path)))
                    {
                        seed.Open();
                        using var tx = seed.BeginTransaction();
                        using var q = new SqlCeCommand("CREATE TABLE Items (Id int PRIMARY KEY, V int)", seed, tx);
                        q.ExecuteNonQuery();
                        q.CommandText = "INSERT INTO Items VALUES(@id,0)";
                        var id = q.Parameters.AddWithValue("@id", 1);
                        for (int i = 1; i <= 256; i++)
                        {
                            id.Value = i;
                            q.ExecuteNonQuery();
                        }
                        tx.Commit(CommitMode.Immediate);
                    }
                    using (var file = new FileStream(path, FileMode.Append))
                        file.Write(new byte[65536]);
                    File.Copy(path, control);
                    foreach (bool fast in new[] { false, true })
                    {
                        AppContext.SetSwitch(Switch, fast);
                        using var db = new SqlCeConnection(Options(fast ? path : control));
                        db.Open();
                        void Change(string sql, bool rollback = false, bool eligible = true)
                        {
                            var before = Handle(db);
                            using var tx = db.BeginTransaction();
                            using var cmd = new SqlCeCommand(sql, db, tx);
                            if (cmd.ExecuteNonQuery() != 1) throw new Exception(sql);
                            if (rollback) tx.Rollback();
                            else tx.Commit(CommitMode.Immediate);
                            if (ReferenceEquals(before, Handle(db)) != (rollback || fast && eligible))
                                throw new Exception("Unexpected publication path for " + sql);
                        }
                        Change("UPDATE Items SET V=99 WHERE Id=2", rollback: true);
                        for (int i = 0; i < 6; i++) Change("UPDATE Items SET V=V+1 WHERE Id=7");
                        Change("DELETE FROM Items WHERE Id=8");
                        using var prior = new SqlCeCommand("UPDATE Items SET V=11 WHERE Id=3", db);
                        prior.ExecuteNonQuery();
                        Change("UPDATE Items SET V=12 WHERE Id=4", eligible: false);
                        Change("UPDATE Items SET V=13 WHERE Id=5");
                    }
                    if (!File.ReadAllBytes(control).AsSpan().SequenceEqual(File.ReadAllBytes(path)))
                        throw new Exception("Shadow commit changed the physical file layout.");
                    if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid shadow file.");
                    using var reopened = new SqlCeConnection(Options(path));
                    reopened.Open();
                    using var read = new SqlCeCommand("SELECT SUM(V) FROM Items", reopened);
                    if (read.ExecuteScalar() is not 42) throw new Exception("Wrong shadow data.");
                }
                finally
                {
                    File.Delete(control);
                    if (output == null) File.Delete(path);
                }
            }
        }
        finally { AppContext.SetSwitch(Switch, original); }
        Console.WriteLine("Exclusive shadow commits matched staged bytes across all three encryption settings.");
    }
}
