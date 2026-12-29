using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;
using System.Data.SqlTypes;

// Shared between the Windows CE reference and the managed provider.
public static class ReaderStateTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Throws<T>(Func<object> operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    static void Inspect(SqlCeDataReader reader, bool scroll, bool empty, bool single)
    {
        using (reader)
        {
            Check(reader.FieldCount > 0 && reader.GetOrdinal("id") == 0, "Reader metadata.");
            Throws<IndexOutOfRangeException>(() => reader.GetOrdinal("UnknownColumn"));
            Throws<InvalidOperationException>(() => reader.GetValue(0));
            if (scroll) Check(reader.HasRows != empty, "Initial HasRows.");
            else Throws<InvalidOperationException>(() => reader.HasRows);
            if (empty) Check(!reader.Read(), "Unexpected row.");
            else
            {
                Check(reader.Read() && reader.GetInt32(0) == 1, "First row.");
                Check(!reader.NextResult() && reader.GetInt32(0) == 1, "NextResult changed position.");
                if (scroll)
                {
                    Check(reader.HasRows, "Unexpected empty cursor.");
                    Throws<InvalidOperationException>(() => reader.GetValue(0));
                    Check(reader.Read() && reader.GetInt32(0) == 1, "HasRows did not rewind.");
                }
                else
                {
                    Throws<InvalidOperationException>(() => reader.HasRows);
                    Check(reader.GetInt32(0) == 1, "HasRows moved a forward reader.");
                }
                if (!single) Check(reader.Read() && reader.GetInt32(0) == 2, "Second row.");
                Check(!reader.Read() && !reader.Read(), "Unexpected third row.");
                if (single) Check(reader.GetInt32(0) == 1, "SingleRow discarded its value.");
                else Throws<InvalidOperationException>(() => reader.GetInt32(0));
            }
            reader.Close();
            Check(reader.IsClosed && !reader.NextResult() && reader.Depth == 0, "Closed reader state.");
            Throws<InvalidOperationException>(() => reader.Read());
            Throws<InvalidOperationException>(() => reader.HasRows);
            Throws<InvalidOperationException>(() => reader.GetDataTypeName(0));
            Throws<InvalidOperationException>(() => reader.GetSchemaTable());
        }
    }

    static void CheckSchemaOnly(SqlCeConnection db)
    {
        using (var tx = db.BeginTransaction())
        using (var q = new SqlCeCommand("", db, tx))
        {
            foreach (string text in new[] {
                "UPDATE Entries SET Id=9 WHERE Id=1",
                "UPDATE Entries SET Id=@newId WHERE Id=@oldId",
                "DELETE FROM Entries WHERE Id=?",
                "DELETE FROM Entries",
                "INSERT INTO Entries(Id) VALUES (1)",
                "INSERT INTO Entries(Id) VALUES (1/0)",
                "INSERT INTO Entries(Id) VALUES (@missing)",
                "INSERT INTO Entries(Id) SELECT Id FROM Entries",
                "CREATE TABLE Other (Id int)",
                "CREATE TABLE Entries (Id int)",
                "ALTER TABLE Entries ADD Extra int",
                "CREATE INDEX IX ON Entries (Id)",
                "DROP INDEX Entries.PK_Entries",
                "DROP TABLE Entries",
                "DROP TABLE Absent" })
            {
                q.CommandText = text;
                using (var r = q.ExecuteReader(CommandBehavior.SchemaOnly))
                    Check(r.FieldCount == 0 && r.RecordsAffected == -1 && r.GetSchemaTable() == null &&
                        !r.Read() && !r.NextResult(), "SchemaOnly executed " + text);
            }
            q.CommandText = "SELECT Id FROM Entries WHERE Id=@missing";
            using (var r = q.ExecuteReader(CommandBehavior.SchemaOnly))
                Check(!r.Read() && r.FieldCount == 1 && r.GetName(0) == "Id", "Unbound predicate.");
            Check(q.Parameters.Count == 0, "SchemaOnly changed command parameters.");
            q.CommandText = "UPDATE Entries SET Missing=9";
            try { q.ExecuteReader(CommandBehavior.SchemaOnly).Dispose(); throw new Exception("Invalid column accepted."); }
            catch (SqlCeException error) { if (error.NativeError != 25503) throw; }
            q.CommandText = "SELECT * FROM Entries ORDER BY Id";
            using (var r = q.ExecuteReader())
                Check(r.FieldCount == 1 && r.Read() && r.GetInt32(0) == 1 && r.Read() &&
                    r.GetInt32(0) == 2 && !r.Read(), "SchemaOnly changed table contents.");
            q.CommandText = "CREATE TABLE Other (Id int)";
            q.ExecuteNonQuery();
            q.CommandText = "CREATE INDEX IX ON Entries (Id)";
            q.ExecuteNonQuery();
            q.CommandText = "UPDATE Entries SET Id=3 WHERE Id=2";
            using (var r = q.ExecuteReader())
            {
                Check(!r.Read() && r.FieldCount == 0 && r.RecordsAffected == 1 &&
                    r.GetSchemaTable() == null, "DML reader metadata.");
                Throws<InvalidOperationException>(() => r.GetName(0));
            }
            tx.Rollback();
        }
    }

    static void CheckNull(IDataRecord row)
    {
        Check(row.IsDBNull(0), "Expected a null field.");
        Throws<SqlNullValueException>(() => row.GetBoolean(0));
        Throws<SqlNullValueException>(() => row.GetByte(0));
        Throws<SqlNullValueException>(() => row.GetDateTime(0));
        Throws<SqlNullValueException>(() => row.GetDecimal(0));
        Throws<SqlNullValueException>(() => row.GetDouble(0));
        Throws<SqlNullValueException>(() => row.GetFloat(0));
        Throws<SqlNullValueException>(() => row.GetGuid(0));
        Throws<SqlNullValueException>(() => row.GetInt16(0));
        Throws<SqlNullValueException>(() => row.GetInt32(0));
        Throws<SqlNullValueException>(() => row.GetInt64(0));
        Throws<SqlNullValueException>(() => row.GetString(0));
        Throws<NotSupportedException>(() => row.GetChar(0));
    }

    static void CheckTypedAccess(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE NullableValues (V int, C nchar(1))";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO NullableValues VALUES (NULL, 'X')";
        q.ExecuteNonQuery();
        foreach (string text in new[] { "SELECT * FROM NullableValues", "SELECT * FROM NullableValues ORDER BY C", "NullableValues" })
        {
            q.CommandType = text == "NullableValues" ? CommandType.TableDirect : CommandType.Text;
            q.CommandText = text;
            using (var r = q.ExecuteReader())
            {
                Throws<NotSupportedException>(() => r.GetChar(-1));
                Throws<InvalidOperationException>(() => r.GetInt32(0));
                Check(r.Read(), "Missing nullable row.");
                CheckNull(r);
                Check(r.GetValue(0) == DBNull.Value && r.GetSqlInt32(0).IsNull && r.GetSqlString(0).IsNull, "SQL NULL accessors.");
                Throws<InvalidCastException>(() => r.GetInt32(1));
                Throws<NotSupportedException>(() => r.GetChar(1));
                Check(r.GetString(1) == "X", "Single character string.");
                r.Close();
                Throws<NotSupportedException>(() => r.GetChar(1));
            }
        }
        q.CommandType = CommandType.Text;
        q.CommandText = "SELECT * FROM NullableValues";
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable))
        {
            var record = rs.CreateRecord();
            CheckNull(record);
            Check(record.GetValue(0) == null, "Unset field.");
            record.SetValue(0, DBNull.Value);
            CheckNull(record);
            Throws<NotSupportedException>(() => { record.SetChar(1, 'Y'); return 0; });
            record.SetValue(1, 'Y');
            Check(record.GetString(1) == "Y", "Boxed character conversion.");
            Throws<NotSupportedException>(() => record.GetChar(1));
            Throws<NotSupportedException>(() => { rs.SetChar(1, 'Y'); return 0; });
            Check(rs.Read(), "Missing editable row.");
            CheckNull(rs);
            Throws<NotSupportedException>(() => { rs.SetChar(1, 'Y'); return 0; });
            Check(rs.GetString(1) == "X", "SetChar changed the field.");
            rs.SetInt32(0, 42);
            Check(rs.GetInt32(0) == 42, "Pending integer.");
            rs.SetValue(0, DBNull.Value);
            CheckNull(rs);
        }
    }

    static void CheckNames(SqlCeCommand q)
    {
        foreach (string order in new[] { "", " ORDER BY C" })
        {
            q.CommandText = "SELECT V, C AS v FROM NullableValues" + order;
            using (var r = q.ExecuteReader())
            {
                Check(r.GetOrdinal("V") == 0 && r.GetOrdinal("v") == 1, "Exact name before case folding.");
                Check(r.GetOrdinal("Ｖ") == 0, "Width fallback.");
                Throws<IndexOutOfRangeException>(() => r.GetOrdinal("C"));
                Throws<IndexOutOfRangeException>(() => r.GetOrdinal("\0" + "1"));
                Check(r.Read() && r["V"] == DBNull.Value && (string)r["v"] == "X", "Named access.");
            }
        }
        q.CommandText = "SELECT A.Id, B.Id FROM Entries A JOIN Entries B ON A.Id < B.Id";
        using (var r = q.ExecuteReader())
        {
            Throws<IndexOutOfRangeException>(() => r["A.Id"]);
            Check(r.GetName(0) == "Id" && r.GetName(1) == "Id" && r.Read() &&
                (int)r["Id"] == 1 && r.GetInt32(1) == 2, "Repeated join column.");
        }
        q.CommandText = "SELECT C AS [さ] FROM NullableValues";
        using (var r = q.ExecuteReader())
            Check(r.GetOrdinal("サ") == 0 && r.GetOrdinal("ｻ") == 0, "Kana and width fallback.");
        q.CommandText = "SELECT C AS [Ｖ], V FROM NullableValues";
        using (var r = q.ExecuteReader())
            Check(r.GetOrdinal("Ｖ") == 0 && r.GetOrdinal("v") == 1, "Case folding before width folding.");
        q.CommandText = "SELECT C AS V, V FROM NullableValues";
        using (var r = q.ExecuteReader())
            Check(r.GetOrdinal("V") == 0 && r.GetOrdinal("v") == 0 && r.Read() && (string)r["V"] == "X",
                "First duplicate field.");
        q.CommandText = "SELECT C AS Column1, 5, 6 FROM NullableValues";
        using (var r = q.ExecuteReader())
            Check(r.GetName(0) == "Column1" && r.GetName(1) == "Column1" && r.GetName(2) == "Column2" &&
                r.GetOrdinal("Column1") == 0 && r.Read() && r.GetInt32(1) == 5, "Generated names.");
        q.CommandText = "SELECT V, C AS v FROM NullableValues";
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable))
        {
            var record = rs.CreateRecord();
            Check(record.GetName(1) == "C" && record.GetOrdinal("v") == 1 && record.GetOrdinal("V") == 0,
                "Record base name and alias lookup.");
            Check(record.GetSqlMetaData(1).Name == "v" && rs.GetSqlMetaData(1).Name == "v", "Metadata labels.");
            Throws<IndexOutOfRangeException>(() => record.GetOrdinal("C"));
            record["v"] = "Y";
            Check(record.IsDBNull(0) && record.GetString(1) == "Y", "Named assignment.");
        }
        foreach (string alias in new[] { "v", "Ｖ", "V " })
        {
            q.CommandText = "SELECT V AS V, C AS [" + alias + "] FROM NullableValues";
            try { q.ExecuteReader().Dispose(); throw new Exception("Duplicate alias accepted."); }
            catch (SqlCeException e) { if (e.NativeError != 25523) throw; }
        }
    }

    static void CheckSetter(IDataRecord row, string method, object value, params int[] allowed)
    {
        var setter = row.GetType().GetMethod(method, new[] { typeof(int), value.GetType() });
        if (setter == null) throw new Exception("Missing " + method);
        for (int i = 0; i < row.FieldCount; i++)
        {
            bool valid = Array.IndexOf(allowed, i) >= 0;
            object previous = row.GetValue(i);
            try
            {
                setter.Invoke(row, new object[] { i, value });
                Check(valid, method + " accepted " + row.GetName(i));
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                if (valid || e.InnerException == null || e.InnerException.GetType() != typeof(ArgumentException)) throw;
                Check(System.Collections.StructuralComparisons.StructuralEqualityComparer.Equals(previous, row.GetValue(i)),
                    method + " changed " + row.GetName(i) + " after rejection.");
            }
        }
    }

    static void CheckSetters(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE SetterTypes (I int,S nvarchar(10),C nchar(1),M money,N numeric(8,2)," +
            "B varbinary(8),L ntext,X image,A tinyint,H smallint,K bigint,Z bit,R real,F float,D datetime," +
            "G uniqueidentifier,BB binary(8),RV rowversion)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO SetterTypes (I) VALUES(42)";
        q.ExecuteNonQuery();
        q.CommandText = "SELECT * FROM SetterTypes";
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
        {
            Check(rs.Read(), "Missing row for setters.");
            var record = rs.CreateRecord();
            for (int i = 0; i < record.FieldCount; i++) record.SetValue(i, DBNull.Value);
            foreach (IDataRecord row in new IDataRecord[] { record, rs })
            {
                CheckSetter(row, "SetInt32", 1, 0);
                CheckSetter(row, "SetString", "123", 1, 2, 6);
                CheckSetter(row, "SetDecimal", 1.235m, 3, 4);
                CheckSetter(row, "SetByte", (byte)1, 8);
                CheckSetter(row, "SetInt16", (short)1, 9);
                CheckSetter(row, "SetInt64", 1L, 10);
                CheckSetter(row, "SetBoolean", true, 11);
                CheckSetter(row, "SetFloat", 1f, 12);
                CheckSetter(row, "SetDouble", 1d, 13);
                CheckSetter(row, "SetDateTime", new DateTime(2020, 1, 1), 14);
                CheckSetter(row, "SetGuid", Guid.Empty, 15);
                CheckSetter(row, "SetSqlInt32", new SqlInt32(2), 0);
                CheckSetter(row, "SetSqlString", new SqlString("456"), 1, 2, 6);
                CheckSetter(row, "SetSqlMoney", new SqlMoney(2m), 3);
                CheckSetter(row, "SetSqlDecimal", new SqlDecimal(1.245m), 4);
                CheckSetter(row, "SetSqlBinary", new SqlBinary(new byte[] { 1, 2 }), 5, 7, 16);
                CheckSetter(row, "SetSqlByte", new SqlByte(2), 8);
                CheckSetter(row, "SetSqlInt16", new SqlInt16(2), 9);
                CheckSetter(row, "SetSqlInt64", new SqlInt64(2), 10);
                CheckSetter(row, "SetSqlBoolean", new SqlBoolean(false), 11);
                CheckSetter(row, "SetSqlSingle", new SqlSingle(2), 12);
                CheckSetter(row, "SetSqlDouble", new SqlDouble(2), 13);
                CheckSetter(row, "SetSqlDateTime", new SqlDateTime(2021, 2, 3), 14);
                CheckSetter(row, "SetSqlGuid", new SqlGuid(Guid.Empty), 15);
                Check(row.GetDecimal(4) == 1.25m, "SQL decimal rounding.");
            }
            Check(record.GetSqlDecimal(4).Precision == 8, "SetSqlDecimal precision.");
            record.SetDecimal(4, -1.245m);
            Check(record.GetDecimal(4) == -1.25m && record.GetSqlDecimal(4).Precision == 3, "Decimal scale.");
            Throws<SqlTruncateException>(() => { record.SetDecimal(4, 999999.995m); return 0; });
            Check(record.GetDecimal(4) == -1.25m, "Overflow replaced field.");
            record.SetValue(4, 1.245m);
            Check(record.GetDecimal(4) == 1.245m, "SetValue rounded too early.");
            record.SetDecimal(3, 1.234567m);
            Throws<OverflowException>(() => { record.SetDecimal(3, decimal.MaxValue); return 0; });
            Check(record.GetDecimal(3) == 1.234567m, "Money range check.");
            record.SetDefault(0);
            Throws<ArgumentException>(() => { record.SetSqlString(0, SqlString.Null); return 0; });
            Check(record.IsSetAsDefault(0), "Rejected assignment cleared DEFAULT.");
            record.SetValue(0, "22");
            Check(record.GetInt32(0) == 22, "Boxed numeric conversion.");
            Throws<ArgumentException>(() => { record.SetValue(0, new byte[1]); return 0; });
            Throws<IndexOutOfRangeException>(() => record.SetValues(new object[19]));
            Throws<IndexOutOfRangeException>(() => rs.SetValues(new object[19]));
            Check(record.GetInt32(0) == 22 && rs.GetInt32(0) == 2, "Oversize array changed fields.");
            Throws<FormatException>(() => record.SetValues(new object[] { 33, "abc", "x", "bad" }));
            Check(record.GetInt32(0) == 33, "SetValues did not keep earlier assignments.");
            record.SetValue(0, new SqlString("raw"));
            Check((string)record.GetValue(0) == "raw", "Boxed SQL type was converted.");
            record.SetValue(1, 1.25m);
            Check(record.GetString(1) == 1.25m.ToString(System.Globalization.CultureInfo.CurrentCulture), "Boxed decimal culture.");
#if NET8_0_OR_GREATER
#pragma warning disable CS8625
#endif
            Throws<ArgumentNullException>(() => record.GetValues(null));
            Throws<ArgumentNullException>(() => rs.GetValues(null));
#if NET8_0_OR_GREATER
#pragma warning restore CS8625
#endif

            var insert = rs.CreateRecord();
            insert.SetInt32(0, 100);
            insert.SetDecimal(4, 1.245m);
            Throws<ArgumentException>(() => { insert.SetInt32(4, 7); return 0; });
            rs.Insert(insert, DbInsertOptions.PositionOnInsertedRow);
            Check(rs.GetDecimal(4) == 1.25m, "Inserted numeric value.");
            rs.SetSqlDecimal(4, new SqlDecimal(-1.245m));
            Throws<SqlTruncateException>(() => { rs.SetDecimal(4, 1000000m); return 0; });
            rs.Update();
        }
        q.CommandText = "SELECT N FROM SetterTypes WHERE I=100";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetDecimal(0) == -1.25m && !r.Read(), "Updated numeric value.");
        }
    }

    static void CheckInsertPosition(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE Positions (Id int)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO Positions VALUES (1)";
        q.ExecuteNonQuery();
        int id = 1;
        foreach (bool direct in new[] { false, true })
        foreach (bool scroll in new[] { false, true })
        foreach (int flags in new[] { 0, 1, 2, 3, 4, 5, 6, 7, -1 })
        {
            id++;
            q.CommandType = direct ? CommandType.TableDirect : CommandType.Text;
            q.CommandText = direct ? "Positions" : "SELECT * FROM Positions";
            bool conflicting = (flags & 3) == 3;
            bool unsupported = flags == 2 && !direct && !scroll;
            var options = ResultSetOptions.Updatable | (scroll ? ResultSetOptions.Scrollable : ResultSetOptions.None);
            using (var rs = q.ExecuteResultSet(options))
            {
                Check(rs.Read(), "Position test missing first row.");
                int original = rs.GetInt32(0);
                var record = rs.CreateRecord();
                record.SetInt32(0, id);
                try
                {
                    rs.Insert(record, (DbInsertOptions)flags);
                    Check(!conflicting && !unsupported, "Invalid insert position accepted.");
                }
                catch (ArgumentException) { if (!conflicting) throw; }
                catch (SqlCeException e) { if (!unsupported || e.NativeError != 25593) throw; }
                Check(rs.GetInt32(0) == (flags == 2 && !unsupported ? id : original), "Wrong insert position.");
            }
            q.CommandType = CommandType.Text;
            q.CommandText = "SELECT COUNT(*) FROM Positions WHERE Id=" + id;
            Check(Convert.ToInt32(q.ExecuteScalar()) == (conflicting || unsupported ? 0 : 1), "Unexpected inserted row count.");
        }
    }

    static void CheckBuffers(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE BufferRows (Id int, S nvarchar(10) DEFAULT 'abc', B varbinary(10), L ntext, X image)";
        q.ExecuteNonQuery();
        q.CommandText = "SELECT * FROM BufferRows";
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable | ResultSetOptions.Scrollable))
        {
            var record = rs.CreateRecord();
            record.SetInt32(0, 1);
            foreach (int i in new[] { 1, 3 })
            {
                var chars = "abc".ToCharArray();
                record.SetObjectRef(i, chars);
                chars[0] = 'Z';
                Check(ReferenceEquals(chars, record.GetValue(i)) && record.GetString(i) == "Zbc", "Character reference.");
                Throws<InvalidCastException>(() => { record.SetChars(i, 1, new[] { 'x' }, 0, 1); return 0; });
                Check(ReferenceEquals(chars, record.GetValue(i)) && chars[1] == 'b', "Rejected character patch.");
            }
            foreach (int i in new[] { 2, 4 })
            {
                var bytes = new byte[] { 1, 2, 3 };
                record.SetObjectRef(i, bytes);
                record.SetBytes(i, 1, new byte[] { 9 }, 0, 1);
                Check(ReferenceEquals(bytes, record.GetValue(i)) && bytes[1] == 9, "In-place byte patch.");
                record.SetBytes(i, 4, new byte[] { 8 }, 0, 1);
                Check(!ReferenceEquals(bytes, record.GetValue(i)) && bytes.Length == 3 &&
                    BitConverter.ToString((byte[])record.GetValue(i)) == "01-09-03-00-08", "Buffer growth.");
            }
            rs.Insert(record, DbInsertOptions.PositionOnInsertedRow);
            var original = (byte[])rs.GetValue(2);
            Check(ReferenceEquals(original, rs.GetValue(2)), "Inline binary cache.");
            Check(!ReferenceEquals(rs.GetValue(4), rs.GetValue(4)), "Image read isolation.");
            rs.SetBytes(2, 0, new byte[] { 4 }, 0, 1);
            Check(original[0] == 4 && ReferenceEquals(original, rs.GetValue(2)), "Pending binary patch.");
            Check(rs.ReadFirst() && ((byte[])rs.GetValue(2))[0] == 1, "Discarded edit leaked into row.");
            ((byte[])rs.GetValue(2))[0] = 77;
            rs.SetInt32(0, 2);
            rs.Update();
            Check(((byte[])rs.GetValue(2))[0] == 1, "Unassigned bytes written.");
            foreach (int i in new[] { 1, 3 })
            {
                var chars = "xyz".ToCharArray();
                rs.SetObjectRef(i, chars);
                chars[0] = 'Y';
            }
            foreach (int i in new[] { 2, 4 })
            {
                var bytes = new byte[] { 3, 4 };
                rs.SetObjectRef(i, bytes);
                rs.SetBytes(i, 1, new byte[] { 7 }, 0, 1);
                Check(bytes[1] == 7, "Pending reference.");
            }
            rs.Update();
            var boxed = rs.CreateRecord();
            boxed.SetInt32(0, 3);
            boxed.SetValue(1, new SqlChars("abc".ToCharArray()));
            boxed.SetValue(2, new SqlBytes(new byte[] { 1 }));
            Check(boxed.IsDBNull(1) && boxed.IsDBNull(2) && boxed.GetValue(1) == null && boxed.GetValue(2) == null,
                "Boxed SQL buffers.");
            rs.Insert(boxed, DbInsertOptions.PositionOnInsertedRow);
            Check(rs.IsDBNull(1) && rs.IsDBNull(2), "Boxed SQL buffers must not select defaults.");
#if NET8_0_OR_GREATER
            var large = rs.CreateRecord();
            large.SetInt32(0, 4);
            var payload = new byte[131072];
            payload[65536] = 123;
            large.SetValue(4, payload);
            rs.Insert(large, DbInsertOptions.PositionOnInsertedRow);
            var slice = new byte[8];
            rs.GetBytes(4, 65536, slice, 0, slice.Length);
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 128; i++)
                Check(rs.GetBytes(4, 65536, slice, 0, slice.Length) == 8 && slice[0] == 123, "Result set image slice.");
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine("Result set image slices allocated {0} bytes.", allocated);
            Check(allocated < payload.Length, "Partial reads copied the entire image.");
            rs.Delete();
#endif
        }
    }

    static void VerifyBuffers(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT * FROM BufferRows ORDER BY Id", db))
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(0) == 2 && r.GetString(1) == "Yyz" && r.GetString(3) == "Yyz" &&
                BitConverter.ToString((byte[])r.GetValue(2)) == "03-07" &&
                BitConverter.ToString((byte[])r.GetValue(4)) == "03-07", "Reopened buffers.");
            Check(r.Read() && r.GetInt32(0) == 3 && r.IsDBNull(1) && r.IsDBNull(2) && !r.Read(), "Reopened NULLs.");
        }
    }

    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                foreach (string sql in new[] {
                    "CREATE TABLE Entries (Id int NOT NULL, CONSTRAINT PK_Entries PRIMARY KEY (Id))",
                    "INSERT INTO Entries VALUES (1)", "INSERT INTO Entries VALUES (2)" })
                {
                    q.CommandText = sql;
                    q.ExecuteNonQuery();
                }
                CheckSchemaOnly(db);
                CheckTypedAccess(q);
                CheckNames(q);
                CheckSetters(q);
                CheckInsertPosition(q);
                CheckBuffers(q);
                foreach (string text in new[] { "SELECT Id FROM Entries", "SELECT Id FROM Entries ORDER BY Id",
                    "SELECT Id FROM Entries WHERE Id<0", "Entries" })
                {
                    bool direct = text == "Entries";
                    bool empty = text.Contains("WHERE");
                    q.CommandText = text;
                    q.CommandType = direct ? CommandType.TableDirect : CommandType.Text;
                    foreach (var index in direct ? new[] { "", "PK_Entries" } : new[] { "" })
                    {
                        if (index != "") q.IndexName = index;
                        foreach (var mode in new[] { CommandBehavior.Default, CommandBehavior.SchemaOnly,
                            CommandBehavior.KeyInfo, CommandBehavior.SingleRow, CommandBehavior.SequentialAccess,
                            (CommandBehavior)64 | CommandBehavior.SingleRow, (CommandBehavior)128 | CommandBehavior.SchemaOnly })
                            Inspect(q.ExecuteReader(mode), direct, empty || (mode & CommandBehavior.SchemaOnly) != 0,
                                (mode & CommandBehavior.SingleRow) != 0);
                        Inspect(q.ExecuteResultSet(ResultSetOptions.Scrollable), true, empty, false);
                        Inspect(q.ExecuteResultSet(ResultSetOptions.None), direct, empty, false);
                    }
                }
            }
            using (var reopened = new SqlCeConnection(cs))
            {
                reopened.Open();
                VerifyBuffers(reopened);
            }
        }
        finally { File.Delete(path); }
    }
}
