namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    sealed record CommonTable(Column[] Columns, List<object[]> Rows);
    Dictionary<string, CommonTable>? commonTables;

    void ReadCommonTables(Sdf db, bool schemaOnly)
    {
        commonTables = new(StringComparer.OrdinalIgnoreCase);
        bool recursive = Take("RECURSIVE");
        var mode = schemaOnly ? CommandBehavior.SchemaOnly : CommandBehavior.Default;
        do
        {
            string name = Identifier();
            if (commonTables.ContainsKey(name)) throw Syntax();
            List<string>? names = null;
            if (Take("(")) { names = Names(); Require(")"); }
            Require("AS");
            Require("(");
            bool self = false;
            if (recursive)
            {
                int nesting = 0;
                for (int i = position; i < tokens.Count; i++)
                {
                    if (tokens[i] == "(") nesting++;
                    if (tokens[i] == ")" && --nesting < 0) break;
                    if ((Same(tokens[i], "FROM") || Same(tokens[i], "JOIN")) && i + 1 < tokens.Count &&
                        Same(tokens[i + 1].Trim('[', ']', '"'), name)) self = true;
                }
            }

            using var seed = self
                ? SelectCore(db, mode, false, 1, null, true, null)
                : Select(db, mode, false, 1, insertSource: true);
            names ??= seed.Columns.Cast<DataColumn>().Select(c => c.Caption).ToList();
            if (names.Count != seed.Columns.Count || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
                throw Syntax();
            var columns = UnionColumns(seed).Select((c, i) => c with { Name = names[i], Nullable = true }).ToArray();
            var rows = seed.Rows.Cast<DataRow>().Select(r => (object[])r.ItemArray!).ToList();
            if (self)
            {
                Require("UNION");
                bool all = Take("ALL");
                var seen = all ? null : new HashSet<object[]>(new ValueComparer(db.Collation));
                if (seen != null) rows = rows.Where(seen.Add).ToList();
                var frontier = rows;
                int start = position, firstParameter = parameterIndex;
                for (int pass = 0; ; pass++)
                {
                    if (pass >= 1000) throw new InvalidOperationException("Recursive CTE exceeded 1000 iterations.");
                    // Only the preceding generation participates in this step.
                    commonTables[name] = new(columns, frontier);
                    position = start;
                    parameterIndex = firstParameter;
                    using var step = Select(db, mode, false, 1, insertSource: true);
                    if (step.Columns.Count != columns.Length) throw Syntax();
                    if (schemaOnly || frontier.Count == 0) break;
                    var next = ConvertUnion(step.Rows.Cast<DataRow>().Select(r => (object[])r.ItemArray!),
                        UnionColumns(step), columns);
                    frontier = (seen == null ? next : next.Where(seen.Add)).ToList();
                    if (frontier.Count == 0) break;
                    rows.AddRange(frontier);
                }
            }
            commonTables[name] = new(columns, rows);
            Require(")");
        } while (Take(","));
    }
}
