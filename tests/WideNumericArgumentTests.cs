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

    static void Overflow(SqlCeCommand command, string expression)
    {
        command.CommandText = "SELECT " + expression;
        try { command.ExecuteScalar(); }
        catch (SqlCeException error)
        {
            if (error.NativeError != 25901) throw;
            return;
        }
        throw new Exception("Expected overflow for " + expression);
    }

    public static void Run(string cs, string reference)
    {
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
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
