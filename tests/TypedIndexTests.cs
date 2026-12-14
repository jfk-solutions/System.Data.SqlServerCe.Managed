using System;
using System.Data;
using System.Data.SqlServerCe;

public static class TypedIndexTests
{
    static readonly string[] Names = { "G", "B", "V", "F", "R", "M", "D", "N", "T", "C", "A" };
    static readonly object[][] Values = {
        new object[] { new Guid("00112233-4455-6677-8899-aabbccddeeff"), new byte[] { 1, 2, 0 },
            new byte[] { 1, 2, 0 }, 1.25d, 1.25f, 1.25m, new DateTime(2000, 1, 2, 12, 0, 0),
            1.25m, true, "Ab", "Ab" },
        new object[] { new Guid("11223344-5566-7788-99aa-001122334455"), new byte[] { 0 },
            new byte[] { 1, 2 }, -2.5d, -2.5f, -2.5m, new DateTime(1899, 12, 31, 12, 0, 0),
            -2.5m, false, " ", " " }
    };

    public static void Create(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = c.CreateCommand())
            {
                q.CommandText = "CREATE TABLE Samples (Id int, G uniqueidentifier NOT NULL, B binary(12), " +
                    "V varbinary(12), F float, R real, M money, D datetime, N numeric(10,3), T bit, " +
                    "C nchar(6), A nvarchar(6), CONSTRAINT IXG PRIMARY KEY(G))";
                q.ExecuteNonQuery();
                for (int i = 1; i < Names.Length; i++)
                {
                    q.CommandText = "CREATE INDEX IX" + Names[i] + " ON Samples(" + Names[i] + ")";
                    q.ExecuteNonQuery();
                }
                for (int i = 0; i < Values.Length; i++)
                {
                    q.CommandText = "INSERT INTO Samples VALUES(" + i + ",@G,@B,@V,@F,@R,@M,@D,@N,@T,@C,@A)";
                    q.Parameters.Clear();
                    for (int j = 0; j < Names.Length; j++) q.Parameters.AddWithValue("@" + Names[j], Values[i][j]);
                    q.ExecuteNonQuery();
                }
            }
        }
    }

    // Only the original runtime creates these weights. The reader can use
    // them without knowing how to generate non-ASCII collation keys.
    public static void CreateLocalized(string cs)
    {
        using (var engine = new SqlCeEngine(cs + ";Locale Identifier=1033")) engine.CreateDatabase();
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = c.CreateCommand())
            {
                foreach (string sql in new[] {
                    "CREATE TABLE Labels (Title nvarchar(32), CONSTRAINT IXLabel PRIMARY KEY(Title))",
                    "INSERT INTO Labels VALUES('Zebra')", "INSERT INTO Labels VALUES('Bravo')",
                    "INSERT INTO Labels VALUES('\u00c4pfel')", "INSERT INTO Labels VALUES('Caf\u00e9')" })
                {
                    q.CommandText = sql;
                    q.ExecuteNonQuery();
                }
            }
        }
    }

    public static void CheckLocalized(string cs)
    {
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = new SqlCeCommand("Labels", c) { CommandType = CommandType.TableDirect, IndexName = "IXLabel" })
            {
                q.SetRange(DbRangeOptions.Default, new object[] { "A" }, new object[] { "D" });
                using (var r = q.ExecuteReader())
                {
                    if (!r.Read() || r.GetString(0) != "\u00c4pfel" ||
                        !r.Seek(DbSeekOptions.FirstEqual, "Bravo") || !r.Read() || r.GetString(0) != "Bravo" ||
                        !r.Read() || r.GetString(0) != "Caf\u00e9" || r.Read())
                        throw new Exception("Localized index range or seek failed.");
                }
            }
        }
    }

    public static void Check(string cs)
    {
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Typed index verification.");
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = new SqlCeCommand("SELECT Id FROM Samples ORDER BY G", c))
            using (var r = q.ExecuteReader())
                if (!r.Read() || r.GetInt32(0) != 1 || !r.Read() || r.GetInt32(0) != 0)
                    throw new Exception("SQL GUID order.");
            for (int j = 0; j < Names.Length; j++)
            using (var q = new SqlCeCommand("Samples", c) { CommandType = CommandType.TableDirect, IndexName = "IX" + Names[j] })
            using (var r = q.ExecuteReader())
            {
                for (int i = 0; i < Values.Length; i++)
                    if (!r.Seek(DbSeekOptions.FirstEqual, Values[i][j]) || !r.Read() || r.GetInt32(0) != i)
                        throw new Exception("Seek failed for " + Names[j] + " at " + i);
            }
        }
    }
}
