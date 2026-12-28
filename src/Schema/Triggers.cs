namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal static string TriggerEvent(string sql) =>
        sql.StartsWith("AFTER DELETE ", StringComparison.OrdinalIgnoreCase) ? "DELETE" :
        sql.StartsWith("AFTER UPDATE ", StringComparison.OrdinalIgnoreCase) ? "UPDATE" : "INSERT";

    internal Definition[]? Triggers(string table, string verb)
    {
        if (!HasTable(ObjectTable)) return null;
        List<Definition>? matches = null;
        foreach (var d in Definitions())
            if (d.Kind == "TRIGGER" && Same(d.Target, table) && TriggerEvent(d.Sql) == verb)
                (matches ??= []).Add(d);
        return matches?.ToArray();
    }
}

internal sealed partial class Statement
{
    // Nested statements share the outer statement's unpublished image.
    // An active trigger cannot call itself, even through another table.
    sealed record TriggerFrame(Sdf Database, string Name, TriggerFrame? Previous);
    TriggerFrame? triggerFrame;
    readonly record struct Transition(object[]? Old, object[]? New);

    void FireTriggers(Sdf db, SqlCeConnection connection, Heap heap, Sdf.Definition[] triggers, Transition row)
    {
        foreach (var trigger in triggers) RunTrigger(db, connection, heap, trigger, row.Old, row.New);
    }

    void RunTrigger(Sdf db, SqlCeConnection connection, Heap heap, Sdf.Definition trigger, object[]? old, object[]? next)
    {
        int depth = 0;
        for (var frame = triggerFrame; frame != null; frame = frame.Previous)
        {
            if (Same(frame.Name, trigger.Name)) return;
            if (++depth >= 16) throw new NotSupportedException("Trigger nesting exceeds 16 levels.");
        }
        bool validate = old == null && next == null;
        var verb = Sdf.TriggerEvent(trigger.Sql);
        var input = Tokenize(trigger.Sql, CommandType.Text);
        int offset = verb == "INSERT" ? 0 : 2;
        if (offset >= input.Count) throw Syntax();
        while (offset < input.Count)
        {
            if (input[offset].ToUpperInvariant() is not ("INSERT" or "UPDATE" or "DELETE"))
                throw new NotSupportedException("Trigger actions must be INSERT, UPDATE or DELETE statements.");
            using var action = new SqlCeCommand("", command.Connection, command.EffectiveTransaction);
            var body = new List<string>();
            while (offset < input.Count && input[offset] != ";")
            {
                string token = input[offset++];
                if (token[0] is '@' or '?') throw Syntax();
                bool before = Same(token, "OLD");
                if ((before || Same(token, "NEW")) && offset + 1 < input.Count && input[offset] == ".")
                {
                    if (before && verb == "INSERT" || !before && verb == "DELETE") throw Syntax();
                    string name = DecodeIdentifier(input[offset + 1]) ?? throw Syntax();
                    int ordinal = Array.FindIndex(heap.Columns, c => Same(c.Name, name));
                    if (ordinal < 0) throw InvalidColumn(new(token, name));
                    var column = heap.Columns[ordinal];
                    string parameter = "@row" + offset;
                    var type = column.Code switch
                    {
                        CeType.Numeric => SqlDbType.Decimal,
                        CeType.RowVersion => SqlDbType.Timestamp,
                        _ => Enum.Parse<SqlDbType>(column.Code.ToString())
                    };
                    var p = action.Parameters.Add(parameter, type);
                    if (column.Code == CeType.Numeric) (p.Precision, p.Scale) = (column.Precision, column.Scale);
                    p.Value = (before ? old : next)?[ordinal] ?? DBNull.Value;
                    body.Add(parameter);
                    offset += 2;
                }
                else body.Add(token);
            }
            // Only tokens from the definition contribute SQL. OLD and NEW
            // values are bound parameters, including strings with semicolons.
            action.CommandText = string.Join(" ", body);
            var nested = new Statement(action) { triggerFrame = new(db, trigger.Name, triggerFrame) };
            nested.Execute(connection, validate ? CommandBehavior.SchemaOnly : CommandBehavior.Default, false);
            offset++;
        }
    }
}

public sealed partial class SqlCeConnection
{
    internal void LockTriggerTarget(string table, bool delete) => file!.Shared.Locks.Write(this, table, false, delete);
}
