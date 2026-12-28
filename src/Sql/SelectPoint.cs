using System.Runtime.CompilerServices;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // One binding per snapshot. Command text changes replace the token list.
    // The heap is index-only and holds no result rows or parameter values.
    sealed record PointSelect(IReadOnlyList<string> Tokens, object Revision, Heap Heap,
        string Name, IndexPart[] Parts, int Output)
    {
        internal readonly Heap.SnapshotProjection? Projection = Heap.LongValues == null ? null :
            new() { Outputs = Parts[0].Ordinal == Output ? [Output] : [Parts[0].Ordinal, Output] };
    }
    static readonly ConditionalWeakTable<Sdf, PointSelect> PointSelects = new();

    // A scalar point read needs neither a DataTable nor a live reader.
    // Rebind on every execution and leave other query shapes to the parser.
    internal static bool TryPointScalar(SqlCeCommand command, SqlCeConnection session,
        IReadOnlyList<string> tokens, out object? result)
    {
        result = null;
        var db = session.Snapshot(null, false);
        if (!PointSelects.TryGetValue(db, out var plan) || plan.Tokens != tokens || plan.Revision != db.Revision)
            return false;
        var heap = plan.Heap;
        if (!session.ProtectRead(heap.Name!)) return false;
        int parameter = 0;
        int ordinal = plan.Parts[0].Ordinal;
        var key = heap.Columns[ordinal];
        object input = ComparisonParameter(ReadParameter(command, tokens[7], false, ref parameter), key);
        if (!CanSeekComparison(key, input)) return false;
        object value = ComparisonValue(input, key, tokens[7]);
        if (value is DBNull) return true;
        var cursor = new IndexCursor(plan.Name, plan.Parts, heap.Columns, new(DbRangeOptions.Match, [value], null))
            { SingleLookup = true };
        foreach (var hit in db.ScanIndex(heap, cursor, false, plan.Projection))
        {
            if (hit.Values[ordinal] is DBNull || ComparePredicate(hit.Values[ordinal], value, key.Collation, false) != 0)
                continue;
            result ??= SqlCeDataReader.ClrValue(Materialize(hit.Values[plan.Output]));
        }
        return true;
    }
}
