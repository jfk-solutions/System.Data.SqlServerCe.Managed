using System;
using System.Data;
using System.Data.SqlServerCe;
using System.Data.SqlTypes;
using System.IO;

public static class ParameterMetadataTests
{
    enum Code : ushort { Item = 42 }

    public static void Run()
    {
        ParameterNames();
        object[] values = { (sbyte)3, (ushort)3, 3U, 3UL, Code.Item, TypeCode.String };
        DbType[] types = { DbType.SByte, DbType.UInt16, DbType.UInt32, DbType.UInt64, DbType.UInt16, DbType.Int32 };
        SqlDbType[] sql = { SqlDbType.TinyInt, SqlDbType.SmallInt, SqlDbType.Int, SqlDbType.BigInt,
            SqlDbType.SmallInt, SqlDbType.Int };
        for (int i = 0; i < values.Length; i++)
        {
            var p = new SqlCeParameter("p", values[i]);
            if (p.DbType != types[i] || p.SqlDbType != sql[i] || !Equals(p.Value, values[i]))
                throw new Exception("Inferred type for " + values[i].GetType());
            p.DbType = types[i];
            p.Value = DBNull.Value;
            if (p.DbType != types[i] || p.SqlDbType != sql[i]) throw new Exception("Explicit type " + types[i]);
            p.SqlDbType = SqlDbType.Int;
            if (p.DbType != (sql[i] == SqlDbType.Int ? types[i] : DbType.Int32))
                throw new Exception("Unexpected DbType after SqlDbType assignment.");
        }

        var number = new SqlCeParameter("n", SqlDbType.Decimal);
        number.Value = 123.450m;
        Check(number, 6, 3);
        number.Value = SqlDecimal.Null;
        Check(number, 0, 0);
        number.Precision = 8;
        number.Value = 2.1m;
        Check(number, 8, 1);
        number.Scale = 3;
        number.Value = 7;
        Check(number, 8, 3);
        number.ResetDbType();
        Check(number, 8, 3);

        var inferred = new SqlCeParameter("p", 123.450m);
        inferred.ResetDbType();
        Check(inferred, 0, 0);
        var configured = new SqlCeParameter { Precision = 8, Scale = 3, Value = 2.1m };
        Check(configured, 8, 3);

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                QueryBinding(db);
                Reuse(db);
                MultipleBindings(db);
                Project(db, 1.005m, 8, 2, 1.01m);
                Project(db, -1.005m, 8, 2, -1.01m);
                Project(db, 42, 8, 2, 42.00m);
                Project(db, DBNull.Value, 38, 0, DBNull.Value);
                Project(db, SqlDecimal.Null, 38, 0, DBNull.Value);
                try
                {
                    Project(db, 999999.995m, 8, 2, DBNull.Value);
                    throw new Exception("Accepted decimal overflow after rounding.");
                }
                catch (SqlCeException e)
                {
                    if (e.NativeError != 26306 || e.HResult != -2147467259) throw;
                }
            }
        }
        finally { File.Delete(path); }
    }

    static void ParameterNames()
    {
        string[,] pairs = {
            { "\uFF21", "a" }, { "\u304b", "\u30ab" }, { "\uff88", "\u30cd" },
            { "\u00e9", "e\u0301" }, { "Stra\u00dfe", "STRASSE" },
            { "\u00c6", "ae" }, { "\u0153", "oe" }, { "\u00de", "th" }
        };
        for (int i = 0; i < pairs.GetLength(0); i++)
        using (var command = new SqlCeCommand())
        {
            var ps = command.Parameters;
            string name = pairs[i, 1];
            var first = ps.AddWithValue("@" + pairs[i, 0], 1);
            if (ps.IndexOf(name) != 0 || ps.IndexOf("@" + name) != 0 || ps.Contains(name))
                throw new Exception("Parameter lookup " + i);
            try
            {
                var unexpected = ps[name];
                throw new Exception("Unexpected parameter " + unexpected);
            }
            catch (IndexOutOfRangeException) { }
            var second = ps.AddWithValue("@" + name, 2);
            if (ps.IndexOf(name) != 0 || !ps.Contains(name) || ps[name] != second)
                throw new Exception("Parameter precedence " + i);
            ps.RemoveAt(name);
            if (ps.Count != 1 || ps[0] != second || ps.Contains(first))
                throw new Exception("Parameter removal " + i);
        }
        using (var command = new SqlCeCommand())
        {
            var ps = command.Parameters;
            if (ps.AddWithValue("@", 1).ParameterName != "Parameter1")
                throw new Exception("Unnamed parameter with a prefix.");
            ps.AddWithValue("@a", 2);
            if (ps.IndexOf("\u00e1") != -1 || ps.IndexOf("a ") != -1)
                throw new Exception("Parameter accents or trailing spaces ignored.");
        }
    }

    static void MultipleBindings(SqlCeConnection db)
    {
        using (var create = new SqlCeCommand("CREATE TABLE PairValues (Label nvarchar(10), Amount numeric(9,3))", db))
            create.ExecuteNonQuery();

        foreach (bool positional in new[] { false, true })
        foreach (bool numberFirst in new[] { false, true })
        foreach (bool insert in new[] { false, true })
        foreach (string change in new[] { "same", "precision", "scale", "smaller", "integral", "null" })
        using (var tx = db.BeginTransaction())
        {
            string fields = numberFirst ? "Amount, Label" : "Label, Amount";
            string args = positional ? "?, ?" : numberFirst ? "@n, @s" : "@s, @n";
            string sql = insert ? "INSERT INTO PairValues (" + fields + ") VALUES (" + args + ")" : "SELECT " + args;
            using (var q = new SqlCeCommand(sql, db, tx))
            {
                var number = new SqlCeParameter("n", SqlDbType.Decimal);
                number.Precision = 6;
                number.Scale = 2;
                number.Value = change == "null" ? (object)DBNull.Value : 0m;
                var text = new SqlCeParameter("s", SqlDbType.NChar, 3);
                text.Value = "old";
                // Named parameters can be added in a different order than they appear.
                bool addNumberFirst = positional ? numberFirst : !numberFirst;
                q.Parameters.Add(addNumberFirst ? number : text);
                q.Parameters.Add(addNumberFirst ? text : number);
                q.Prepare();
                if (insert) q.ExecuteNonQuery();
                else q.ExecuteScalar();

                text.Size = 5;
                text.Value = "abcde";
                if (change == "precision") number.Precision = 7;
                if (change == "smaller") number.Precision = 5;
                if (change == "smaller" || change == "integral") number.Scale = 1;
                if (change == "scale") number.Scale = 3;
                number.Value = 1.237m;
                if (insert)
                {
                    q.ExecuteNonQuery();
                    q.CommandText = "SELECT " + fields + " FROM PairValues WHERE Amount > 0";
                    q.Parameters.Clear();
                }
                string label = change == "same" || change == "smaller" ? "abc" : "abcde";
                decimal expected = change == "scale" ? 1.237m : change == "integral" ? 1.2m : 1.24m;
                using (var r = q.ExecuteReader())
                {
                    if (!r.Read() || r.GetString(numberFirst ? 1 : 0) != label ||
                        r.GetDecimal(numberFirst ? 0 : 1) != expected || r.Read())
                        throw new Exception("Unexpected binding after " + change + " in " + sql);
                }
            }
            tx.Rollback();
        }
    }

    static void Reuse(SqlCeConnection db)
    {
        foreach (string reset in new[] { "none", "prepare", "same", "change", "replace", "clear", "reopen" })
        using (var q = new SqlCeCommand("SELECT @p", db))
        {
            var p = q.Parameters.Add("@p", SqlDbType.Int);
            p.Value = 1;
            q.Prepare();
            if (!Equals(q.ExecuteScalar(), 1)) throw new Exception("Initial binding.");
            if (reset == "replace") q.Parameters[0] = p = new SqlCeParameter("@p", SqlDbType.Int);
            if (reset == "clear")
            {
                q.Parameters.Clear();
                p = q.Parameters.Add("@p", SqlDbType.Int);
            }
            p.SqlDbType = SqlDbType.NVarChar;
            p.Value = "123";
            if (reset == "prepare") q.Prepare();
            if (reset == "same") q.CommandText = "SELECT @p";
            if (reset == "change") q.CommandText = "SELECT @p AS A";
            if (reset == "reopen") { db.Close(); db.Open(); }
            bool retained = reset == "none" || reset == "replace" || reset == "clear";
            if (!Equals(q.ExecuteScalar(), retained ? (object)123 : "123") ||
                p.SqlDbType != SqlDbType.NVarChar || !Equals(p.Value, "123"))
                throw new Exception("Parameter declaration after " + reset);
        }

        using (var q = new SqlCeCommand("SELECT @p", db))
        {
            var p = q.Parameters.Add("@p", SqlDbType.Decimal);
            p.Precision = 6;
            p.Scale = 2;
            p.Value = 1m;
            q.ExecuteScalar();
            p.Precision = 5;
            p.Scale = 1;
            p.Value = 1.234m;
            if (!Equals(q.ExecuteScalar(), 1.23m)) throw new Exception("Retained decimal scale.");
            p.Precision = 7;
            p.Scale = 3;
            if (!Equals(q.ExecuteScalar(), 1.234m)) throw new Exception("Expanded decimal scale.");
        }

        foreach (var type in new[] { SqlDbType.NChar, SqlDbType.Binary })
        using (var q = new SqlCeCommand("SELECT @p", db))
        {
            bool binary = type == SqlDbType.Binary;
            var p = q.Parameters.Add("@p", type);
            p.Value = binary ? (object)new byte[] { 1, 2 } : "ab";
            q.ExecuteScalar();
            p.Value = binary ? (object)new byte[] { 1, 2, 3 } : "abc";
            try { q.ExecuteScalar(); throw new Exception("Unlimited repeated input for " + type); }
            catch (InvalidOperationException) { }
            q.Prepare();
            var value = q.ExecuteScalar();
            if (binary ? !(value is byte[]) || ((byte[])value).Length != 8000 :
                !Equals(value, "abc".PadRight(4000))) throw new Exception("Reprepared width for " + type);
        }

        foreach (var type in new[] { SqlDbType.NChar, SqlDbType.NVarChar, SqlDbType.Binary, SqlDbType.VarBinary })
        foreach (int limit in new[] { 2, 7, 0 })
        using (var q = new SqlCeCommand("SELECT @p", db))
        {
            bool binary = type == SqlDbType.Binary || type == SqlDbType.VarBinary;
            var p = q.Parameters.Add("@p", type, 3);
            p.Value = binary ? (object)new byte[] { 1, 2 } : "ab";
            q.ExecuteScalar();
            p.Size = limit;
            p.Value = binary ? (object)new byte[] { 1, 2, 3, 4, 5 } : "abcde";
            object result;
            try { result = q.ExecuteScalar() ?? DBNull.Value; }
            catch (InvalidOperationException) { if (limit == 0) continue; throw; }
            if (limit == 0 || p.Size != limit) throw new Exception("Reused width for " + type);
            string expected = limit == 7 ? "abc" : type == SqlDbType.NChar ? "ab " : "ab";
            if (binary) expected = limit == 7 ? "01-02-03" : type == SqlDbType.Binary ? "01-02-00" : "01-02";
            if (!Equals(expected, binary ? BitConverter.ToString((byte[])result) : result))
                throw new Exception("Reused value for " + type);
        }
    }

    static void QueryBinding(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT @p", db))
        {
            var p = q.Parameters.Add("@p", SqlDbType.Money);
            p.Value = 1.99999m;
            if (!Equals(q.ExecuteScalar(), 1.9999m)) throw new Exception("Currency binding.");
        }
        foreach (int size in new[] { 0, 5 })
        {
            using (var q = new SqlCeCommand("SELECT @p", db))
            {
                var p = q.Parameters.Add("@p", SqlDbType.NChar);
                p.Size = size;
                p.Value = "xy";
                if (!Equals(q.ExecuteScalar(), "xy".PadRight(size == 0 ? 4000 : size)))
                    throw new Exception("NChar padding.");
            }
            using (var q = new SqlCeCommand("SELECT @p", db))
            {
                var p = q.Parameters.Add("@p", SqlDbType.Binary);
                p.Size = size;
                p.Value = new byte[] { 1, 2 };
                var bytes = q.ExecuteScalar() as byte[];
                if (bytes == null || bytes.Length != (size == 0 ? 8000 : size) || bytes[0] != 1 || bytes[1] != 2 ||
                    bytes[2] != 0 || ((byte[])p.Value).Length != 2) throw new Exception("Binary padding.");
            }
        }
        using (var q = new SqlCeCommand("CREATE TABLE T (Id int NOT NULL PRIMARY KEY, V int)", db))
        {
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO T VALUES(1,1)";
            q.ExecuteNonQuery();
        }
        var previous = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            foreach (string sql in new[] { "SELECT @p", "SELECT V FROM T WHERE Id=@p",
                "SELECT V FROM T WHERE V=@p", "SELECT V FROM T WHERE Id>=@p AND Id<2" })
            using (var q = new SqlCeCommand(sql, db))
            {
                var p = q.Parameters.Add("@p", SqlDbType.Decimal);
                p.Precision = 6;
                p.Scale = 2;
                p.Value = "1,001";
                q.Prepare();
                if (!Equals(q.ExecuteScalar(), sql == "SELECT @p" ? (object)1m : 1))
                    throw new Exception("Decimal binding in " + sql);
                p.Value = "1.001";
                if (!Equals(q.ExecuteScalar(), sql == "SELECT @p" ? (object)1001m : null))
                    throw new Exception("Repeated decimal binding in " + sql);
                using (var bit = new SqlCeCommand(sql, db))
                {
                    p = bit.Parameters.Add("@p", SqlDbType.Bit);
                    p.Value = "1";
                    try
                    {
                        bit.ExecuteScalar();
                        throw new Exception("Accepted invalid bit in " + sql);
                    }
                    catch (FormatException) { }
                }
            }
        }
        finally { System.Threading.Thread.CurrentThread.CurrentCulture = previous; }
    }

    static void Project(SqlCeConnection db, object input, int precision, int scale, object expected)
    {
        using (var q = new SqlCeCommand("SELECT @p AS Amount", db))
        {
            var p = q.Parameters.Add("@p", SqlDbType.Decimal);
            p.Precision = 8;
            p.Scale = 2;
            p.Value = input;
            using (var r = q.ExecuteReader())
            {
                Check(p, 8, 2);
                var row = r.GetSchemaTable().Rows[0];
                if ((short)row["NumericPrecision"] != precision || (short)row["NumericScale"] != scale ||
                    !r.Read() || !Equals(r.GetValue(0), expected) ||
                    (expected != DBNull.Value && r.GetSqlDecimal(0).Scale != scale))
                    throw new Exception("Projected decimal metadata or value for " + input);
            }
        }
    }

    static void Check(SqlCeParameter p, int precision, int scale)
    {
        if (p.Precision != precision || p.Scale != scale)
            throw new Exception("Unexpected decimal metadata " + p.Precision + "," + p.Scale);
    }
}
