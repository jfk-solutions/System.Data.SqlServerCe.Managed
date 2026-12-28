using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlServerCe;
using System.Data.SqlTypes;
using System.Globalization;
using System.IO;
using System.Threading;

public static class ParameterWriteMatrix
{
    static string Read(SqlCeCommand cmd)
    {
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) throw new Exception("Missing parameterized row.");
            if (r.IsDBNull(0)) return "NULL";
            if (r.GetDataTypeName(0) == "Numeric") return r.GetSqlDecimal(0).ToString();
            object value = r.GetValue(0);
            if (value is DateTime) return ((DateTime)value).ToString("O", CultureInfo.InvariantCulture);
            if (value is string) return ((string)value).Replace("\u0003", "\\u0003");
            if (value is byte[]) return BitConverter.ToString((byte[])value);
            if (value is float) return BitConverter.ToString(BitConverter.GetBytes((float)value));
            if (value is double) return BitConverter.ToString(BitConverter.GetBytes((double)value));
            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }
    }

    static string Probe(SqlCeConnection db, object input, bool update, SqlDbType? type = null, int size = 3)
    {
        using (var tx = db.BeginTransaction())
        using (var cmd = new SqlCeCommand("", db, tx))
        {
            if (update)
            {
                cmd.CommandText = "INSERT INTO Dest VALUES (NULL)";
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = update ? "UPDATE Dest SET V = @p" : "INSERT INTO Dest VALUES (@p)";
            string result;
            try
            {
                if (type.HasValue)
                {
                    var parameter = cmd.Parameters.Add("@p", type.Value);
                    if (type == SqlDbType.Decimal)
                    {
                        parameter.Precision = 5;
                        parameter.Scale = 2;
                    }
                    if (type == SqlDbType.NVarChar || type == SqlDbType.VarBinary) parameter.Size = size;
                    parameter.Value = input;
                }
                else cmd.Parameters.AddWithValue("@p", input);
                cmd.ExecuteNonQuery();
                cmd.Parameters.Clear();
                cmd.CommandText = "SELECT V FROM Dest";
                result = Read(cmd);
            }
            catch (SqlCeException e) { result = e.NativeError + "/" + e.HResult; }
            catch (InvalidCastException e) { result = e.GetType().Name; }
            catch (OverflowException e) { result = e.GetType().Name; }
            catch (FormatException e) { result = e.GetType().Name; }
            catch (ArgumentException e) { result = e.GetType().Name; }
            catch (SqlTypeException e) { result = e.GetType().Name; }
            catch (InvalidOperationException e) { result = e.GetType().Name; }
            tx.Rollback();
            return result;
        }
    }

    public static void VerifyTyped(string path, bool datesAndGuids)
    {
        var reference = File.ReadAllLines(path);
        var actual = Run(!datesAndGuids, datesAndGuids);
        if (reference.Length != (datesAndGuids ? 3700 : 2904) || actual.Length != reference.Length)
            throw new Exception("Typed parameter case count changed.");
        for (int i = 0; i < reference.Length; i++)
            if (actual[i] != reference[i]) throw new Exception("Expected " + reference[i] + ", got " + actual[i]);
        Console.WriteLine("Typed parameter writes matched {0} reference outcomes.", actual.Length * 2);
    }

    public static void Verify(string path)
    {
        var reference = File.ReadAllLines(path);
        var actual = Run();
        if (reference.Length != 598 || actual.Length != reference.Length) throw new Exception("Parameter case count changed.");
        int differences = 0;
        for (int i = 0; i < reference.Length; i++)
        {
            // The CLR parser itself differs by one ULP on some Windows runtimes.
            const string digits = "12345678901234567890.123456789012345678";
            const string input = "float String '" + digits + "'|";
            if (reference[i] == input + "E2-63-9D-31-95-6A-E5-43|E2-63-9D-31-95-6A-E5-43|")
            {
                double parsed = double.Parse(digits, CultureInfo.InvariantCulture);
                string bits = BitConverter.ToString(BitConverter.GetBytes(parsed));
                if (actual[i] != input + bits + "|" + bits + "|")
                    throw new Exception("Parameter conversion disagrees with CLR parsing for " + digits);
                if (actual[i] != reference[i]) differences += 2;
                continue;
            }
            if (actual[i] == reference[i]) continue;
            throw new Exception("Expected " + reference[i] + ", got " + actual[i]);
        }
        Console.WriteLine("Parameterized writes matched {0} of {1} reference outcomes.", actual.Length * 2 - differences, actual.Length * 2);
    }

    static string[] Run(bool typed = false, bool temporal = false)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        var previous = Thread.CurrentThread.CurrentCulture;
        var rows = new List<string>();
        try
        {
            var culture = new CultureInfo("en-US", false);
            culture.DateTimeFormat.ShortDatePattern = "M/d/yyyy";
            culture.DateTimeFormat.LongTimePattern = "h:mm:ss tt";
            Thread.CurrentThread.CurrentCulture = culture;
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var cmd = db.CreateCommand())
            {
                db.Open();
                foreach (string target in temporal
                    ? new[] { "datetime", "uniqueidentifier", "nvarchar(50)", "varbinary(32)", "int", "bigint", "float", "bit", "money", "numeric(12,4)" }
                    : typed
                    ? new[] { "int", "bit", "money", "numeric(12,4)", "nvarchar(50)", "varbinary(32)",
                        "smallint", "bigint", "tinyint", "real", "float", "numeric(38,18)" }
                    : new[] { "bit", "tinyint", "smallint", "int", "bigint", "real", "float", "money",
                    "numeric(8,2)", "numeric(38,18)", "nvarchar(50)", "uniqueidentifier", "varbinary(32)" })
                {
                    cmd.CommandText = "CREATE TABLE Dest (V " + target + ")";
                    cmd.ExecuteNonQuery();
                    if (temporal)
                    {
                        var id = new Guid("12345678-9abc-4ef0-1234-56789abcdef0");
                        foreach (var type in new SqlDbType?[] { null, SqlDbType.UniqueIdentifier, SqlDbType.DateTime,
                            SqlDbType.NVarChar, SqlDbType.VarBinary, SqlDbType.Int, SqlDbType.BigInt, SqlDbType.Bit, SqlDbType.Money, SqlDbType.Float })
                        foreach (object value in new object[] { DBNull.Value, id, Guid.Empty, id.ToString(), id.ToString("B"),
                            id.ToString("N"), id.ToString("P"), " " + id + " ", id + "abc", id.ToString("B") + "abc", new string('x', 39), new string('x', 40), new string('x', 41), new string('0', 41),
                            new string(' ', 41) + "1", new string('0', 40) + "9",
                            "{" + id, "{" + id + "x", "invalid", "", id.ToByteArray(), new byte[] { 1, 2, 3 },
                            new DateTime(1753, 1, 1), new DateTime(1899, 12, 31, 14, 15, 16, 999),
                            new DateTime(2020, 2, 29, 13, 14, 15, 125), new DateTime(2020, 2, 29, 23, 59, 59, 999),
                            DateTime.MinValue, DateTime.MaxValue, new DateTime(1600, 1, 1), new DateTime(9999, 12, 31, 23, 59, 59, 997),
                            new DateTime(9999, 12, 31, 23, 59, 59, 999), "2024-02-29", "2023-02-29", "12/31/2020 14:15:16", 0, 42, -1 })
                        {
                            string label = value is DateTime ? ((DateTime)value).ToString("O", CultureInfo.InvariantCulture)
                                : value is byte[] ? BitConverter.ToString((byte[])value) : value.ToString() ?? "";
                            string key = target + " " + (type.HasValue ? type.ToString() : "Inferred") + " " +
                                value.GetType().Name + " '" + label + "'";
                            rows.Add(key + "|" + Probe(db, value, false, type, 50) + "|" + Probe(db, value, true, type, 50) + "|");
                        }
                    }
                    else if (typed)
                    {
                        foreach (var type in new[] { SqlDbType.Int, SqlDbType.Bit, SqlDbType.Decimal, SqlDbType.Money,
                            SqlDbType.Float, SqlDbType.NVarChar, SqlDbType.VarBinary, SqlDbType.TinyInt,
                            SqlDbType.SmallInt, SqlDbType.BigInt, SqlDbType.Real })
                        foreach (object value in new object[] { DBNull.Value, false, 42, 12345, 1.5m, 1.23567m,
                            -1, 256, 32768, 12345678, 2147483648L, -0.75m, -0.5m, -1.5m, 2.5m, 0.125m, 999.995m,
                            "1", "12345", "1.23567", "False", new byte[] { 1, 2, 3, 4 } })
                        {
                            string key = target + " " + type + " " + value.GetType().Name + " '" +
                                (value is byte[] ? BitConverter.ToString((byte[])value) : value) + "'";
                            rows.Add(key + "|" + Probe(db, value, false, type) + "|" + Probe(db, value, true, type) + "|");
                        }
                    }
                    else foreach (object value in new object[] {
                        DBNull.Value, false, true, (byte)42, (short)-3, 0, 1, -1, 255, 256, 32768, 2147483648L, long.MaxValue,
                        0.5m, 1.5m, 2.5m, -1.5m, 1.005m, 1.23456m, -1.23456m, 999999.995m,
                        1.5f, 2.5d, -0.5d, 1.23456d, "", " ", "0", "1", "2", "-1", "true", "False", "xyz", " 42 ",
                        "1.25", "1,234", "1e2", "1.23456", "-1.23456", "12345678901234567890.123456789012345678",
                        "12345678-1234-1234-1234-123456789abc", new Guid("12345678-1234-1234-1234-123456789abc"),
                        new byte[] { 1, 2, 3 }, new DateTime(2020, 2, 29, 13, 14, 15, 123), new SqlDecimal(1.235m)
                    })
                    {
                        string key = target + " " + value.GetType().Name + " '" + (value is byte[] ? BitConverter.ToString((byte[])value) : value) + "'";
                        rows.Add(key + "|" + Probe(db, value, false) + "|" + Probe(db, value, true) + "|");
                    }
                    cmd.CommandText = "DROP TABLE Dest";
                    cmd.ExecuteNonQuery();
                }
            }
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
            File.Delete(path);
        }
        return rows.ToArray();
    }
}
