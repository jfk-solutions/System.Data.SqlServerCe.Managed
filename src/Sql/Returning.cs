namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // Discover the extended INSERT shape before selecting a writable snapshot.
    // The usual single tuple still uses the transaction's append batch.
    bool ExtendedInsert(out bool conflict)
    {
        conflict = false;
        bool multiple = false;
        int depth = 0;
        for (int i = position; i < tokens.Count; i++)
        {
            string token = tokens[i];
            if (token == "(") depth++;
            else if (token == ")") depth--;
            else if (depth == 0)
            {
                if (token == ",") multiple = true;
                if (Same(token, "ON")) return conflict = true;
                if (Same(token, "RETURNING") || Same(token, "OUTPUT")) return true;
            }
        }
        return multiple;
    }

    sealed class OutputRows(Column[] columns, int[] ordinals, bool[]? previous = null, string?[]? aliases = null)
    {
        internal readonly DataTable Result = new();
        internal void Describe()
        {
            for (int n = 0; n < ordinals.Length; n++)
            {
                int i = ordinals[n];
                string name = aliases?[n] ?? columns[i].Name;
                var field = Result.Columns.Add(Result.Columns.Contains(name) ? $"\0{n}" : name, columns[i].ResultType);
                if (field.ColumnName != name) field.Caption = name;
                field.ExtendedProperties["Column"] = columns[i];
            }
        }

        internal void Add(object[] values, object[]? old = null)
        {
            var result = new object[ordinals.Length];
            for (int n = 0; n < result.Length; n++)
                result[n] = (previous?[n] == true ? old ?? values : values)[ordinals[n]];
            Result.Rows.Add(result);
        }
    }

    OutputRows? ReadOutput(Heap heap, string verb, bool[]? required = null)
    {
        if (!Take("OUTPUT")) return null;
        var columns = new List<int>();
        var previous = new List<bool>();
        var aliases = new List<string?>();
        do
        {
            bool old = Take("DELETED");
            if (!old) Require("INSERTED");
            if (old && verb == "INSERT" || !old && verb == "DELETE") throw Syntax();
            Require(".");
            void Include(int i, string? alias)
            {
                if (required != null) required[i] = true;
                columns.Add(i);
                previous.Add(old);
                aliases.Add(alias);
            }
            if (Take("*"))
            {
                for (int i = 0; i < heap.Columns.Length; i++)
                    if (!heap.Columns[i].SystemColumn) Include(i, null);
            }
            else Include(heap.Index(Identifier()), Take("AS") ? Identifier() : null);
        } while (Take(","));
        var output = new OutputRows(heap.Columns, columns.ToArray(), previous.ToArray(), aliases.ToArray());
        output.Describe();
        return output;
    }

    OutputRows? Returning(Heap heap, bool[]? required = null)
    {
        if (!Take("RETURNING")) return null;
        int[] columns = Take("*")
            ? Enumerable.Range(0, heap.Columns.Length).Where(i => !heap.Columns[i].SystemColumn).ToArray()
            : Names().Select(heap.Index).ToArray();
        if (required != null)
            foreach (int i in columns) required[i] = true;
        var output = new OutputRows(heap.Columns, columns);
        output.Describe();
        return output;
    }

    (DataTable? Result, int Affected) InsertRows(SqlCeConnection connection, Sdf db, Heap heap,
        List<Dictionary<int, object?>> rows, Sdf.Definition[]? triggers, OutputRows? output)
    {
        TableIndex? index = null;
        Dictionary<int, BoundScalar>? assignments = null;
        if (Take("ON"))
        {
            if (output != null) throw Syntax();
            Require("CONFLICT");
            Require("(");
            var target = Names().Select(heap.Index).ToArray();
            Require(")");
            index = heap.Indexes.FirstOrDefault(ix => ix.Unique && ix.Parts.Select(p => p.Ordinal).SequenceEqual(target))
                ?? throw new InvalidOperationException("The conflict target must match a unique index.");
            Require("DO");
            if (!Take("NOTHING"))
            {
                Require("UPDATE");
                Require("SET");
                assignments = [];
                var fields = Fields(heap.Name!, heap.Columns).Concat(Fields("excluded", heap.Columns)
                    .Select(f => f with { Scope = 1 })).ToArray();
                do
                {
                    int i = heap.Index(Identifier());
                    var c = heap.Columns[i];
                    if (c.Identity != null || c.SystemColumn || i == heap.RowVersionOrdinal)
                        throw Identity.ReadOnly(c, true);
                    Require("=");
                    assignments.Add(i, BindScalar(ReadScalar(1), fields));
                } while (Take(","));
            }
        }
        output ??= Returning(heap);
        Take(";");
        if (position != tokens.Count) throw Syntax();
        if (schemaOnly) return (output?.Result, -1);
        var updateTriggers = assignments == null ? null : db.Triggers(heap.Name!, "UPDATE");
        int affected = 0;
        SqlCeConnection.Reservation? last = null;
        try
        {
            foreach (var changes in rows)
            {
                var values = new object[heap.Columns.Length];
                for (int i = 0; i < values.Length; i++)
                    values[i] = changes.GetValueOrDefault(i) ?? DefaultValue(heap.Columns[i]);
                var reservation = InsertIdentity(connection, db, heap, values, changes.Keys);
                last?.Accept();
                last?.Dispose();
                last = reservation;
                if (last != null)
                    foreach (int i in changes.Keys)
                        if (heap.Columns[i].Identity != null) throw Identity.ReadOnly(heap.Columns[i], false);
                int match = index == null ? -1 : Sdf.ConflictRow(heap, index, values);
                if (match >= 0)
                {
                    if (assignments == null) continue;
                    var old = heap.DecodeStorage(heap.Rows[match]);
                    object[] input = [.. old, .. values];
                    values = (object[])old.Clone();
                    foreach (var (i, expression) in assignments)
                        values[i] = AssignmentValue(expression.Read(input), heap.Columns[i], source: expression.Column);
                    db.Stamp(heap, values, false);
                    db.ReplaceRow(heap, match, heap.Encode(values, heap.Rows[match], old));
                    output?.Add(heap.Decode(heap.Rows[match]));
                    db.Save(heap, updating: true);
                    if (updateTriggers != null)
                    {
                        FireTriggers(db, connection, heap, updateTriggers, new(old, heap.DecodeStorage(heap.Rows[match])));
                        heap = db.Table(heap.Name!, true);
                    }
                }
                else
                {
                    db.Stamp(heap, values, true);
                    var record = heap.Encode(values);
                    output?.Add(heap.Decode(record));
                    if (index == null) db.StageInsert(heap, record);
                    else
                    {
                        heap.Rows.Add(record);
                        db.Save(heap);
                    }
                    db.AcceptTrackedInsert(heap);
                    if (triggers is { Length: > 0 })
                    {
                        db.FlushInserts();
                        FireTriggers(db, connection, heap, triggers, new(null, heap.DecodeStorage(record)));
                        heap = index == null ? db.InsertTable(heap.Name!) : db.Table(heap.Name!, true);
                    }
                }
                affected++;
            }
            db.FlushInserts();
            if (triggerFrame == null && (affected != 0 || last != null)) ApplyTarget(connection, db);
            last?.Accept();
            return (output?.Result, affected);
        }
        finally { last?.Dispose(); }
    }
}

internal sealed partial class Sdf
{
    internal static int ConflictRow(Heap heap, TableIndex index, object[] values)
    {
        var key = IndexBytes(index, heap.Columns, values);
        int[] ordinals = index.Parts.Select(p => p.Ordinal).ToArray();
        return heap.Rows.FindIndex(row => key.AsSpan().SequenceEqual(
            IndexBytes(index, heap.Columns, heap.DecodeKeys(row, ordinals))));
    }
}
