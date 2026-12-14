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

## Storage design comparisons

[SQLite's page cache](https://www.sqlite.org/arch.html) separates index operations from page access and transaction handling. For SDF, useful measurements include how many pages an insert changes, how many unchanged pages it revisits and how often the provider has to repack a table. Compare narrow inserts that fit in a page with wide inserts that require a new page. Check peer visibility and reopen the database in both cases.

[SQLite WAL](https://www.sqlite.org/wal.html) can append changes sequentially and checkpoint them later. A native CE reader must be able to open the published SDF on its own. The managed provider therefore keeps deferred page changes in memory and publishes a complete SDF at flush. Include the last close in throughput measurements to capture that cost. Changing the on-disk write strategy requires independent interruption and recovery tests.
