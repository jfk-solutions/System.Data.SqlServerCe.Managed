using System.Runtime.CompilerServices;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // Keep at most one simple range binding per snapshot. Only the two
    // operands may change. Readers own their metadata and cursor positions.
    sealed record RangeSelect(object Revision, string[] Shape, Heap Heap, int Key, int[] Outputs,
        ColumnOrigin[] Origins, DbRangeOptions Options);
    static readonly ConditionalWeakTable<Sdf, RangeSelect> RangeSelects = new();

    void RememberRange(Sdf db, Heap heap, int key, int[] outputs, DataTable result, DbRangeOptions options)
    {
        int where = tokens.Count - 8;
        if (where != 2 * outputs.Length + 2 || outputs.Length == 0 || !Same(tokens[0], "SELECT") ||
            !Same(tokens[where - 2], "FROM") || !Same(tokens[where], "WHERE") ||
            tokens[where + 2] is not (">" or ">=") || !Same(tokens[where + 4], "AND") ||
            tokens[where + 6] is not ("<" or "<=")) return;
        var origins = new ColumnOrigin[outputs.Length];
        for (int i = 0; i < outputs.Length; i++)
        {
            if (i > 0 && tokens[2 * i] != "," ||
                result.Columns[i].ColumnName != heap.Columns[outputs[i]].Name ||
                result.Columns[i].ExtendedProperties["Origin"] is not ColumnOrigin origin) return;
            origins[i] = origin;
        }
        var shape = tokens.ToArray();
        shape[^5] = shape[^1] = "";
        RangeSelects.AddOrUpdate(db, new(db.Revision, shape, heap, key, outputs, origins, options));
    }

    DataTable? RepeatRange(Sdf db, SqlCeConnection connection)
    {
        if (!RangeSelects.TryGetValue(db, out var plan) || plan.Revision != db.Revision ||
            tokens.Count != plan.Shape.Length) return null;
        for (int i = 0; i < tokens.Count; i++)
            if (plan.Shape[i].Length != 0 && plan.Shape[i] != tokens[i]) return null;

        var column = plan.Heap.Columns[plan.Key];
        int parameter = 0;
        object? Bound(string token)
        {
            if (token == "?" || token[0] == '@' && !token.StartsWith("@@", StringComparison.Ordinal))
                return ComparisonParameter(ReadParameter(command, token, false, ref parameter), column);
            return token.AsSpan().ContainsAnyExceptInRange('0', '9') ? null : ConvertValue(token, column);
        }
        if (!connection.ProtectRead(plan.Heap.Name!)) throw new RefreshQueryException();
        var low = Bound(tokens[^5]);
        if (low is not (int or long) || !CanSeekComparison(column, low)) return null;
        var high = Bound(tokens[^1]);
        if (high is not (int or long) || !CanSeekComparison(column, high)) return null;
        var range = new KeyRange(plan.Options, [low], [high]);
        var index = db.Lookup(plan.Heap, plan.Key, range, allowRange: true);
        if (index == null || db.SelectRange(plan.Heap, index) is not { } reader) return null;

        var result = new DataTable(plan.Heap.Name);
        foreach (var origin in plan.Origins)
        {
            var field = result.Columns.Add(origin.Column.Name, origin.Column.ResultType);
            field.ExtendedProperties["Column"] = origin.Column;
            field.ExtendedProperties["Origin"] = origin;
        }
        var projection = new Heap.SnapshotProjection
        {
            Forward = new(plan.Key, Convert.ToInt64(low), Convert.ToInt64(high), plan.Options, plan.Outputs)
        };
        result.ExtendedProperties["ForwardRange"] = reader.HeapOrder(projection: projection).GetEnumerator();
        return result;
    }
}
