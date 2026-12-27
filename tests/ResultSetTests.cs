using System.Data.SqlServerCe;
using System.Data.SqlTypes;

static class ResultSetTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    internal static void Run(SqlCeConnection db)
    {
        using var tx = db.BeginTransaction();
        using var q = new SqlCeCommand("SELECT * FROM Mixed", db, tx);
        try
        {
            using var invalid = q.ExecuteResultSet(ResultSetOptions.Insensitive | ResultSetOptions.Updatable);
            throw new Exception("Invalid sensitivity accepted.");
        }
        catch (SqlCeException e) when (e.NativeError == 25590 && e.Errors[0].NumericErrorParameters[0] == 9) { }

        using (var count = new SqlCeCommand("SELECT COUNT(*) FROM Mixed", db, tx)
                   .ExecuteResultSet(ResultSetOptions.Insensitive))
        {
            Check(count.Sensitivity == ResultSetSensitivity.Insensitive && count.Read() && count.GetInt32(0) > 0,
                "Read-only aggregate.");
        }

        using var r = q.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable);
        Check(r.Sensitivity == ResultSetSensitivity.Sensitive && r.ReadFirst(), "First row.");
        RecordBufferTests.CheckFields(r.CreateRecord(), 14, 7);
        var d = r.CreateRecord();
        long[] lengths = [1, 2, 4, 8, 4, 8, 16, 20, 1, 8, 8, 8, 9, 9, 10];
        for (int i = 0; i < lengths.Length; i++)
        {
            var field = r.GetSqlMetaData(i);
            var recordField = d.GetSqlMetaData(i);
            Check(field.MaxLength == lengths[i] && field.Name == r.GetName(i) &&
                field.SqlDbType == recordField.SqlDbType && recordField.MaxLength == lengths[i],
                "Cursor field metadata.");
        }
        var numeric = d.GetSqlMetaData(13);
        Check(numeric.Precision == 14 && numeric.Scale == 3 && numeric.TypeName == "decimal" &&
            numeric.Adjust(1.2346m) == 1.235m && numeric.Adjust(SqlDecimal.Null).IsNull, "Decimal metadata.");
        Check(r.GetSqlMetaData(11).Adjust("Hi") == "Hi      " &&
            r.GetSqlMetaData(14).Adjust("0123456789extra") == "0123456789" &&
            r.GetSqlMetaData(12).Adjust(new byte[] { 1, 2 })!.Length == 9, "Metadata sizing.");
        Check(new SqlMetaData("n", System.Data.SqlDbType.Decimal, 29, 4).MaxLength == 17 &&
            new SqlMetaData("v", System.Data.SqlDbType.NVarChar, SqlMetaData.Max).MaxLength == -1,
            "Explicit field metadata.");
        try { numeric.Adjust(1L); throw new Exception("Mismatched metadata type."); }
        catch (ArgumentException) { }
        Check(d[0] == null && d.IsDBNull(0) && !d.IsSetAsDefault(0) && d.GetSqlByte(0).IsNull, "Unset field.");
        d.SetValue(2, "123");
        Check(d.GetInt32(2) == 123, "Immediate type conversion.");
        d.SetSqlInt32(2, SqlInt32.Null);
        Check(d[2] is DBNull && d.GetSqlInt32(2).IsNull, "SQL null.");
        d.SetSqlByte(0, 7);
        d.SetSqlInt16(1, (short)9);
        d.SetSqlInt32(2, 20);
        d.SetSqlInt64(3, 5000000000L);
        d.SetSqlSingle(4, 1.5f);
        d.SetSqlDouble(5, 0.125);
        var guid = Guid.NewGuid();
        d.SetSqlGuid(6, guid);
        d.SetSqlBinary(7, new byte[] { 10, 20, 30 });
        d.SetBytes(7, 1, [1, 2, 3], 1, 1);
        d.SetSqlBoolean(8, true);
        d.SetSqlMoney(9, new SqlMoney(5.25m));
        d.SetSqlDateTime(10, new DateTime(2020, 4, 1));
        d.SetSqlDecimal(13, new SqlDecimal(27.5m));
        d.SetSqlString(14, "abcdef");
        d.SetChars(14, 2, ['X','Y'], 0, 2);
        Check(d.GetSqlString(14).Value == "abXYef" && d.GetSqlBinary(7).Value.SequenceEqual(new byte[] { 10, 2, 30 }),
            "Partial field writes.");
        d.SetDefault(14);
        Check(d.IsSetAsDefault(14) && d.GetString(14) == "abXYef", "Record default flag.");
        char[] chars = ['a','b'];
        d.SetObjectRef(14, chars);
        chars[0] = 'c';
        Check(!d.IsSetAsDefault(14) && d.GetString(14) == "cb", "Referenced array.");
        r.Insert(d, DbInsertOptions.PositionOnInsertedRow);
        Check(r.GetSqlByte(0).Value == 7 && r.GetSqlInt16(1).Value == 9 && r.GetSqlInt32(2).Value == 20 &&
            r.GetSqlInt64(3).Value == 5000000000 && r.GetSqlSingle(4).Value == 1.5f &&
            r.GetSqlDouble(5).Value == 0.125 && r.GetSqlGuid(6).Value == guid && r.GetSqlBinary(7).Value[1] == 2 &&
            r.GetSqlBoolean(8).Value && r.GetSqlMoney(9).Value == 5.25m &&
            r.GetSqlDateTime(10).Value == new DateTime(2020, 4, 1) &&
            r.GetSqlDecimal(13).Value == 27.5m && r.GetSqlString(14).Value == "cb", "Typed insertion.");
        r.SetSqlString(14, "pending");
        r.SetBytes(7, 3, [44], 0, 1);
        Check((string)r[14] == "pending" && r.GetSqlBinary(7).Value.Length == 4, "Pending field reads.");
        Check(r.ReadFirst() && r.ReadLast() && r.GetString(14) == "cb" && r.GetSqlBinary(7).Value.Length == 3,
            "Movement discarded pending edits.");
        r.SetDefault(14);
        try { r.GetString(14); throw new Exception("Read pending default."); }
        catch (InvalidOperationException) { }
        r.SetSqlInt32(2, 99);
        r.Update();
        Check(r.IsSetAsDefault(14) && r.ReadLast() && !r.IsSetAsDefault(14) && r.IsDBNull(14) && r.GetInt32(2) == 99, "Default update.");
        var iterator = (ResultSetEnumerator)r.GetEnumerator();
        Check(iterator.MoveNext(), "First enumerated record.");
        var first = iterator.Current;
        Check(iterator.MoveNext() && first.GetByte(0) == 250 && !ReferenceEquals(first, iterator.Current),
            "Detached enumerated record.");
        iterator.Reset();
        Check(iterator.MoveNext() && iterator.Current.GetByte(0) == 250, "Reset enumeration.");
        r.Close();
        tx.Rollback();
    }
}
