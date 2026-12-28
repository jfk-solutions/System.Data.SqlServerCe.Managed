using System;
using System.Collections.Generic;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;

public static class AlterConversionMatrix
{
    static string Format(object value)
    {
        if (value is byte[]) return BitConverter.ToString((byte[])value);
        if (value is DateTime) return ((DateTime)value).ToString("O", CultureInfo.InvariantCulture);
        if (value is double) return BitConverter.ToString(BitConverter.GetBytes((double)value));
        if (value is float) return BitConverter.ToString(BitConverter.GetBytes((float)value));
        if (value is string) return "'" + (string)value + "'";
        if (value is DBNull) return "NULL";
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    // The same source runs under CE 4 on .NET Framework and on all managed platforms.
    public static void Verify(string reference)
    {
        var expected = File.ReadAllLines(reference);
        var actual = Run();
        if (expected.Length != actual.Length) throw new Exception("Incomplete ALTER COLUMN reference");
        for (int i = 0; i < actual.Length; i++)
            if (actual[i] != expected[i])
                throw new Exception("ALTER COLUMN expected " + expected[i] + ", got " + actual[i]);
        Console.WriteLine("ALTER COLUMN matched {0} reference conversions.", actual.Length);
    }

    public static string[] Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string[] types = { "int", "bigint", "smallint", "tinyint", "bit", "numeric(12,3)", "money",
            "real", "float", "datetime", "nvarchar(50)", "nchar(6)", "varbinary(20)", "binary(4)",
            "uniqueidentifier", "ntext", "image" };
        string[] literals = { "-123", "3000000000", "123", "23", "1", "-123.456", "123.4567", "12.75", "-12.75",
            "'2020-03-04 15:16:17.123'", "'123'", "'-17'", "0x01020304", "0x01020304",
            "'11223344-5566-7788-9900-aabbccddeeff'", "'abc'", "0x01020304" };
        string[] edges = { "money", "bit", "tinyint", "numeric(4,2)", "datetime", "nvarchar(3)" };
        var results = new List<string>();
        try
        {
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var cmd = db.CreateCommand())
            {
                db.Open();
                Action<string, string, string[]> probe = (source, literal, targets) =>
                {
                    cmd.CommandText = "CREATE TABLE Probe (V " + source + ")";
                    cmd.ExecuteNonQuery();
                    cmd.CommandText = "INSERT INTO Probe VALUES (" + literal + ")";
                    cmd.ExecuteNonQuery();
                    cmd.CommandText = "SELECT V FROM Probe";
                    var before = cmd.ExecuteScalar() ?? DBNull.Value;
                    foreach (var target in targets)
                    using (var tx = db.BeginTransaction())
                    using (var q = new SqlCeCommand("", db, tx))
                    {
                        string result;
                        try
                        {
                            q.CommandText = "ALTER TABLE Probe ALTER COLUMN V " + target;
                            q.ExecuteNonQuery();
                            q.CommandText = "SELECT V FROM Probe";
                            result = Format(q.ExecuteScalar() ?? DBNull.Value);
                        }
                        catch (SqlCeException e) { result = e.NativeError + "/" + e.HResult; }
                        results.Add(source + " " + literal + " > " + target + "|" + result);
                        tx.Rollback();
                        var restored = cmd.ExecuteScalar() ?? DBNull.Value;
                        if (before.GetType() != restored.GetType() || Format(before) != Format(restored))
                            throw new Exception("ALTER rollback changed " + source + " after conversion to " + target);
                    }
                    cmd.CommandText = "SELECT COUNT(*) FROM Probe";
                    if (!Equals(cmd.ExecuteScalar(), 1)) throw new Exception("ALTER rollback lost a row.");
                    cmd.CommandText = "DROP TABLE Probe";
                    cmd.ExecuteNonQuery();
                };
                for (int i = 0; i < types.Length; i++)
                    probe(types[i], literals[i], types);
                foreach (string source in types) probe(source, "NULL", types);
                foreach (string source in new[] { "nchar(16)", "nvarchar(16)" })
                    foreach (string text in new[] { "123", "1", "0", "2", "-17", "-1", "+1", "1.25", "12.50",
                        "1234", "abc", "true", "false", " 123 ", "123 ", "", "0.00", "3000000000", "490101", "500101" })
                        probe(source, "'" + text + "'", edges);
                foreach (string source in new[] { "int", "bigint" })
                    foreach (string days in new[] { "-657435", "-657434", "-53691", "-53690", "-53689", "-53688",
                        "2958463", "2958464", "2958465", "2958466" })
                        probe(source, days, edges);
                foreach (string text in new[] { "123", "1234", "12345", "123  ", "true ", "1.230" })
                    probe("nvarchar(5)", "'" + text + "'", edges);
                foreach (string source in new[] { "money", "float", "real", "datetime", "uniqueidentifier" })
                    probe(source, literals[Array.IndexOf(types, source)], new[] { "nvarchar(3)" });
            }
        }
        finally { File.Delete(path); }
        return results.ToArray();
    }
}
