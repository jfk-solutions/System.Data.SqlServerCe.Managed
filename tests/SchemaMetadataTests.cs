using System;
using System.Data;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;
using System.Text;

// Compile against both providers. Each line identifies the query, execution
// mode and ordinal so that a single changed metadata field is easy to locate.
public static class SchemaMetadataTests
{
    static readonly string[] Queries = {
        "SELECT * FROM Shapes",
        "SELECT Id AS K,Name,Code,Id+2 AS Plus,1 AS C FROM Shapes",
        "SELECT Code,Code FROM Shapes",
        "SELECT DISTINCT Id,Name FROM Shapes",
        "SELECT COUNT(*) AS Total FROM Shapes",
        "SELECT Code,COUNT(*) AS N FROM Shapes GROUP BY Code",
        "SELECT K FROM Other",
        "SELECT K,J FROM Other",
        "SELECT a.Id,b.K,b.Title FROM Shapes a LEFT JOIN Other b ON a.Id=b.K",
        "SELECT b.Title FROM Shapes a LEFT JOIN Other b ON a.Id=b.K",
        "SELECT a.Id,b.Name FROM Shapes a INNER JOIN Shapes b ON a.Id=b.Id",
        "SELECT Id FROM Shapes UNION ALL SELECT L FROM Shapes",
        "SELECT s.C FROM (SELECT Code AS C FROM Shapes) s",
        "SELECT 1 AS one",
        "Shapes"
    };

    static void Capture(StringBuilder log, SqlCeDataReader reader, string query, string mode)
    {
        using (reader)
        {
            DataTable schema = reader.GetSchemaTable();
            if (schema == null || !object.ReferenceEquals(schema, reader.GetSchemaTable()) ||
                schema.TableName != "SchemaTable" || !schema.Locale.Equals(CultureInfo.InvariantCulture) ||
                schema.Columns.Count != 19 || schema.Rows.Count != reader.FieldCount)
                throw new Exception("Invalid schema table for " + query);
            foreach (DataColumn column in schema.Columns)
                if (!column.ReadOnly) throw new Exception("Writable metadata column " + column.ColumnName);
            if (log.Length == 0)
            {
                foreach (DataColumn column in schema.Columns)
                    log.Append(column.ColumnName).Append(':').Append(column.DataType.FullName).Append('|');
                log.AppendLine();
            }
            foreach (DataRow field in schema.Rows)
            {
                log.Append(query).Append('|').Append(mode).Append('|').Append(field.RowState).Append('|')
                    .Append(field["IsKey", DataRowVersion.Original]).Append('|');
                foreach (var value in field.ItemArray)
                    log.Append(value == DBNull.Value ? "NULL" : value is SqlCeType ?
                        ((SqlCeType)value).SqlDbType.ToString() : Convert.ToString(value, CultureInfo.InvariantCulture)).Append('|');
                log.AppendLine();
            }
            if (query == "SELECT Code,Code FROM Shapes" && mode != "Default" &&
                (!object.Equals(schema.Rows[0]["IsKey"], true) || !object.Equals(schema.Rows[1]["IsKey"], false) ||
                 schema.Rows[0].RowState != DataRowState.Modified))
                throw new Exception("Expected only the first unique field to become a key.");
        }
    }

    static void CheckKeys(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("CREATE UNIQUE INDEX ByTitle ON Other (J,Title)", db))
        {
            q.ExecuteNonQuery();
            q.CommandText = "SELECT K,Title FROM Other";
            using (var reader = q.ExecuteReader(CommandBehavior.KeyInfo))
            {
                var table = reader.GetSchemaTable();
                foreach (DataRow field in table.Rows)
                    if (!object.Equals(field["IsKey"], true) || !object.Equals(field["IsUnique"], false))
                        throw new Exception("Missing part of a composite key.");
            }
        }
        using (var adapter = new SqlCeDataAdapter("SELECT Name,Code AS Alternate FROM Shapes", db))
        using (var result = new DataTable())
        {
            adapter.MissingSchemaAction = MissingSchemaAction.AddWithKey;
            adapter.Fill(result);
            if (result.PrimaryKey.Length != 1 || result.PrimaryKey[0].ColumnName != "Alternate" ||
                result.Rows.Find((short)3) == null)
                throw new Exception("Adapter missed the projected unique key.");
        }
    }

    public static string Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        var log = new StringBuilder();
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "CREATE TABLE Shapes (Id int IDENTITY PRIMARY KEY, Code smallint NOT NULL UNIQUE, " +
                    "Name nvarchar(10), Fixed nchar(8), Bin binary(5), Raw varbinary(20), Photo image, Details ntext, " +
                    "Stamp rowversion, U uniqueidentifier, D datetime, Cost money, Price numeric(10,3), L bigint, " +
                    "Tiny tinyint, B bit, X real, Y float)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Shapes(Code,Name) VALUES(3,'cat')";
                q.ExecuteNonQuery();
                q.CommandText = "CREATE TABLE Other (K int NOT NULL, J int NOT NULL, Title nvarchar(10) NOT NULL, PRIMARY KEY(K,J))";
                q.ExecuteNonQuery();
                foreach (string sql in Queries)
                {
                    q.CommandText = sql;
                    q.CommandType = sql == "Shapes" ? CommandType.TableDirect : CommandType.Text;
                    foreach (var flag in new[] { CommandBehavior.Default, CommandBehavior.KeyInfo,
                        CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo })
                        Capture(log, q.ExecuteReader(flag), sql, flag.ToString());
                    Capture(log, q.ExecuteResultSet(ResultSetOptions.Scrollable), sql, "Scrollable");
                }
                CheckKeys(db);
            }
        }
        finally { File.Delete(path); }
        return log.ToString();
    }

    public static void Compare(string path)
    {
        string[] native = File.ReadAllLines(path);
        string[] managed = Run().TrimEnd().Split(new[] { Environment.NewLine }, StringSplitOptions.None);
        if (native.Length != managed.Length) throw new Exception("Schema metadata row count mismatch.");
        for (int i = 0; i < native.Length; i++)
            if (native[i] != managed[i]) throw new Exception("Schema mismatch\n" + native[i] + "\n" + managed[i]);
        Console.WriteLine("Matched {0} reader schema rows.", native.Length - 1);
    }
}
