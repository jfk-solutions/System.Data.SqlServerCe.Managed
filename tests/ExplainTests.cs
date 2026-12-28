using System.Data;
using System.Data.SqlServerCe;

static class ExplainTests
{
    internal static void Run(string connectionString)
    {
        using var db = new SqlCeConnection(connectionString);
        db.Open();
        using var q = db.CreateCommand();
        void Execute(string sql)
        {
            q.CommandText = sql;
            q.ExecuteNonQuery();
        }
        void Plan(string query, params string[] expected)
        {
            q.CommandText = "EXPLAIN QUERY PLAN " + query;
            using var reader = q.ExecuteReader();
            if (reader.FieldCount != 4 || reader.GetName(3) != "detail") throw new Exception("Plan schema");
            var steps = new List<string>();
            while (reader.Read())
            {
                if (reader.GetInt32(0) != steps.Count + 1 || reader.GetInt32(1) != 0 || reader.GetInt32(2) != 0)
                    throw new Exception("Invalid plan ordinal");
                steps.Add(reader.GetString(3));
            }
            foreach (string part in expected)
                if (!steps.Any(step => step.Contains(part, StringComparison.OrdinalIgnoreCase)))
                    throw new Exception(query + " expected " + part + " in " + string.Join(", ", steps));
        }
        Execute("CREATE TABLE PlanItems (K int PRIMARY KEY, V int)");
        Execute("INSERT INTO PlanItems VALUES (1,0),(2,2),(3,3)");
        Plan("SELECT 1/V FROM PlanItems", "SCAN PlanItems", "PROJECT 1");
        Plan("SELECT V FROM PlanItems WHERE K=1", "SEARCH PlanItems", "POINT");
        Plan("SELECT K FROM PlanItems WHERE V>=1", "SCAN PlanItems");
        Execute("CREATE INDEX PlanValue ON PlanItems(V)");
        q.Parameters.AddWithValue("@min", 2);
        Plan("SELECT K FROM PlanItems WHERE V>=@min ORDER BY K", "PlanValue", "RANGE", "ORDER BY");
        q.Parameters.Clear();
        Plan("SELECT p.V,COUNT(*) FROM PlanItems p JOIN PlanItems s ON s.K=p.K GROUP BY p.V", "JOIN", "GROUP BY");
        Plan("SELECT TOP (2) WITH TIES K, RANK() OVER (ORDER BY V) FROM PlanItems ORDER BY V", "WINDOW", "TOP WITH TIES");
        using (var schema = q.ExecuteReader(CommandBehavior.SchemaOnly))
            if (schema.FieldCount != 4 || schema.Read()) throw new Exception("SchemaOnly plan");
        foreach (string invalid in new[] { "DELETE FROM PlanItems", "SELECT * INTO Other FROM PlanItems",
            "SELECT K FROM PlanItems WITH (UPDLOCK)", "SELECT * FROM PlanItems FOR UPDATE" })
        {
            try { Execute("EXPLAIN QUERY PLAN " + invalid); throw new Exception("Accepted " + invalid); }
            catch (NotSupportedException) { }
        }
        q.CommandText = "SELECT COUNT(*) FROM PlanItems";
        if (q.ExecuteScalar() is not 3) throw new Exception("EXPLAIN changed rows");
        Execute("DROP TABLE PlanItems");
    }
}
