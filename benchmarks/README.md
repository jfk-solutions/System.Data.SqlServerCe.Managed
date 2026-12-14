# Local provider comparison

Build in Release mode and run the following in PowerShell 7 on Windows. Supply the original CE 4 assembly in a private directory containing its x86 dependencies. The script copies that directory into a temporary workspace. It needs the .NET Framework compiler, 32-bit Windows PowerShell and a .NET 10 host.

```powershell
dotnet build -c Release
./benchmarks/Compare.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll -Hosts @("dotnet")
```

The same optimized AnyCPU executable runs against the original provider on .NET Framework x86 and the managed provider on each supplied .NET host. Each run starts with a fresh copy of the same native database containing 5,000 indexed integer keys and 64-character strings. The first run warms up the runtime. Output shows the median, minimum and maximum elapsed milliseconds for three further runs. Each timing covers all operations in the indicated group. File copying and the final reopen checks are outside the timed regions.

The scan consumes both columns. The parameterized SQL query reuses its command, and the table-direct lookup reuses a reader. Transactional inserts, updates and deletes include immediate commit. The default insert loop has no explicit transaction and uses each provider's default durability policy. The final managed-only measurement enables deferred inserts on an isolated copy and includes disposal. Every run checks lookup results and verifies row counts, updates and deletions after reopening.

InsertDefaultAndClose and InsertIntervalAndClose start from separate fresh copies of the same 5,000-row file. Each times 20 autocommit inserts and the final close, then reopens the file and checks the row count. The latter sets Flush Interval explicitly to 10 seconds. The former omits the option. The execution order alternates between samples. The managed-only InsertSyncAndClose workload enables SynchronousWrites on a third copy. All three timings include the last disk publication.

## Bulk insert comparison

Pass `-Bulk` to run a separate comparison of 2,000 result-set inserts per fresh database copy.

```powershell
./benchmarks/Compare.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll -Hosts @("dotnet") -Bulk
```

Each timer starts after opening and includes cursor disposal and closing the last connection. Default uses individual inserts. Transaction uses one explicit transaction with immediate commit. Their order alternates between runs. OptIn runs last on the managed provider and enables BatchResultSetInserts for the cursor without an explicit transaction. This changes when other readers can observe inserts and when errors surface. Use it only on isolated working copies. After each timed run the client reopens the file and checks every inserted key and string in order.

This is a local diagnostic. Runtime, architecture, emulation, caching, storage and default durability all affect results. It does not establish a hardware-independent performance ratio.

## Immediate commit costs

Run this managed-only diagnostic with .NET 10. The final directory argument selects a scratch directory for the seed and its copies.

```sh
dotnet run -c Release --project benchmarks/Providers -- Managed 1000000 ./benchmarks/Providers/bin/scratch --commits
```

One warm-up and nine measured iterations each start from a fresh copy of the same indexed database. Each iteration updates one row and then deletes another on the same connection. The CSV reports elapsed milliseconds and bytes allocated on the calling thread from transaction start through immediate commit and disposal. The second measurement includes refreshing the connection after the first commit. Copying, opening, closing and verifying both changes and the row count after reopen are outside the timed regions.

## Storage design comparisons

[SQLite's page cache](https://www.sqlite.org/arch.html) separates index operations from page access and transaction handling. For SDF, useful measurements include how many pages an insert changes, how many unchanged pages it revisits and how often the provider has to repack a table. Compare narrow inserts that fit in a page with wide inserts that require a new page. Check peer visibility and reopen the database in both cases.

[SQLite WAL](https://www.sqlite.org/wal.html) can append changes sequentially and checkpoint them later. A native CE reader must be able to open the published SDF on its own. The managed provider therefore keeps deferred page changes in memory and publishes a complete SDF at flush. Include the last close in throughput measurements to capture that cost. Changing the on-disk write strategy requires independent interruption and recovery tests.

## Four-provider SQL comparison

On Windows with PowerShell 7, the .NET 10 SDK, the .NET 10 x86 runtime, .NET Framework 4.8 and the CE 4 x86 runtime, run the following from the repository root. Supply the original assembly in a private folder with its native dependencies.

```powershell
./benchmarks/CompareProviders.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll |
    Set-Content -Encoding utf8 measurements.csv
```

Pass `-Sizes 5000` for a smoke test. The default sizes are 5,000, 50,000, 100,000 and 1,000,000 rows. The benchmark project is isolated from the library and solution. Its two SQLite packages are benchmark dependencies only.

The same C# source runs in separate x86 processes. The original SQL CE 4 provider uses .NET Framework. The managed provider and both SQLite providers use .NET 10. The full run uses 16 processes. Each warms up on 5,000 rows and then runs three measured iterations on new local files. The CSV includes all measured runs. Compare medians within each workload. OS caches are not cleared.

- Each database has an integer primary key and a non-null nvarchar(16) value. Keys start at zero. Values are Item followed by six digits. SQLite uses its INTEGER PRIMARY KEY rowid alias. SQLite pooling is off. Writes use the DELETE journal with FULL synchronization for the insert. CE transactions use immediate commit.
- Insert uses one reused, parameterized SQL command and a single transaction. Timing includes command preparation, generating values, checking affected counts, committing and closing. Database creation and DDL are outside the timer. This is a different workload from the CE result-set benchmark.
- Open measures reopening after commit. Scan reads both columns, checks every string and verifies every key occurs exactly once. Range checks 1,000 rows starting at the midpoint. Lookup reuses a prepared command for 100 deterministic primary keys. MAX and COUNT each run once. Each read includes result verification.
- Update changes key 7 and delete removes key 8 in separate committed transactions. A final untimed reopen verifies both changes and the remaining row count.
- Database layout, transaction implementations, runtime, emulation, caching and storage all affect timings. Results describe this workload and do not predict performance on other machines.

### Snapshot cache comparison

To measure the effect of `Max Buffer Size` on the same managed workload, run these commands in PowerShell 7. The final argument is in KiB. Each invocation writes 27 CSV rows without a header.

```powershell
dotnet build benchmarks/Providers -c Release -r win-x86
foreach ($size in 65536, 4096) {
    ./benchmarks/Providers/bin/Release/net10.0/win-x86/Providers.exe Managed 1000000 $env:TEMP --buffer-kib $size |
        Set-Content -Encoding utf8 "managed-$size.csv"
}
```

These [separate measurements](../docs/cache-x86.csv) used provider revision `beed354` on Windows ARM64 under x86 emulation. The 64 MiB run came first. Each column gives the median of three runs.

| One million rows | 4 MiB (default) | 64 MiB |
| --- | ---: | ---: |
| Insert and close | 5,403 ms | 4,188 ms |
| Open | 179 ms | 67 ms |
| Scan | 287 ms | 143 ms |
| 100 primary key queries | 35.3 ms | 7.31 ms |
| Update and commit | 659 ms | 80 ms |
| Delete and commit | 771 ms | 79 ms |

The larger cache can hold the encoded snapshot for this table. With a smaller budget, staging and checking a complete file can reload the same extents from temporary storage several times. The trade-off is additional memory per open database. A larger table can exceed either budget. Neither setting changes the SDF format or skips commit checks.

### Exclusive shadow commit comparison

At `059e922` the [default run](../docs/providers-x86.csv) took 67.78 ms for an update and 61.51 ms for a delete. The [exclusive run](../docs/shadow-x86.csv) took 3.21 ms and 2.17 ms respectively. These are medians of three timed runs on Windows ARM64 under x86 emulation.

Run the same one-million-row workload first with the default publication policy and then with [exclusive shadow commits](../docs/storage.md#exclusive-shadow-commits). The second command sets both the switch and exclusive connection mode. These samples are separate from the four-provider comparison. Both commands include the immediate commit in the update and delete timings and verify values after reopening.

```powershell
dotnet build benchmarks/Providers -c Release -r win-x86
$exe = './benchmarks/Providers/bin/Release/net10.0/win-x86/Providers.exe'
& $exe Managed 1000000 $env:TEMP
& $exe Managed 1000000 $env:TEMP --shadow
```

### Publication with a spilled snapshot

The [before and after measurements](publication-x86.csv) repeat the 4096 KiB command above at `7ee6a24` and with batched [publication reads](../docs/storage.md#snapshot-cache). Both used the same Windows ARM64 host, x86 .NET 10.0.15 and one million rows. The median for a single update including commit fell from 659 to 243 ms. A single delete including commit fell from 812 to 369 ms. Each median covers three timed runs after warm-up. The four-provider charts use the earlier revision shown in their test setup.

The cost still depends on the entire file size. Processing several checksums concurrently trades CPU capacity for lower elapsed time. Results may differ on single-core or heavily loaded systems.

## Four-provider feature checks

Use the same Windows prerequisites and original DLL directory as the SQL comparison. Run the following in PowerShell 7.

```powershell
./benchmarks/CompareProviders.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll -Features |
    Set-Content -Encoding utf8 features.csv
```

[FeatureProbe.cs](Providers/FeatureProbe.cs) exercises the SQL statements behind the [comparison table](https://jfk-solutions.github.io/System.Data.SqlServerCe.Managed/#features). Each provider uses a new local database. A passed probe covers the specific example, including a result check where applicable. A rejected statement records the exception type. Other syntax or third-party extensions may offer similar behavior. The adapter probe constructs the provider’s named DataAdapter. The SQLite backup probes open a second file through each provider’s backup API and read a known value from the copy. SQLite foreign keys are enabled explicitly.

For each provider the script starts a separate writer in its temporary directory. The writer commits row 1, inserts row 2 in a new transaction and checks that both are visible inside it. The parent terminates only this child after receiving its readiness marker. A new process must see exactly row 1. SQL CE uses immediate commit. SQLite uses the DELETE journal and FULL synchronization. This checks abrupt process exit with one small transaction. It does not simulate loss of power, disk failure, deferred writes or every possible interruption during commit.

[BulkCopy](BulkCopy/Program.cs) uses LINQ to DB 6.0.0 on .NET 10 x86 for all four providers. Each process loads one provider. The same 128 values are copied with a batch size of 32 using synchronous and asynchronous calls, explicit identity values and a transaction rollback. The test checks counts and sums before commit or rollback and the final row count afterward. These are correctness checks. The timed charts use prepared statements.

The window probes compare all four output rows, including a tie and a second partition. The checks use the built-in functions and SQL dialect of the installed versions. A rejected statement only describes that particular syntax. The [CSV](../docs/features.csv) includes the provider and outcome of each probe. The result-set loop runs only on SQL CE and the SQLite backup and WAL probes run only on SQLite.

## Transaction comparison

Run the following command using the Windows prerequisites above.

```powershell
./benchmarks/CompareProviders.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll -Transactions |
    Set-Content -Encoding utf8 transactions.csv
```

The [observations](../docs/transactions.csv) record the requested isolation level and the level returned by the transaction, or the exception from BeginTransaction. Default calls DbConnection.BeginTransaction() with no arguments. TypedDefault checks the separate parameterless SqlCeConnection method. Dashes mark operations that were not attempted.

For each accepted DbConnection request, one connection reads the value of an existing primary key in the transaction. A second connection attempts an autocommit update to that key, an insert at a different key and an update to a third key. SQL CE uses a 200 ms lock timeout. SQLite commands use a one-second timeout with pooling disabled and no shared cache or WAL configuration. The first transaction rolls back before the next case. The tests distinguish peer write outcomes for these statements. They do not prove row-level locking or rule out every isolation anomaly.
