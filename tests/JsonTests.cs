using System.Data.SqlServerCe;
using System.Text.Json;

static class JsonTests
{
    internal static void Run(string connectionString)
    {
        using var db = new SqlCeConnection(connectionString);
        db.Open();
        using var q = db.CreateCommand();

        void Expect(string expression, object value)
        {
            q.CommandText = "SELECT " + expression;
            object? actual = q.ExecuteScalar();
            if (!Equals(value, actual)) throw new Exception(expression + " returned " + actual);
        }

        Expect("ISJSON('{}')", 1);
        Expect("ISJSON('3')", 0);
        Expect("ISJSON('3', SCALAR)", 1);
        Expect("ISJSON('null', VALUE)", 1);
        Expect("ISJSON('bad')", 0);
        Expect("ISJSON(NULL)", DBNull.Value);
        Expect("ISJSON('[]', OBJECT)", 0);
        Expect("ISJSON('[]', ARRAY)", 1);
        Expect("JSON_QUERY('[1, 2]')", "[1, 2]");
        Expect("JSON_QUERY('{\"a\":[1,2]}','$.a')", "[1,2]");
        Expect("JSON_QUERY('[1]', '$[0]')", DBNull.Value);
        Expect("JSON_VALUE('{\"a.b\":[true]}', '$.\"a.b\"[0]')", "true");
        Expect("JSON_VALUE('{\"a\\\"b\":3}', '$.\"a\\\"b\"')", "3");
        Expect("JSON_VALUE('[{}]', '$[0]')", DBNull.Value);
        Expect("JSON_VALUE('[null]', 'strict $[0]')", DBNull.Value);
        Expect("JSON_VALUE('{}', 'lax $.absent')", DBNull.Value);
        Expect("JSON_MODIFY('{\"n\":3}', '$.n', NULL)", "{}");
        Expect("JSON_MODIFY('{\"n\":3}', 'strict $.n', NULL)", "{\"n\":null}");
        Expect("JSON_MODIFY('[1,2]', '$[0]', NULL)", "[null,2]");
        Expect("JSON_MODIFY('{}', '$.n', 12)", "{\"n\":12}");
        Expect("JSON_MODIFY('{}', '$.n', JSON_QUERY('[1]'))", "{\"n\":[1]}");
        Expect("JSON_MODIFY('{}', '$.n', '[1]')", "{\"n\":\"[1]\"}");
        Expect("JSON_MODIFY('{\"n\":[1]}', 'append $.n', 2)", "{\"n\":[1,2]}");
        Expect("JSON_VALUE(JSON_MODIFY('{}','$.n','a\"b\\c'),'$.n')", "a\"b\\c");
        Expect("JSON_MODIFY(NULL, '$', 2)", DBNull.Value);
        q.Parameters.AddWithValue("@doc", "[\"" + new string('a', 4001) + "\"]");
        Expect("JSON_VALUE(@doc,'$[0]')", DBNull.Value);
        foreach (var expression in new[] {
            "JSON_VALUE(@doc,'strict $[0]')", "JSON_VALUE('{}','strict $.x')",
            "JSON_QUERY('[1]','strict $[0]')", "JSON_VALUE('bad','$')",
            "JSON_MODIFY('{}','strict $.absent',4)", "JSON_MODIFY('{}','$.absent.b',4)",
            "JSON_MODIFY('[]','$[5]',2)", "JSON_VALUE('{}','$.absent[')" })
        {
            q.CommandText = "SELECT " + expression;
            try { q.ExecuteScalar(); throw new Exception("Invalid JSON expression accepted " + expression); }
            catch (Exception e) when (e is ArgumentException or JsonException) { }
        }
        q.Parameters.Clear();
        foreach (var sql in new[] { "CREATE TABLE Documents (Id int,Body ntext,Path nvarchar(10))",
            "INSERT INTO Documents VALUES (1,'[1,2]','$[0]'),(2,'[3,4]','$[1]')",
            "UPDATE Documents SET Body=JSON_MODIFY(Body,Path,Id+10)" })
        {
            q.CommandText = sql;
            q.ExecuteNonQuery();
        }
        q.CommandText = "SELECT JSON_VALUE(Body,Path) FROM Documents ORDER BY Id";
        using (var rows = q.ExecuteReader())
            if (!rows.Read() || rows.GetString(0) != "11" || !rows.Read() || rows.GetString(0) != "12")
                throw new Exception("JSON paths must follow the current row.");
        q.CommandText = "DROP TABLE Documents";
        q.ExecuteNonQuery();
    }
}
