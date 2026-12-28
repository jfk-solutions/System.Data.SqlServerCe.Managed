using System;
using System.Collections.Generic;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;

public static class TextConversionMatrix
{
    // The same source runs under CE 4 on .NET Framework and on all managed platforms.
    public static void Verify(string reference, bool integers)
    {
        var expected = File.ReadAllLines(reference);
        var actual = integers ? Integers() : Money();
        if (expected.Length != actual.Length) throw new Exception("Incomplete conversion reference");
        for (int i = 0; i < actual.Length; i++)
            if (actual[i] != expected[i])
                throw new Exception("Text conversion expected " + expected[i] + ", got " + actual[i]);
        Console.WriteLine("Text to {0} matched {1} reference conversions.", integers ? "integer" : "money", actual.Length);
    }

    public static string[] Money()
    {
        return RunCases(new[] {
            "", " ", "  0 ", ".", "+", "-", "-.", "+.", "0.", ".1", "-.1", "1.5", "1,5", "1.000,25",
            "12,34.56", "1,,2", ",123", ",.25", "1,", "1,.23", "1.2,3", "1 000", "1 2.3", "1.23 4",
            "$", "$1", "1$", "$ 1", "1 $", "1-$", "$-1", "-$1", "$+1", "+$1", "- $ 1", "$ - 1",
            "- 1", "+ 1", "1+", "1-", "(1)", "($1)", "$$1", "$1$", "1$2", "--1", "+-1",
            "\u20ac1.25", "1.25\u20ac", "\u00a31", "\u00a51", "\u20b91", "\u20bd1", "\u00a41", "\u00a21",
            "\u20a91", "\u20aa1", "\uff041", "USD 1", "EUR 1", "1\u00a0234.56", "\u00a01.50\u00a0",
            "1.2,34", "1.23,4", "1.23,45", "1.234,5", "1.2345,6", "1.23456,7", "1.2,3,4",
            "1.,23", "1.2,", ",", ",,", ",,1", "1,2,3", "1,23,456", "1,2.3,4", "1,234,567.89",
            "1, 2", "1 ,2", "$ ,12", ",-1", ",$1", "1.2,,3", "\u00091.5\u0009", "\u000a1.5",
            "1,2345", "1,23456", "1234,567", "12345,6", "1234567,890", "1,234,5", "1,234,56",
            "12,3456,789", "1,234.5,6", "1,234.56,7", "1,23.4,5", "12,3.45", "123.4,5", "1234.5,6",
            "1234.,5", "12.3,4", "12.34,5", "123,45", "1234,5", "12,345.67", "1234,567.89",
            "\u20a01", "\u20a11", "\u20a21", "\u20a31", "\u20a41", "\u20a51",
            "\u20a61", "\u20a71", "\u20a81", "\u20ab1", "\u20ad1", "\u20ae1",
            "\u20af1", "\u20b01", "\u20b11", "\u20b21", "\u20b31", "\u20b41",
            "\u20b51", "\u20b61", "\u20b71", "\u20b81", "\u20ba1", "\u20bb1",
            "\u20bc1", "\u20be1", "\u20bf1", "\u20c01", "\u20ff1", "\u0e3f1",
            "\uffe51", "\u01921", "\u09f31", "\u060b1", "\u058f1",
            "123456,789", "12345678,9", "123456789,0", "1234567890,1", "12345678901,2", "123456789012,3",
            "1,234567,890", "1,2345678,90", "1,2345,67", "1234567,89,0", "1.234567,8", "0000,1", "00001,2",
            "\u20c11", "\u20cf1", "\u20d01", "\u09f21", "\u09fb1", "\u0af11", "\u0bf91", "\u17db1", "\ufdfc1",
            "\u0009", "\u00a0", "$- 1.00", "1234567,8", "0000000,1", "1234567,890,123", "1234567,8901", "1234567,", "1234567,.8",
            "123456.7,8", "12345.67,8", "1234.567,8", "123.4567,8", "1,23.45,6", "1,2.34,5", "1.2,345,6",
            "1,234,567,890", "1,234,567,890,123", "1.2345,", "1.23456,", "1.234567890,1", "1e2", "1.2.3", "123abc", "0x12", "NaN", "1.1234", "1.12345", "-1.12345", "-0.00005",
            "0.99999", "1.12349a", "1.123456789", "1.123456789012345678901234567890123456789",
            "922337203685477.5807", "-922337203685477.5808", "922337203685477.5808", "-922337203685477.5809",
            "999999999999999999999999999999999999", "000000000000000000000000000000000001" }, new[] { "money" }, "nchar(50)");
    }

    public static string[] Integers()
    {
        return RunCases(new[] {
            "", " ", "  0 ", "+", "-", "-0", "+0", "00", "1", "2", "-1", "+1", "+ 1", "- 1", "1-", "1+",
            " 123 ", "1 2", "1,234", ".5", "1.0", "1e2", "0x12", "$1", "abc", "True", "true ", " false", "FALSE",
            "1 ", " 1", "  ", "TRUE ", "TrUe", "0 ", "000 ", " 01", "- 0", "0-", "0.0", "1.00", "1.", ".0",
            "1.5", "-0.5", "2.5", "3,4", "1,,2", ",1", "1,", "1 234", "1,23,4", "1e-1", "12e+1", "1E0", "1.2e2",
            "1e-2", "1e100", "-1e100", "1E", "1d2", "2D+1", "1e 2", "1 e2", "1e2-", "1e2.0", "1e999999",
            "(1)", "( 1 )", "($1)", "$-1", "-$1", "$ 1", "1$", "1 $", "1- ", "- 1-", "1 +", "++0", "1 2 3",
            "\u20ac1", "\u00a31", "\u00a51", "1\u00a0", "1\u00a02", "1  2", "1\t2", "1 2 ", "0 0", "0042",
            "5e-1", "6e-1", "15e-1", "25e-1", "35e-1", "-5e-1", "-6e-1", "-15e-1", "1e-500",
            "-0e5", "0e500", "1,23e2", "1e2,3", "$1e2", "1e2$", "1e-1-", "(1e2)", "10e-1",
            "21474836474e-1", "21474836475e-1", "21474836476e-1", "-21474836485e-1", "9e9223372036854775808",
            "0e10", "0e100", "0e308", "0e309", "0e310", "1e1000000", "1e2147483647", "1e2147483648",
            "1e9999999999", "1e999999999999999", "1e00000000000000001", "1e-9999999999", "0e-500",
            "10000e-1", "1D-3", "( 12)", "(12 )", "  -  42 ", "Infinity", "NaN", "1E+2", "1e+",
            "0e2", "0e3", "0e4", "0e6", "0e9", "0e11", "0e15", "0e18", "0e19", "0e20",
            "1e9999999", "1e10000000", "1e99999999", "1e100000000", "1e999999999", "1e1000000000",
            "1e2147483646", "1e2147483640", "1e2000000000", "1e-2147483646", "1e-2147483647", "1e-2147483648",
            "1e1000000001", "1e1000000009", "1e1000000010", "1e1073741824", "1e1500000000", "1e-1000000001",
            "1e1073741823", "1e1073741820", "1e1073741819", "1e1073741800", "1e1050000000", "1e-1073741824",
            "255", "256", "-255", "-256", "32767", "32768", "-32768", "-32769", "65535",
            "2147483647", "2147483648", "-2147483648", "-2147483649", "4294967295", "4294967296",
            "9223372036854775807", "9223372036854775808", "-9223372036854775808", "-9223372036854775809",
            "18446744073709551615", "999999999999999999999999999999999999", "000000000000000000000000000001",
            "999999999999999999999999a", "256a", "-1a", "++1", "+-1", "--1",
            "\t1", "1\t", "\n1", "1\n", "\u00a01", "\uff11", "\u0661", "\u22121"
        }, new[] { "bit", "tinyint", "smallint", "int", "bigint" }, "nvarchar(50)");
    }

    static string[] RunCases(string[] inputs, string[] targets, string source)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        var results = new List<string>();
        try
        {
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                foreach (var text in inputs)
                {
                    string literal = "N'" + text + "'";
                    string label = text;
                    foreach (char c in text)
                        if (c > 127 || c < 32) label = label.Replace(c.ToString(), "U+" + ((int)c).ToString("X4") + " ");
                    q.CommandText = "CREATE TABLE Samples (V " + source + ")";
                    q.ExecuteNonQuery();
                    q.CommandText = "INSERT INTO Samples VALUES (" + literal + ")";
                    q.ExecuteNonQuery();
                    foreach (string target in targets)
                    foreach (string mode in new[] { "CAST", "CONVERT", "ALTER" })
                    using (var tx = db.BeginTransaction())
                    using (var cmd = new SqlCeCommand("", db, tx))
                    {
                        string result;
                        try
                        {
                            if (mode == "ALTER")
                            {
                                cmd.CommandText = "ALTER TABLE Samples ALTER COLUMN V " + target;
                                cmd.ExecuteNonQuery();
                                cmd.CommandText = "SELECT V FROM Samples";
                            }
                            else cmd.CommandText = mode == "CAST" ? "SELECT CAST(" + literal + " AS " + target + ")"
                                : "SELECT CONVERT(" + target + ",V) FROM Samples";
                            object value = cmd.ExecuteScalar() ?? DBNull.Value;
                            if (value is DBNull) throw new Exception("Unexpected NULL for " + label);
                            result = target == "money" ? ((decimal)value).ToString("0.0000", CultureInfo.InvariantCulture)
                                : value.GetType().Name + " " + Convert.ToString(value, CultureInfo.InvariantCulture);
                        }
                        catch (SqlCeException e) { result = e.NativeError + "/" + e.HResult; }
                        results.Add((target == "money" ? "" : target + " ") + mode + " '" + label + "'|" + result);
                        tx.Rollback();
                    }
                    q.CommandText = "DROP TABLE Samples";
                    q.ExecuteNonQuery();
                }
            }
        }
        finally { File.Delete(path); }
        return results.ToArray();
    }
}
