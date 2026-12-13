using System.Data;
using System.Data.SqlServerCe;

static class AdapterTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    internal static void Run(SqlCeConnection db)
    {
        using var ddl = db.CreateCommand();
        ddl.CommandText = "CREATE TABLE Records (Id int PRIMARY KEY, Tag nvarchar(10), Qty int, Code smallint NOT NULL UNIQUE)";
        ddl.ExecuteNonQuery();
        using var adapter = new SqlCeDataAdapter("SELECT * FROM Records", db);
        using var builder = new SqlCeCommandBuilder(adapter);
        Check(builder.QuoteIdentifier("a]b") == "[a]]b]" && builder.UnquoteIdentifier("[a]]b]") == "a]b",
            "Identifier quoting.");
        using (var reader = adapter.SelectCommand!.ExecuteReader(CommandBehavior.KeyInfo | CommandBehavior.SchemaOnly))
        {
            var schema = reader.GetSchemaTable();
            Check((bool)schema.Rows[0]["IsKey"] && (bool)schema.Rows[0]["IsUnique"] &&
                !(bool)schema.Rows[3]["IsKey"] && (bool)schema.Rows[3]["IsUnique"], "Key metadata.");
        }
        Check(builder.GetInsertCommand().CommandText ==
            "INSERT INTO [Records] ([Id], [Tag], [Qty], [Code]) VALUES (@p1, @p2, @p3, @p4)", "Insert SQL.");
        Check(builder.GetUpdateCommand().Parameters.Count == 10 &&
            builder.GetDeleteCommand().Parameters.Count == 6, "Original values and null checks.");
        var events = new List<string>();
        adapter.RowUpdating += (_, e) =>
        {
            Check(e.Command != null, "Missing generated command.");
            events.Add("before " + e.StatementType);
        };
        adapter.RowUpdated += (_, e) =>
        {
            Check(e.Command != null, "Missing executed command.");
            events.Add("after " + e.StatementType);
        };
        using var data = new DataTable();
        adapter.MissingSchemaAction = MissingSchemaAction.AddWithKey;
        adapter.Fill(data);
        Check(data.PrimaryKey.Length == 1 && data.PrimaryKey[0].ColumnName == "Id", "Adapter key.");
        var row = data.Rows.Add(42, DBNull.Value, 3, 10);
        Check(adapter.Update(data) == 1, "Insert via adapter.");
        row["Tag"] = "changed";
        Check(adapter.Update(data) == 1, "Update original null.");
        row.Delete();
        Check(adapter.Update(data) == 1, "Delete via adapter.");
        Check(string.Join(",", events) == "before Insert,after Insert,before Update,after Update,before Delete,after Delete",
            "Typed events.");
        row = data.Rows.Add(7, "start", DBNull.Value, 8);
        adapter.Update(data);
        ddl.CommandText = "UPDATE Records SET Tag = 'external' WHERE Id = 7";
        ddl.ExecuteNonQuery();
        row["Tag"] = "stale";
        try { adapter.Update(data); throw new Exception("Stale change overwritten."); }
        catch (DBConcurrencyException) { }
        ddl.CommandText = "SELECT Tag FROM Records WHERE Id = 7";
        Check((string)ddl.ExecuteScalar()! == "external", "Preserve concurrent change.");
    }
}
