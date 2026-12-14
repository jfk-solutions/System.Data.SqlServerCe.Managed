using System.Reflection;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.DataProvider.SqlCe;
using LinqToDB.DataProvider.SQLite;
using LinqToDB.Mapping;

string provider = args[0];
bool ce = provider is "Managed" or "CE4";
string path = Path.Combine(args[1], Guid.NewGuid() + (ce ? ".sdf" : ".db"));
if (ce)
{
    // One provider per process. Both SQL CE assemblies have the same simple name.
    var assembly = Assembly.LoadFrom(args[2]);
    SqlCeTools.ResolveSqlCe(assembly);
    SqlCeTools.CreateDatabase(path);
}
using var db = ce ? SqlCeTools.CreateDataConnection("Data Source=" + path)
    : SQLiteTools.CreateDataConnection("Data Source=" + path + ";Pooling=False",
        provider == "Microsoft.Data.Sqlite" ? SQLiteProvider.Microsoft : SQLiteProvider.System);
if (ce && !string.Equals(db.OpenDbConnection().GetType().Assembly.Location, args[2], StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Unexpected SQL CE provider");

db.Execute(ce ? "CREATE TABLE Copies (Id int IDENTITY(1,1) PRIMARY KEY, V int NOT NULL)"
              : "CREATE TABLE Copies (Id INTEGER PRIMARY KEY AUTOINCREMENT, V int NOT NULL)");
var rows = Enumerable.Range(1, 128).Select(i => new Entry { Id = 1000 + i, V = i }).ToArray();
foreach (var mode in new[] { "BulkCopy", "BulkCopyAsync", "KeepIdentity", "BulkRollback" })
{
    db.Execute("DELETE FROM Copies");
    var options = new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows,
        MaxBatchSize = 32, KeepIdentity = mode == "KeepIdentity" };
    using var tx = db.BeginTransaction();
    var copied = mode == "BulkCopyAsync" ? await db.BulkCopyAsync(options, rows) : db.BulkCopy(options, rows);
    if (copied.RowsCopied != rows.Length || db.Execute<int>("SELECT COUNT(*) FROM Copies") != rows.Length ||
        db.Execute<int>("SELECT SUM(V) FROM Copies") != rows.Sum(r => r.V))
        throw new InvalidDataException(mode);
    if (mode == "KeepIdentity" && db.Execute<int>("SELECT COUNT(*) FROM Copies WHERE Id=1000+V") != rows.Length)
        throw new InvalidDataException(mode);
    if (mode == "BulkRollback") tx.Rollback();
    else tx.Commit();
    if (db.Execute<int>("SELECT COUNT(*) FROM Copies") != (mode == "BulkRollback" ? 0 : rows.Length))
        throw new InvalidDataException(mode);
    Console.WriteLine($"{provider},{mode},Passed");
}

[Table("Copies")]
sealed class Entry
{
    [PrimaryKey, Identity] public int Id { get; set; }
    [Column] public int V { get; set; }
}
