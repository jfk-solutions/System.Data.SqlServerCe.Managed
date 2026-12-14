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
        command.Parameters.Clear();
        command.CommandText = "CREATE TABLE Archive (Id int PRIMARY KEY, Caption nvarchar(80))";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT Archive SELECT Id, UPPER(Title) FROM Notes";
        if (command.ExecuteNonQuery() != 1) throw new Exception("Archive copy failed.");
        command.CommandText = "INSERT Archive SELECT Id + 1, Caption FROM Archive";
        if (command.ExecuteNonQuery() != 1) throw new Exception("Archive self-copy failed.");
        tx.Commit(CommitMode.Immediate);
    }

    using (var writer = new SqlCeConnection(options.ConnectionString))
    using (var peer = new SqlCeConnection(options.ConnectionString))
    {
        writer.Open();
        peer.Open();
        using var edit = new SqlCeCommand("UPDATE Archive SET Caption='Changed' WHERE Id=2", writer);
        if (edit.ExecuteNonQuery() != 1) throw new Exception("Deferred update failed.");
        using var read = new SqlCeCommand("SELECT Caption FROM Archive WHERE Id=2", peer);
        if (read.ExecuteScalar() is not "Changed") throw new Exception("Peer missed an autocommit update.");
    }
    using (var reader = new SqlCeConnection(options.ConnectionString))
    {
        reader.Open();
        using var read = new SqlCeCommand("SELECT Caption FROM Archive WHERE Id=2", reader);
        if (read.ExecuteScalar() is not "Changed") throw new Exception("Last close lost an update.");
        using var restore = new SqlCeCommand("UPDATE Archive SET Caption=UPPER('Updated café') WHERE Id=2", reader);
        restore.ExecuteNonQuery();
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
    query.CommandText = "SELECT SUM(Id * 2) FROM Archive GROUP BY LEN(Caption) " +
        "HAVING COUNT(*) = 2 ORDER BY LEN(Caption) OFFSET 0 ROWS FETCH NEXT 1 ROW ONLY";
    if (query.ExecuteScalar() is not 6) throw new Exception("Grouped archive readback failed.");
    query.CommandText = "SELECT COUNT(*) FROM Archive a WHERE EXISTS " +
        "(SELECT 1 FROM Notes n WHERE n.Id=a.Id AND UPPER(n.Title)=a.Caption)";
    if (query.ExecuteScalar() is not 1) throw new Exception("Correlated archive readback failed.");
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
