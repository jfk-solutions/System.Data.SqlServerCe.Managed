using System.Data.SqlServerCe;

public static class LegacyStore
{
    public static void Write(string connectionString, int id)
    {
        using (var db = new SqlCeConnection(connectionString))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var cmd = new SqlCeCommand("INSERT INTO Items VALUES (@id)", db, tx))
            {
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
                tx.Commit(CommitMode.Immediate);
            }
        }
    }
}
