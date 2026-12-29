using System;
using System.Data.SqlServerCe;

public static class WideNumericArgumentTests
{
    static void Expect(SqlCeCommand command, string expression, object expected)
    {
        command.CommandText = "SELECT " + expression;
        var actual = command.ExecuteScalar();
        if (!object.Equals(actual, expected))
            throw new Exception(expression + " returned " + actual + ", expected " + expected);
    }

    static void Overflow(SqlCeCommand command, string expression, int expected = 25901)
    {
        command.CommandText = "SELECT " + expression;
        try { command.ExecuteScalar(); }
        catch (SqlCeException error)
        {
            if (error.NativeError != expected) throw;
            return;
        }
        throw new Exception("Expected error " + expected + " for " + expression);
    }

    static void NumericCasts(SqlCeCommand q)
    {
        foreach (bool convert in new[] { false, true })
        {
            Func<string, int, string, string> sql = (value, scale, type) =>
            {
                string source = "CAST('" + value + "' AS numeric(38," + scale + "))";
                return convert ? "CONVERT(" + type + "," + source + ")" : "CAST(" + source + " AS " + type + ")";
            };
            foreach (string sign in new[] { "", "-" })
            {
                decimal unit = sign == "" ? 0.0001m : -0.0001m;
                Expect(q, sql(sign + "0.00005", 30, "money"), 0m);
                Expect(q, sql(sign + "0.00015", 30, "money"), 2 * unit);
                Expect(q, sql(sign + "0.00025", 30, "money"), 2 * unit);
                Expect(q, sql(sign + "0.000050000000000000001", 30, "money"), unit);
                Expect(q, sql(sign + "0.0000500000000000000001", 30, "money"), 0m);
                Expect(q, sql(sign + "0.00000000000000000000000000000000000001", 38, "bit"), true);
            }
            Expect(q, sql("-922337203685477.58085", 23, "money"), -922337203685477.5808m);
            Overflow(q, sql("922337203685477.58075", 23, "money"));
            Expect(q, sql("-9223372036854775808.9", 19, "bigint"), long.MinValue);
            Expect(q, sql("-2147483648.9", 28, "int"), int.MinValue);
            Expect(q, sql("-32768.9999", 30, "smallint"), short.MinValue);
            Expect(q, sql("255.99999", 30, "tinyint"), byte.MaxValue);
            Overflow(q, sql("-79228162514264337593543950335", 0, "tinyint"), 25953);
            Overflow(q, sql("-79228162514264337593543950336", 0, "tinyint"));
        }
    }

    public static void Run(string cs, string reference)
    {
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            NumericCasts(q);
            var cases = System.IO.File.ReadAllLines(reference);
            if (cases.Length != 234) throw new Exception("Incomplete numeric reference.");
            foreach (var test in cases)
            {
                var fields = test.Split('|');
                string number = "CAST('" + fields[0] + "' AS numeric(38," + fields[1] + "))";
                q.CommandText = "SELECT CAST(" + number + " AS float)," + number + "+0e0,CAST(" + number + " AS real)";
                using (var r = q.ExecuteReader())
                {
                    if (!r.Read() ||
                        BitConverter.DoubleToInt64Bits(r.GetDouble(0)).ToString("X16") != fields[2] ||
                        BitConverter.DoubleToInt64Bits(r.GetDouble(1)).ToString("X16") != fields[2] ||
                        BitConverter.ToInt32(BitConverter.GetBytes(r.GetFloat(2)), 0).ToString("X8") != fields[3])
                        throw new Exception("Unexpected floating point bits for " + number);
                }
            }
            Console.WriteLine("Matched {0} floating point results for numeric(38,s).", cases.Length * 3);
            Expect(q, "DATEADD(d,CAST(1.9 AS numeric(38,30)),0)", new DateTime(1900, 1, 2));
            Expect(q, "DATEADD(d,CAST(-1.9 AS numeric(38,30)),0)", new DateTime(1899, 12, 31));
            Expect(q, "DATEADD(ms,CAST(-2147483648 AS numeric(38,0)),0)", new DateTime(1899, 12, 7, 3, 28, 36, 353));
            Expect(q, "DATEADD(d,CAST(NULL AS numeric(38,0)),0)", DBNull.Value);
            Overflow(q, "DATEADD(ms,CAST(2147483648 AS numeric(38,0)),0)");
            Overflow(q, "DATEADD(d,CAST(123456789012345678901234567890 AS numeric(38,0)),0)");
            Expect(q, "DATEADD(d,1,CAST(1.5 AS numeric(38,30)))", new DateTime(1900, 1, 3, 12, 0, 0));
            Expect(q, "DATEPART(hour,CAST(1.5 AS numeric(38,30)))", 12);
            Expect(q, "DATENAME(day,CAST(-1.5 AS numeric(38,30)))", "30");
            Expect(q, "DATEDIFF(ms,0,CAST(1.5 AS numeric(38,30)))", 129600000);
            Overflow(q, "DATEDIFF(ms,0,CAST(0.5 AS numeric(38,31)))");
        }
    }
}
