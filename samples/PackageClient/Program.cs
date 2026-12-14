using System.Data.Common;
using System.Runtime.InteropServices;
using System.Data.SqlServerCe;

var assembly = typeof(SqlCeConnection).Assembly.GetName();
if (assembly.Name != "System.Data.SqlServerCe" || assembly.Version != new Version(4, 0, 0, 0))
    throw new Exception("Unexpected provider assembly identity.");

const string invariant = "System.Data.SqlServerCe.4.0";
DbProviderFactories.RegisterFactory(invariant, SqlCeProviderFactory.Instance);
var factory = DbProviderFactories.GetFactory(invariant);

string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
var options = new SqlCeConnectionStringBuilder
{
    DataSource = file,
    InitialLcid = 1033,
    Password = Guid.NewGuid().ToString("N")
};
using var engine = new SqlCeEngine(options.ConnectionString);
engine.CreateDatabase();
try
{
    using (var connection = new SqlCeConnection(options.ConnectionString))
    {
        connection.Open();
        using var tx = connection.BeginTransaction();
        using var command = new SqlCeCommand(
            "CREATE TABLE Notes (Id int PRIMARY KEY, Title nvarchar(80))", connection, tx);
        command.ExecuteNonQuery();
        command.CommandText = "CREATE INDEX IX_Title ON Notes(Title)";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO Notes VALUES (1, @title)";
        command.Parameters.AddWithValue("@title", "Café");
        command.ExecuteNonQuery();
        command.CommandText = "UPDATE Notes SET Title=@title WHERE Id=1";
        command.Parameters["@title"].Value = "Updated café";
        if (command.ExecuteNonQuery() != 1) throw new Exception("Update failed.");
        tx.Commit(CommitMode.Immediate);
    }

    if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Verification failed.");
    if (!SqlCeChangeTracking.UpgradePublicTracking(options.ConnectionString))
        throw new Exception("Tracking compatibility check failed.");
    using var reopened = factory.CreateConnection() as SqlCeConnection
        ?? throw new Exception("Factory did not return a SQL CE connection.");
    reopened.ConnectionString = options.ConnectionString;
    reopened.Open();
    using var query = new SqlCeCommand("SELECT Title FROM Notes WHERE Id=1", reopened);
    if (query.ExecuteScalar() is not "Updated café") throw new Exception("Readback failed.");
    using (var indexed = new SqlCeCommand("Notes", reopened)
        { CommandType = System.Data.CommandType.TableDirect, IndexName = "IX_Title" })
    using (var rows = indexed.ExecuteReader())
        if (!rows.Seek(DbSeekOptions.FirstEqual, "UPDATED CAFÉ") || !rows.Read() || rows.GetInt32(0) != 1)
            throw new Exception("Localized seek failed.");
    using var tracking = new SqlCeChangeTracking(reopened);
    tracking.EnableTracking("Notes", TrackingKeyType.PrimaryKey, TrackingOptions.All);
    using var observer = reopened.BeginTransaction();
    using var count = new SqlCeCommand("SELECT COUNT(*) FROM Notes", reopened, observer);
    using (var deletion = reopened.BeginTransaction())
    {
        query.Transaction = deletion;
        query.CommandText = "DELETE FROM Notes WHERE Id=1";
        if (query.ExecuteNonQuery() != 1) throw new Exception("Tracked delete failed.");
        if (count.ExecuteScalar() is not 1) throw new Exception("Uncommitted delete visible.");
        deletion.Commit(CommitMode.Immediate);
    }
    if (count.ExecuteScalar() is not 0) throw new Exception("Committed delete missing.");
    observer.Rollback();
    query.Transaction = null;
    query.CommandText = "SELECT __sysRK FROM __sysOCSDeletedRows WHERE __sysTName='Notes'";
    if (query.ExecuteScalar() is not byte[] key || tracking.UnpackTombstoneKey("Notes", key)[0] is not 1)
        throw new Exception("Deleted key mismatch.");
    Console.WriteLine($"Package client passed on {RuntimeInformation.ProcessArchitecture} .NET {Environment.Version} with {assembly.FullName}");
}
finally
{
    File.Delete(file);
}
