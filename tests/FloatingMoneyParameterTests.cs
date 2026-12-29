using System;
using System.Data;
using System.Data.SqlServerCe;

public static class FloatingMoneyParameterTests
{
    static void Write(SqlCeConnection db, SqlDbType? declared, object input, decimal? expected, bool update)
    {
        using (var tx = db.BeginTransaction())
        using (var q = db.CreateCommand())
        {
            q.Transaction = tx;
            if (update)
            {
                q.CommandText = "INSERT INTO FloatingMoney VALUES(0)";
                q.ExecuteNonQuery();
            }
            q.CommandText = update ? "UPDATE FloatingMoney SET V=@p" : "INSERT INTO FloatingMoney VALUES(@p)";
            if (declared.HasValue) q.Parameters.Add("@p", declared.Value).Value = input;
            else q.Parameters.AddWithValue("@p", input);
            string label = q.CommandText + " " + (declared.HasValue ? declared.ToString() : input.GetType().Name) + " " + input;
            try
            {
                if (q.ExecuteNonQuery() != 1) throw new Exception("Unexpected row count for " + label);
            }
            catch (SqlCeException error)
            {
                if (expected.HasValue || !declared.HasValue || error.NativeError != 25901 || error.HResult != -2147217900)
                    throw;
                return;
            }
            catch (OverflowException)
            {
                if (expected.HasValue || declared.HasValue) throw;
                return;
            }
            if (!expected.HasValue) throw new Exception("Expected overflow for " + label);
            q.Parameters.Clear();
            q.CommandText = "SELECT V FROM FloatingMoney";
            var actual = q.ExecuteScalar();
            if (!object.Equals(actual, expected.Value))
                throw new Exception(label + " stored " + actual + ", expected " + expected);
        }
    }

    static void Check(SqlCeConnection db, double number, decimal? real, decimal? floating, decimal? inferredSingle, decimal? inferredDouble)
    {
        foreach (int sign in new[] { 1, -1 })
        foreach (bool update in new[] { false, true })
        {
            double value = sign * number;
            Write(db, SqlDbType.Real, (float)value, sign * real, update);
            Write(db, SqlDbType.Float, value, sign * floating, update);
            Write(db, null, (float)value, sign * inferredSingle, update);
            Write(db, null, value, sign * inferredDouble, update);
        }
    }

    public static void Run(string cs)
    {
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "CREATE TABLE FloatingMoney (V money)";
            q.ExecuteNonQuery();
            try
            {
                // Declared real, declared float, inferred Single, inferred Double.
                Check(db, 0.00005, 0m, 0.0001m, 0m, 0m);
                Check(db, 0.00015, 0.0002m, 0.0001m, 0.0001m, 0.0001m);
                Check(db, 0.00025, 0.0003m, 0.0003m, 0.0002m, 0.0002m);
                Check(db, 0.03125, 0.0312m, 0.0312m, 0.0312m, 0.0312m);
                Check(db, 0.09375, 0.0938m, 0.0938m, 0.0937m, 0.0937m);
                Check(db, 1.23455, 1.2345m, 1.2346m, 1.2345m, 1.2345m);
                Check(db, 123.456789, 123.4568m, 123.4568m, 123.4568m, 123.4567m);
                Check(db, 1234567.890125, 1234567.875m, 1234567.8901m, 1234568m, 1234567.8901m);
                Check(db, 123456789012.34567, 123456790528m, 123456789012.3457m, 123456800000m, 123456789012.346m);
                Check(db, 123456789012345.67, 123456788103168m, 123456789012345.6719m, 123456800000000m, 123456789012346m);
                Check(db, 922337203685477.5, 922337180385280m, 922337203685477.5m, 922337200000000m, null);
                Check(db, 922337203685478d, 922337180385280m, null, 922337200000000m, null);
                Check(db, 1e15, null, null, null, null);
                Check(db, 1e30, null, null, null, null);
            }
            finally
            {
                q.CommandText = "DROP TABLE FloatingMoney";
                q.ExecuteNonQuery();
            }
        }
    }
}
