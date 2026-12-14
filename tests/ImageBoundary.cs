using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

// Opt-in because each invocation can allocate more than half a GiB.
public static class ImageBoundary
{
#if !NET
    public static void Main(string[] args) { Run(args[0], args[1]); }
#endif

    const int Limit = 579404880;

    public static void Run(string path, string action)
    {
        if (action != "read" && action != "write" && action != "reject") throw new ArgumentException("action");
        if (action != "read" && File.Exists(path)) throw new IOException("Expected a new database path.");
        var cs = "Data Source=" + path + ";Max Database Size=4091;Max Buffer Size=32768";
        using (var engine = new SqlCeEngine(cs))
        {
            if (action != "read") engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                if (action != "read")
                {
                    q.CommandText = "CREATE TABLE L (Id int, V image)";
                    q.ExecuteNonQuery();
                    var data = new byte[Limit + (action == "reject" ? 1 : 0)];
                    for (int i = 0; i < data.Length; i += 4080) data[i] = (byte)(i / 4080 % 253 + 1);
                    data[data.Length - 1] = 211;
                    q.CommandText = "INSERT INTO L VALUES (1,@v)";
                    q.Parameters.Add("@v", SqlDbType.Image).Value = data;
                    try
                    {
                        if (q.ExecuteNonQuery() != 1 || action == "reject") throw new Exception("Unexpected insert result.");
                    }
                    catch (SqlCeException ex)
                    {
                        if (action != "reject" || ex.NativeError != 0 || ex.HResult != unchecked((int)0x80030070)) throw;
                    }
                    q.Parameters.Clear();
                }
                else
                {
                    q.CommandText = "SELECT V FROM L";
                    using (var r = q.ExecuteReader())
                    {
                        if (!r.Read() || r.GetBytes(0, 0, null, 0, 0) != Limit) throw new Exception("Incorrect image length.");
                        var data = (byte[])r.GetValue(0);
                        for (int i = 0; i < Limit; i += 4080)
                            if (data[i] != (byte)(i / 4080 % 253 + 1)) throw new Exception("Bad block at " + i);
                        if (data[Limit - 1] != 211) throw new Exception("Missing final byte.");
                    }
                }
                q.CommandText = "SELECT COUNT(*) FROM L";
                if (!Equals(q.ExecuteScalar(), action == "reject" ? 0 : 1)) throw new Exception("Unexpected row count.");
            }
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid image file.");
        }
        Console.WriteLine("IMAGE boundary passed for " + action);
    }
}
