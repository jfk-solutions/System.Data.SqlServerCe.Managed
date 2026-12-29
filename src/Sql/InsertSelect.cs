namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    static SqlCeException InsertCount(bool named, int targets, int values)
    {
        string message = named
            ? "The count of column names and source expressions do not match. " +
                $"[ Column name count = {targets},Source expression count = {values} ]"
            : "The number of columns in the query and the table must match. " +
                $"[ Number of columns in query = {values}, Number of columns in table = {targets} ]";
        var error = new SqlCeError(named ? 25502 : 25558, -2147217900, message, ["", "", ""]);
        error.NumericErrorParameters[0] = named ? targets : values;
        error.NumericErrorParameters[1] = named ? values : targets;
        return new SqlCeException(error);
    }

    int InsertFromQuery(SqlCeConnection connection, Sdf db, Heap heap, List<int> targets, bool named, Sdf.Definition[]? triggers)
    {
        // Freeze the source before appending, including when it reads the target table.
        using var source = Select(db, schemaOnly ? CommandBehavior.SchemaOnly : CommandBehavior.Default, false, insertSource: true);
        Take(";");
        if (position != tokens.Count) throw Syntax();
        if (source.Columns.Count != targets.Count)
            throw InsertCount(named, targets.Count, source.Columns.Count);
        // CE binds the source expression before inspecting the row values.
        // An untyped SELECT NULL has type varbinary, even when assigned to NTEXT.
        var inputs = new Column[targets.Count];
        for (int i = 0; i < targets.Count; i++)
        {
            var input = inputs[i] = (Column)source.Columns[i].ExtendedProperties["Column"]!;
            ValidateMoneyAssignment(input, heap.Columns[targets[i]], false);
            if (heap.Columns[targets[i]].Code == CeType.NText && input.Code == CeType.VarBinary)
                throw new SqlCeException(new SqlCeError(25947, -2147467259,
                    "The conversion is not supported. [ Type to convert from (if known) = varbinary, Type to convert to (if known) = ntext ]",
                    ["varbinary", "ntext", ""]));
        }
        if (schemaOnly) return -1;
        if (source.Rows.Count == 0) return 0;

        SqlCeConnection.Reservation? last = null;
        try
        {
            foreach (DataRow input in source.Rows)
            {
                var values = new object[heap.Columns.Length];
                for (int i = 0; i < targets.Count; i++)
                {
                    int target = targets[i];
                    var column = heap.Columns[target];
                    values[target] = column.Code is CeType.Binary or CeType.VarBinary && input[i] is not (DBNull or byte[])
                        ? CastBytes(input[i], inputs[i], column, false)
                        : AssignmentValue(input[i], column, source: column.Code == CeType.Money || inputs[i].Code == CeType.Money
                            ? inputs[i] : null);
                }
                for (int i = 0; i < values.Length; i++)
                    values[i] ??= DefaultValue(heap.Columns[i]);

                // On failure keep only the latest identity counter, never any staged rows.
                var reservation = InsertIdentity(connection, db, heap, values, targets);
                last?.Accept();
                last?.Dispose();
                last = reservation;
                if (reservation != null)
                    foreach (int target in targets)
                        if (heap.Columns[target].Identity != null) throw Identity.ReadOnly(heap.Columns[target], false);
                db.Stamp(heap, values, true);
                var encoded = heap.Encode(values);
                db.StageInsert(heap, encoded);
                db.AcceptTrackedInsert(heap);
                if (triggers is { Length: > 0 })
                {
                    db.FlushInserts();
                    FireTriggers(db, connection, heap, triggers, new(null, heap.DecodeStorage(encoded)));
                    heap = db.InsertTable(heap.Name!);
                }
            }
            db.FlushInserts();
            if (triggerFrame == null) ApplyTarget(connection, db);
            last?.Accept();
            return source.Rows.Count;
        }
        finally { last?.Dispose(); }
    }
}
