namespace System.Data.SqlServerCe;

// Extensions use ordinary CE tables and types. Native clients can inspect
// these rows but do not interpret a definition or execute a trigger.
internal sealed partial class Sdf
{
    internal const string ObjectTable = "SqlCeManagedDefinitions";
    internal sealed record Definition(string Name, string Kind, string Target, string Sql);
    static readonly Column[] DefinitionColumns =
    [
        new("ObjectName", CeType.NVarChar, 256, 0, false),
        new("ObjectKind", CeType.NVarChar, 32, 1, false),
        new("TableName", CeType.NVarChar, 256, 2, false),
        new("DefinitionSql", CeType.NText, 8000, 3, false)
    ];

    Heap Definitions(bool write)
    {
        var table = Table(ObjectTable, write);
        if (table.Columns.Length != DefinitionColumns.Length ||
            !table.Columns.Zip(DefinitionColumns).All(p => p.First.Name == p.Second.Name && p.First.Code == p.Second.Code) ||
            !HasDefinitionKey())
            throw new InvalidOperationException("The managed definition table name is already in use.");
        return table;
    }

    bool HasDefinitionKey() => catalog.Any(r => Short(r, 15) == 2 && Same(Name(r, 0), ObjectTable) &&
        Same(Name(r, 1), "PK_SqlCeManagedDefinitions"));

    internal IEnumerable<Definition> Definitions()
    {
        if (!HasTable(ObjectTable) || !HasDefinitionKey()) yield break;
        var table = Definitions(false);
        foreach (var row in table.Rows)
        {
            var values = table.Decode(row);
            yield return new((string)values[0], (string)values[1], (string)values[2], (string)values[3]);
        }
    }

    internal void Define(Definition item)
    {
        if (Same(item.Name, ObjectTable) || HasTable(item.Name) || Definitions().Any(d => Same(d.Name, item.Name)))
            throw new InvalidOperationException("Duplicate SQL object name.");
        if (!HasTable(ObjectTable))
            CreateTable(ObjectTable, DefinitionColumns.ToList(), [new("PK_SqlCeManagedDefinitions", true, ["ObjectName"])], []);
        var table = Definitions(true);
        table.Rows.Add(table.Encode([item.Name, item.Kind, item.Target, item.Sql]));
        Save(table);
    }

    internal void DropDefinition(string name, string kind)
    {
        if (!HasTable(ObjectTable)) throw new InvalidOperationException("Unknown SQL object.");
        var table = Definitions(true);
        int index = table.Rows.FindIndex(row =>
        {
            var values = table.Decode(row);
            return Same(name, (string)values[0]) && kind == (string)values[1];
        });
        if (index < 0) throw new InvalidOperationException("Unknown SQL object.");
        DeleteRows(table, [index]);
        Save(table, deleting: true);
    }
}

internal sealed partial class Statement
{
    void SqlObject(SqlCeConnection connection, bool create)
    {
        string kind = Next().ToUpperInvariant();
        string name = Identifier();
        using var write = connection.BeginWrite(command.EffectiveTransaction, Sdf.ObjectTable, ddl: true);
        var db = connection.Snapshot(command.EffectiveTransaction, true);
        string target = "";
        string triggerEvent = "INSERT";
        if (!create)
        {
            Take(";");
            if (position != tokens.Count) throw Syntax();
            db.DropDefinition(name, kind);
        }
        else
        {
            if (kind == "VIEW") Require("AS");
            else
            {
                Require("AFTER");
                triggerEvent = Next().ToUpperInvariant();
                if (triggerEvent is not ("INSERT" or "UPDATE" or "DELETE")) throw Syntax();
                Require("ON");
                target = Identifier();
                if (Same(target, Sdf.ObjectTable) || target.StartsWith("__", StringComparison.Ordinal) || !db.HasTable(target)) throw Syntax();
                if (Take("FOR")) { Require("EACH"); Require("ROW"); }
                Require("BEGIN");
            }
            int end = tokens.Count;
            if (tokens[end - 1] == ";") end--;
            if (kind == "TRIGGER")
            {
                if (!Same(tokens[end - 1], "END")) throw Syntax();
                end--;
                if (tokens[end - 1] == ";") end--;
            }
            if (position >= end) throw Syntax();
            var body = tokens.Skip(position).Take(end - position).ToArray();
            if (body.Any(t => t[0] is '@' or '?' || kind == "VIEW" && t == ";")) throw Syntax();
            string sql = string.Join(" ", body);
            if (kind == "VIEW")
            {
                using var schema = ViewQuery(db, sql, name, true, 1);
            }
            else
            {
                // Earlier definitions store the INSERT body without an event prefix.
                if (triggerEvent != "INSERT") sql = "AFTER " + triggerEvent + " " + sql;
                RunTrigger(db, connection, db.Table(target, false, indexOnly: true),
                    new(name, kind, target, sql), null, null);
            }
            db.Define(new(name, kind, target, sql));
        }
        connection.Apply(db);
    }

    DataTable ViewQuery(Sdf db, string sql, string name, bool schemaOnly, int depth)
    {
        if (depth > 64) throw Syntax();
        using var query = new SqlCeCommand(sql, command.Connection, command.EffectiveTransaction);
        var statement = new Statement(query);
        var data = statement.Select(db, schemaOnly ? CommandBehavior.SchemaOnly : CommandBehavior.Default,
            false, depth, derivedAlias: name);
        if (statement.position != statement.tokens.Count) throw Syntax();
        return data;
    }

    Source ReadView(Sdf db, Sdf.Definition view, bool schemaOnly, int depth)
    {
        string alias = Alias() ?? view.Name;
        if (!command.ExecutionConnection.ProtectRead(Sdf.ObjectTable)) throw new RefreshQueryException();
        var data = ViewQuery(db, view.Sql, view.Name, schemaOnly, depth + 1);
        var columns = UnionColumns(data).Select((c, i) => c with { Name = data.Columns[i].ColumnName }).ToArray();
        return new(Fields(alias, columns), data.Rows.Cast<DataRow>().Select(r => new Row(r.ItemArray!, -1)), null);
    }
}
