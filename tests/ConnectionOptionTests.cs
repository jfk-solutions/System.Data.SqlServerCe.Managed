using System;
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

    public static void Run()
    {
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
