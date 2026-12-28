using System;
using System.Collections.Generic;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;

// The same source runs under CE 4 on .NET Framework and on modern .NET.
public static class NumericComparison
{
    static IEnumerable<string> Expressions()
    {
        const string small = "CAST(1.23 AS numeric(12,2))";
        foreach (var x in new[] { "V", "N", small, "CAST(1.2345678901234567890123456789 AS numeric(35,28))" })
            foreach (var y in new[] { "CAST(0.125 AS money)", "CAST(12345 AS bigint)", "CAST(3 AS numeric(38,0))",
                "CAST(3.21 AS numeric(30,8))", "CAST(1 AS bit)", "CAST(22 AS tinyint)", "CAST(123 AS smallint)",
                "0.0000000000000000000000000001", "1.235", "12345.12345", "2" })
                foreach (var op in "+-/*") yield return x + op + y;
        foreach (var op in "+*/")
        {
            foreach (var x in new[] { "V", "N" })
                foreach (var y in new[] { "CAST(2 AS bigint)", "CAST(2 AS smallint)", "CAST(2 AS tinyint)",
                    "CAST(1 AS bit)", "'2'", "2.00", "CAST(2 AS money)", "CAST(2 AS numeric(20,3))" })
                    yield return x + op + y;
            foreach (var x in new[] { "V", "N", small })
                foreach (var y in new[] { "1", "CAST(1 AS bigint)", "CAST(1 AS bit)", "'2.3'", "'xyz'" })
                    yield return y + op + x;
            foreach (var x in new[] { "V", "CAST(1 AS numeric(12,2))" })
                foreach (var y in new[] { "'2'", "'2.30'", "'1234567890'", "CAST(123456 AS bigint)" })
                    yield return x + op + y;
        }
        foreach (var x in new[] { "V", "-V", "N", "-N", "CAST(1.25 AS numeric(38,30))", "CAST(-123.9 AS numeric(38,30))" })
        {
            foreach (var type in new[] { "varbinary(19)", "datetime", "numeric(38,2)", "smallint" })
                yield return "CAST(" + x + " AS " + type + ")";
            yield return "CAST(CAST(" + x + " AS varbinary(19)) AS numeric(38,30))";
        }
        foreach (var literal in new[] { "1.25", "-1.999999999999999999999999999999", "0.000000000000000000000000000001" })
            foreach (var type in new[] { "tinyint", "int", "bit", "money", "datetime", "numeric(12,2)", "nvarchar(44)" })
                yield return "CAST(CAST(" + literal + " AS numeric(38,30)) AS " + type + ")";
        foreach (var expression in new[] {
            "V+V",
            "V-V",
            "V*V",
            "V/V",
            "V/3",
            "3/V",
            "V+N",
            "V-N",
            "N/V",
            "V/N",
            "V*0.1",
            "V*1.234567890",
            "V+0.12",
            "V/0.12",
            "V+CAST(1 AS money)",
            "V+CAST(1 AS bigint)",
            "V+CAST(0.1 AS float)",
            "N/3",
            "N-1.11",
            "V+1-1",
            "V/3*3",
            "CAST(V AS numeric(10,2))",
            "CAST(N AS float)",
            "CAST(N AS bigint)",
            "CAST(V AS bit)",
            "CAST(V AS real)",
            "CAST(N AS nvarchar(60))",
            "-V",
            "-N",
            "CAST(CAST(V AS varbinary(19)) AS numeric(8,2))",
            "CAST(CAST(1.23 AS float) AS numeric(38,30))",
            "CAST(CAST(1.23 AS real) AS numeric(38,30))",
            "CAST(CAST(2 AS bit) AS numeric(38,30))",
            "CAST('0.000000000000000000000000000001' AS numeric(38,30))",
            "V/7",
            "V/11",
            "V*CAST(1 AS numeric(38,0))",
            "CAST(123.123456789012345678901234567890 AS numeric(38,30)) / 7",
        }) yield return expression;
    }

    static string Read(SqlCeCommand command, string expression)
    {
        command.CommandText = "SELECT " + expression + " FROM Amounts";
        try
        {
            using (var r = command.ExecuteReader())
            {
                var metadata = r.GetSchemaTable().Rows[0];
                if (!r.Read()) throw new Exception(expression);
                string type = r.GetDataTypeName(0);
                string value;
                if (type == "Numeric")
                {
                    var number = r.GetSqlDecimal(0);
                    value = number.Precision + ":" + number.Scale + ":" + number;
                }
                else if (r[0] is byte[]) value = BitConverter.ToString((byte[])r[0]);
                else if (r[0] is double) value = BitConverter.DoubleToInt64Bits((double)r[0]).ToString();
                else if (r[0] is float) value = BitConverter.ToInt32(BitConverter.GetBytes((float)r[0]), 0).ToString();
                else if (r[0] is decimal) value = ((decimal)r[0]).ToString("G29", CultureInfo.InvariantCulture);
                else if (r[0] is DateTime) value = ((DateTime)r[0]).Ticks.ToString();
                else value = Convert.ToString(r[0], CultureInfo.InvariantCulture) ?? "";
                return type + " " + metadata["NumericPrecision"] + "," + metadata["NumericScale"] + " " + value;
            }
        }
        catch (SqlCeException error) { return "CE " + error.NativeError; }
    }

    public static void Run(string reference, bool export)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        var results = new List<string>();
        var seen = new HashSet<string>();
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "CREATE TABLE Amounts (Id int, V numeric(38,30), N numeric(38,4))";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Amounts VALUES (1,12345678.123456789012345678901234567890,123456789012345678901234567890.9876)";
                q.ExecuteNonQuery();
                foreach (var expression in Expressions())
                    if (seen.Add(expression)) results.Add(expression + "|" + Read(q, expression));
            }
        }
        finally { File.Delete(path); }
        if (export) { File.WriteAllLines(reference, results); return; }
        var expected = File.ReadAllLines(reference);
        if (expected.Length != results.Count) throw new Exception("Different numeric test counts.");
        for (int i = 0; i < expected.Length; i++)
            if (expected[i] != results[i]) throw new Exception(expected[i] + " vs " + results[i]);
        Console.WriteLine("Matched {0} numeric expressions against CE 4.", results.Count);
    }
}
