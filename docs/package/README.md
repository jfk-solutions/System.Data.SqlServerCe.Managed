# System.Data.SqlServerCe.Managed

Fully managed provider for .NET 8 and later. This package supplies the unsigned System.Data.SqlServerCe.dll assembly, version 4.0.0.0. It has no native SQL CE runtime or external package dependencies.

Use a separate working copy of each database. Remove the original SQL CE assembly reference before adding this package. The namespace stays the same.

```csharp
using System.Data.SqlServerCe;

var options = new SqlCeConnectionStringBuilder { DataSource = "example.sdf", InitialLcid = 1033 };
using var engine = new SqlCeEngine(options.ConnectionString);
engine.CreateDatabase();
using var connection = new SqlCeConnection(options.ConnectionString);
connection.Open();
using var command = connection.CreateCommand();
command.CommandText = "CREATE TABLE Notes (Id int PRIMARY KEY, Title nvarchar(80))";
command.ExecuteNonQuery();
```

The example requires a new file path. For an existing supported CE 4 file, skip CreateDatabase. Compatibility is partial, including SQL grammar, collations, encryption modes, schema changes and concurrency. CE 4 change tracking supports primary keys and ROWGUIDCOL keys. For older public tracking, call SqlCeChangeTracking.UpgradePublicTracking after upgrading the database file. Replication and Remote Data Access server communication are unavailable. Local configuration and validation are supported for both APIs. Merge subscription storage is unavailable. Strong-name enforcement can prevent existing binaries from loading this assembly.

Writes are deferred by default in 1.0. Connections in the same process see committed changes immediately. Close all connections before copying an SDF. For a durable write before close use a writing transaction and call `Commit(CommitMode.Immediate)`. A crash can lose changes awaiting publication. Applications requiring the previous synchronous behavior can call `AppContext.SetSwitch("System.Data.SqlServerCe.Managed.SynchronousWrites", true)` before opening the first connection.

For full-file replacement, set `AppContext.SetSwitch("System.Data.SqlServerCe.Managed.SafeFileReplacement", true)` before opening connections. The default page-based path can require repair if power fails during a header write. Full replacement adds I/O and does not change deferred commit timing.

See the [migration guide](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/blob/main/docs/migration.md) and [compatibility roadmap](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/blob/main/docs/roadmap.md).

Independent project under the [MIT license](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/blob/main/LICENSE). Microsoft software is distributed separately under its own terms.
