using System.Data;
using System.Data.SqlServerCe;

static class SchemaTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    internal static void Run(SqlCeConnection db)
    {
        Check(Guid.TryParse(db.DatabaseIdentifier, out var id), "Open database identifier.");
        var metadata = db.GetSchema();
        Check(metadata.Rows.Count == 10 && metadata.Columns.Count == 3, "Schema collection inventory.");
        var restrictions = db.GetSchema("Restrictions");
        Check(restrictions.Rows.Count == 21, "Restriction count.");
        foreach (DataRow item in metadata.Rows)
        {
            var name = (string)item["CollectionName"];
            Check(db.GetSchema(name.ToLowerInvariant()).TableName == name, "Collection casing.");
            Check(restrictions.Select($"CollectionName = '{name}'").Length == (int)item["NumberOfRestrictions"],
                "Restriction metadata.");
        }
        Check(db.GetSchema("ReservedWords").Rows.Count == 185, "Reserved word count.");
        var types = db.GetSchema("DataTypes");
        Check(types.Rows.Count == 18 && types.Columns.Count == 23 &&
            (int)types.Select("TypeName = 'nvarchar'")[0]["ColumnSize"] == 4000, "Provider SQL types.");
        var info = db.GetSchema("DataSourceInformation");
        Check((string)info.Rows[0]["DataSourceProductVersion"] == db.ServerVersion &&
            (int)info.Rows[0]["ParameterNameMaxLength"] == 128, "Provider version and parameter names.");
        Check(db.GetSchema("Tables", [null, null, "products"]).Rows.Count == 1 &&
            db.GetSchema("Tables", [null, null, "%"]).Rows.Count == 0, "Table restriction.");
        var columns = db.GetSchema("Columns", [null, null, "Products", "Title"]);
        Check(columns.Rows.Count == 1 && (int)columns.Rows[0]["CHARACTER_OCTET_LENGTH"] == 120,
            "Column restriction.");
        var indexes = db.GetSchema("Indexes", [null, null, "Order Details", "PK_Order"]);
        Check(indexes.Rows.Count == 1, "One row per index.");
        var parts = db.GetSchema("IndexColumns", [null, null, "Order Details", "PK_Order"]);
        Check(parts.Rows.Count == 2 && (string)parts.Rows[0]["COLUMN_NAME"] == "Item_Id" &&
            (int)parts.Rows[1]["ORDINAL_POSITION"] == 2, "Composite index parts.");
        var keys = db.GetSchema("ForeignKeys", [null, null, "Order Details", "FK_Order"]);
        Check(keys.Rows.Count == 1 && (string)keys.Rows[0]["IS_DEFERRABLE"] == "NO", "Foreign key restriction.");
        try { db.GetSchema("Tables", [null, null, null, null, null]); throw new Exception("Extra restrictions."); }
        catch (ArgumentException) { }
        using (var tx = db.BeginTransaction())
        {
            using var q = new SqlCeCommand("CREATE TABLE SchemaProbe (Id int)", db, tx);
            q.ExecuteNonQuery();
            Check(db.GetSchema("Tables", [null, null, "SchemaProbe"]).Rows.Count == 0, "Uncommitted schema escaped transaction.");
            q.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='SchemaProbe'";
            Check(q.ExecuteScalar() is 1, "Transaction lost pending schema.");
            tx.Rollback();
        }
        Check(db.GetSchema("Tables", [null, null, "SchemaProbe"]).Rows.Count == 0, "Schema rollback.");
        var properties = db.GetDatabaseInfo().ToDictionary(p => p.Key, p => p.Value);
        Check(properties["Encryption Mode"] == "" && properties["Case Sensitive"] == "False", "File properties.");
        db.Close();
        Check(db.DatabaseIdentifier == null, "Closed identifier.");
        db.Open();
        Check(Guid.Parse(db.DatabaseIdentifier!) != id, "Identifier after reopen.");
    }
}
