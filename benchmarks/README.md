# Local provider comparison

Build in Release mode and run the following in PowerShell 7 on Windows. Supply the original CE 4 assembly in a private directory containing its x86 dependencies. The script copies that directory into a temporary workspace. It needs the .NET Framework compiler, 32-bit Windows PowerShell and a .NET 10 host.

```powershell
dotnet build -c Release
./benchmarks/Compare.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll -Hosts @("dotnet")
```

The same optimized AnyCPU executable runs against the original provider on .NET Framework x86 and the managed provider on each supplied .NET host. Each run starts with a fresh copy of the same native database containing 5,000 indexed integer keys and 64-character strings. The first run warms up the runtime. Output shows the median, minimum and maximum elapsed milliseconds for three further runs. Each timing covers all operations in the indicated group. File copying and the final reopen checks are outside the timed regions.

The scan consumes both columns. The parameterized SQL query reuses its command, and the table-direct lookup reuses a reader. Transactional inserts, updates and deletes include immediate commit. The default insert loop has no explicit transaction and uses each provider's default durability policy. The final managed-only measurement enables deferred inserts on an isolated copy and includes disposal. Every run checks lookup results and verifies row counts, updates and deletions after reopening.

InsertDefaultAndClose and InsertIntervalAndClose start from separate fresh copies of the same 5,000-row file. Each times 20 autocommit inserts and the final close, then reopens the file and checks the row count. The latter sets Flush Interval explicitly to 10 seconds. The former omits the option. The execution order alternates between samples. The managed-only InsertSyncAndClose workload enables SynchronousWrites on a third copy. All three timings include the last disk publication.

## Complex SQL queries

Run the [shared query client](Providers/QueryProbe.cs) with a 32-bit CE 4 installation and the .NET 10 x86 runtime available. The command produces the [homepage query data](../docs/queries-x86.json).

```powershell
./benchmarks/CompareProviders.ps1 -Provider C:/path/to/System.Data.SqlServerCe.dll -Queries |
    Set-Content -Encoding utf8 ./docs/queries-x86.json
```

The client creates two databases outside the timed region. Microsoft SQL CE 4 creates the SDF used by all CE clients. Microsoft.Data.Sqlite creates the database used by both SQLite clients. Each contains 100,000 rows with Id and V from 0 to 99,999, D set to NULL below 50,000 and Id otherwise, and Bucket equal to Id modulo 10. The indexes are V and (D DESC, Id). Id has no independent index.

Five predicates cover IN, correlated EXISTS with a filter, NOT EXISTS across the NULL boundary and a hit and a miss on a composite index. Each runs twice per sample, once projecting Id and two strings and once returning COUNT(*). Items has the same two text columns as Labels. The client materializes each matching row into a C# object and retains the array until it verifies every ID and both strings after timing. The miss must produce an empty array. COUNT(*) produces a single C# integer and may use a different execution plan. The grouped HAVING query materializes four objects and verifies all four numeric fields of each after timing.

Three queries scan a separate unindexed Labels table. Each allocates an array and 100,000 C# objects of the same class. The baseline reads only Id with GetInt32. The two text queries also call GetString for a unique 10-character ASCII label or a 64-character multilingual label. The client keeps all objects and checks every ID and string after timing. These comparisons include scanning, decoding and object creation. Text length and character set vary together, so the timings cannot isolate the cost of crossing a native boundary.

The ordered query filters the same unindexed table to IDs 25,000 through 74,999 and sorts by descending ID. The timer includes array allocation and creation of 50,000 C# objects with an integer and two strings each. The client calls GetString twice per row. After timing, it verifies the complete array in order, including both strings. The seed inserts IDs in ascending order. The managed provider checks the observed order and can reverse a strictly increasing sequence. These measurements do not represent sorting randomly ordered keys.

All fifteen workloads include command creation, execution, reading and disposal on an open connection. Each round runs a new process per provider with two warm-ups and three timed executions per query. Three rounds rotate the starting provider. The site shows the median of all nine samples in milliseconds or microseconds. The JSON includes the exact SQL, expected result count and all durations in milliseconds.

The published run used managed revision `fb09c5d`, CE 4.0.8876.1, Microsoft.Data.Sqlite 10.0.16 and System.Data.SQLite 2.0.5 on Windows ARM64 with x86 emulation. CE 4 used .NET Framework and the other clients used .NET 10.0.15. System load varied. The safe write switch affects publication, so small differences across the three managed modes on reads should be interpreted cautiously.

## Bulk insert comparison

Pass `-Bulk` to run a separate comparison of 2,000 result-set inserts per fresh database copy.

```powershell
./benchmarks/Compare.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll -Hosts @("dotnet") -Bulk
```

Each timer starts after opening and includes cursor disposal and closing the last connection. Default uses individual inserts. Transaction uses one explicit transaction with immediate commit. Their order alternates between runs. OptIn runs last on the managed provider and enables BatchResultSetInserts for the cursor without an explicit transaction. This changes when other readers can observe inserts and when errors surface. Use it only on isolated working copies. After each timed run the client reopens the file and checks every inserted key and string in order.

This is a local diagnostic. Runtime, architecture, emulation, caching, storage and default durability all affect results. It does not establish a hardware-independent performance ratio.

## Transaction memory and point commits

Compare `1efcb9e` with `9eb77f5` using the benchmark client from the latter revision. The measurements use .NET 10.0.15 x86 on Windows ARM64. Each command runs in a separate process.

```powershell
dotnet build benchmarks/Providers -c Release -r win-x86
$exe = './benchmarks/Providers/bin/Release/net10.0/win-x86/Providers.exe'
foreach ($mode in '--retained', '--allocations', '--memory', '--commits') {
    & $exe Managed 1000000 $env:TEMP $mode
}
```

[One million inserts](transaction-memory-x86.csv) used sequential primary keys in one transaction. Each median covers three fresh files after a 5,000-row warm-up. The newer build ran first. CSV rows pair observations by run number across separate processes.

| Measurement | Before | After |
| --- | ---: | ---: |
| Estimated live managed growth before commit | 51.60 MiB | 36.29 MiB |
| Calling thread allocated through close | 768.59 MiB | 744.09 MiB |
| Highest private process memory observed | 167.18 MiB | 124.09 MiB |
| Highest working set observed | 242.36 MiB | 199.18 MiB |
| Insert including commit and close | 2,527.91 ms | 2,260.20 ms |

The retained mode uses the difference between two `GC.GetTotalMemory(true)` estimates, after beginning the transaction and after disposing the insert command before commit. This includes other live managed objects in the process. The allocation mode reports elapsed time and cumulative calling-thread allocations without forcing collection. The [memory probe](#memory-comparison) samples process peaks separately. The [storage notes](../docs/storage.md#large-writes-and-unchanged-payloads) describe the block layout and ordered index conditions.


Each point comparison uses four series of nine measured copies per build. The update runs immediately after open and the delete follows it. Both include immediate commit. A is the earlier build and B the newer build.

| Seed | Operation | Before (KiB allocated) | After (KiB allocated) | Before (ms) | After (ms) |
| --- | --- | ---: | ---: | ---: | ---: |
| [Generated per series](directory-commits-x86.csv) | Update | 1,016.71 | 72.77 | 49.45 | 56.20 |
| Generated per series | Delete | 1,181.52 | 237.61 | 49.90 | 55.77 |
| [Identical seed](identical-commits-x86.csv) | Update | 1,017.35 | 73.40 | 59.65 | 58.51 |
| Identical seed | Delete | 1,182.19 | 238.27 | 57.81 | 57.10 |

The first experiment ran A B B A B A A B. The second ran B A A B A B B A using the same client location and copies of a single SDF. Each series starts a new process. Calling-thread allocations fell consistently. Timings increased in the first experiment and differed by less than 2% in the second. There is no consistent improvement in immediate commit latency. The default writer still stages, flushes and checks a full file.

Create the synthetic seed once. Use the same input for each tested assembly. The diagnostic only changes disposable copies.

```powershell
$seed = Join-Path $env:TEMP ("entries-" + [guid]::NewGuid() + ".sdf")
& $exe Managed 1000000 $seed --create-commit-seed
& $exe Managed 1000000 $env:TEMP --commits-from $seed
```

## Immediate commit costs

Run the managed diagnostic with .NET 10. The final directory argument selects a scratch directory for the seed and its copies. For all four providers, use the [Windows comparison setup](#four-provider-sql-comparison) and the PowerShell command below.

```powershell
./benchmarks/CompareProviders.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll -Commits -Sizes 1000000 |
    Set-Content -Encoding ascii commits-x86.csv
```

```sh
dotnet run -c Release --project benchmarks/Providers -- Managed 1000000 ./benchmarks/Providers/bin/scratch --commits
```

One warm-up and nine measured iterations each start from a fresh copy of the same indexed database. Each iteration measures opening, updating one row and deleting another on the same connection. The CSV reports elapsed milliseconds and bytes allocated on the calling thread. Both writes include the transaction through immediate commit and disposal. Delete includes refreshing the connection after the update. Copying, closing and verifying both changes and the row count after reopen are outside the timed regions.

### One point write through final close

The [point-close results](point-close-x86.csv) use the same prepared 1,000,000-row SDF for every series. The timer includes command creation, one write, command disposal, transaction commit and disposal when explicit, and the last connection close. Each operation gets a separate flushed copy. Opening and verification are outside the timer. The client checks the affected row and total count after reopening.

The current `--point-close-from` probe also runs `DeleteImmediateCloseLast` on a separate fresh copy. It deletes the final key (`rows - 1`) to exercise the full heap directory walk. Compare it with `DeleteImmediateClose` at key 7. Both include an immediate commit and final close. The probe rotates the five operations, discards one warm-up per operation and verifies the row count and key after reopening.

| Provider and series | Update auto | Delete auto | Update immediate | Delete immediate |
| --- | ---: | ---: | ---: | ---: |
| Managed exclusive, before (A) | 56.96 | 60.88 | 6.01 | 6.71 |
| Managed exclusive, after (B) | 5.93 | 6.41 | 6.70 | 6.57 |
| Microsoft CE 4 (M) | 11.27 | 12.06 | 6.54 | 6.78 |

Times are median milliseconds on Windows ARM64. Both managed builds used .NET 10.0.15 x86 with `--shadow`. A used the provider at `9902eae`. B also allows one deferred generation to use the page writer. Microsoft CE 4.0.8876.1 ran under .NET Framework x86 with its normal file mode. The series order was M A B B A, with one warm-up and nine timed iterations per series. The workload order rotates. These results apply to the exclusive option and this machine. Immediate updates were slightly slower in B. The default managed mode still stages a full replacement.

To reproduce, create a seed with `--create-commit-seed` as above. On a working copy, use CE 4 to select Payload at Id 7, update it to its original value 'Item000007', count all rows and select the value again. Close the connection. First use of an unprepared seed can dominate CE 4 timings. Pass the resulting path as `$prepared` to each client.

```powershell
& $managed Managed 1000000 $env:TEMP --point-close-from $prepared --shadow
& $native CE4 1000000 $env:TEMP --point-close-from $prepared
```

### Ten keyed changes in one transaction

The [raw measurements](batch-close-x86.csv) compare the managed provider at `e4891fe` (A) and `600bdcf` (B) using the same benchmark client. Each sample updates or deletes ten rows at IDs 1, 100001, …, 900001 in a million-row database. Timing includes ten commands, one immediate transaction and the last close. Copying, flushing the initial copy, opening and verifying every affected key and the row count after reopening are outside the timer.

| File and mode | Update ms A → B | Delete ms A → B | Update MB A → B | Delete MB A → B |
| --- | ---: | ---: | ---: | ---: |
| Fresh seed, exclusive shadow | 371.23 → 79.41 | 514.99 → 153.03 | 400.19 → 3.89 | 535.78 → 136.90 |
| Extra 256 KiB, exclusive shadow | 272.37 → 10.70 | 325.58 → 97.23 | 400.45 → 1.17 | 536.04 → 133.38 |
| Extra 256 KiB, default | 265.85 → 75.11 | 339.91 → 178.10 | 400.44 → 1.18 | 536.04 → 133.40 |

Medians of 18 samples per cell on Windows ARM64, .NET 10.0.15 x86. Each configuration ran twice in A B B A order with one warm-up and nine timed iterations per series. MB measures managed allocation on the calling thread in decimal megabytes. Timings varied between series. Compare builds within a row. The exclusive option still stages a replacement when relocation needs more space. Deletes also walk preceding heap pages to maintain bookmark positions.

Use a new seed path and a separate disposable copy for the extra space.

```powershell
& $managed Managed 1000000 $seed --create-commit-seed
& $managed Managed 1000000 $env:TEMP --batch-close-from $seed --shadow
Copy-Item $seed $extra
$file = [IO.File]::OpenWrite($extra)
try { $file.SetLength($file.Length + 256KB); $file.Flush($true) } finally { $file.Dispose() }
& $managed Managed 1000000 $env:TEMP --batch-close-from $extra --shadow
& $managed Managed 1000000 $env:TEMP --batch-close-from $extra
```

### Indexed deletes and bookmark positions

The [bookmark measurements](bookmarks-x86.csv) compare `0b810af` (A) with `2be7091` (B) on the same million-row seed with 256 KiB of extra space. The provider needs the physical row ordinal to keep updatable cursors on the correct record. B sums counts from immutable page views and reads slots on edited pages and the target page. This still walks the directory up to the target.

| Operation | A ms | B ms | A allocated MB | B allocated MB |
| --- | ---: | ---: | ---: | ---: |
| Open | 36.96 | 36.23 | 9.94 | 9.94 |
| Update ID 7, immediate commit | 18.19 | 19.10 | 0.068 | 0.068 |
| Delete ID 8, immediate commit | 2.62 | 2.90 | 0.231 | 0.231 |
| Ten distributed updates, commit and close | 10.14 | 11.19 | 1.17 | 1.17 |
| Ten distributed deletes, commit and close | 88.14 | 13.27 | 133.38 | 2.42 |

The benchmark ran on Windows ARM64 using .NET 10.0.15 x86 and exclusive shadow commits. Results are medians of 18 samples per cell with one warm-up per series in A B B A order. MB counts managed allocations on the calling thread. Only the distributed deletes showed a large improvement. The single-row tests run in sequence after opening a fresh copy. The distributed tests flush the copy before timing and include final close, so their times are not directly comparable with the single-row tests.

```powershell
& $managed Managed 1000000 $env:TEMP --commits-from $extra --shadow
& $managed Managed 1000000 $env:TEMP --batch-close-from $extra --shadow
```

### Opening and committing on a fresh copy

The [one-million-row comparison](commits-1000000-x86.csv) used `c35b515` on Windows ARM64 with all four clients running as x86 processes. Each provider creates its own seed. After a warm-up, each of nine iterations starts with a file copy. The OS cache remains active. Values are median milliseconds.

| Provider | Open | First update + commit | Following delete + commit |
| --- | ---: | ---: | ---: |
| SQL CE Managed | 30.12 | 57.16 | 55.04 |
| Microsoft SQL CE 4 | 30.08 | 558.30 | 1.65 |
| Microsoft.Data.Sqlite | 1.28 | 7.66 | 1.84 |
| System.Data.SQLite | 0.84 | 7.76 | 1.71 |
| [Managed exclusive shadow](commits-shadow-x86.csv) | 30.81 | 14.66 | 2.65 |

The update is the first SQL operation. In the main chart it follows a scan and several queries. Microsoft CE took 547 to 635 ms for this first update on copies. The experiment does not isolate the cause. The last row uses a separate invocation with `--commits --shadow` and has [different recovery risks](../docs/storage.md#exclusive-shadow-commits).

### Effect of concurrent checks

[Four series per provider build](parallel-checks-x86.csv) used the same managed diagnostic executable with the earlier and later provider assemblies in separate processes. Series ran in B A A B A B B A order. Each series has a new seed, one warm-up and nine measured copies with one million rows. All 36 samples per build and operation are included, including the 1,059 ms update outlier. Values are median milliseconds on Windows ARM64 under x86 emulation.

| Build | Open | Update + commit | Delete + commit |
| --- | ---: | ---: | ---: |
| A · `49a46fb` | 34.96 | 48.76 | 48.78 |
| B · `d4330ee` | 28.73 | 43.82 | 42.45 |

The unencrypted loader checks mapped chunks in parallel. Staged and original file checks overlap on Windows. These measurements predate page-level publication in the default connection mode. CPU load, scheduling and storage delays vary between runs. The caller allocation column excludes worker threads.

## Storage design comparisons

[SQLite's page cache](https://www.sqlite.org/arch.html) separates index operations from page access and transaction handling. For SDF, useful measurements include how many pages an insert changes, how many unchanged pages it revisits and how often the provider has to repack a table. Compare narrow inserts that fit in a page with wide inserts that require a new page. Check peer visibility and reopen the database in both cases.

[SQLite WAL](https://www.sqlite.org/wal.html) can append changes sequentially and checkpoint them later. A native CE reader must be able to open the published SDF on its own. The managed provider therefore keeps deferred page changes in memory and publishes a complete SDF at flush. Include the last close in throughput measurements to capture that cost. Changing the on-disk write strategy requires independent interruption and recovery tests.

## Homepage measurements

Run these commands sequentially in PowerShell 7 with the x86 Microsoft provider. Use a fresh output directory. The supplementary probes use the x86 build from CompareProviders and the ARM64 dotnet host for the additional CE workloads.

```powershell
$p = 'C:/path/to/x86/System.Data.SqlServerCe.dll'
$d = New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid()))
./benchmarks/CompareProviders.ps1 -Provider $p | Set-Content "$d/providers-x86.csv" -Encoding ascii
./benchmarks/CompareProviders.ps1 -Provider $p -Memory | Set-Content "$d/memory-x86.csv" -Encoding ascii
./benchmarks/CompareProviders.ps1 -Provider $p -Sizes 1000000 -Commits | Set-Content "$d/commits.csv" -Encoding ascii
./benchmarks/CompareSupplementary.ps1 -Provider $p -OutputDirectory $d
```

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
- Open measures reopening after commit. Scan and Range allocate an array and one C# object per row inside the measured operation. Each object contains the ID from GetInt32 and the payload from GetString. Range returns 1,000 rows starting at the midpoint. Lookup reuses a prepared command for 100 deterministic primary keys and stores the returned strings in a new array. All providers keep these arrays through reader and command disposal and the end of sampling. The client then verifies every string and checks for missing or duplicate rows outside the measurement. MAX and COUNT each return one checked scalar.
- Update changes key 7 and delete removes key 8 in separate committed transactions. A final untimed reopen verifies both changes and the remaining row count.
- Database layout, transaction implementations, runtime, emulation, caching and storage all affect timings. Results describe this workload and do not predict performance on other machines.

### Repeated range reads

Run `./benchmarks/CompareProviders.ps1 -Provider $p -Ranges | Set-Content ranges-x86.csv -Encoding ascii` for the homepage comparison. The script rotates the six configurations across three rounds. Each round uses a new process per configuration, the same million-row SDF for all CE clients and one separately seeded file per SQLite provider. The tables report the median of 303 samples per cell. Allocations cover the calling thread, including the result objects.

Use the same seed to compare provider builds. Each process opens one connection and runs 15 warm-ups and 101 measured queries per range width. The starting key advances by 100 for each query around the midpoint of the table. Each sample includes the C# object array and strings, with verification after timing. Take the median per workload. These warm reads differ from the homepage's single range query after a full scan.

```powershell
dotnet build benchmarks/Providers -c Release -r win-x86
$exe = './benchmarks/Providers/bin/Release/net10.0/win-x86/Providers.exe'
$seed = Join-Path $env:TEMP "$([guid]::NewGuid()).sdf"
& $exe Managed 1000000 $seed --create-commit-seed
& $exe Managed 1000000 $seed --ranges-from | Set-Content ranges.csv
```

For SQLite, create a separate seed with the corresponding provider and a fresh file name. For CE 4, use the .NET Framework executable and the same SDF. All providers run the same range loop.

### Snapshot cache comparison

To measure the effect of `Max Buffer Size` on the same managed workload, run these commands in PowerShell 7. The final argument is in KiB. Each invocation writes 27 CSV rows without a header.

```powershell
dotnet build benchmarks/Providers -c Release -r win-x86
foreach ($size in 65536, 4096) {
    ./benchmarks/Providers/bin/Release/net10.0/win-x86/Providers.exe Managed 1000000 $env:TEMP --buffer-kib $size |
        Set-Content -Encoding utf8 "managed-$size.csv"
}
```

These [separate measurements](../docs/cache-x86.csv) used provider revision `2b0b0de` on Windows ARM64 under x86 emulation. The 64 MiB run came first. Each column gives the median of three runs.

| One million rows | 4 MiB (default) | 64 MiB |
| --- | ---: | ---: |
| Insert and close | 3,034.76 ms | 1,859.88 ms |
| Open | 54.50 ms | 103.82 ms |
| Scan | 225.09 ms | 307.53 ms |
| 100 primary key queries | 12.00 ms | 6.58 ms |
| Update and commit | 5.57 ms | 7.29 ms |
| Delete and commit | 2.70 ms | 2.63 ms |

The snapshot can also use private paging space. Neither buffer setting changes the SDF format or skips commit checks.

### Managed write modes

The homepage groups three managed runs. Each uses a separate process, the same workload and the same SDF format. Compare the medians across the three runs per size. Memory is measured separately.

| Mode | Connection and publication | Timing | Memory |
| --- | --- | --- | --- |
| Default | Read Write, eligible page commits | [CSV](../docs/providers-x86.csv) | [CSV](../docs/memory-x86.csv) |
| Exclusive | Exclusive, eligible page commits | [CSV](../docs/shadow-x86.csv) | [CSV](../docs/shadow-memory-x86.csv) |
| Safe | Read Write, [full file replacement](../docs/storage.md#safe-file-replacement) | [CSV](../docs/safe-x86.csv) | [CSV](../docs/safe-memory-x86.csv) |

Run the following commands separately. Append `--memory` to measure memory. The update and delete timers include immediate commit. The separate point, batch and append probes also include final close.

The large open probe uses the same two-million-row SDF for all three managed modes. It measures the first connection after the last close, then a second connection while the first remains open where sharing is allowed. Each series has one warm-up and 20 measured runs with warm OS caches. Each connection checks the final indexed value outside the timer. Use `--create-commit-seed` with 2000000 rows and `--opens-from` with the same row count to reproduce it.

Each append probe runs one warm-up and nine measured copies per managed mode. Each starts with one million rows and 256 KiB of extra space. The timer covers command creation, 16 parameterized inserts with sequential keys and closing the last connection. The transaction series also includes beginning one transaction and committing it immediately after the final insert. Reopening, checking all 16 keys and payloads and checking the final count are outside the timer. To repeat a single series, use `--append-close-from` (autocommit) or `--append-tx-close-from` (one transaction) with the same seed as `--batch-close-from`.

```powershell
dotnet build benchmarks/Providers -c Release -r win-x86
$exe = './benchmarks/Providers/bin/Release/net10.0/win-x86/Providers.exe'
& $exe Managed 1000000 $env:TEMP
& $exe Managed 1000000 $env:TEMP --shadow
& $exe Managed 1000000 $env:TEMP --safe
```

### Publication with a spilled snapshot

The [before and after measurements](publication-x86.csv) repeat the 4096 KiB command above at `7ee6a24` and with batched [publication reads](../docs/storage.md#snapshot-cache). Both used the same Windows ARM64 host, x86 .NET 10.0.15 and one million rows. The median for a single update including commit fell from 659 to 243 ms. A single delete including commit fell from 812 to 369 ms. Each median covers three timed runs after warm-up. The four-provider charts identify their measured revision in the test setup.

The cost still depends on the entire file size. Processing several checksums concurrently trades CPU capacity for lower elapsed time. Results may differ on single-core or heavily loaded systems.

## Memory comparison

Use the same prerequisites and inputs as the [SQL comparison](#four-provider-sql-comparison). Run memory sampling separately to avoid polluting the timings.

```powershell
./benchmarks/CompareProviders.ps1 -Provider C:/path/to/x86/System.Data.SqlServerCe.dll -Memory |
    Set-Content -Encoding ascii memory-x86.csv
```

[All 432 observations](../docs/memory-x86.csv) at `11d2925` use bytes. The table shows medians in MiB for one million inserts including commit and close on Windows ARM64 under x86 emulation. Each provider and size has its own process. All four engines are embedded. The process includes the database, client, runtime and sampler. Each iteration starts with a fresh file, but caches and heap space can survive earlier operations.

| Provider | Calling thread allocated | Private peak observed | Working set peak observed | SQLite allocator peak |
| --- | ---: | ---: | ---: | ---: |
| SQL CE Managed | 162.34 | 123.27 | 197.26 | — |
| Microsoft SQL CE 4 | 156.40 | 83.70 | 107.79 | — |
| Microsoft.Data.Sqlite | 274.66 | 80.20 | 110.54 | 2.06 |
| System.Data.SQLite | 179.29 | 81.91 | 115.93 | 2.06 |

- `CallerAllocated` counts cumulative [.NET allocations on the calling thread](https://learn.microsoft.com/en-us/dotnet/api/system.gc.getallocatedbytesforcurrentthread), including temporary objects and client work such as value generation.
- `RuntimeAllocatedEstimate` covers more threads. Modern .NET uses `GC.GetTotalAllocatedBytes(true)`. The Framework build uses [AppDomain monitoring](https://learn.microsoft.com/en-us/dotnet/api/system.appdomain.monitoringtotalallocatedmemorysize), which can report zero over short intervals. The chart uses the consistent calling-thread counter.
- `Private` covers committed private memory. `Working` includes shared pages resident in RAM. Each has Start, Peak and End values. The probe samples at both boundaries and requests a 1 ms sleep between background samples. Scheduling can make intervals longer. Check `Samples` for the actual count. Short operations may have only boundary observations and peaks can be missed.
- `DefaultHeapStart` and `DefaultHeapEnd` are outstanding allocations on the default Windows heap from [HeapSummary](https://learn.microsoft.com/en-us/windows/win32/api/heapapi/nf-heapapi-heapsummary) when available. They exclude separate heaps and direct virtual allocations.
- `SqliteHeapPeak` is the [SQLite allocator high-water mark](https://www.sqlite.org/c3ref/memory_highwater.html) reset just before each operation. It includes outstanding bytes at entry. Empty cells indicate unavailable counters.

Subtracting cumulative allocations from a peak cannot establish native allocation traffic. Measuring cumulative native allocations across heaps requires separate allocator tracing with verified coverage.

## Managed allocation comparison

To profile the managed workload on Windows ARM64 without process sampling, run this at each revision.

```powershell
dotnet build benchmarks/Providers -c Release -r win-arm64
./benchmarks/Providers/bin/Release/net10.0/win-arm64/Providers.exe Managed 1000000 $env:TEMP --allocations
```

[Three runs per revision](allocations-arm64.csv) on .NET 10.0.15 ARM64 after warm-up gave these medians for one million inserts. The two builds ran sequentially. Compare times cautiously and keep these figures separate from x86 results.

| Revision | Calling thread allocated (bytes) | Time (ms) |
| --- | ---: | ---: |
| `0bc59a0` | 5,645,696,072 | 2,056.28 |
| `4d41dc0` | 1,644,995,112 | 1,382.23 |

Removing empty result tables, using spans for parameter names and short records, and packing binary keys directly reduced cumulative calling-thread allocations by 70.9%.

## Integer batch comparison

[Paired workloads](batch-keys-x86.csv) on Windows ARM64 under x86 emulation, .NET 10.0.15. Each build ran the same one-million-row client after a 5,000-row warm-up. These medians cover one transaction with sequential integer keys and close.

| Revision | Time (ms) | Caller allocated (MiB) | Observed private peak (MiB) | Observed working set peak (MiB) |
| --- | ---: | ---: | ---: | ---: |
| `c861560` | 3,342.78 | 878.38 | 207.88 | 283.06 |
| `a0da18d` | 2,601.53 | 768.59 | 170.90 | 244.11 |

To reproduce, build each revision in Release for win-x86 and run the following at the repository root.

```powershell
dotnet build benchmarks/Providers -c Release -r win-x86
$exe = './benchmarks/Providers/bin/Release/net10.0/win-x86/Providers.exe'
& $exe Managed 1000000 $env:TEMP --memory
& $exe Managed 1000000 $env:TEMP --allocations
```

The CSV joins the elapsed time from the allocation run with the three memory columns from the separate memory run by workload and run number. Each mode ran three iterations. The optimized build ran first. Timing and sampled process peaks can vary with GC scheduling. Compare these results within this experiment. The four-provider charts retain their original common baseline.

### Applying RavenDB performance ideas

- [GC-friendly data structures](https://ayende.com/blog/204260-a/high-performance-data-structures-design-optimizing-for-the-gc). A batch with one unique non-null int or bigint index now tracks the initial contiguous run with two bounds. After the first gap, additional keys go into a set of integers. This reduces object references without changing SDF key encoding. Composite and nullable keys retain the general comparison path. The measured gain applies to sequential inserts. Random keys still require storage proportional to row count.
- [Clearing a set](https://ayende.com/blog/202469-c/optimizing-the-cost-of-clearing-a-set). The index builder and batch now reuse projection arrays, overwriting every requested slot before reading it. There is no need to clear unused slots. A bitmap indexed by arbitrary signed 64-bit keys would need a separate mapping. The small pending dictionary tracks constraints per row, so a versioned bitmap there would add complexity for little expected benefit.
- [Making costs visible](https://ayende.com/blog/202467-c/making-the-costs-visible-then-fixing-them). The end-to-end results show an insert gain. Single-row deletes remained around 56 ms. Measure publication, validation and flushing separately before changing the commit path. The default immediate commit still verifies and replaces the file.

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
