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
        var expected = WithWrites(reference);
        var actual = integers ? Integers() : Money();
        if (expected.Length != actual.Length) throw new Exception("Incomplete conversion reference");
        for (int i = 0; i < actual.Length; i++)
            if (actual[i] != expected[i])
                throw new Exception("Text conversion expected " + expected[i] + ", got " + actual[i]);
        Console.WriteLine("Text to {0} matched {1} reference conversions.", integers ? "integer" : "money", actual.Length);
    }

    public static string[] Money()
    {
        return RunCases(MoneyInputs, new[] { "money" }, "nchar(50)");
    }

    static readonly string[] MoneyInputs = {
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
            "999999999999999999999999999999999999", "000000000000000000000000000000000001",
            "1\t", "1\n", "1\v", "1\f", "1\r", "1\u001c", "1\u001f", "1\u0085", "1\u00a0", "1\u1680", "1\u180e",
            "1\u2000", "1\u2001", "1\u2002", "1\u2003", "1\u2004", "1\u2005", "1\u2006", "1\u2007", "1\u2008",
            "1\u2009", "1\u200a", "1\u200b", "1\u2028", "1\u2029", "1\u202f", "1\u205f", "1\u3000", "1\ufeff",
            "\u0085", "\u180e", "\u180e1", "\u30001", "1\t2", "$\t1", "1.23456\t", "1.5 \t\u00a0 ", "$1\t",
            "  -1.23456\u3000", "1 \u0085\t"
    };

    public static void VerifyVariableMoney(string reference)
    {
        // Every input is shorter than 50 characters. Only the literal CAST
        // and INSERT fill the declared source buffer in these cases.
        var expected = WithWrites(reference);
        var actual = RunCases(MoneyInputs, new[] { "money" }, "nvarchar(50)", true);
        if (actual.Length != expected.Length) throw new Exception("Incomplete variable money comparison");
        for (int i = 0; i < actual.Length; i++)
        {
            string entry = expected[i];
            if (!entry.StartsWith("CAST ", StringComparison.Ordinal) && !entry.StartsWith("INSERT '", StringComparison.Ordinal)
                && !entry.EndsWith("|25901/-2147467259", StringComparison.Ordinal))
                entry = entry.Substring(0, entry.IndexOf('|')) + "|25906/-2147467259";
            if (actual[i] != entry) throw new Exception("Variable money expected " + entry + ", got " + actual[i]);
        }
        Console.WriteLine("Verified {0} variable-width money cases.", actual.Length);
    }

    static readonly string[] NumericInputs = {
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
    };

    public static string[] Integers()
    {
        return RunCases(NumericInputs, new[] { "bit", "tinyint", "smallint", "int", "bigint" }, "nvarchar(50)");
    }

    public static void VerifyFloating(string reference, bool managed)
    {
        var expected = WithWrites(reference);
        var thread = System.Threading.Thread.CurrentThread;
        var culture = thread.CurrentCulture;
        if (!managed)
        {
            CheckFloating(expected, Floating(), culture.Name, false);
            return;
        }
        try
        {
            foreach (string name in new[] { "en-US", "de-DE" })
            {
                thread.CurrentCulture = CultureInfo.GetCultureInfo(name);
                CheckFloating(expected, Floating(), name, true);
            }
        }
        finally { thread.CurrentCulture = culture; }
    }

    static void CheckFloating(string[] expected, string[] actual, string culture, bool managed)
    {
        if (actual.Length != expected.Length) throw new Exception("Incomplete floating-point reference");
        // Compare each native run to a complete observed result set. Do not
        // accept a mixture of the two behaviors at extreme exponents.
        int primary = 0, alternate = 0, failures = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            var fields = expected[i].Split('|');
            string result = fields[1];
            if (fields.Length == 4 && fields[2] == "de-DE" && culture == "de-DE")
                result = fields[3];
            if (fields.Length == 4 && fields[2] == "alternate")
            {
                if (actual[i] == fields[0] + "|" + result) primary++;
                else if (!managed && actual[i] == fields[0] + "|" + fields[3])
                {
                    alternate++;
                    continue;
                }
            }
            if (actual[i] != fields[0] + "|" + result)
            {
                Console.WriteLine("Floating mismatch: " + actual[i] + " expected " + result);
                failures++;
            }
        }
        if (failures != 0) throw new Exception("Floating-point mismatches: " + failures);
        if (primary != 162 && alternate != 162) throw new Exception("Inconsistent extreme exponent results");
        Console.WriteLine("Verified {0} floating-point cases in {1}, {2} extreme exponent results.",
            expected.Length, culture, alternate == 0 ? "standard" : "alternate");
    }

    public static string[] Floating()
    {
        var inputs = new List<string>(NumericInputs) {
            ".", ".e1", "1.2.3", "1.23-", "1.234,5", "1.2,3", "1,234.56", "1.5d2", "1.e2", ".1e-2",
            "-0.0", "0e-1", "-0e-100", "-1e-500", "-Infinity", "+Infinity", "nan", "-nan", "1.#INF",
            "1e37", "1e38", "1e39", "1e-37", "1e-38", "1e-39", "1e-44", "1e-45", "1e-46", "-1e-46",
            "3.4028234e38", "3.4028235e38", "3.4028236e38", "1.17549435e-38", "1.40129846e-45",
            "16777216", "16777217", "16777219", "9007199254740991", "9007199254740992", "9007199254740993",
            "1e307", "1e308", "1e309", "-1e309", "1e-307", "1e-308", "1e-309", "1e-320", "1e-323", "1e-324",
            "4.9406564584124654e-324", "2.2250738585072014e-308", "1.7976931348623157e308", "1.7976931348623159e308",
            "0e128", "0e150", "0e199", "0e200", "0e240", "0e250", "0e254", "0e255", "0e256", "0e257",
            "0e300", "0e301", "0e302", "0e303", "0e304", "0e305", "0e306", "0e307", "-0e308", "0.0e308",
            "1e-300", "1e-301", "1e-302", "1e-303", "1e-304", "1e-305", "1e-306", "1e-310", "1e-311",
            "1.7976931348623158e308", "1.000000059604644775390625", "-1.0000000596046448",
            "1.234,56", "1,23.45", "1,2.3", "1.2,3.4", "1,2,3", "1.234.567", "1.234.567,89",
            "1,234,567.89", "1 234,56", "1 234.56", "1,2,3.4", ",5", ".5,1", "1.2,", ".1.2", "1..2",
            "\u20ac1.50", "\u20ac1,50", "1,50\u20ac", "$1.50", "$1,50", "\u00a31.50", "\u00a51.50",
            "00e256", "0.0e256", "0.00e256", "-0e256", "1.0e-307", "10e-308", "0.1e-306", "-1e-307",
            "2e-307", "3e-307", "4e-307", "5e-307", "6e-307", "7e-307", "8e-307", "9e-307", "1.1e-307",
            "0.1", "0.01", "0.1234567890123456789", "3.14159265358979323846264338327950288", "1.0000000596046448"
        };
        return RunCases(inputs.ToArray(), new[] { "real", "float" }, "nvarchar(50)");
    }

    static readonly string[] Modes = { "CAST", "CONVERT", "ALTER", "INSERT", "UPDATE", "INSERT SELECT" };
    static string[] WithWrites(string reference)
    {
        // For each input, the CE write results agree with ALTER, including
        // the HRESULT (which can differ from CAST for the same native error).
        var results = new List<string>();
        foreach (var line in File.ReadAllLines(reference))
        {
            results.Add(line);
            int start = line.IndexOf("ALTER '", StringComparison.Ordinal);
            if (start < 0) continue;
            for (int i = 3; i < Modes.Length; i++)
                results.Add(line.Substring(0, start) + Modes[i] + line.Substring(start + "ALTER".Length));
        }
        return results.ToArray();
    }

    public static void VerifyDates(string reference)
    {
        const string prefix = "CAST('";
        var inputs = new List<string>();
        var expected = new List<string>();
        foreach (var line in File.ReadAllLines(reference))
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            int end = line.IndexOf("' AS datetime)|", StringComparison.Ordinal);
            if (end < 0) continue;
            string text = line.Substring(prefix.Length, end - prefix.Length);
            inputs.Add(text);
            string result = line.Substring(line.IndexOf('|'));
            foreach (var mode in Modes) expected.Add("datetime " + mode + " '" + text + "'" + result);
        }
        var actual = RunCases(inputs.ToArray(), new[] { "datetime" }, "nvarchar(50)");
        if (inputs.Count != 110 || expected.Count != actual.Length) throw new Exception("Incomplete datetime cases");
        for (int i = 0; i < actual.Length; i++)
            if (actual[i] != expected[i])
                throw new Exception("Expected " + expected[i] + ", got " + actual[i]);
        Console.WriteLine("Verified {0} datetime text conversions.", actual.Length);
    }

    public static void VerifyNumerics(string reference, bool managed)
    {
        // All six statements produced identical values or errors in CE.
        // Store one reference per declaration and input, checking every mode.
        var expected = File.ReadAllLines(reference);
        var actual = Numerics();
        if (expected.Length * Modes.Length != actual.Length)
            throw new Exception("Incomplete numeric reference");
        int index = 0, guards = 0;
        foreach (var row in expected)
        {
            int split = row.IndexOf(' ');
            string suffix = row.Substring(split);
            if (suffix.EndsWith("|ReadOverflow", StringComparison.Ordinal))
            {
                if (managed) suffix = suffix.Replace("|ReadOverflow", "|25901/-2147467259");
                guards++;
            }
            foreach (var mode in Modes)
            {
                string entry = row.Substring(0, split) + " " + mode + suffix;
                if (entry != actual[index]) throw new Exception("Expected " + entry + ", got " + actual[index]);
                index++;
            }
        }
        if (guards != 2) throw new Exception("Unexpected numeric overflow guard count.");
        Console.WriteLine("Verified {0} numeric conversions including {1} guarded overflows.",
            actual.Length, guards * Modes.Length);
    }

    public static string[] Numerics()
    {
        return RunCases(new[] {
            "", " ", "   ", "+", "-", "-0", "+0", "00", "1", "2", "-1", "+1", "+ 1", "- 1", "1-", "1+",
            " 123 ", "1 2", "1,234", ".5", "1.0", "1e2", "0x12", "$1", "abc", "True", "false",
            "1 ", " 1", "000 ", " 01", "- 0", "0-", "0.0", "1.00", "1.", ".0", ".", "-.", "+.", "1.2.3",
            "1.5", "-0.5", "2.5", "3,4", "1,,2", ",1", "1,", "1 234", "1,23,4", "1e-1", "1E0", "1.2e2",
            "1d2", "1,234.56", "1.234,56", "(1)", "($1)", "$-1", "-$1", "$ 1", "1$", "1 $", "1- ", "- 1-", "1 +",
            "++1", "+-1", "--1", "\t1", "1\t", "\n1", "1\n", "\u00a01", "\uff11", "\u0661", "\u22121",
            "0.0049", "0.005", "-0.005", "0.015", "-0.015", "1.2345", "-1.2345", "9.995", "-9.995", "99.99",
            "0.99999999999999999999999999999999999999", "12345678901234567890123456789012345678",
            "123456789012345678901234567890123456789", "000000000000000000000000000000000000000001",
            "0.123456789012345678901234567890123456789", "0.000000000000000000000000000000000000005",
            "1.2349999999999999999999999999999999999", "1.23499999999999999999999999999999999999999",
            "12.123456789012345678901234567890123456", "12345678901234567890.123456789012345678",
            "00000000000000000000000000000000000000000000000000",
            "00000000000000000000012345678901234567890123456789", "000012345678901234567890123456789012345678",
            "1.00000000000000000000000000000000000000", "1.000000000000000000000000000000000000000",
            "0.000000000000000000000000000000000000000", ".00000000000000000000000000000000000001",
            "0.00000000000000000000000000000000000001", "-.00000000000000000000000000000000000001",
            "1.23456789012345678901234567890123456789", "1.234567890123456789012345678901234567890",
            "000000000000000000000000000000000000000000.12",
            "999999999999999999999999999999999999999x", "999999999999999999999999999999999999999.",
            "\t", "\n", "\u00a0", " + ", " - ", " . ", "  +.25 ", "+.1", " .25 ", "-.25  ", "1 .5", "1. 5", ". 5",
            "0.0000000005", "0.0000000015", "-0.0000000015", "123456789.123456789", "1.00000000000000000000000000000"
        }, new[] { "numeric(3,2)", "numeric(18,9)", "numeric(28,0)", "numeric(38,0)", "numeric(38,18)", "numeric(38,38)" }, "nvarchar(50)");
    }

    static string ReadNumber(SqlCeCommand command)
    {
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new Exception("Missing numeric result.");
            try
            {
                var number = reader.GetSqlDecimal(0);
                return number.Precision + ":" + number.Scale + ":" + number;
            }
            catch (OverflowException) { return "ReadOverflow"; }
        }
    }

    static string[] RunCases(string[] inputs, string[] targets, string source, bool updateFromColumn = false)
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
                bool numeric = targets[0].StartsWith("numeric(", StringComparison.Ordinal);
                // Each write rolls back, so the destination stays empty.
                for (int i = 0; i < targets.Length; i++)
                {
                    q.CommandText = "CREATE TABLE Converted" + i + " (V " + targets[i] + ")";
                    q.ExecuteNonQuery();
                }
                foreach (var text in inputs)
                {
                    string literal = "N'" + text + "'";
                    string label = text;
                    foreach (char c in text)
                        if (c > 127 || c < 32) label = label.Replace(c.ToString(), "U+" + ((int)c).ToString("X4") + " ");
                    q.CommandText = "CREATE TABLE Samples (V " + source + (updateFromColumn ? ", Amount money)" : ")");
                    q.ExecuteNonQuery();
                    q.CommandText = "INSERT INTO Samples (V) VALUES (" + literal + ")";
                    q.ExecuteNonQuery();
                    foreach (string target in targets)
                    foreach (string mode in Modes)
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
                            else if (mode == "UPDATE" && updateFromColumn)
                            {
                                cmd.CommandText = "UPDATE Samples SET Amount = V";
                                cmd.ExecuteNonQuery();
                                cmd.CommandText = "SELECT Amount FROM Samples";
                            }
                            else if (mode == "INSERT" || mode == "UPDATE" || mode == "INSERT SELECT")
                            {
                                string destination = "Converted" + Array.IndexOf(targets, target);
                                if (mode == "UPDATE")
                                {
                                    cmd.CommandText = "INSERT INTO " + destination + " VALUES (NULL)";
                                    cmd.ExecuteNonQuery();
                                }
                                cmd.CommandText = mode == "UPDATE" ? "UPDATE " + destination + " SET V = " + literal
                                    : mode == "INSERT" ? "INSERT INTO " + destination + " VALUES (" + literal + ")"
                                    : "INSERT INTO " + destination + " SELECT V FROM Samples";
                                cmd.ExecuteNonQuery();
                                cmd.CommandText = "SELECT V FROM " + destination;
                            }
                            else cmd.CommandText = mode == "CAST" ? "SELECT CAST(" + literal + " AS " + target + ")"
                                : "SELECT CONVERT(" + target + ",V) FROM Samples";
                            if (numeric) result = ReadNumber(cmd);
                            else
                            {
                                object value = cmd.ExecuteScalar() ?? DBNull.Value;
                                if (value is DBNull) throw new Exception("Unexpected NULL for " + label);
                                result = target == "money" ? ((decimal)value).ToString("0.0000", CultureInfo.InvariantCulture)
                                    : target == "datetime" ? ((DateTime)value).ToString("O", CultureInfo.InvariantCulture)
                                    : target == "float" ? BitConverter.ToString(BitConverter.GetBytes((double)value))
                                    : target == "real" ? BitConverter.ToString(BitConverter.GetBytes((float)value))
                                    : value.GetType().Name + " " + Convert.ToString(value, CultureInfo.InvariantCulture);
                            }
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
