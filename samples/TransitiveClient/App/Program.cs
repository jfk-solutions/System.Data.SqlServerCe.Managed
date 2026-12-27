using System.Data.SqlServerCe;

var provider = typeof(SqlCeConnection).Assembly.GetName();
var original = typeof(LegacyStore).Assembly.GetReferencedAssemblies().Single(a => a.Name == provider.Name);
if (original.GetPublicKeyToken() is not { Length: 8 } || original.Version != provider.Version)
    throw new Exception($"Expected the legacy library to reference signed CE 4, got {original}.");

var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
var cs = new SqlCeConnectionStringBuilder { DataSource = file }.ConnectionString;
try
{
    using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
    using (var db = new SqlCeConnection(cs))
    {
        db.Open();
        using var create = new SqlCeCommand("CREATE TABLE Items (Id int PRIMARY KEY)", db);
        create.ExecuteNonQuery();
    }
    LegacyStore.Write(cs, 42);
    using var check = new SqlCeConnection(cs);
    check.Open();
    using var read = new SqlCeCommand("SELECT Id FROM Items", check);
    if (read.ExecuteScalar() is not 42) throw new Exception("Missing legacy write.");
    Console.WriteLine($"Legacy write passed on .NET {Environment.Version} with {provider}.");
}
finally
{
    File.Delete(file);
}
