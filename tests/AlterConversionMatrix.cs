using System;
using System.Collections.Generic;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;

public static class AlterConversionMatrix
{
    static object ReadOriginal(SqlCeCommand command, string source)
    {
        if (!source.StartsWith("numeric(", StringComparison.Ordinal)) return command.ExecuteScalar() ?? DBNull.Value;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new Exception("Missing original row.");
            return reader.IsDBNull(0) ? (object)DBNull.Value : reader.GetSqlDecimal(0);
        }
    }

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
    public static void Verify(string reference, bool managed)
    {
        var expected = File.ReadAllLines(reference);
        var actual = Run();
        if (expected.Length != actual.Length) throw new Exception("Incomplete ALTER COLUMN reference");
        int guards = 0;
        for (int i = 0; i < actual.Length; i++)
        {
            // An optional third field identifies a managed rejection of a CE
            // conversion that produces an unreadable or wrapped value.
            var fields = expected[i].Split('|');
            if (fields.Length == 3)
            {
                if (fields[2] != "25901/-2147467259") throw new Exception("Unexpected overflow guard");
                expected[i] = fields[0] + "|" + fields[managed ? 2 : 1];
                guards++;
            }
            if (actual[i] != expected[i])
                throw new Exception("ALTER COLUMN expected " + expected[i] + ", got " + actual[i]);
        }
        if (guards != 6) throw new Exception("Unexpected number of overflow guards.");
        Console.WriteLine("ALTER COLUMN verified {0} cases including {1} provider differences.", actual.Length, guards);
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
                    var before = ReadOriginal(cmd, source);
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
                            if (target.StartsWith("numeric(", StringComparison.Ordinal))
                            {
                                using (var reader = q.ExecuteReader())
                                {
                                    if (!reader.Read()) throw new Exception("ALTER lost a row.");
                                    try { result = reader.IsDBNull(0) ? "NULL" : reader.GetSqlDecimal(0).ToString(); }
                                    catch (OverflowException) { result = "ReadOverflow"; }
                                }
                            }
                            else result = Format(q.ExecuteScalar() ?? DBNull.Value);
                        }
                        catch (SqlCeException e) { result = e.NativeError + "/" + e.HResult; }
                        results.Add(source + " " + literal + " > " + target + "|" + result);
                        tx.Rollback();
                        var restored = ReadOriginal(cmd, source);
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
                string[] numbers = { "numeric(1,0)", "numeric(3,2)", "numeric(6,3)", "numeric(18,0)",
                    "numeric(28,9)", "numeric(38,10)", "int", "bigint", "tinyint", "money", "nvarchar(50)" };
                foreach (string value in new[] { "0.00001", "-0.00001", "0.005", "-0.005", "1.5", "-1.5",
                    "9.995", "-9.995", "255.99999", "999.99999", "2147483647.5", "-2147483648.5",
                    "922337203685477.58075", "-922337203685477.58085", "9223372036854775807.5", "-9223372036854775808.5" })
                {
                    probe("numeric(28,5)", value, numbers);
                    probe("nvarchar(50)", "'" + value + "'", numbers);
                }
                foreach (string value in new[] { "0.00005", "-0.00005", "1.00015", "-1.00015", "1.00025", "-1.00025",
                    "922337203685477.58074", "-922337203685477.58086", "922337203685477.5808", "-922337203685477.5809",
                    "922337203685477", "922337203685478", "1000000000000000", "999999999999999.9", "9999999999999999" })
                {
                    probe("numeric(28,5)", value, new[] { "money" });
                    probe("nvarchar(50)", "'" + value + "'", new[] { "money" });
                    probe("nvarchar(" + value.Length + ")", "'" + value + "'", new[] { "money" });
                }
                foreach (string value in new[] { "0.000049999", "0.000050000", "0.000050001", "-0.000050001",
                    "1.000250001", "-1.000250001", "0.000059999", "0.000099999" })
                {
                    probe("numeric(38,18)", value, new[] { "money" });
                    probe("numeric(38,33)", value, new[] { "money" });
                }
                foreach (string value in new[] { "-0.12344", "-0.12345", "-0.12349", "-0.12344999", "-0.12345999",
                    "0.12344999", "0.12345999", "922337203685477.58075", "-922337203685477.58085",
                    "922337203685477.580700", "9223372036854775808", "92233720368547758.08", "$1.23", "1,234.56",
                    " 1.23 ", "1.23 ", " 1.23", "(1.23)", ".25", "-.25", "+.25", "1.", "12.3.4", "1e2" })
                    probe("nvarchar(" + value.Length + ")", "'" + value + "'", new[] { "money" });
            }
        }
        finally { File.Delete(path); }
        return results.ToArray();
    }
}
