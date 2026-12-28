using System.Data;
using System.Data.SqlServerCe;
using System.Data.SqlTypes;

static class ParameterTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    // Shared with the .NET Framework CE 4 client.
    public static void CheckCollection()
    {
        using (var command = new SqlCeCommand())
        {
            var parameters = command.Parameters;
            var first = parameters.AddWithValue("@a", 1);
            Reject<ArgumentException>(() => parameters.AddWithValue("@@A", 2));
            var second = new SqlCeParameter("second", 2);
            parameters.Insert(-1, second);
            second.ParameterName = "@@A";
            Check(parameters.IndexOf("A") == 0 && parameters.IndexOf("@a") == 0 &&
                parameters.IndexOf("@@a") == 1 && parameters.IndexOf("@@@a") == -1, "Parameter prefix and append.");
            Reject<ArgumentOutOfRangeException>(() => parameters.Insert(-2, new SqlCeParameter()));
            Reject<InvalidCastException>(() => parameters.Contains((object)"a"));
            Reject<InvalidCastException>(() => parameters.IndexOf((object)"a"));
            Reject<InvalidCastException>(() => parameters.Remove((object)"a"));
            Reject<ArgumentNullException>(() => parameters.AddRange(null!));
            Reject<ArgumentNullException>(() => parameters.Contains((object)null!));
            Reject<ArgumentNullException>(() => parameters.Remove(null!));
            Check(parameters.IndexOf((object)null!) == -1, "Null parameter index.");

            var next = new SqlCeParameter("b", 3);
            Reject<InvalidCastException>(() => parameters.AddRange(new object[] { next, "invalid" }));
            Reject<ArgumentNullException>(() => parameters.AddRange(new object[] { next, null! }));
            Check(parameters.Count == 2, "Invalid array attached a parameter.");
            Reject<ArgumentException>(() => parameters.AddRange(new[] { next, first }));
            Check(parameters.Count == 3 && parameters[2] == next, "Duplicate ownership lost the valid prefix.");
            first.ParameterName = new string('a', 128);
            Reject<ArgumentOutOfRangeException>(() => first.ParameterName += "a");
            Reject<ArgumentOutOfRangeException>(() => first.SourceVersion = (DataRowVersion)0);
            Check(first.ParameterName.Length == 128 && first.SourceVersion == DataRowVersion.Current,
                "Parameter metadata changed after failed assignment.");
        }
    }

    internal static void Run()
    {
        CheckCollection();
        ParameterMetadataTests.Run();
        IntegralPredicateTests.Run();
        ScaledPredicateTests.Run();
        var p = new SqlCeParameter();
        Check(p.SqlDbType == SqlDbType.NVarChar && p.Size == 0 && p.Value == null, "Default parameter.");
        p.Value = 123.450m;
        Check(p.Precision == 6 && p.Scale == 3 && p.DbType == DbType.Decimal, "Decimal inference.");
        p.Value = new SqlMoney(12);
        Check(p.DbType == DbType.Currency && p.Precision == 0, "Money inference.");
        p.Value = DBNull.Value;
        Check(p.SqlDbType == SqlDbType.Money, "Null type preservation.");
        p.DbType = DbType.StringFixedLength;
        Check(p.SqlDbType == SqlDbType.NChar, "Fixed-length string mapping.");
        p.ResetDbType();
        Check(p.SqlDbType == SqlDbType.NVarChar, "Reset parameter.");
        Reject<ArgumentException>(() => p.SqlDbType = SqlDbType.Xml);
        Reject<InvalidOperationException>(() => p.Direction = ParameterDirection.Output);
        Reject<ArgumentOutOfRangeException>(() => p.Size = -1);
        Reject<ArgumentOutOfRangeException>(() => p.Precision = 39);
        var original = new SqlCeParameter("Value", SqlDbType.VarBinary, 3, ParameterDirection.Input, true,
            0, 0, "Payload", DataRowVersion.Original, new byte[] { 9, 8, 7 });
        var copy = (SqlCeParameter)((ICloneable)original).Clone();
        ((byte[])copy.Value!)[0] = 4;
        Check(((byte[])original.Value!)[0] == 9 && copy.SourceVersion == DataRowVersion.Original &&
            copy.SourceColumn == "Payload" && copy.IsNullable, "Independent clone.");

        using var command = new SqlCeCommand();
        var parameters = command.Parameters;
        parameters.Add(original);
        Check(parameters["@VALUE"] == original && parameters.Add(p).ParameterName == "Parameter1",
            "Parameter names.");
        Reject<ArgumentException>(() => parameters.AddWithValue("@value", 1));
        Reject<ArgumentException>(() => p.ParameterName = "VALUE");
        Reject<IndexOutOfRangeException>(() => _ = parameters["missing"]);
        using var other = new SqlCeCommand();
        Reject<ArgumentException>(() => other.Parameters.Add(original));
        parameters["value"] = copy;
        other.Parameters.Add(original);
        parameters.Clear();
        other.Parameters.Clear();
        parameters.Add(original);
        parameters.RemoveAt("@value");

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf"), path);
        try
        {
            using var db = new SqlCeConnection("Data Source=" + path);
            db.Open();
            command.Connection = db;
            using (var txInsert = db.BeginTransaction())
            using (var insert = new SqlCeCommand("CREATE TABLE TypedBatch (V int, Label nvarchar(10))", db, txInsert))
            {
                insert.ExecuteNonQuery();
                insert.CommandText = "INSERT INTO TypedBatch VALUES (@v, @label)";
                var number = insert.Parameters.Add("@v", SqlDbType.Bit);
                var label = insert.Parameters.Add("@label", SqlDbType.NVarChar, 3);
                number.Value = 42;
                label.Value = 12345;
                insert.ExecuteNonQuery();
                number.Value = 0;
                label.Value = 45678;
                insert.ExecuteNonQuery();
                number.SqlDbType = SqlDbType.Decimal;
                number.Precision = 5;
                number.Scale = 2;
                number.Value = 3.75m;
                label.Size = 2;
                label.Value = 789;
                insert.ExecuteNonQuery();
                insert.Parameters.Clear();
                insert.CommandText = "SELECT V, Label FROM TypedBatch ORDER BY V";
                using (var rows = insert.ExecuteReader())
                {
                    foreach (var (n, textValue) in new[] { (0, "456"), (1, "123"), (3, "78") })
                        Check(rows.Read() && rows.GetInt32(0) == n && rows.GetString(1) == textValue, "Repeated typed insert.");
                    Check(!rows.Read(), "Unexpected typed insert.");
                }
                txInsert.Rollback();
            }
            command.CommandText = "UPDATE Items SET Name = ? WHERE Id = ?";
            try { command.ExecuteNonQuery(); throw new Exception("Missing parameters accepted."); }
            catch (SqlCeException e) when (e.NativeError == 25950 && e.Errors[0].NumericErrorParameters[0] == 1) { }
            var text = parameters.Add("text", SqlDbType.NVarChar, 2);
            text.Value = "abcd";
            parameters.AddWithValue("id", new SqlInt32(5));
            Check(command.ExecuteNonQuery() == 1 && (string)text.Value == "abcd", "Positional write.");
            command.CommandText = "SELECT Name FROM Items WHERE Id = @id AND Id = @ID";
            Check((string)command.ExecuteScalar()! == "ab", "Repeated named parameter.");
            parameters["id"].Value = 42;
            Check((string)command.ExecuteScalar()! == "hello", "Parameter rebinding.");
            command.CommandText = "SELECT Name FROM Items WHERE Id = ? AND Id = @id";
            try { command.ExecuteScalar(); throw new Exception("Mixed parameters accepted."); }
            catch (SqlCeException e) when (e.NativeError == 25573) { }
            using var tx = db.BeginTransaction();
            command.Transaction = tx;
            command.CommandText = "Delete [Items] WHERE Id = @id";
            Check(command.ExecuteNonQuery() == 1, "Filtered DELETE without FROM.");
            command.CommandText = "DELETE Items";
            Check(command.ExecuteNonQuery() == 1, "Full DELETE without FROM.");
            command.CommandText = "SELECT COUNT(*) FROM Items";
            Check((int)command.ExecuteScalar()! == 0, "Delete visibility.");
            tx.Rollback();
            command.Transaction = null;
            Check((int)command.ExecuteScalar()! == 2, "Delete rollback.");
        }
        finally { File.Delete(path); }
    }
}
