namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    enum MergeSide { Both, SourceOnly, TargetOnly }
    sealed record MergeRule(MergeSide Side, Func<object[], bool>? Condition, bool Delete,
        Dictionary<int, BoundScalar?> Values);

    MergeRule ReadMergeRule(Sdf db, Heap heap, Field[] target, Field[] source, Field[] both)
    {
        bool missing = Take("NOT");
        Require("MATCHED");
        var side = missing ? MergeSide.SourceOnly : MergeSide.Both;
        if (missing && Take("BY"))
        {
            if (Take("SOURCE")) side = MergeSide.TargetOnly;
            else Require("TARGET");
        }
        var fields = side switch { MergeSide.Both => both, MergeSide.SourceOnly => source, _ => target };
        var condition = Take("AND") ? Predicate(db, fields) : null;
        Require("THEN");
        var assignments = new Dictionary<int, BoundScalar?>();
        void Assign(int i, bool insert)
        {
            var column = heap.Columns[i];
            if (column.SystemColumn || i == heap.RowVersionOrdinal || !insert && column.Identity != null)
                throw Identity.ReadOnly(column, !insert);
            var value = Take("DEFAULT") ? null : BindScalar(ReadScalar(1), fields);
            if (!assignments.TryAdd(i, value)) throw Syntax();
        }
        if (side == MergeSide.SourceOnly)
        {
            Require("INSERT");
            int[] columns;
            if (Take("("))
            {
                columns = Names().Select(name => Resolve(target, new(null, name))).ToArray();
                Require(")");
            }
            else columns = Enumerable.Range(0, target.Length).Where(i => !target[i].Column.SystemColumn &&
                target[i].Column.Identity == null && i != heap.RowVersionOrdinal).ToArray();
            Require("VALUES");
            Require("(");
            for (int n = 0; n < columns.Length; n++)
            {
                if (n != 0) Require(",");
                Assign(columns[n], true);
            }
            Require(")");
        }
        else if (Take("DELETE")) return new(side, condition, true, assignments);
        else
        {
            Require("UPDATE");
            Require("SET");
            do
            {
                int i = Resolve(target, ReadReference());
                Require("=");
                Assign(i, false);
            } while (Take(","));
        }
        return new(side, condition, false, assignments);
    }

    // Restrict the hash lookup to a complete equality on matching integer
    // types. Other comparisons must go through the ordinary SQL predicate.
    (int Target, int Source)? MergeKeys(int start, Field[] fields, int width)
    {
        if (position - start != 7 || tokens[start + 1] != "." || tokens[start + 3] != "=" ||
            tokens[start + 5] != ".") return null;
        int Key(int i) => Resolve(fields, new(DecodeIdentifier(tokens[i]), DecodeIdentifier(tokens[i + 2])!));
        int a = Key(start), b = Key(start + 4);
        if (b < a) (a, b) = (b, a);
        return a < width && b >= width && fields[a].Column.Code is CeType.Int or CeType.BigInt &&
            fields[a].Column.Code == fields[b].Column.Code ? (a, b - width) : null;
    }

    int Merge(SqlCeConnection connection)
    {
        Take("INTO");
        string table = TargetIdentifier();
        string alias = position < tokens.Count && Same(tokens[position], "USING") ? table : Alias() ?? table;
        Require("USING");
        // A mixed statement can reach different dependent tables on UPDATE and DELETE.
        using var write = schemaOnly || temporaryTarget ? (SqlCeConnection.WriteScope?)null :
            connection.BeginWrite(command.EffectiveTransaction, table);
        using var delete = schemaOnly || temporaryTarget || !tokens.Contains("DELETE", StringComparer.OrdinalIgnoreCase)
            ? (SqlCeConnection.WriteScope?)null : connection.BeginWrite(command.EffectiveTransaction, table, delete: true);
        var db = temporaryTarget ? TemporaryDatabase(connection) : connection.Snapshot(command.EffectiveTransaction, !schemaOnly);
        scalarDatabase = db;
        var heap = db.Table(table, !schemaOnly);
        var target = Fields(alias, heap.Columns, db, table);
        var source = ReadSource(db, 0, schemaOnly, false);
        if (source.Fields.Any(f => Same(f.Source, alias))) throw Syntax();
        Field[] both = [.. target, .. source.Fields];
        Require("ON");
        int start = position;
        var on = Predicate(db, both);
        var keys = MergeKeys(start, both, target.Length);
        var rules = new List<MergeRule>();
        while (Take("WHEN"))
        {
            var rule = ReadMergeRule(db, heap, target, source.Fields, both);
            if (rules.Any(r => r.Side == rule.Side && (r.Condition == null || r.Delete == rule.Delete)))
                throw Syntax();
            rules.Add(rule);
        }
        Take(";");
        if (rules.Count == 0 || position != tokens.Count) throw Syntax();
        if (schemaOnly) return -1;

        MergeRule? Choose(MergeSide side, object[] input)
        {
            foreach (var rule in rules)
                if (rule.Side == side && (rule.Condition == null || rule.Condition(input))) return rule;
            return null;
        }
        // Freeze both the source and all chosen changes before touching the
        // target. A matching row with no action is still a match on both sides.
        var rows = source.Rows.Select(r => RequireRow(r).Values).ToArray();
        var seen = new bool[rows.Length];
        var all = Enumerable.Range(0, rows.Length);
        var lookup = keys is { } k ? all.ToLookup(i => Materialize(rows[i][k.Source])) : null;
        var joined = new object[both.Length];
        var removed = new HashSet<int>();
        var updates = new Dictionary<int, object[]>();
        void Plan(int index, object[] original, MergeRule rule, object[] input)
        {
            if (updates.ContainsKey(index) || removed.Contains(index))
                throw new InvalidOperationException("MERGE cannot update or delete the same target row twice.");
            if (rule.Delete) removed.Add(index);
            else
            {
                var next = (object[])original.Clone();
                foreach (var (i, expr) in rule.Values)
                    next[i] = expr == null ? DefaultValue(heap.Columns[i])
                        : AssignmentValue(expr.Read(input), heap.Columns[i], expr.Parameter, expr.Column);
                updates.Add(index, next);
            }
        }
        for (int i = 0; i < heap.Rows.Count; i++)
        {
            var original = heap.DecodeStorage(heap.Rows[i]);
            original.CopyTo(joined, 0);
            bool matched = false;
            var candidates = keys is { } key ? lookup![original[key.Target]] : all;
            foreach (int j in candidates)
            {
                rows[j].CopyTo(joined, target.Length);
                if (!on(joined)) continue;
                matched = seen[j] = true;
                if (Choose(MergeSide.Both, joined) is { } rule) Plan(i, original, rule, joined);
            }
            if (!matched && Choose(MergeSide.TargetOnly, original) is { } absent)
                Plan(i, original, absent, original);
        }
        var inserts = new List<Dictionary<int, object?>>();
        for (int j = 0; j < rows.Length; j++)
        {
            if (seen[j] || Choose(MergeSide.SourceOnly, rows[j]) is not { } insert) continue;
            var values = new Dictionary<int, object?>();
            foreach (var (i, expr) in insert.Values)
                values[i] = expr == null ? null : AssignmentValue(expr.Read(rows[j]), heap.Columns[i], expr.Parameter, expr.Column);
            inserts.Add(values);
        }

        // Keep the original row order for update cascades. Each stage works on
        // the private image, with exactly one publication after all checks pass.
        var updateTriggers = updates.Count == 0 ? null : db.Triggers(table, "UPDATE");
        var deleteTriggers = removed.Count == 0 ? null : db.Triggers(table, "DELETE");
        List<Transition>? changed = updateTriggers == null ? null : [];
        List<Transition>? deleted = deleteTriggers == null ? null : [];
        foreach (var (i, next) in updates)
        {
            db.Stamp(heap, next, false);
            var record = heap.Rows[i];
            var old = heap.DecodeStorage(record);
            db.ReplaceRow(heap, i, heap.Encode(next, record, old));
            changed?.Add(new(old, heap.DecodeStorage(heap.Rows[i])));
        }
        if (updates.Count != 0) db.Save(heap, updating: true);
        if (removed.Count != 0)
        {
            if (updates.Count != 0) heap = db.Table(table, true);
            if (deleted != null)
                foreach (int i in removed) deleted.Add(new(heap.DecodeStorage(heap.Rows[i]), null));
            db.DeleteRows(heap, removed);
            db.Save(heap, deleting: true);
        }
        if (changed != null)
            foreach (var row in changed) FireTriggers(db, connection, heap, updateTriggers!, row);
        if (deleted != null)
            foreach (var row in deleted) FireTriggers(db, connection, heap, deleteTriggers!, row);
        int affected = updates.Count + removed.Count;
        if (inserts.Count != 0)
        {
            var triggers = db.Triggers(table, "INSERT");
            return affected + InsertRows(connection, db, db.InsertTable(table), inserts, triggers, null).Affected;
        }
        if (affected != 0) ApplyTarget(connection, db);
        return affected;
    }
}
