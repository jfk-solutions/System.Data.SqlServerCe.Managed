# System.Data.SqlServerCe.Managed

[![Release](https://img.shields.io/github/v/release/jfk-solutions/System.Data.SqlServerCe.Managed)](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/releases/latest)
[![NuGet](https://img.shields.io/nuget/v/SqlServerCe.Managed?logo=nuget)](https://www.nuget.org/packages/SqlServerCe.Managed/)
[![.NET 8+](https://img.shields.io/badge/.NET-8%2B-512BD4?logo=dotnet)](src/System.Data.SqlServerCe.csproj)
[![Interoperability tests](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/actions/workflows/interop.yml/badge.svg?branch=main)](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/actions/workflows/interop.yml)
[![MIT license](https://img.shields.io/badge/license-MIT-087965)](LICENSE)
[![Sponsor](https://img.shields.io/badge/Sponsor-jogibear9988-b82d72?logo=githubsponsors)](https://github.com/sponsors/jogibear9988)

[Project site](https://jfk-solutions.github.io/System.Data.SqlServerCe.Managed/) · [Performance](https://jfk-solutions.github.io/System.Data.SqlServerCe.Managed/#performance) · [Migration](docs/migration.md) · [Compatibility](docs/compatibility.md) · [Roadmap](docs/roadmap.md)

A fully managed implementation of SQL Server Compact for .NET, targeting Windows, Linux and macOS. The goal is to replace the reference to System.Data.SqlServerCe while keeping existing namespaces, application code and SDF files.

**1.0 supports a subset of SQL CE 4 behavior.** Validate your schema and queries on a copy before migrating. Keep backups. Review the [compatibility matrix](docs/compatibility.md) and [write modes](docs/storage.md#shadow-commits) before enabling writes.

## Install

Remove the original provider reference. Add the package to a .NET 8 or later project.

```sh
dotnet add package SqlServerCe.Managed --version 1.0.0
```

If another package pulls in Microsoft.SqlServer.Compact, [override the transitive dependency](docs/migration.md#override-a-transitive-dependency) in the app project. Keep `using System.Data.SqlServerCe;` unchanged.

For offline installation, download the package from [GitHub Releases](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/releases/tag/v1.0.0) and pass its directory with `--source`.

The original GitHub release used the local package ID `System.Data.SqlServerCe.Managed`. NuGet.org reserves that prefix. Use `SqlServerCe.Managed` for the published package. Install only one of these packages. The assembly and namespace are unchanged.

## Build a local package

Build the package from the repository root with a .NET 8 or later SDK.

```sh
dotnet pack src/System.Data.SqlServerCe.csproj -c Release
```

Use `src/bin/Release` as a local NuGet feed. The package ID is `SqlServerCe.Managed` and the version is `1.0.0`. The library retains the assembly name `System.Data.SqlServerCe`. See the [migration guide](docs/migration.md), [compatibility matrix](docs/compatibility.md) and [package-only example](samples/PackageClient/Program.cs).

## Release automation

Publishing a GitHub release runs the [release workflow](.github/workflows/release.yml). Tags such as `1.2.3` and `v1.2.3-preview.1` set the NuGet version. Use a prerelease suffix for a GitHub prerelease. The assembly version stays at `4.0.0.0`. The workflow runs the interoperability matrix, verifies the packaged client on .NET 8 and 10 and uploads the tested package as a workflow artifact. Only the publish job can request a short-lived NuGet credential.

For automated publishing, configure [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) on NuGet.org for user `jogibear9988`, owner `jfk-solutions`, repository `System.Data.SqlServerCe.Managed` and workflow `release.yml`. Leave the environment empty. Confirm package ID availability before publishing.

## Source layout

The [SDK project](src/System.Data.SqlServerCe.csproj) builds one assembly. All folders retain the same namespace.

| Directory | Responsibilities |
| --- | --- |
| [Provider](src/Provider) | ADO.NET connections, commands, adapters, readers and result sets |
| [Sql](src/Sql) | Query execution, expressions, functions and type conversions |
| [Schema](src/Schema) | Catalog, DDL, constraints, identities and statistics |
| [Storage](src/Storage) | SDF pages, encryption, heaps, large values and maintenance |
| [Indexes](src/Indexes) | Index reads, key encoding and indexed row writes |
| [Transactions](src/Transactions) | Isolation, enlistment, file sharing and deferred writes |
| [Tracking](src/Tracking) | Change tracking, upgrades and cleanup |

## License and reference material

The project is available under the [MIT license](LICENSE). This is an independent implementation. Microsoft does not sponsor or endorse this project. The license covers this project's contributions. Microsoft software used for comparison is distributed separately under its own terms.

We study the [Go reader](https://github.com/jamestjat/sqlce/tree/c4362d519f8002d9b627f956f6b2fb60efedcbcc) and [C++ reader](https://github.com/boykopovar/sqlce/tree/b5bade934794a0763ffaa370512c03ab9ce5b60e) for file format information. The implementation is written in C#. Microsoft's SQL Server Compact 4.0 provider is the compatibility reference for Windows integration tests.

## Run the interoperability tests

With a .NET 8 SDK or newer and the .NET 8 runtime, run the following from the repository root.

```sh
dotnet run --project tests
```

The test copies a [native fixture](docs/storage.md) to a temporary file. To keep the result for native verification, pass a new path with `dotnet run --project tests -- managed.sdf`. The test also writes companion files ending in `.long.sdf`, `.long-native.sdf`, `.deep.sdf`, `.deep-native.sdf`, `.prefix.sdf`, `.empty.sdf`, `.growth.sdf`, `.schema.sdf`, `.indexed.sdf`, `.split.sdf`, `.mixed.sdf`, `.secure.sdf`, `.newsecure.sdf`, `.wide.sdf`, `.payloads.sdf`, `.large.sdf`, `.schema.sdf.compact.sdf`, `.generated.sdf`, `.repair.sdf`, `.key.sdf`, `.pointer.sdf`, `.refs.sdf`, `.native-refs.sdf`, `.typed-managed.sdf`, `.typed-native.sdf`, `.localized.sdf`, `.latin.sdf`, `.tracking.sdf`, `.tracking-upgrade.sdf`, `.tracking-upgrade-native.sdf`, `.tracking-managed.sdf`, `.tracking-native.sdf`, `.tracking-altered-native.sdf`, `.tracking-managed.sdf.altered.sdf` and `.upgrade.sdf`. Use a fresh path for each run. The Windows CI job runs [VerifyNative.ps1](tests/VerifyNative.ps1) against that output using the original x86 provider. The script adds a row, so only use it on disposable test output. Run `dotnet run --project tests -- --after-native managed.sdf` to validate that row through the managed provider.

## Change tracking

**After enabling tracking for the first time in a database, reopen the connection before using autocommit.** Like CE 4, a session opened before the tracking tables existed can still write rows without recording insert or update sequence numbers or delete tombstones. Alternatively, start an explicit transaction after enabling tracking and assign it to every write command.

For a supported CE 3.5 SP2 file, first use `SqlCeEngine.Upgrade` on a working copy. Then call `SqlCeChangeTracking.UpgradePublicTracking(connectionString)` with the CE 4 connection string. The second step migrates legacy public tracking for primary and GUID keys. It leaves other legacy modes alone. Check the return value before writing. A read-only database requiring changes returns false. An already upgraded database returns true. Like CE 4, this method can throw NullReferenceException if opening the database fails. Open the file separately to diagnose format and connection errors.

SqlCeChangeTracking reads CE 4 tracking options and the persisted commit sequence. PackTombstoneKey and UnpackTombstoneKey support primary keys in index order and GUID tracking keys. SqlCeTransaction.TrackingContext is scoped to the active transaction. EnableTracking and DisableTracking support primary keys and GUIDs. For GUID tracking, declare a column such as `Id uniqueidentifier ROWGUIDCOL NOT NULL`. Omitting it from an insert generates a new GUID. Use non-null GUID keys because a null value cannot identify a deleted row. Use an explicit column list for tracked inserts. CE adds __sysChangeTxBsn, __sysInsertTxBsn and __sysTrackingContext to tables with insert or update tracking. The provider records committed deletes in __sysOCSDeletedRows and maps out-of-order commits in __sysTxCommitSequence. Purge older tombstones before purging transaction history. Both cleanup methods accept a time period in days or a commit sequence number. Compact preserves CE 4 tracking metadata, tombstones and commit mappings. It retains the last committed sequence number. Native maintenance may advance that number through internal transactions. DisableTracking preserves columns appended after tracking began and adjusts index positions. Keys that directly reference the tracking fields prevent removal.

## Precompiled clients on .NET 8 and 10

The assembly uses the name System.Data.SqlServerCe and version 4.0.0.0. It is unsigned. On Windows, Linux and macOS, .NET 8 and 10 resolved the signed Microsoft assembly reference to the managed DLL in the test client directory. Hosts that enforce the Microsoft public key token can reject the replacement. The package does not target the .NET Framework runtime.

On Windows, run the following in PowerShell 7 with .NET 8 and 10 installed. The [test client](tests/Framework/Client.cs) is compiled once with the .NET Framework compiler against Microsoft SQL CE 4. Each runtime launches the same executable with only the managed provider in its directory. It exercises exception handling, migration, encrypted database creation, parameterized updates, cursor reuse, data binding, local transactions, TransactionScope and adapter reads.

The [binary reference probe](tests/Framework/ReferenceProbe.cs) also resolves 791 references generated from the original assembly. These include 58 types, 712 methods and constructors and 21 fields. Resolving a method checks its binding. The client exercises a subset of those methods.

```powershell
dotnet build -c Release
./tests/Framework/Verify.ps1 -Provider path/to/original/System.Data.SqlServerCe.dll
```

## Create a database

```csharp
var options = new System.Data.SqlServerCe.SqlCeConnectionStringBuilder
{
    DataSource = "new.sdf",
    InitialLcid = 1033
};
using var engine = new System.Data.SqlServerCe.SqlCeEngine(options.ConnectionString);
engine.CreateDatabase();
Console.WriteLine(engine.Verify());

using var db = new System.Data.SqlServerCe.SqlCeConnection(options.ConnectionString);
db.Open();
using var command = db.CreateCommand();
command.CommandText = "CREATE TABLE Products (Id bigint PRIMARY KEY, Title nvarchar(60), Price money, Available bit)";
command.ExecuteNonQuery();
command.CommandText = "INSERT INTO Products VALUES (1, @title, 1.2345, 1)";
command.Parameters.AddWithValue("@title", "Tea");
command.ExecuteNonQuery();
```

Creation initializes a plain SQL CE 4.0 file and refuses to overwrite an existing file. Verify checks mapped pages and catalog structure. Full logical integrity checking is pending. The Windows test also uses the original provider to create a table in the managed output file (the test path plus `.empty.sdf`).

## Example

Reference `src/System.Data.SqlServerCe.csproj` and use a copy of `tests/Fixtures/Items.sdf` named `demo.sdf`.

```csharp
using System.Data.SqlServerCe;

using var connection = new SqlCeConnection("Data Source=demo.sdf");
connection.Open();
using var command = connection.CreateCommand();
command.CommandText = "UPDATE Items SET Qty = @qty WHERE Id = 42";
command.Parameters.AddWithValue("@qty", 17);
Console.WriteLine(command.ExecuteNonQuery());
command.CommandText = "SELECT Name, Qty FROM Items WHERE Id = 42";
using var reader = command.ExecuteReader();
while (reader.Read())
    Console.WriteLine($"{reader.GetString(0)} {reader.GetInt32(1)}");
```

## Editing rows

Use a table-direct command or a single-table SELECT with ExecuteResultSet. Updatable records support inserts and edits within a connection transaction. Result sets materialize their rows in memory. Concurrent refresh, all sensitivity semantics and streaming remain pending. SqlCeDataAdapter.Fill can populate a DataTable from a SELECT.

## Current limits

The tested path covers plain and password-protected CE 4.0 files (AES-128/SHA-256 and AES-256/SHA-512) with unindexed heap records, [mixed scalar types](docs/storage.md#scalar-types), nulls, projections, COUNT, MIN, MAX, SUM, AVG, compound filters, parameterized CRUD, commit and rollback. The connection string builder exposes the CE 4 options. The builder checks numeric ranges and accepts Yes and No for Boolean options. The first open sets the shared database and [query workspace limits](docs/storage.md#temporary-query-space). SQL parsing, comparison semantics, public APIs and exception behavior are incomplete.

**Encrypted files.** Use `Encryption Mode=Engine Default` with a password to create a mode 4 database. The default with a password alone is mode 3. Opening an existing file uses its header. As in Microsoft CE 4, `Compact(null)` rewrites a mode 4 file with mode 3. To retain mode 4, pass a destination connection string with a password and `Encryption Mode=Engine Default`. See [storage details](docs/storage.md#password-protected-files).

Queries can project several aggregates together, group by multiple columns, filter groups with HAVING and order by aggregate aliases. For example, the following query returns the five categories with the largest totals among those with at least two recorded quantities.

```sql
SELECT TOP (5) Category, SUM(Quantity) AS Total, AVG(Quantity) AS MeanQuantity
FROM Stock
GROUP BY Category
HAVING COUNT(Quantity) >= 2
ORDER BY Total DESC
```

SUM and AVG ignore NULL values. AVG of an integer column returns an integer. For numeric columns, CE can report a larger scale than the number of fractional digits returned. The provider uses integer arithmetic for decimal accumulation and division. Use GetSqlDecimal for results outside the range of System.Decimal. Aggregate arguments can include scalar functions and arithmetic. For example, `SUM(Qty * 2) + 1` doubles each quantity before summing and adds one to the group total. Use HAVING to filter on aggregate expressions. GROUP BY accepts column references and scalar expressions such as `UPPER(Category)` and `Qty % 2`. Repeat the full expression in SELECT or HAVING. CE treats separate parameter occurrences as distinct when matching expressions, even if they share a name. Nested aggregates such as `SUM(MAX(Qty))` are rejected.

Scalar expressions support parentheses, unary signs, addition, subtraction, multiplication, division, integer remainder and text concatenation. Use expressions in projections, filters, ordering, INSERT values and UPDATE assignments. Each assignment reads the original row, so a single statement can swap columns. For example, the following statement moves one unit between counters.

```sql
UPDATE Inventory
SET Available = Available - 1, Reserved = Reserved + 1
WHERE Id = @id AND Available > 0
```

Scientific notation such as `1.25e-3` produces a SQL float (CLR Double). Literals such as `.5` and `2.` produce decimals. SQL CE can infer a floating-point type for a parameter used in arithmetic. Integer assignments truncate fractional results toward zero. The provider reports error 25901 on checked arithmetic overflow or division by zero. For exact values up to 38 digits, bind a SqlDecimal parameter and use GetSqlDecimal when reading the result.

```csharp
using var cmd = new SqlCeCommand("SELECT V FROM Amounts WHERE V = @amount ORDER BY Id", db);
cmd.Parameters.AddWithValue("@amount",
    System.Data.SqlTypes.SqlDecimal.Parse("12345678.123456789012345678901234567890"));
using var reader = cmd.ExecuteReader();
while (reader.Read()) Console.WriteLine(reader.GetSqlDecimal(0));
```

With a `numeric(38,30)` column, GetValue, GetDecimal and ExecuteScalar can throw OverflowException even for small values because the declared scale exceeds 28. A string parameter can also overflow during binding. The [precision tests](tests/AlterColumnTests.cs) demonstrate typed parameters, cursor writes and rollback.

Mixed numeric arithmetic and casts are checked against [372 CE 4 expressions](tests/NumericComparison.cs). Use the returned `SqlDecimal.Scale` when formatting a value. The schema scale can differ for expressions involving bigint. Windowed SUM and AVG use the same exact decimal accumulator as grouped queries. Sliding frames retain fractional digits when earlier rows leave the frame.

WHERE and JOIN predicates support BETWEEN, IN (including correlated subqueries), LIKE, IS NULL and grouped NOT, AND and OR with SQL three-valued logic. LIKE accepts % and _ wildcards and a single ESCAPE character. Brackets are literal and trailing spaces count. Matching uses invariant case folding and does not yet reproduce every database collation.

Use named parameters such as `@id` or positional `?` markers in a single command. Named parameters can be reused. Size limits the bound text or binary value while retaining the original Value. Only input parameters are supported.

**For numeric keys, match the parameter type, precision and scale to the column.** In both Microsoft CE 4 and this source build, an explicit Decimal value of 1.004 can match 10.04 on an indexed numeric(8,2) column. This also affects UPDATE and DELETE. See the [tested parameter comparisons](docs/compatibility.md#parameters-on-numeric-and-money-columns).

GETDATE() supplies a statement-local timestamp for datetime inserts, updates and filters. Variable columns can declare a combined maximum above the row limit. The writer compresses Latin-1 NVARCHAR values and enforces the 8,060-byte budget on the stored row.

Use INSERT with a SELECT source to copy a query result. INTO is optional for both SELECT and VALUES sources. The provider materializes the source in memory before it appends rows, so a table can also be its own source.

```sql
INSERT INTO Archive (ItemId, Name)
SELECT Id, Name FROM Items WHERE Qty > @minimum
```

Source columns map to destination columns by position. Omitted columns receive defaults. A constraint failure discards the copied rows while preserving earlier statements in the transaction. Allocated identity values remain consumed. For large copies, allow memory for the result set and the writable database image.

Scalar projections support literals, nested functions and queries without FROM. For example, this query normalizes labels for display and filters on their trimmed length.

```sql
SELECT Id, UPPER(LTRIM(RTRIM(Name))) AS Caption, DATALENGTH(Name) AS Bytes
FROM Items
WHERE LEN(LTRIM(Name)) BETWEEN 1 AND 20
ORDER BY Caption
```

Other supported functions include LOWER, SUBSTRING, CHARINDEX, REPLACE, REPLICATE, SPACE, STUFF, GETDATE and NEWID. SQL CE uses the single-argument ISNULL(value) to test for null. Use COALESCE for a fallback of the same type. A writable single-table cursor can update projected base columns and recompute derived values. Directly changing a derived value fails with error 25588.

Hexadecimal literals use the `0x` prefix. The empty literal `0x` has length zero and is distinct from SQL NULL. An odd number of digits gets a leading zero, so `0xABC` represents bytes 0A BC. With two binary operands, `+` concatenates the bytes.

```sql
SELECT CAST(0x01020304 AS int) AS Id, SUBSTRING(0xAABBCC, 2, 2) AS Suffix
```

This returns 16909060 and bytes BB CC. If exact binary length matters, include a DATALENGTH check in the predicate. SQL CE can ignore trailing zero bytes during a scan.

Use CAST or CONVERT to choose an expression's result type. CONVERT also accepts a style number. For example, style 112 produces an eight-digit date.

```sql
SELECT CAST('42' AS int) AS Id,
       CONVERT(nvarchar(8), CAST('2024-02-03' AS datetime), 112) AS DateKey
```

This returns 42 and `20240203`. Specify the length explicitly when converting to text. A short nvarchar target truncates the result. A longer nchar target pads it with spaces. A direct parameter takes its type from the enclosing conversion, so binding a Double with value 1.9 to `CAST(@p AS int)` returns 2, while `CAST(1.9 AS int)` returns 1.

Math functions include ABS, SIGN, CEILING, FLOOR, ROUND, POWER, SQRT, EXP, LOG, LOG10, PI, DEGREES, RADIANS, SIN, COS, TAN, COT, ASIN, ACOS, ATAN, ATN2 and RAND. Use a negative length to round to the left of the decimal point. A nonzero third argument truncates toward zero.

```sql
SELECT ROUND(125, -1), ROUND(-1.25, 1, 1), POWER(2, -1), POWER(2.0, -1)
```

The results are 130, -1.20, 0 and 0.5. POWER uses the type of its first argument to determine the result type. Each RAND() expression returns the same value across the rows of a query. Use RAND(seed) to start a reproducible sequence.

Use a typed DateTime parameter for date calculations. A numeric date literal represents days relative to January 1, 1900. Binding a number directly to a datetime parameter raises InvalidCastException. DATEADD clamps a day that falls beyond the target month to its last day. DATEDIFF counts calendar boundaries, with weeks starting on Sunday. DATENAME returns English month and weekday names.

```sql
SELECT DATEPART(year, Started), DATEADD(day, 1, Started)
FROM Journal
WHERE DATEDIFF(day, Started, @endDate) > 0
```

Use an ordered query with a unique tie breaker to read a page. Bind `@skip` to a nonnegative integer and `@size` to a positive integer.

```sql
SELECT Id, Name FROM Items
ORDER BY Name, Id
OFFSET @skip ROWS FETCH NEXT @size ROWS ONLY
```

Omit FETCH to return the remaining rows. TOP accepts a parenthesized parameter, such as `TOP (@size)`, and cannot be combined with OFFSET. Counts support integer constant arithmetic or a single parameter. Paging follows grouping and duplicate elimination. Sorting may still read and buffer the whole input.

Use `UNION ALL` to append results and `UNION` to remove duplicate rows. Branches must return the same number of columns. A trailing ORDER BY applies to the combined result. Use a name from the first SELECT and specify an alias for computed columns. For example, `SELECT 2 AS n UNION ALL SELECT 1 ORDER BY n` returns 1 followed by 2. Parentheses control where duplicates are removed. For example, `SELECT 3 UNION ALL (SELECT 1 UNION SELECT 3)` keeps both occurrences of 3. Some mixed-type conversions remain unsupported.

A derived table in FROM needs an alias. Give constants, calculations and aggregates a column name in every branch. An inner ORDER BY requires TOP or OFFSET.

```sql
SELECT totals.Category, totals.Total
FROM (
    SELECT Category, SUM(Quantity) AS Total
    FROM Stock
    GROUP BY Category
) AS totals
WHERE totals.Total > 10
ORDER BY totals.Total DESC
```

The provider buffers the derived table. Simple projections of one base table can preserve writable column mappings through aliases and sorting. Computed-only projections and combined UNION results are read-only.

The managed query engine adds [window functions](docs/compatibility.md#window-functions) such as `ROW_NUMBER()`, `LAG()` and running sums. These queries require the managed provider. The [SDF file format and write limits](docs/storage.md#sdf-read-and-write-limits) are independent of this SQL extension.

Queries support aliases, qualified projections, INNER JOIN, LEFT OUTER JOIN, RIGHT OUTER JOIN, CROSS JOIN, comma joins, CROSS APPLY, OUTER APPLY, DISTINCT, TOP, UNION, UNION ALL, ORDER BY, single-column IN subqueries and correlated EXISTS / NOT EXISTS predicates. EXISTS supports grouped and paged subqueries. An implicit aggregate such as `SELECT COUNT(*)` produces a row even for empty input. To test for matching rows, use `EXISTS (SELECT 1 FROM ... WHERE ...)` or filter the aggregate with HAVING.

A reader preserves repeated column names in projections such as `SELECT a.Id, b.Id`. Read by ordinal to access both fields. `GetOrdinal("Id")` returns the first match. Explicit aliases must be unique. The [shared query tests](tests/UnionTests.cs) cover nested joins, correlated APPLY, repeated names and integer bitwise operators (`&`, `|`, `^`, `~`).

A searched `CASE WHEN` expression evaluates conditions in order and returns the first matching result. If no branch matches and there is no `ELSE`, the result is SQL NULL. A correlated `OUTER APPLY` keeps the left row when its subquery returns no rows. `CROSS APPLY` omits it. The [expression tests](tests/ScalarTests.cs) exercise both forms against SQL CE 4.

The [relationship query](tests/Relationships.sql) demonstrates discovery through INFORMATION_SCHEMA. TABLES, COLUMNS, INDEXES, KEY_COLUMN_USAGE, TABLE_CONSTRAINTS and REFERENTIAL_CONSTRAINTS expose the supported catalog layouts. COLUMNS includes identity counters and default expressions. Advanced index options still need metadata support. Joins use nested loops. In [29 tested locales](docs/storage.md#text-index-keys), comparisons use CE weights for supported Latin, Greek and Cyrillic text and ignore trailing spaces. Other strings sort after supported values using ordinal case-insensitive comparison. Other locales still use ordinal case-insensitive comparison. Database-specific collation, implicit conversions between columns and duplicate output labels remain open.

CREATE TABLE currently supports simple column declarations with explicit nullability, printable ASCII identifiers, supported Latin, Greek and Cyrillic identifiers in the tested locales, and multi-page catalogs. The writer compresses common key prefixes on catalog and user index pages. For encoded keys of 512 bytes or more, CE stores 508 bytes and a checksum. Distinct long values can therefore compare equal in an index, including for uniqueness and foreign key checks. See [storage notes](docs/storage.md). Inline and table-level PRIMARY KEY and UNIQUE constraints support integer, GUID, binary, floating-point, money, datetime, numeric, bit and supported text keys in multi-level trees. Standalone indexes support the same key types and per-column ASC and DESC ordering. Use `CREATE INDEX IX_Order ON Items (Qty DESC, Id ASC)`, `CREATE UNIQUE INDEX UX_Id ON Items (Id)` or `DROP INDEX Items.IX_Order`. Compact preserves supported standalone indexes. Table-level foreign keys support NO ACTION, CASCADE, SET NULL and SET DEFAULT for both ON UPDATE and ON DELETE with supported unique target keys. ALTER TABLE ADD can append multiple nullable columns to a populated table. Adding a required column to a populated table requires a non-null default. Self references support NO ACTION. CE rejects cascading self references and multiple cascade paths.

You can change a column's type, width or nullability, set or remove its default and drop an unused column. Specify `NOT NULL` explicitly when changing a required ordinary column. Omitting it allows nulls. Changing a default affects future writes. Existing values must fit the new type. Remove dependent indexes and keys before changing the type or dropping a column. Each example is a separate command.

```sql
ALTER TABLE Items ALTER COLUMN Label nvarchar(120) NOT NULL
ALTER TABLE Items ALTER COLUMN Qty DROP DEFAULT
ALTER TABLE Items ALTER COLUMN Qty SET DEFAULT 1
ALTER TABLE Items DROP COLUMN Extra
```

Use ALTER TABLE to add a primary key, unique constraint, foreign key or default to an existing table. Every column in a new primary key must already be declared NOT NULL. The engine checks existing rows before applying the statement. Drop referencing foreign keys before removing a referenced key.

```sql
ALTER TABLE Parents ADD CONSTRAINT PK_Parents PRIMARY KEY (Id)
ALTER TABLE Parents ADD CONSTRAINT UX_Pair UNIQUE (Grp, Seq)
ALTER TABLE Children ADD CONSTRAINT FK_Ref FOREIGN KEY (RefId) REFERENCES Parents(Id)
ALTER TABLE Children DROP CONSTRAINT FK_Ref
ALTER TABLE Items ADD CONSTRAINT DF_Qty DEFAULT 1 FOR Qty
ALTER TABLE Items DROP CONSTRAINT DF_Qty
```

Execute each line as a separate command. Use the table-level `DEFAULT … FOR` form to retain a name for later removal. CE generates its own name for inline defaults. Use `ALTER COLUMN Qty DROP DEFAULT` when the name is unknown. A primary key used for change tracking cannot be removed while tracking remains active.

Schema changes participate in explicit transactions. Assign the transaction to every command. This example discards both the new column and its index.

```csharp
using var tx = connection.BeginTransaction(IsolationLevel.ReadCommitted);
using var ddl = new SqlCeCommand("ALTER TABLE Entries ADD Extra int DEFAULT 42", connection, tx);
ddl.ExecuteNonQuery();
ddl.CommandText = "CREATE INDEX IX_Extra ON Entries(Extra)";
ddl.ExecuteNonQuery();
tx.Rollback();
```

Disposing an unfinished transaction also rolls back the changes. A successful commit ends the transaction. To reverse a committed change, apply a compensating migration or restore a backup. Recreating a dropped table alone cannot recover its data.

Column defaults support numeric and string literals, NULL, GETDATE() and NEWID(). SQL INSERT uses defaults for omitted columns. Use DEFAULT in a VALUES list or an UPDATE assignment to request the declared value. Explicit NULL remains NULL. ALTER TABLE ADD applies the declared default to existing rows. Arbitrary SQL expressions are unsupported.

Use `Id int IDENTITY(1,1) PRIMARY KEY` or `bigint IDENTITY` with an optional seed and nonzero increment. Omit the identity column from the INSERT column list. `SELECT @@IDENTITY` returns the last generated value in the current transaction or session as a decimal. Rolled back inserts consume numbers. A single-row insert waiting behind another identity insert can reserve a value before obtaining the index lock. A timeout can therefore leave a gap in the sequence. Use `SET IDENTITY_INSERT Tickets ON` to supply explicit values in SQL INSERT and `SET IDENTITY_INSERT Tickets OFF` to resume generation. Explicit values leave the counter and @@IDENTITY unchanged. Use `ALTER TABLE Tickets ADD TicketId int IDENTITY(1,1) PRIMARY KEY` to append a new identity column. Existing rows receive generated values in heap order. An empty table keeps the seed for the first insert. An existing ordinary column cannot be converted into an identity column.

DROP TABLE releases owned heap, index and large-value pages and rejects tables referenced by other tables. Index keys support printable ASCII including dots, brackets and hyphens. The 29 tested locales also support Latin-1, Latin Extended-A, selected combining accents, monotonic Greek and Cyrillic U+0400 through U+045F. For example, Straße and STRASSE conflict in a unique index. Prefix ranges use the primary letter weights, so Äp matches both Apfel and Äpfel. Catalog sort weights have been tested with US English and German defaults.

The reader and writer support inline page directories and multiple bitmap groups for heaps and large values. The reader and writer support chained rows, including Unicode fields larger than one page. IMAGE and NTEXT use inline, direct and indirect long-value storage. The tests include an encrypted 7 MB image. The [SDF limits](docs/storage.md#sdf-read-and-write-limits) cover file size, individual values, catalog layouts and index keys. Use an explicit transaction for bulk inserts. Consecutive inserts share a private database image, check unique and foreign keys as rows arrive, and rebuild affected heaps and indexes at commit or before other writes. Reads within the transaction see the pending rows. Capacity and index layout failures can surface at flush time and require rollback. Snapshots share unchanged 64 KiB blocks. Writable opens read the entire file. [Read-only opens](docs/storage.md#read-only-opens) can skip blocks containing no active pages.

`Temp File Max Size` controls temporary query space when `Temp File Directory` is set. Both size options use MiB and default to 256. Without a separate directory, queries use the available `Max Database Size` budget. Large sorts, grouped keys and DISTINCT projections can raise CE error 25104. These limits apply to logical work pages. They do not cap total process memory or the snapshot cache.

`Max Buffer Size` controls the [snapshot cache](docs/storage.md#snapshot-cache) in KiB. It defaults to 4,096 KiB. Larger snapshots use private temporary storage. With the default settings, OS paging can use up to 64 MiB more per database. Set `Temp File Directory` to use only file-backed spill storage. Allow space in the system temporary directory or set `Temp File Directory`. [Large writes](docs/storage.md#large-writes-and-unchanged-payloads) can use a separate window of modified blocks of the same size. Indexes, queries and buffered rows need additional memory. Set `Max Database Size` for files larger than the default 256 MiB. The [high address test](docs/storage.md#testing-high-page-addresses) exercises the last page of a 4,091 MiB file.

### Multiple connections

Independent Read Write connections in one process share a database identifier and the last committed image for the same absolute path. Each connection verifies its own credentials. Readers see committed changes on the next statement. An open cursor can retain an earlier snapshot. Use a separate connection for each concurrent operation.

SqlCeConnection.BeginTransaction() defaults to ReadCommitted. DbConnection.BeginTransaction() reports Unspecified and also reads the latest committed data. RepeatableRead protects reads until transaction completion. Inserts can proceed until the read locks escalate to a table lock. A complete primary key equality can allow a peer to update another row. This covers INT, BIGINT, NVARCHAR and UNIQUEIDENTIFIER keys. Supply GUID values as Guid parameters. Broader queries can lock the entire table. Serializable protects the whole table against inserts, updates and deletes. ReadUncommitted, Snapshot and Chaos are rejected.

### Reserving work across connections

Use one connection per worker and an explicit ReadCommitted transaction. The following managed extension picks the first available job and marks it as claimed before releasing the reservation.

```csharp
using var tx = connection.BeginTransaction();
using var next = new SqlCeCommand(
    "SELECT TOP (1) Id FROM Jobs WHERE State = 0 ORDER BY Id FOR UPDATE SKIP LOCKED",
    connection, tx);
if (next.ExecuteScalar() is int id)
{
    using var claim = new SqlCeCommand("UPDATE Jobs SET State = 1 WHERE Id = @id", connection, tx);
    claim.Parameters.AddWithValue("@id", id);
    claim.ExecuteNonQuery();
}
tx.Commit();
```

`FOR UPDATE` waits for competing writers or update reservations. Add `NOWAIT` to fail immediately with native error 25090, or `SKIP LOCKED` to skip busy rows before applying `TOP`. Closing the reader keeps reservations until commit or rollback. The equivalent table hints for these two options are `WITH (UPDLOCK, NOWAIT)` and `WITH (UPDLOCK, READPAST)`. Without `UPDLOCK`, the hints only read.

These extensions coordinate connections in one process. Use a single base table with an INT or BIGINT primary key and select columns directly. See [locking read limits](docs/compatibility.md#locking-reads) for supported query shapes and differences from Microsoft CE.

### Lock escalation

The first connection to a file sets `Default Lock Escalation` for the shared session. The default is 100 and the minimum is 50. The number counts locks, so a table lock can take effect before that many rows have been read. With the default setting, [the comparison tests](docs/compatibility.md#lock-escalation) observe escalation on the 97th distinct primary key and the 98th row of a plain forward scan. Commit or roll back to release the locks.

### Closing an explicit transaction

Close or dispose every reader and result set opened on the transaction before calling Commit, Rollback or Dispose. Reading the last row, calling NextResult or disposing the command leaves the cursor open. An InvalidOperationException in this case leaves the transaction active. Close the remaining cursors and retry the operation. Closing the connection itself closes its readers and rolls back active explicit transactions. Changing a command's Transaction property to another transaction or clearing it while its own cursor is open raises InvalidOperationException. Assigning the same transaction is allowed.

### TransactionScope

On commit or rollback, the coordinator closes the enlisted readers and result sets automatically. The connection stays open unless a reader requested CommandBehavior.CloseConnection. A command can be used again after the scope ends.

Opening a connection inside a System.Transactions.TransactionScope enlists it automatically. For an already open connection, close its readers and result sets before calling EnlistTransaction with the current transaction. The command's Transaction property stays null during automatic enlistment. Closing the connection before the scope ends leaves the pending changes and locks with the transaction until completion. Enlist=false disables both automatic and explicit enlistment, matching the tested CE 4 runtime.

A connection can have several explicit local transactions. Assign the intended transaction to each command. A command without one uses the committed view unless the connection is enlisted in an ambient scope. Committing or rolling back clears the transaction from its commands. Closing the connection rolls back all outstanding local transactions. Local transactions have independent read locks and private changes.

Use one enlisted connection per transaction. Distributed promotion and simultaneous local transactions on an enlisted connection are unsupported. Ambient Serializable and RepeatableRead map to the corresponding managed isolation levels. Other ambient levels use ReadCommitted.

### File access and locking

Two transactions in the same process can update different rows on the same page. This works for simple updates such as `UPDATE T SET V=V+1 WHERE Id=@id` when the filter matches the complete primary key. The provider merges the encoded changes at commit. A competing update to the same key waits. A peer can insert a new key or delete a different key after the update. Either operation reserves the primary index against later writes until commit or rollback. Single-row SQL inserts into separate eligible tables can overlap, including tables with identity columns. Updates on different rows can also overlap when they change different secondary indexes or disjoint leaf ranges of the same index. The old and new ranges stay reserved through commit or rollback. A single-row insert or a delete by primary key can follow an update when their secondary index ranges are disjoint. Starting with an insert or delete can block later writes even on a different leaf.

A child insert or reassignment protects the new parent, including composite and self-referencing links. Unrelated rows remain available for supported primary keys, including composite keys and references through alternate unique indexes. Integer key cascades, including chains through shared primary keys, can run alongside writes to unrelated tables. A parent key update can also allow changes to unaffected child rows. See [concurrent cascades](docs/compatibility.md#concurrent-cascades) for the tested cases. Other parent layouts can take a shared table lock. See [parallel updates](docs/compatibility.md#parallel-updates) for the exact limits.

Other writes reserve the file for one writer through commit or rollback. Opt-in cursor batches hold that reservation until flush. Default Lock Timeout sets the wait in milliseconds (5000 by default). A timeout raises SqlCeLockTimeoutException with native error 25090. A write to an unrelated table can also time out because locking is coarser than native CE row locking.

Even `SELECT COUNT(*)` on a writable connection can [refresh stale integer index statistics](docs/compatibility.md#automatic-statistics-refresh) and write catalog pages. An indexed UPDATE or DELETE can also refresh statistics even if it matches no rows. To inspect an SDF without modifying it, specify `Mode=Read Only` and `Temp File Directory`.

Exclusive mode requires sole access. Shared Read permits one writer and Read Only connections. Read Only requires Temp File Directory and rejects writes. File Access Retry Timeout handles OS file sharing violations in seconds (0 to 30). On Windows the default mode permits copying an open file between writes. Unix writers retain an exclusive advisory lock.

The default `Mode=Read Write` and `Mode=Exclusive` both use [shadow commits](docs/storage.md#shadow-commits) for eligible point writes. The provider flushes and checks the new pages before switching roots, then flushes and checks the header. Other connections in the same process see the committed snapshot. **Close all connections before copying an SDF for backup.** A concurrent file copy can mix generations. A power loss during the header write can require repair. [Opt-in exclusive recovery](docs/storage.md#opt-in-recovery-on-exclusive-open) can restore a verified new generation, including an unacknowledged change.

### Safe file replacement

To avoid overwriting the active header in place, set this process-wide switch once at startup before opening any connections.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.SafeFileReplacement", true);
```

The switch is off by default. It applies to both Read Write and Exclusive. Allow disk space for another complete database and expect slower small writes. The default `Commit()` still defers disk publication. Use `transaction.Commit(CommitMode.Immediate)` to wait for it. Keep independent backups. See [storage guarantees and limitations](docs/storage.md#safe-file-replacement).

Full replacement also handles unsupported page layouts, full rewrites, shrink operations and multiple pending deferred generations. The provider flushes and validates a temporary image, checks the original contents and access rules, then verifies the replacement after reopening. Forced termination can leave a sibling `.tmp` file. The provider does not promote such files on restart. Avoid simultaneous writers in other processes and multiple paths to the same file.

On Windows, staged writes create the temporary image with the source file's discretionary access control list. New databases and separate destination files use the destination directory defaults. On Unix, new databases and separate copies request mode `0600`. In-place writes restore the nine ordinary Unix permission bits from the open database. The Unix behavior still needs platform verification. Replacement can change file identity, ownership, group, extended ACLs and other metadata. Use a private database directory. Managed processes using the same full path and mutex namespace coordinate opens and replacements. External writers can still change a file between the last check and rename. Keep verified backups.

The current source matches all 849 entries in the CE 4 reflection comparison. This covers type names, base types, declared public methods, constructors and fields. The [metadata comparison](tests/ApiMetadata.cs) matches 1,215 entries, including protected cursor members, enum storage types and designer attributes. All platforms use the same reference file. Windows also checks against the installed provider. The [binary client](tests/Framework/Client.cs) derives from `SqlCeResultSet`, overrides `OnMove` and runs unchanged on .NET 8 and 10 after compilation against CE 4. These checks do not establish full behavioral or binary compatibility.

SqlCeReplication and SqlCeRemoteDataAccess support local configuration and request validation. Merge subscription storage, synchronization and Remote Data Access server communication are unavailable. Configured requests for these operations throw NotSupportedException. Other DDL and legacy encryption modes remain open.

### Deferred file writes

Autocommit statements and deferred transactions use delayed file replacement by default. `Flush Interval` accepts 1 through 1000 seconds and defaults to 10. For example, `Data Source=sample.sdf;Flush Interval=10` lets autocommit statements and deferred transactions share an upcoming disk write. Connections in the same process see committed changes immediately. The first connection to open the file sets the schedule until all sessions close. The first pending commit starts the timer. A setting of 10 schedules a write after ten seconds. Thread scheduling, contention and I/O can delay completion. Later writes share that deadline. Closing the last connection or committing a writing transaction with `CommitMode.Immediate` also writes the latest committed image. An empty transaction does not force a write.

A crash before publication can lose recent commits. Close every connection before copying a database. A transient failure on final close can leave the connection open so the application can retry.

For applications that require a synchronous file replacement on every commit, set this process-wide switch before the first connection opens. It overrides the interval until all sessions close.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.SynchronousWrites", true);
```

The managed provider raises InfoMessage once after a successful file replacement that required a retry. FlushFailure reports a publication I/O or access error before the original exception propagates. Both events carry the OS error HResult in Errors[0]. Diagnostic handler exceptions are traced and do not change the outcome of the write. A background flush failure raises FlushFailure on the timer thread when the initiating connection is available. The provider retries while the shared file remains usable. Exact native timer scheduling and warning parity remain unverified.

## Discover schema

GetSchema() lists ten CE metadata collections. For example, `db.GetSchema("Columns", new string?[] { null, null, "Products" })` returns the columns of Products. Restrictions use exact case-insensitive matches. A null restriction leaves a field unrestricted. Provider metadata describes the CE 4 contract, including SQL types and syntax that remain on the roadmap.

Use `reader.GetSchemaTable()` to inspect the columns returned by a query. Request `CommandBehavior.KeyInfo` for key and uniqueness flags. A result set requests these automatically. SQL CE can mark individual parts of composite keys even if the query omits other key columns. Include the entire key when generating updates. The [schema tests](tests/SchemaMetadataTests.cs) also cover projected aliases and unique columns with `MissingSchemaAction.AddWithKey`.

## Update a DataTable

For single-table queries with a primary key, SqlCeCommandBuilder can generate commands for SqlCeDataAdapter.Update. The [adapter tests](tests/AdapterTests.cs) cover original NULL values, typed row events and detection of a conflicting update.

Leave ConflictOption unset for the default comparison of searchable values. CE 4 rejects assigning CompareAllSearchableValues explicitly. To detect edits to columns outside the projection, include the primary key and a rowversion column in the SELECT and set builder.ConflictOption to ConflictOption.CompareRowVersion before generating commands. Refresh the row after a write to obtain its new version.

```csharp
using var adapter = new SqlCeDataAdapter("SELECT * FROM Products", db);
using var builder = new SqlCeCommandBuilder(adapter);
var products = new DataTable();
adapter.MissingSchemaAction = MissingSchemaAction.AddWithKey;
adapter.Fill(products);
products.Rows.Add(42L, "Notebook", 3.50m, true);
adapter.Update(products);
```

## Work with result sets

Pass a result set as the second argument to ExecuteResultSet to reuse the cursor instance. Rebinding resets pending edits, navigation and metadata. Obtain a fresh view after rebinding.

For aggregate queries, DISTINCT projections and INFORMATION_SCHEMA views, requesting Scrollable alone returns an insensitive cursor. Requests for sensitive or writable cursors can fail with a SqlCeException. A forward-only DISTINCT projection of exactly the columns in a unique index can remain writable, including composite keys projected in reverse order. Writable joins remain incomplete.

Sensitive, scrollable single-table queries keep their original result order and membership across changes from another local connection. Moving the cursor refreshes values and skips deleted records. The current row stays buffered until navigation. Table-direct cursors also pick up inserts and reapply their index range. Unordered forward scans without TOP or DISTINCT reapply the predicate to new and changed records. Insensitive cursors retain their materialized snapshot. Table-direct commands reject Insensitive.

Bookmarks exist in memory while the database is open. They survive managed heap repacking and distinguish duplicate records. The provider does not reproduce physical slot reuse after a delete. Query-plan-dependent behavior, including ordered forward scans, and live changes to joined results or subquery inputs remain incomplete.

Scrollable result sets implement IListSource. ResultSetView exposes an IBindingList and ITypedList with selectable Columns and Ordinals. On writable cursors, edit RowView.UpdatableRecord through IEditableObject, use AddNew to insert a row and RemoveAt to delete one. Each view takes its own list of rows. Changes outside the view may require a new view. Sorting and searching through IBindingList are unsupported.

A single-table projection can be updated through ExecuteResultSet. Call Update before navigating away from a changed row. Moving the cursor discards pending edits. Scrollable cursors support absolute and relative positions and enumeration of detached records. GetSqlMetaData exposes field types, sizes, precision and scale. Typed SqlTypes accessors and SetBytes / SetChars support partial field changes. Unset fields on insert and SetDefault use the column default, or NULL when no default is declared. Use DBNull.Value for an explicit NULL.

For table-direct commands, set IndexName to order by a named index and use SetRange to restrict the rows. Seek positions the reader before the matching row. Call Read to access it.

```csharp
using var scan = new SqlCeCommand("Codes", db)
{
    CommandType = CommandType.TableDirect,
    IndexName = "PK_Codes"
};
scan.SetRange(DbRangeOptions.Default, new object[] { 3 }, new object[] { 5 });
using var reader = scan.ExecuteReader();
if (reader.Seek(DbSeekOptions.FirstEqual, 3) && reader.Read())
    Console.WriteLine(reader.GetString(1));
```

Use `Read()` to test for a first row on a forward SQL reader. As in CE 4, `HasRows` throws on these readers and rewinds scrollable and table-direct cursors. `NextResult()` always returns false and leaves the cursor in place.

For indexed table-direct commands, ExecuteReader reads one record at a time. Seek searches the stored keys without loading the preceding rows. This works with or without SetRange. With CommandBehavior.SingleRow, each successful seek allows one read. Outside a transaction the reader retains the committed database image and a list of the relevant index pages until closed.

In a transaction, opening an indexed reader can rebuild pending index entries on the transaction's private image. This does not commit the transaction. Navigation checks for changes and uses the previous index key and row bookmark to resume. If a command deletes the target between Seek and Read, Read returns true and accessing the deleted value raises SqlCeException. The following Read can advance to the next key.

For a composite index, ExcludeNulls without bounds skips NULL in the leading component. With Match and a partial key, it skips NULL in the next component. This affects the scan start. A direct seek can still reach a leading NULL in an ascending index when only ExcludeNulls is specified.

Bounded scans use branch separators to skip subtrees outside the range. ExecuteResultSet still materializes the matching rows. Use SetRange before execution to limit those rows. Result sets also count row heads on each table page for bookmarks. Result sets over pending insert batches without physical row pointers use an in-memory sort. Stored text keys can contain non-ASCII characters, but text bounds and new keys still require supported sort weights.

Sensitive table-direct cursors reload their index on navigation after a local change. After Update, getters return the edited row even if its key moved outside the range. Relative movement resumes from the original index position. A row moved forward can appear again later in the scan. Use a successful Seek or ReadFirst to navigate in the updated order. A failed Seek preserves the current position. Sorted and filtered SQL projections do not automatically reapply their ordering or predicates after edits.

## Optional batching for isolated working copies

If a precompiled client repeatedly calls SqlCeResultSet.Insert without a transaction, the host can enable cursor batching before opening the result set.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.BatchResultSetInserts", true);
```

This process-wide switch defaults to false. With batching enabled, consecutive inserts through one cursor share a private image until cursor movement, another command on the connection, transaction start, cursor disposal or connection close. Close the cursor and handle errors from disposal. Publishing the batch writes the file synchronously, including any earlier deferred commits. If a temporary I/O or access error prevents replacement after batch preparation and the session remains usable, remove the obstruction and retry the failed close without reinserting the rows. The batch keeps the writer slot during this interval. A process exit, failed batch preparation or an unusable session can still lose the batch. This mode changes durability and is intended for isolated working copies. Explicit transactions remain independent of this switch.

## Measuring performance

Simple forward readers over committed tables stream the selected columns. For example, `SELECT Id FROM Entries` avoids copying unrelated payloads. The reader retains the original snapshot until closed. Use a short reader lifetime to release that snapshot promptly.

The [feature comparison](https://jfk-solutions.github.io/System.Data.SqlServerCe.Managed/#features) covers bulk copy, window functions, SQL syntax, DDL, transactions, recovery, SDF limits and .NET APIs. [Run the feature checks](benchmarks/README.md#four-provider-feature-checks) to reproduce the [individual results](docs/features.csv).

The [interactive comparison](https://jfk-solutions.github.io/System.Data.SqlServerCe.Managed/#performance) covers SQL CE Managed, Microsoft SQL CE 4, Microsoft.Data.Sqlite and System.Data.SQLite at four table sizes up to one million rows. Download the [timings](docs/providers-x86.csv) and [memory measurements](docs/memory-x86.csv), see [how memory is counted](benchmarks/README.md#memory-comparison) or [run the SQL benchmarks](benchmarks/README.md#four-provider-sql-comparison).

Median times at one million rows on Windows ARM64 under x86 emulation, revision `2b0b0de`. Each provider ran three times after warm-up. Host load varied between runs.

| Workload | Managed | Microsoft SQL CE 4 | Microsoft.Data.Sqlite | System.Data.SQLite |
| --- | ---: | ---: | ---: | ---: |
| Insert in one transaction and close | 2,319.03 ms | 33,094.61 ms | 1,452.22 ms | 1,531.86 ms |
| Scan and verify all rows | 248.85 ms | 798.32 ms | 550.89 ms | 584.37 ms |
| Open | 43.80 ms | 11.53 ms | 0.80 ms | 1.09 ms |
| 100 primary key queries | 6.78 ms | 8.76 ms | 5.54 ms | 8.02 ms |
| Range of 1,000 rows | 4.56 ms | 436.31 ms | 0.79 ms | 1.34 ms |
| MAX(Id) | 0.67 ms | 0.85 ms | 0.35 ms | 0.60 ms |
| COUNT(*) | 0.29 ms | 305.21 ms | 33.46 ms | 32.96 ms |
| Update one row and commit | 4.47 ms | 2.33 ms | 3.83 ms | 2.99 ms |
| Delete one row and commit | 2.05 ms | 1.62 ms | 2.30 ms | 2.43 ms |

In the [memory run](docs/memory-x86.csv) at `2b0b0de`, inserting one million rows allocated 150.91 MiB on the calling thread. Observed private memory peaked at 59.20 MiB.

A [separate comparison on fresh copies](docs/commits.csv) runs the update before any queries. The table above measures both writes after scans and lookups.

The main measurements use the default connection mode. The [exclusive run](docs/shadow-x86.csv) sets `Mode=Exclusive` and requires sole access. Both modes use the same eligibility checks for page-level writes. The [safe run](docs/safe-x86.csv) uses Read Write with [safe file replacement](#safe-file-replacement).

The [local comparison](benchmarks/README.md) runs one compiled client with both providers. It measures opening, scanning, SQL point queries, direct index seeks, inserts and updates on separate copies of the same database. For repeated lookups, put an equality condition on a unique integer or GUID column first in the WHERE clause. For selective ranges, start with a predicate such as `Id >= @first AND Id < @end` on a leading integer index column. For related writes, use an explicit transaction to publish the changes together.

DELETE can use a unique key lookup to release a row and maintain its indexes without moving neighboring records. Removing a page or changing an index separator can require a full rewrite. Released slots may retain deleted bytes.

UPDATE can use the same unique key lookup. When encoded index keys stay unchanged, the provider can preserve the original row pointer while shortening, moving or splitting the record across existing pages. Shortened and moved records can leave old bytes in free space. For eligible updates and deletes, the new page copies occupy free physical slots and a new root map selects them. Tables with long columns or foreign key relationships and databases with change tracking use the full update path.

Inserts can avoid rebuilding the table from the first write after opening a file. The rows must fit on the last data page and their keys must fit in the rightmost index leaves without changing separators. Explicit transactions remain preferable for bulk loads.

## Views and row triggers

`CREATE VIEW` and `CREATE TRIGGER` are opt-in [managed extensions](docs/compatibility.md#stored-sql-definitions). The first such statement creates a visible, ordinary CE 4 table named `SqlCeManagedDefinitions`. The table stays in the database after the last definition is dropped. Existing databases do not need a format upgrade.

**Only the managed SQL engine evaluates these definitions.** Microsoft SQL CE can inspect the table but does not execute the triggers. Do not rely on these rules for integrity across native clients, table-direct writes or result-set updates. Review definitions before writing to databases from other sources.

## 64-bit expressions

SQL CE 4 stores `bigint` values natively. The managed provider also accepts `DATEDIFF_BIG` and `COUNT_BIG` as query extensions. Both return `Int64`. Use `GetInt64` to read the result.

```sql
SELECT DATEDIFF_BIG(ms, '1900-01-01', '2020-01-01') AS ElapsedMs
SELECT COUNT_BIG(*) AS Total, COUNT_BIG(ClosedAt) AS Closed FROM Tickets
```

`DATEDIFF_BIG` uses the SQL CE datetime range and precision. Microsecond and nanosecond units scale the resulting datetime values without adding timestamp precision. A difference outside the signed 64-bit range raises an overflow error. `COUNT_BIG` also works with GROUP BY and OVER. Applications sharing files with Microsoft SQL CE can store the results in ordinary bigint columns. The original provider cannot execute these two functions.

### JSON, dates and split values

```sql
SELECT JSON_VALUE('{"item":{"id":3}}', '$.item.id') AS ItemId
SELECT JSON_MODIFY('{"tags":[]}', 'append $.tags', 'blue') AS Updated
SELECT EOMONTH(DATEFROMPARTS(2024, 2, 1)) AS LastDay
SELECT value, ordinal FROM STRING_SPLIT('one,two,three', ',', 1) ORDER BY ordinal
```

Use `ISJSON` to validate input and `JSON_QUERY` to extract an object or array. For per-row lists, use `CROSS APPLY STRING_SPLIT(t.Tags, ',', 1) AS s`. Use OUTER APPLY to keep rows with no tokens. See [JSON and date limits](docs/compatibility.md#managed-query-extensions).

### Filtered and expression indexes

For repeated searches over the same data, the provider can index a subset of rows or a calculated key. To allow the first such index to create the visible definition table, enable the following option.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateIndexMetadata", true);
```

Run each statement separately.

```sql
CREATE INDEX IX_Live ON Items (Qty) WHERE Active = 1
CREATE INDEX IX_Label ON Items (LOWER(Label))
EXPLAIN QUERY PLAN SELECT Id FROM Items WHERE Qty = 5 AND Active = 1
SELECT Id FROM Items WHERE LOWER(Label) = 'blue'
```

Look for `USING MANAGED INDEX` in the plan. The first matching query builds the keys in memory. Repeated searches reuse them until the committed snapshot changes. Only the definition goes into the SDF. Microsoft SQL CE can still update the base rows. See [matching rules and limits](docs/compatibility.md#filtered-and-expression-indexes).

### Virtual computed columns

Use a calculated value in SQL without storing another field in the SDF. When a permanent database has no managed definitions yet, opt in to creating the definition table.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateComputedMetadata", true);
```

```sql
CREATE TABLE OrderLines (Qty int, Price int, Total AS (Qty * Price))
INSERT INTO OrderLines (Qty, Price) VALUES (2, 7)
SELECT Total FROM OrderLines
```

Run the statements separately. The query returns 14. Changing Qty to 3 makes the next query return 21, including when a native client changes Qty. Microsoft SQL CE sees only Qty and Price in OrderLines. See [computed column limits](docs/compatibility.md#virtual-computed-columns).

### CHECK constraints

Use a row predicate to reject invalid writes. On a permanent table, allow the provider to create its visible definition table if the database does not already have one.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateCheckMetadata", true);
```

```sql
CREATE TABLE Prices (
    Id int PRIMARY KEY,
    Price numeric(8,2) NOT NULL,
    CONSTRAINT CK_Price CHECK (Price >= 0)
)
```

The switch controls creation of `SqlCeManagedDefinitions` for CHECK. Existing rules remain active with the switch off. Local `#` tables need no switch.

**Microsoft SQL CE can write values that violate managed rules.** After external writes, run `ALTER TABLE Prices CHECK CONSTRAINT ALL` to validate existing rows. See [CHECK constraints](docs/compatibility.md#check-constraints) for details.

### Connection-local tables

Run each statement separately on the same open connection.

```sql
SELECT Id INTO #Batch FROM Scores WHERE Team = 1

SELECT SUM(s.Points)
FROM Scores AS s JOIN #Batch AS b ON s.Id = b.Id

DROP TABLE #Batch
```

You can also use `CREATE TABLE #Batch (Id int PRIMARY KEY)`. The provider keeps local tables in memory until you drop them or close the connection. Transactions and savepoints include their data and schema. Use the bare name `#Batch` for local storage. **Quoted names such as `[#Batch]` refer to permanent tables in the SDF.** See [scope and concurrency limits](docs/compatibility.md#connection-local-tables).

### Inspecting a query

```sql
EXPLAIN QUERY PLAN SELECT Points FROM Scores WHERE Id = 42
```

Read the `detail` column to see whether a lookup uses a scan or an index. The managed provider binds the query with the current parameters without projecting the result rows. The output describes the selected operations and does not measure runtime or memory.

### Creating a table from a query

The managed provider can create a regular CE 4 table and fill it in one statement. The example copies the ten highest scores and every row tied at the cutoff.

```sql
SELECT TOP (10) WITH TIES Id, Points AS Amount
INTO ScoreCopy
FROM Scores
ORDER BY Points DESC
```

The destination must be new. Give expressions distinct column aliases. The table stores values without copying indexes, constraints, defaults or identity generation. An empty result still creates the table. A failed copy leaves no table behind. Microsoft CE can read and modify the resulting SDF.

### Merging changes

Use MERGE to apply source rows to a target in a single transaction. Here each ID updates an existing score or inserts a new one.

```sql
MERGE INTO Scores AS t
USING (VALUES (1, 25), (2, 30)) AS s(Id, Points)
ON t.Id = s.Id
WHEN MATCHED THEN UPDATE SET Points = s.Points
WHEN NOT MATCHED THEN INSERT (Id, Team, Points) VALUES (s.Id, 1, s.Points)
```

A source can also be a table or a SELECT. If two source rows try to modify one target row, the statement fails. See [managed SQL extensions](docs/compatibility.md#managed-query-extensions) for supported branches and limits.

### Joined writes and OUTPUT

The managed engine can apply adjustments from a second table and return both versions of each changed value.

```sql
UPDATE c SET V = c.V + d.Amount
OUTPUT DELETED.V AS BeforeValue, INSERTED.V AS AfterValue
FROM Changes AS c JOIN Deltas AS d ON c.Id = d.K
```

Use ExecuteReader to consume the result. Put the target first in FROM. Make sure each target row matches at most one source row for UPDATE. DELETE accepts multiple matches and deletes the target once. Use `UPDATE TOP (n)` or `DELETE TOP (n)` for a bounded batch with no guaranteed row order.

Scalar subqueries in SET read the original values, so earlier changes in the same statement do not affect later assignments. Microsoft CE 4 rejects these extensions. See [query limits](docs/compatibility.md#managed-query-extensions) before sharing SQL between engines.

### Additional SQL functions

The managed provider can count distinct valid numbers and build an ordered list in one query. For a team with raw values `'3'`, `'bad'`, `'3'` and labels `' A '`, `' B '`, NULL in ID order, the query returns 1 and `A, B`.

```sql
SELECT Team,
       COUNT(DISTINCT TRY_CAST(RawValue AS int)) AS ValueCount,
       STRING_AGG(TRIM(Label), ', ') WITHIN GROUP (ORDER BY Id) AS Labels
FROM Jobs
GROUP BY Team
```

- `TRY_CAST` and `TRY_CONVERT` return NULL for malformed values and overflow. An unsupported type pair or an error evaluating the input expression still raises an error.
- `COUNT`, `COUNT_BIG`, `SUM` and `AVG` accept DISTINCT on one expression in ordinary aggregates. They ignore NULL. Integer AVG returns an integer. DISTINCT retains a set of values per group.
- `STRING_AGG` skips NULL inputs. Use a constant or parameter as the separator. WITHIN GROUP buffers the text and sort keys per group. Include a unique tie breaker for reproducible order.
- `NULLIF` returns NULL for equal arguments. `IIF` evaluates the selected branch. `CONCAT` treats NULL as empty text. `TRIM` removes spaces by default and supports character sets such as `TRIM('.' FROM Label)`.
- `GETUTCDATE()` returns the same UTC datetime throughout one statement.

These are managed SQL extensions. Microsoft CE 4 cannot run these expressions. They do not change the SDF format.

## Case-sensitive databases

Add `Case Sensitive=True` when creating an SDF to allow values such as `abc` and `ABC` in the same unique text index. Table and column names remain case-insensitive. Reopening the file uses its stored setting. Check `GetDatabaseInfo()` to see the active value.

Compaction preserves the setting unless you specify `Case Sensitive` in the destination connection string. With `Compact(null)`, the engine connection string supplies that option. A conversion to case-insensitive comparison fails with error 25016 if it would create duplicate keys. See [text index coverage](docs/storage.md#text-index-keys) for locale limits.

## Maintain a CE 4 database

**Automatic shrinking** uses `Autoshrink Threshold=60` by default. Set it to `0` on the first connection to keep spare space for future writes. An immediate commit can shorten the file, while deferred writes reach disk on flush. See [automatic shrink](docs/storage.md#automatic-shrink) for the calculation and tests.

**Choose the sort order before compacting.** Use `Locale Identifier=0` in the destination string to keep the stored locale. To retain it during `Compact(null)`, set the option on the engine. Without a locale option, compact uses the creation default, which may change the ordering of text keys. To select a specific locale across platforms, supply its numeric ID. Creating a new database with ID zero raises CE error 25033.

Close all connections first and keep a backup. `Shrink()` packs mapped pages in place, preserving logical IDs and encryption. `Verify(VerifyOption.Enhanced)` also decodes all table rows. It checks supported user indexes for missing or duplicate row pointers, key order, uniqueness and agreement with row values. For text outside the supported sort weights, verification checks the index structure and pointers without reconstructing the affected keys. This is not a full catalog or foreign key consistency check.

`Compact(destinationConnectionString)` rebuilds supported tables and constraints, including [cyclic foreign key references](docs/storage.md#foreign-key-cycles). Use a new destination path to keep the source. A missing path selects in-place replacement. **Pass null to reuse the engine password. An empty string or a destination without a password removes encryption.** Unsupported default expressions and index types can prevent compaction. The engine validates the new image before replacing the file. In-place engine operations and commits retry temporary Windows sharing and access failures during file replacement. A positive File Access Retry Timeout specifies the retry window in seconds. With the default value of zero, replacement uses a two-second grace period. This grace period does not apply to opening a connection. Each retry checks the original file contents. A separate process can still change the file between the final check and the rename.

### Repair a damaged file

Work on a copy. Use a new destination so that the original remains available for comparison. Supply the destination password explicitly for encrypted output.

```csharp
using var engine = new System.Data.SqlServerCe.SqlCeEngine("Data Source=damaged.sdf");
engine.Repair("Data Source=recovered.sdf", System.Data.SqlServerCe.RepairOption.RecoverAllOrFail);
```

- RecoverAllOrFail can reconstruct damaged indexes from intact tables. Detected data page corruption raises error 25142 before publication.
- RecoverAllPossibleRows attempts to decode individual records on damaged pages. Values that still decode may have changed. Check recovered data against a trusted copy.
- DeleteCorruptedRows drops records from damaged data pages and records referencing damaged large-value pages.

A failed header checksum raises error 25017 on open. Explicit salvage can recover the newer of two independently verified consecutive generations in [tested interrupted updates](docs/storage.md#interrupted-headers). This can include a change whose commit never completed. Strict repair reports 25142 in these cases.

All modes require readable page maps and a reconstructible catalog. Invalid relationships, unsupported schemas and ambiguous structural damage can prevent recovery. A null destination replaces the input on success using its current settings. An empty destination string replaces it without encryption.

## Upgrade an older file

Opening the tested CE 3.5 SP2 format raises SqlCeException with NativeError 25138. Use a separate destination to retain the original. The parameterless Upgrade method replaces the source on success. A CE 4 file returns error 25169.

```csharp
using var engine = new System.Data.SqlServerCe.SqlCeEngine("Data Source=legacy.sdf");
engine.Upgrade("Data Source=converted.sdf");
```

The [migration tests](docs/storage.md#legacy-upgrade) cover unencrypted CE 3.5 sources with simple primary and foreign keys, an identity and literal defaults. Standalone indexes, advanced collations and other legacy formats remain outside this tested path. Back up files before conversion.

## Measure API coverage

Run `dotnet run --project tests -- --contract` to print the differences against [the reference contract](tests/SqlCe4.contract). A minus sign indicates a missing declaration and a plus sign indicates an extra declaration. The normal interoperability run fails on missing or extra entries. The Windows comparison also checks parameter names, interfaces and modifiers directly against the supplied CE 4 assembly.

The baseline was generated with `tests/ExportContract.ps1 -Provider path/to/System.Data.SqlServerCe.dll` in Windows PowerShell against the Microsoft 4.0.8876.1 package. It includes 58 exported types with base classes, declared public methods (including property and event accessors), constructors, fields and constant values. The report is informational. Matching entries do not establish matching behavior, interface lists, attributes, assembly identity, parameter names or default values.

## Public database checks

The [public sample comparison](docs/storage.md#public-sample-databases) checks 32 SDF files, including Northwind, Chinook, Umbraco and eight legacy upgrades. It compares all 66,373 rows across 657 user tables with Microsoft CE 4 reference digests. Counts include different revisions and schema variants. Six files need native initialization on a disposable copy. On every copy, both providers roll back column and index removal on a populated helper table and verify index seeks after reopen. Microsoft CE then restores the data and drops the table. Both providers check the original digest. Windows CI separately [replays randomized writes](docs/storage.md#randomized-transaction-comparison) with both providers.

## LINQ to DB compatibility

The [comparison workflow](.github/workflows/linq2db.yml) runs the same [upstream tests](https://github.com/linq2db/linq2db/tree/bb2b8a4635e74223a6b091d5fd283696617eb15a/Tests/Linq) against Microsoft SQL CE 4 and the managed provider. The full run uses the upstream `SqlCe` configuration and excludes `SkipCI`. The focused run covers database creation and the two `SqlCeTests` fixtures. Both include cases with known upstream issues. Skips are reported separately.

In the [14 December 2026 full comparison](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/actions/runs/49379511704) at `6968dc5`, the managed provider passed **all 10,919 cases that passed on Microsoft SQL CE 4**. Of 11,054 outcomes, 11,052 matched exactly. The two differences were the direct and service versions of `FullJoinCondition_Regression`. The managed FULL OUTER JOIN satisfied the assertion. The upstream [ActiveIssue wrapper](https://github.com/linq2db/linq2db/blob/bb2b8a4635e74223a6b091d5fd283696617eb15a/Tests/Base/Attributes/ActiveIssueAttribute.cs) reports unexpected successes as failures.

| Microsoft SQL CE 4 | Managed TRX | Cases |
| --- | --- | ---: |
| Passed | Passed | 10,919 |
| Skipped | Skipped | 127 |
| Skipped | Failed with ActiveIssue pass message | 2 |
| Failed | Failed | 6 |

The [strict comparison](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/actions/runs/49349368731) fails on both differences. The second run enabled `-AllowActiveIssuePasses`. This optional setting accepts only a single Microsoft skip paired with a single managed failure carrying the upstream unexpected-pass diagnostic. Both raw outcomes and `Match=False` remain in the CSV alongside `ActiveIssuePass=True`.

Each run includes 11,053 discovered cases plus one explicit mapper benchmark marked skipped. The six shared failures belong to `SelectQueryOptimizationTests`. The suite includes provider-independent tests. Matching outcomes do not establish full SQL or SDF compatibility. The [earlier comparison](docs/linq2db-6aee398.csv) recorded 467 differences.

For a local comparison, use PowerShell 7 on Windows with Git, the .NET 11 SDK, an x64 .NET 10 host and the Microsoft 4.0.8876.1 provider with its native dependencies.

```powershell
./tests/CompareLinqToDB.ps1 -Provider C:\SqlCe\System.Data.SqlServerCe.dll -Suite Regression
```

After the full run, a separate `-Suite BulkCopy` comparison matched all 138 outcomes including database creation. Both providers passed 130 cases and skipped the same eight. The changes cover `ALTER TABLE ... ALTER COLUMN ... IDENTITY(seed, increment)` and the SQL CE parse error for `INSERT ... DEFAULT VALUES`. Rolling back the alteration restores the previous sequence, including any values consumed before the alteration.

The `-Suite Joins` comparison covers database creation, joins, right joins, concatenation and unions. Before adding FULL OUTER JOIN, all 658 outcomes matched the Microsoft baseline with 653 passes and five skips. The broader `-Suite Queries` selection includes those cases plus select queries, filters, predicates and updates from query sources. At `9f5a17b`, 1,199 passed and nine were skipped, matching the saved Microsoft results across all 1,208 cases. This closes 206 differences from the full run in those fixtures. The counts include tests that expect a SQL CE error, such as a scalar subquery in an update assignment. These targeted runs share setup cases and do not replace the full run.

Use `-Suite Focused` for the 84 provider-specific cases or omit `-Suite` for all 11,053 cases selected by the upstream CI filter. The 335-case regression suite includes the focused cases plus queries covering expressions, operators, parameters, aggregates and in-memory sources. Use `-DotNetHost` to select an x64 dotnet executable. The script checks out a pinned revision in a new temporary directory, changes the assembly loader to select and verify the provider, and uses separate database copies. It leaves local logs, TRX files and a comparison CSV there. To compare existing runs, pass `-MicrosoftTrx` and `-ManagedTrx`. The comparison groups repeated names by class, method and displayed case, then compares all outcomes within each group. Missing cases and different outcomes fail the comparison. Two failures with the same status still require reviewing their diagnostics.

In an explicit transaction, UPDLOCK, HOLDLOCK and XLOCK can protect a single primary key. Broader predicates, TABLOCK and PAGLOCK can lock the entire table. ROWLOCK does not prevent escalation. NOLOCK reads the current snapshot and does not expose uncommitted changes from other connections.
