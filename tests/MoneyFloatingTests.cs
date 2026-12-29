using System;
using System.Data;
using System.Data.SqlServerCe;

public static class MoneyFloatingTests
{
    static void Execute(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    static readonly System.Collections.Generic.List<string> Differences = new System.Collections.Generic.List<string>();

    static void Verify(SqlCeCommand q, string sql, string expected, string operation, long units)
    {
        q.CommandText = sql;
        using (var r = q.ExecuteReader())
        {
            if (!r.Read()) throw new Exception("Missing " + operation + " result.");
            string bits = BitConverter.ToInt32(BitConverter.GetBytes(r.GetFloat(0)), 0).ToString("X8") + " " +
                BitConverter.DoubleToInt64Bits(r.GetDouble(1)).ToString("X16");
            if (bits != expected || r.Read())
                Differences.Add(operation + " for money units " + units + " expected " + expected + ", got " + bits);
        }
    }

#if NET8_0_OR_GREATER
    // Exercise the x86 conversion even on 64-bit test hosts.
    static readonly Func<long, bool, double> ExtendedMoney = typeof(SqlCeConnection).Assembly
        .GetType("System.Data.SqlServerCe.Statement", true)!
        .GetMethod("ExtendedMoney", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
        .CreateDelegate<Func<long, bool, double>>();
#endif

    static long? MoneyResult(SqlCeCommand q, string expression)
    {
        q.CommandText = "SELECT " + expression + " FROM MoneySource";
        try
        {
            var value = q.ExecuteScalar();
            if (!(value is decimal)) throw new Exception("Expected a money result for " + expression);
            return decimal.ToOACurrency((decimal)value);
        }
        catch (SqlCeException e)
        {
            if (e.NativeError != 25901) throw;
            return null;
        }
    }

    static void Check(SqlCeCommand q, long units, string expected, string extended = "")
    {
#if NET8_0_OR_GREATER
        string reference = extended.Length == 0 ? expected : extended;
        string actual = BitConverter.SingleToInt32Bits((float)ExtendedMoney(units, true)).ToString("X8") + " " +
            BitConverter.DoubleToInt64Bits(ExtendedMoney(units, false)).ToString("X16");
        if (actual != reference) throw new Exception("Extended conversion mismatch for " + units + ": " + actual);
#endif
        // The CE x86 engine uses extended intermediates except under ARM64 emulation.
        if (extended.Length != 0 && IntPtr.Size == 4 &&
            !string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432"), "ARM64", StringComparison.OrdinalIgnoreCase))
            expected = extended;
        decimal amount = decimal.FromOACurrency(units);
        Execute(q, "DELETE FROM MoneySource");
        Execute(q, "DELETE FROM MoneyDest");
        q.Parameters.Add("@p", SqlDbType.Money).Value = amount;
        Execute(q, "INSERT INTO MoneySource(V) VALUES(@p)");
        q.Parameters.Clear();
        Verify(q, "SELECT CAST(V AS real),CAST(V AS float) FROM MoneySource", expected, "CAST", units);
        Verify(q, "SELECT V+CAST(0 AS real),V+CAST(0 AS float) FROM MoneySource", expected, "money + floating", units);
        Verify(q, "SELECT CAST(0 AS real)+V,CAST(0 AS float)+V FROM MoneySource", expected, "floating + money", units);
        foreach (string predicate in new[] {
            "V=CAST(V AS real)", "V=CAST(V AS float)", "CAST(V AS float)=V", "CAST(V AS real)=V",
            "V BETWEEN CAST(V AS real) AND CAST(V AS real)", "V IN (CAST(V AS real),CAST(V AS real))" })
        {
            q.CommandText = "SELECT COUNT(*) FROM MoneySource WHERE " + predicate;
            if (Convert.ToInt32(q.ExecuteScalar()) != 1)
                Differences.Add(predicate + " failed for money units " + units);
        }
        foreach (string expression in new[] {
            "SQRT(V)", "SIN(V)", "COS(V)", "ATN2(V,1)", "ATN2(1,V)",
            "LOG(V)", "LOG10(V)", "TAN(V)", "ATAN(V)", "COT(V)" })
        {
            if (units < 0 && expression == "SQRT(V)" || units == 0 && expression == "COT(V)" ||
                units <= 0 && (expression == "LOG(V)" || expression == "LOG10(V)")) continue;
            // Compare the two inputs on the same host so differences between math libraries do not affect this test.
            q.CommandText = "SELECT " + expression + "," + expression.Replace("V", "CAST(V AS float)") + " FROM MoneySource";
            using (var r = q.ExecuteReader())
            {
                if (!r.Read() || BitConverter.DoubleToInt64Bits(r.GetDouble(0)) != BitConverter.DoubleToInt64Bits(r.GetDouble(1)))
                    Differences.Add(expression + " differed from explicit float conversion for money units " + units);
            }
        }
        foreach (string expression in new[] { "POWER(V,1)", "RADIANS(V)", "DEGREES(V)" })
        {
            string converted = "CAST(" + expression.Replace("V", "CAST(V AS float)") + " AS money)";
            long? result = MoneyResult(q, expression);
            long? referenceResult = MoneyResult(q, converted);
            if (result != referenceResult)
                Differences.Add(expression + " for money units " + units + " expected " + referenceResult + ", got " + result);
            if (units == 1000 && expression == "DEGREES(V)" && result != 57296)
                throw new Exception("DEGREES must round 0.1000 radians to 5.7296 degrees.");
        }
        Execute(q, "INSERT INTO MoneyDest SELECT V,V FROM MoneySource");
        Verify(q, "SELECT R,F FROM MoneyDest", expected, "INSERT SELECT", units);
        Execute(q, "UPDATE MoneySource SET R=V,F=V");
        Verify(q, "SELECT R,F FROM MoneySource", expected, "UPDATE", units);
        q.Parameters.Add("@r", SqlDbType.Money).Value = amount;
        q.Parameters.Add("@f", SqlDbType.Money).Value = amount;
        Execute(q, "UPDATE MoneyDest SET R=@r,F=@f");
        q.Parameters.Clear();
        Verify(q, "SELECT R,F FROM MoneyDest", expected, "Money parameters", units);
    }

    public static void Run(string cs)
    {
        Differences.Clear();
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = db.CreateCommand())
            {
                q.Transaction = tx;
                Execute(q, "CREATE TABLE MoneySource (V money,R real,F float)");
                Execute(q, "CREATE TABLE MoneyDest (R real,F float)");
                // Raw units of 0.0001, followed by the CE 4 real and float bit patterns.
                Check(q, 0L, "00000000 0000000000000000");
                Check(q, 1L, "38D1B717 3F1A36E2EB1C432D");
                Check(q, 7L, "3A378034 3F46F0068DB8BAC7");
                Check(q, 1000L, "3DCCCCCD 3FB999999999999A");
                Check(q, 123450L, "4145851F 4028B0A3D70A3D71");
                Check(q, 1234567L, "42F6E9D5 405EDD3A92A30553");
                Check(q, 9007199254740993L, "5351B717 426A36E2EB1C432D");
                Check(q, 1234567890123456789L, "56E0910C 42DC12218377DE6B");
                Check(q, 9223372036854775807L, "5851B717 430A36E2EB1C432D");
                Check(q, long.MinValue, "D851B717 C30A36E2EB1C432D");
                Check(q, 5368709440001L, "4E000001 41C0000010000347");
                Check(q, 1374389616640001L, "52000001 4240000010000003");
                Check(q, 175921870929920001L, "55800000 42B0000010000000", "55800001 42B0000010000000");
                Check(q, 175921870929920100L, "55800001 42B0000010000002", "55800001 42B0000010000003");
                Check(q, 175921870929921000L, "55800001 42B0000010000019", "55800001 42B000001000001A");
                Check(q, 2814749934878720001L, "57800000 42F0000010000000", "57800001 42F0000010000000");
                Check(q, 5629499869757440001L, "58000000 4300000010000000", "58000001 4300000010000000");
                Check(q, 5311485561258278490L, "57F189D5 42FE313A902C683E");
                Check(q, -5311485561258278490L, "D7F189D5 C2FE313A902C683E");
                Check(q, 8969238402035181540L, "584BEFD7 43097DFAD71657F1");
                Check(q, 5483195995978826080L, "57F958CD 42FF2B19AF5193A9", "57F958CD 42FF2B19AF5193AA");
                Check(q, 5534683692285535060L, "57FBB033 42FF760658AD3098");
                Check(q, 1234567890123450000L, "56E0910C 42DC12218377DE41", "56E0910C 42DC12218377DE40");
                Check(q, 1234567890123456100L, "56E0910C 42DC12218377DE66", "56E0910C 42DC12218377DE67");
                tx.Rollback();
                if (Differences.Count != 0)
                    throw new Exception(string.Join(Environment.NewLine, Differences));
            }
        }
    }
}
