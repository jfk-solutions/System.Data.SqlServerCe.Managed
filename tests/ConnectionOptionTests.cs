using System;
using System.IO;
using System.Data.SqlServerCe;

// The same assertions run under .NET Framework with CE 4 and under .NET.
public static class ConnectionOptionTests
{
    static void Check(bool valid, string name)
    {
        if (!valid) throw new Exception("Connection option mismatch for " + name);
    }

    static void Reject(Action action, string key)
    {
        try { action(); }
        catch (ArgumentException e)
        {
            Check(e.GetType() == typeof(ArgumentException) && e.Message.Contains(key), key);
            return;
        }
        throw new Exception("Accepted invalid " + key);
    }

    static void Boundary(string key, int min, int max, Action<SqlCeConnectionStringBuilder, int> set)
    {
        var b = new SqlCeConnectionStringBuilder(key + "=" + min);
        Check(Equals(b[key], min), key);
        set(b, max);
        Check(Equals(b[key], max), key);
        var invalid = max == int.MaxValue ? new[] { min - 1 } : new[] { min - 1, max + 1 };
        foreach (int value in invalid)
        {
            string cs = "Data Source=test.sdf;" + key + "=" + value;
            Reject(() => set(b, value), key);
            Reject(() => b[key] = value.ToString(), key);
            Check(Equals(b[key], max), key);
            Reject(() => new SqlCeConnectionStringBuilder(cs), key);
            Reject(() => new SqlCeConnection(cs).Dispose(), key);
            Reject(() => new SqlCeEngine(cs).Dispose(), key);
        }
    }

    static int Locale(string path)
    {
        using (var stream = File.OpenRead(path))
        using (var reader = new BinaryReader(stream))
        {
            stream.Position = 40;
            return reader.ReadInt32();
        }
    }

    static void CheckLocales()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string copy = path + ".copy.sdf";
        string cs = "Data Source=" + path;
        try
        {
            foreach (int id in new[] { 0, 9, 9999, int.MaxValue })
            {
                using (var e = new SqlCeEngine(cs + ";Locale Identifier=" + id))
                {
                    try { e.CreateDatabase(); throw new Exception("Invalid locale accepted " + id); }
                    catch (SqlCeException ex)
                    {
                        Check(ex.NativeError == 25033 && ex.Errors[0].NumericErrorParameters[0] == id, "LCID error");
                    }
                }
                File.Delete(path);
            }
            foreach (int id in new[] { 127, 3072, 4096 })
            {
                using (var e = new SqlCeEngine(cs + ";Locale Identifier=" + id)) e.CreateDatabase();
                Check(Locale(path) == id, "Special LCID");
                File.Delete(path);
            }
            using (var e = new SqlCeEngine(cs)) e.CreateDatabase();
            int creationDefault = Locale(path);
            File.Delete(path);
            int source = creationDefault == 1033 ? 1031 : 1033;
            using (var e = new SqlCeEngine(cs + ";Locale Identifier=" + source))
            {
                e.CreateDatabase();
                e.Compact("Data Source=" + copy + ";Locale Identifier=0");
                Check(Locale(copy) == source, "Preserve locale");
                File.Delete(copy);
                e.Compact("Data Source=" + copy + ";Locale Identifier=1036");
                Check(Locale(copy) == 1036, "Change locale");
                File.Delete(copy);
                e.Compact("Data Source=" + copy);
                Check(Locale(copy) == creationDefault, "Default destination locale");
                e.Compact(null);
                Check(Locale(path) == source, "Explicit in-place locale");
                e.Compact("");
                Check(Locale(path) == creationDefault, "Empty destination locale");
                e.Compact(null);
                using (var plain = new SqlCeEngine(cs)) plain.Compact(null);
                Check(Locale(path) == creationDefault, "Default in-place locale");
            }
        }
        finally { File.Delete(copy); File.Delete(path); }
    }

    static void CheckCaseConversion()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Locale Identifier=1033";
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "CREATE TABLE Codes (Code nvarchar(10) PRIMARY KEY)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Codes VALUES ('ABC')";
                q.ExecuteNonQuery();
            }
            foreach (bool sensitive in new[] { true, false })
            {
                using (var engine = new SqlCeEngine(cs + ";Case Sensitive=" + sensitive))
                {
                    engine.Compact(null);
                    Check(engine.Verify(VerifyOption.Enhanced), "Rebuilt key");
                }
                using (var db = new SqlCeConnection(cs))
                using (var q = db.CreateCommand())
                {
                    db.Open();
                    q.CommandText = "SELECT COUNT(*) FROM Codes WHERE Code='abc'";
                    Check(Equals(q.ExecuteScalar(), sensitive ? 0 : 1), "Case conversion");
                }
            }
        }
        finally { File.Delete(path); }
    }

    public static void Run()
    {
        CheckLocales();
        CheckCaseConversion();
        Boundary("Max Database Size", 16, 4091, (b, n) => b.MaxDatabaseSize = n);
        Boundary("Temp File Max Size", 16, 4091, (b, n) => b.TempFileMaxSize = n);
        Boundary("Max Buffer Size", 256, 262140, (b, n) => b.MaxBufferSize = n);
        Boundary("Locale Identifier", 0, int.MaxValue, (b, n) => b.InitialLcid = n);
        Boundary("Autoshrink Threshold", 0, 100, (b, n) => b.AutoshrinkThreshold = n);
        Boundary("Default Lock Escalation", 50, int.MaxValue, (b, n) => b.DefaultLockEscalation = n);
        Boundary("Default Lock Timeout", 0, int.MaxValue, (b, n) => b.DefaultLockTimeout = n);
        Boundary("File Access Retry Timeout", 0, 30, (b, n) => b.FileAccessRetryTimeout = n);
        Boundary("Flush Interval", 1, 1000, (b, n) => b.FlushInterval = n);
        foreach (var key in new[] { "Encrypt Database", "Case Sensitive", "Enlist", "Persist Security Info" })
        {
            var b = new SqlCeConnectionStringBuilder(key + "=YeS");
            Check(b.ConnectionString == key + "=True", key);
            b[key] = " nO ";
            Check(b.ConnectionString == key + "=False", key);
            try { b[key] = "1"; throw new Exception("Accepted numeric boolean."); }
            catch (FormatException) { }
            foreach (object invalid in new object[] { 0, 1, -1, 1L, 1.0, DBNull.Value, new object() })
            {
                try { b[key] = invalid; throw new Exception("Accepted non-boolean object for " + key); }
                catch (NullReferenceException) { }
                Check(b.ConnectionString == key + "=False", key);
            }
            b[key] = true;
            b["Unknown Option"] = null;
            Check(b.ConnectionString == key + "=True", key);
            b[key == "Encrypt Database" ? "Encrypt" : key] = null;
            Check(!b.ShouldSerialize(key) && b.ConnectionString == "", key);
        }
        const string original = "DataSource=a.sdf;Case Sensitive=yes";
        var engine = new SqlCeEngine(original);
        Reject(() => engine.LocalConnectionString = "SSCE:Temp File Max Size=10", "Temp File Max Size");
        Check(engine.LocalConnectionString == original, "LocalConnectionString");
        engine.Dispose();
        Check(engine.LocalConnectionString == "", "Dispose");
        try { engine.LocalConnectionString = original; throw new Exception("Disposed engine accepted options."); }
        catch (ObjectDisposedException) { }
    }
}
