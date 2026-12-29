# Compatibility matrix

## 1.0.0

[Connection option tests](../tests/ConnectionOptionTests.cs) check the lower and upper bounds of all nine integer options, invalid assignments through typed properties and the indexer, engine and connection constructors, Boolean spellings and disposal. Builder validation and storage support are separate. Storage implements [automatic shrink](storage.md#automatic-shrink). The [temporary space tests](../tests/TempFileLimitTests.cs) compare the first connection’s size settings, indexed and unindexed sorts, DISTINCT and GROUP BY. See [query workspace limits](storage.md#temporary-query-space) for differences in allocation and query planning.

The tests compare SDF headers after creation and compact, including explicit LCIDs 127, 3072 and 4096. Accepting a locale ID does not imply full support for its text weights. A zero destination LCID preserves the stored locale during compact. Omitting the option uses the default for new files. The managed default uses the current .NET culture with a fallback to 1033 on invariant and custom cultures. Native CE used the Windows default even when the thread culture changed. Specify an explicit ID for predictable results. The tests also switch case sensitivity in both directions on an existing text primary key and verify the resulting index.

The [case-sensitive database tests](../tests/CaseSensitiveTests.cs) use both providers to create and reopen CE 4 files. They cover enhanced verification, unique indexes, equality, IN, LIKE, CHARINDEX, grouping, ordering, direct seeks, prefix ranges, case-only updates and duplicate detection during compact. The managed tests also exercise a password-protected file.

The [string argument tests](../tests/ScalarTests.cs) distinguish inferred and declared parameter types. With a decimal value of 2.99, `REPLICATE('x', @p)` returns two characters for a declared numeric(38,10) parameter and three for AddWithValue. SUBSTRING rejects the declared numeric position with error 25922. Use integer parameters for portable positions and lengths.

The [wide numeric test](../tests/WideNumericArgumentTests.cs) compares 702 floating-point results bit for bit with [CE 4 reference values](../tests/SqlCe4.numeric-float). For each scale from 0 through 38 it casts six numeric(38,s) values to float and real and adds a floating-point zero. It also checks DATEADD counts at the int boundaries and fractional counts such as -1.9, which CE truncates to -1.

The [mixed numeric suite](../tests/NumericComparison.cs) runs 372 expressions on CE 4 and the managed provider. It compares values, result types, schema precision and scale for successful queries and native error numbers for rejected expressions. Inputs include numeric(38,30), numeric(38,4), integer types, bit, money, real, float and Unicode text. The suite also compares binary casts, datetime ticks and floating-point bit patterns. A numeric cast to varbinary(19) can lose the most significant magnitude byte. This conversion is distinct from SDF row storage.

For mixed bigint expressions the scale reported in the schema can differ from the returned scale. Adding a bigint value of 2 to numeric(38,30) reports scale 18 and returns 30 fractional digits in the tested case. Multiplication rounds at the result scale. Division truncates and can raise 25901 when the scaled numerator overflows.

[Window tests](../tests/WindowTests.cs) cover high-precision rolling SUM and AVG, partition totals, tied order keys, MIN, MAX, LAG, NULL and overflow. Window syntax is a managed extension. The Windows test reads a persisted sliding sum of 0.000000000000000000000000000001 with the native provider.

The [numeric comparison](../tests/AlterColumnTests.cs) writes indexed numeric(38,30) values one unit apart in the last fractional digit. Both providers read each other's files. The tests cover SQL literals, SqlDecimal parameters, filtered and ordered reads, updates to other fields, transaction rollback, cursor updates, inserts and deletes. They compare SUM, AVG, MIN, MAX, the four basic arithmetic operations, ABS, SIGN, CEILING, FLOOR, ROUND, truncation and conversions to text, money and bigint. Assignments that exceed the tested target precision raise 25901.

[Tracked DDL tests](../tests/TrackingTests.cs) exercise a primary key and a ROWGUIDCOL tracking key in both file directions. With primary-key tracking, adding or dropping a primary key fails with CE error 28605. With GUID tracking the primary key can be replaced. Both modes allow changing a user column from int to bigint and replacing its default. The tests verify rollback, preserved insert sequence numbers and the keys decoded from subsequent delete tombstones. Direct changes to internal tracking columns remain restricted in the managed provider.

Autocommit tracking depends on whether the tracking registry existed when the session opened. The connection that first creates the registry leaves autocommit inserts and updates unstamped and records no delete tombstones. A fresh explicit transaction on that connection tracks changes. Reopening also enables tracking for autocommit. The numeric sequence values can differ between providers because internal operations consume different numbers of transactions.

`CREATE TABLE` and `ALTER TABLE … ADD` accept `[CONSTRAINT name] DEFAULT expression FOR column`. Table-level defaults apply to future inserts. Existing rows keep NULL when a nullable column and its table-level default are added in one statement. The [constraint tests](../tests/AlterConstraintTests.cs) compact the file, drop named defaults from the other provider, roll back, then replace a default and verify subsequent inserts. Inline defaults receive generated names. As in CE 4, INFORMATION_SCHEMA.COLUMNS exposes the expression and TABLE_CONSTRAINTS omits default constraints.

The [parameter metadata comparison](../tests/ParameterMetadataTests.cs) checks SByte and unsigned integer DbType values against their CE storage types. For enum inputs, Value retains the enum and binding uses its underlying number. For Decimal, a nonzero Precision or Scale overrides the corresponding inferred value. ResetDbType clears inferred decimal metadata and preserves configured overrides. For a projected decimal parameter, CE rounds the value to its declared scale before arithmetic and reports overflow after rounding as error 26306. A decimal NULL projects as numeric(38,0) while the parameter keeps its configured metadata. The tests run against Microsoft CE 4 and the managed provider.

The same fixture checks declared query parameters on both providers. Fixed-width NChar and Binary projections pad to the declared size, defaulting to 4,000 characters and 8,000 bytes respectively. Money truncates to four decimal places. Prepared projections, indexed equality and range filters, and a scan bind decimal text using the current culture and reject "1" as a Bit parameter with FormatException.

Reusing a command retains the original SQL parameter type and width in the tested projections, even after replacing or clearing parameters. A smaller Size limits the new input before padding. Increasing Size alone does not widen the prepared result. Unsized NChar and Binary inputs can fail on growth beyond the first value's length. Call Prepare(), reassign CommandText (even the same text), or reopen the connection to bind fresh declarations.

### Parameters on numeric and money columns

**Match the parameter type, precision and scale to the key before updating or deleting rows.** Microsoft CE 4.0.8876.1 can select a different row when it uses a numeric index bound. The managed provider matches the [740 tested cases](../tests/ScaledPredicateTests.cs). The tests check repeated reads, ranges, membership and the actual keys changed by UPDATE and DELETE inside rolled-back transactions.

For example, consider `WHERE K = @p` on a numeric(8,2) column containing the values below. Each row uses a fresh command.

| Input | Without an index | Primary key or leading secondary key |
| --- | --- | --- |
| Decimal 1.00 | 1.00 | 1.00 |
| Decimal 1.000 | 1.00 | 10.00 |
| Decimal 1.004 | No match | 10.04 |
| Money 1 | 1.00 | 100.00 |
| Int 1 | 1.00 | 0.01 |
| AddWithValue 1.004m | 1.00 | 1.00 |

For these index bounds, CE interprets the digits of a wider-scale Decimal at the key's scale. Money supplies four fractional digits and Int supplies none. A narrower Decimal expands to the key's scale. The effect also occurs for numeric(14,6). Predicates such as `<>` and `NOT IN` use the ordinary numeric comparison in the tested cases. On a money key, a Decimal value of 1.00001 remains distinct from 1.0000. These rules affect parameter comparisons only. The file format is unchanged.

The comparison includes 124 simple cases, 360 cases with combined conditions and 256 cases with competing equality lookups. The combined conditions exercise 120 combinations through SELECT, UPDATE and DELETE. For the same Decimal value of 1.004 and a numeric(8,2) column K, these examples illustrate when the scale changes.

| Index | Condition | Comparison applied to K |
| --- | --- | --- |
| (K) or (K DESC) | `K = @p OR K = -1` | Index bound of 10.04 for @p |
| (K) | `K = @p OR Id = 1` | Ordinary comparison to 1.004 |
| (K) | `NOT (K = @p)` | Ordinary comparison to 1.004 |
| (Id, K) | `Id = 4 AND K = @p` | Index bound of 10.04 |
| (Id, K) | `Id > 0 AND K = @p` | Ordinary comparison to 1.004 |
| Separate (Id) and (K) | `Id = 3 AND K < @p` | Ordinary comparison to 1.004 |

**Competing equality lookups can select different rows for reads and writes.** The 256 cases use separate single-column indexes on Id (int) and K (numeric). They vary which index was created first, whether Id is a primary key, whether the table was populated at index creation, parameter order, literal versus parameter binding, and sorting. Both providers reopen the database before the checks.

For `Id = @id AND K = @p`, an unordered SELECT uses the first index in the tested layouts. Ordering by either key favors that index in either direction. UPDATE and DELETE use the last index. If the integer index has no samples at reopen, an integer literal such as `Id = 4` takes precedence in the tested cases. Microsoft CE can make a different choice before the first reopen. The managed provider uses the stored statistics. Joins, additional indexes, different data distributions and other plans may also differ.

The Windows exchange test creates four databases per provider and checks them with the other provider, including enhanced verification and rolled-back changes. Test the actual UPDATE or DELETE in a rolled-back transaction on a disposable copy before migrating mixed-scale predicates.

<a id="integer-index-statistics"></a>

### Fixed-width index statistics

The [file exchange test](../tests/IntegerStatisticsTests.cs) builds ascending and descending indexes over 72 sets of tinyint, smallint, int, bigint, bit, money, datetime, real, float, numeric and uniqueidentifier keys with duplicates, gaps, NULLs and boundary values. Each provider verifies and reads the other file. The [layout check](../tests/StatisticsLayout.cs) matches 134 histogram payloads byte for byte except for their creation timestamps. For ten more histograms over sparse keys, repeated keys or consecutive values near the bigint minimum, the two providers choose different boundaries. The test checks each boundary frequency, interior row count and average frequency against the source keys in both files. Each provider runs 35 parameterized range queries on the other file. The test also checks catalog page ownership after rolling back and committing DROP INDEX and DROP TABLE on both files with the managed provider.

The GUID cases include NULL-only data, duplicate keys and values whose SQL sort order differs from their printable order. The refresh tests compare the persisted boundaries of a descending index over 80 distinct GUIDs.

The writer stores up to 200 steps. For 201 to 397 consecutive, distinct, non-null bigint keys that all round to one double, the writer merges adjacent pairs in the first compaction pass. The comparison covers 201, 202, 285 and 397 rows near the bigint limits in both sort directions. With 1,024 consecutive keys starting at the minimum bigint, the providers still choose different boundaries.

For uniformly spaced int keys it verifies the spacing across the full sample before compacting ranges. The number of end points retained follows observed CE 4 behavior and can differ for other table sizes. When compact ranges do not fit, it selects boundaries by row position and keeps equal keys together. Large presorted unique indexes collect boundaries while planning page splits and merge adjacent ranges when every integer between the endpoints is present. Microsoft CE can choose different boundaries even for consecutive keys beyond 200 distinct values. Query plans can therefore differ.

#### Automatic statistics refresh

A top-level SELECT can update the SDF catalog when it filters on a supported single-column fixed-width index or when that index covers all columns needed by an unfiltered query. The managed provider checks the number of changes since the histogram was built. It refreshes when this exceeds 500 plus one fifth of the current row count. In autocommit mode the check runs after binding the statement, before the client consumes the reader.

| Rows at index creation | Inserts without refresh | Inserts triggering refresh |
| ---: | ---: | ---: |
| 0 | 625 | 626 |
| 5 | 626 | 627 |
| 100 | 650 | 651 |
| 200 | 675 | 676 |

The eight int cases use separate tables and a point lookup after reopening. Twenty additional cases repeat the 625 and 626 insert checks on descending indexes for the other ten types with repeated keys. Both providers stored the same change counters and row counts. The tests include descending keys and replacement of statistics stored outside the catalog row.

Twenty SELECT cases compare the stored row count and change counter for **both** indexes on a table with 10 original rows and 700 inserts. The sixteen autocommit cases include these examples.

| Query on a table with indexes on Id and M | Histograms refreshed by both providers |
| --- | --- |
| SELECT COUNT(*) FROM T | Id and M |
| SELECT MAX(Id) FROM T | Id |
| SELECT COUNT(M) FROM T | M |
| SELECT Id, M FROM T | Neither |
| SELECT MAX(Id), MIN(M) FROM T | Neither |
| SELECT K FROM T WHERE Id=18 AND M=18 | Id and M |
| SELECT K FROM T WHERE Id=18 OR M=18 | Neither |
| SELECT K FROM T WHERE K=0 AND M=18 | M |

Four cases run COUNT(*) or a point lookup in an explicit transaction. A commit persists the refresh and a rollback leaves the original histograms intact. The managed provider also discards requests after a rolled-back savepoint.

Eighteen integer UPDATE and DELETE cases check both histograms and reopen each provider's output with the other provider to verify every surviving row. With a matching integer index, both providers sample **before** the change. Deleting two rows from a table with 710 rows leaves a histogram describing 710 rows. A lookup with no matching row can also refresh the index. The test covers unique and nonunique keys, ranges, commit, rollback, an unindexed filter and an unfiltered update.

Fourteen more UPDATE and DELETE cases check bit, money, datetime, real, float, numeric and uniqueidentifier. The tests compare the refreshed histogram payloads excluding timestamps and verify the frequency of every surviving key after reopening with the other provider.

The managed provider stages the refreshed histogram with the statement. A failed duplicate key update or a rollback discards the new histogram. A cold write can read all index leaves and change catalog pages, requiring a full file replacement even when later changes qualify for page commits. The managed tests check a missed primary key delete with and without rollback on both plain and encrypted files.

Managed refresh requires a single writable connection. It skips competing sessions and stale snapshots. An explicit local transaction defers SELECT refresh until commit and skips those deferred requests if the transaction also writes data. Simple AND terms can refresh several indexes even when just one drives a lookup. Repeated terms on the same index refresh it once. Write refresh excludes joined changes, computed targets and triggered statements. Other plans and index types can differ. For inspection without file changes, use `Mode=Read Only` with `Temp File Directory`.

### Numeric parameters on integer columns

The [integer predicate comparison](../tests/IntegralPredicateTests.cs) covers 65 cases on tinyint, smallint, int and bigint columns. It checks indexed and unindexed reads, IN, BETWEEN, repeated point and range queries, and the affected row counts of transactional UPDATE and DELETE statements.

For an int column, an explicitly declared Decimal parameter with value 1.4 does not equal 1. Using AddWithValue for the same value lets CE infer an integer binding from the column and match 1. An explicit Real parameter can match both 16,777,216 and 16,777,217 because both integers have the same single-precision representation. Float has the equivalent boundary at 2⁵³ for bigint. Use the key's integer type when an operation must target one exact key.

The managed provider can use an integer index bound for an exactly representable parameter. Fractional values, values outside the column range and ambiguous floating-point keys can require a scan. These comparisons do not change the stored SDF keys.

### Parameter name lookup

The [collection tests](../tests/ParameterMetadataTests.cs) distinguish two lookup rules. Both ignore one leading `@`. An input name of `@` alone receives an automatically generated name.

- `IndexOf(string)` and `RemoveAt(string)` select the first linguistic match. The tests cover differences in width, kana, Unicode composition and letter expansions such as ß and ss.
- `Contains(string)`, the string indexer and duplicate detection use case-insensitive name matching without those expansions.

For example, after adding `@Ａ` (fullwidth A) followed by `@a`, `IndexOf("a")` returns 0 while `Parameters["a"]` returns the second parameter. `RemoveAt("a")` removes the first one. Other linguistic comparisons can vary with platform globalization data.

### Reusing commands with decimal parameters

The [two-parameter comparison](../tests/ParameterMetadataTests.cs) covers 48 combinations of SELECT and transactional INSERT, named and positional parameters, both SQL parameter orders and six changes to the decimal input. Each command also increases an NChar parameter from three to five characters.

Starting from decimal(6,2), increasing either the number of integral digits (precision minus scale) or the scale causes CE to bind **all** parameters again. For example, decimal(6,1) makes room for five integral digits. Both providers then return the full five-character text and round 1.237 to 1.2. With decimal(5,1) neither part grows, so both providers retain the three-character width and round to 1.24. A first decimal value of NULL binds as decimal(38,0), so a subsequent decimal(6,2) also triggers rebinding. Other combinations of type changes have limited coverage.

The [command builder comparison](../tests/BuilderTests.cs) covers ordinal and named parameters for five single-table projections, including aliases, identity, rowversion, large values and nullable numeric fields. It compares generated SQL and parameter metadata with CE 4 and exercises conflicting updates. The default ConflictOption is CompareAllSearchableValues, but setting that value explicitly throws NotSupportedException. CE reports IsNullable from the column and ignores assignments to SqlCeParameter.SourceColumnNullMapping.

The [reader schema comparison](../tests/SchemaMetadataTests.cs) checks 240 field descriptions across 15 queries with the default reader, KeyInfo, SchemaOnly with KeyInfo and a scrollable result set. It compares all 19 schema columns, the row state and the original IsKey value. Repeated calls to GetSchemaTable return the same invariant-culture table with read-only columns for the current result. The managed provider clears the cached schema on rebinding. In one CE 4 probe, changing the projection and reusing a result set returned the previous schema.

The projection retains base column and table names across aliases, joins, grouping, derived tables and the first branch of a UNION. If the returned fields come from multiple base tables, they are read-only and KeyInfo reports false for key and uniqueness flags. A single-table projection without a reported key promotes its first unique field. Only that schema row changes from its original non-key state. Projected parts of composite unique indexes are marked as key fields even when the projection is incomplete.

`CommandBehavior.SchemaOnly` accepts supported INSERT, UPDATE, DELETE and table or index DDL without applying the operation. For these commands CE 4 returns zero fields, a null schema table and -1 affected rows. DML still resolves table and column references. DDL can describe a statement whose target does not exist. Schema-only predicates can use missing parameter values without changing the parameter collection. The shared tests cover these cases and combinations of known and unknown behavior bits. Managed extensions such as view, trigger and savepoint commands still reject schema-only execution.

[Reader state tests](../tests/ReaderStateTests.cs) compare forward SQL, scrollable and table-direct cursors with CE 4. A forward SQL reader throws `InvalidOperationException` on `HasRows`, even for empty results. Scrollable and table-direct cursors rewind when asked for `HasRows`. `NextResult()` returns false without discarding the current or remaining rows. A `SingleRow` reader retains the first record after subsequent calls to `Read()` return false.

Column lookup prefers an exact label, then ignores case, then also ignores character width and kana type. The first matching column wins within each step. For example, in `SELECT V, C AS v FROM T`, `reader["v"]` reads C. If a join projects two fields named Id, use ordinals to read both. Unnamed expressions count up from Column1 independently of explicit labels.

On a `SqlCeUpdatableRecord`, `GetName` returns the base column name. Use the projected name for `GetOrdinal` and the string indexer. Both the record and the result set expose the projected name through `GetSqlMetaData`.

For a SQL NULL, call `IsDBNull` before using a typed CLR getter. All eleven scalar getters from `GetBoolean` through `GetString` tested on a null integer throw `SqlNullValueException`, even if the requested type differs from the column. This includes unset fields on a new `SqlCeUpdatableRecord` and pending null edits on a result set. A reader returns `DBNull.Value` from `GetValue`, while `GetSqlInt32` returns `SqlInt32.Null`.

CE 4 rejects `GetChar` and `SetChar` with `NotSupportedException`, even for `nchar(1)`. Use `GetString` and `SetString` for single-character text. An updatable record also accepts a boxed character through `SetValue`.

The connection string builder now exposes an expandable type converter and descriptions for its 18 settings. Its complete constructor descriptor captures the connection string at conversion time, including any password. Keep serialized descriptors out of logs. The managed descriptions are in English. `SqlCeParameter.SqlDbType` carries the provider-specific type marker used by component tooling.

Explicit salvage can rebuild plaintext files with an [erased header](storage.md#erased-header) when two consecutive generations validate. Shared tests compare all three repair policies and verify recovered rows, error codes and unchanged input bytes with a separate destination.

A [shared ordering test](../tests/HyphenOrderTests.cs) checks 500 rows in locale 1033 with leading, repeated and embedded hyphens, duplicates, spaces, dots and digits. It checks both directions with and without an ID tie-breaker before index creation and after reopening with a composite index. CE 4.0.8876.1 and the managed provider returned all rows in the expected order for this dataset. Other inputs and the hotfix build remain unverified.

Deferred writes now use the requested interval without rounding up to the next three-second boundary. A worker test terminates the writer after observing a timer-driven replacement and verifies the encrypted file and all committed rows on reopen. See [publication tests](../tests/PublicationTests.cs).

Before the last connection closes, six immediate update and delete images match Microsoft SQL CE 4 byte for byte across all three encryption settings. [Interrupted header tests](storage.md#interrupted-headers) cover both commit and close. The experimental exclusive writer reads back the new pages before switching roots and checks the header after publication.

Both SQL CE 4 encryption modes are supported for file creation, reopening and updates. Platform Default uses AES-128/SHA-256 and Engine Default uses AES-256/SHA-512. Shrink preserves the mode. **Compact(null) rewrites a password-protected file using Platform Default.** Supply the password and Engine Default in the destination connection string to keep mode 4. The builder exposes the CE 4 property names, categories, visibility, password masking and encryption mode choices.

The current reflection test matches all 849 CE 4 entries. The reference records exported type names and base types, public declared methods, constructors and fields. The test suite also compares 1,215 metadata entries against a [CE 4 reference](../tests/SqlCe4.metadata) on each platform. Windows additionally exports a fresh reference from the original assembly. These include introduced interfaces, type layout flags, enum flags, public properties and events, field attributes, protected methods and constructors on extensible types, method dispatch flags, parameter names, parameter flags, params arrays, enum storage types, default members, type converters, property grid settings and provider deprecations. The probe compares resource category keys and checks description availability. It excludes localized wording, legacy security declarations and modern formatter obsolescence warnings. The probe normalizes enum and delegate serialization across runtimes and excludes finalizers. The managed reader has no native cursor handle to finalize. These comparisons do not verify strong naming, all attributes or runtime behavior.

The [binary reference probe](../tests/Framework/ReferenceProbe.cs) uses .NET Framework to generate a client assembly referencing the signed CE 4 provider. On Windows, Linux and macOS, .NET 8 and 10 resolved all 791 tokens to the unsigned managed provider through the default loader. The probe checks the declaring type, signature, calling convention, dispatch flags, field attributes and type layout metadata. All 58 exported types use automatic layout. The test excludes finalizers and inlined constants. The reflection contract checks constant values separately.

A [precompiled client](../tests/Framework/Client.cs) constructs a derived result set before binding it with `ExecuteResultSet`. It checks protected list access, command behavior, movement callbacks and the current value at each callback. After an out-of-range absolute read, current values are unavailable and the next navigation resumes from the previous bookmark. Closing the cursor invalidates its scrollability, sensitivity and update capabilities.

SqlCeCommand implements ICloneable. Clones share their source connection and active transaction, clone parameters and start without the source index selection. SqlCeProviderFactory implements IServiceProvider and returns null for unregistered services. This package does not supply the separate Entity Framework provider. ResultSetEnumerator is sealed. Precision and Scale on SqlCeParameter follow CE 4 when accessed through the concrete parameter, DbParameter or IDbDataParameter.

SqlCeReplication supports local settings, both authentication constructors, subscriber connection string normalization, validation and disposal. Tests compare ordered errors from Synchronize, AddSubscription and both BeginSynchronize overloads with CE 4. EndSynchronize can retrieve an error inside the completion callback. Oversized passwords and subscriber strings are omitted from diagnostic text and error parameters to avoid exposing secrets.

Subscription storage and server communication are unavailable. Validated AddSubscription and Synchronize calls, DropSubscription, ReinitializeSubscription, LoadProperties and SaveProperties throw NotSupportedException. The asynchronous path delivers failures through EndSynchronize. No subscription files are created or dropped. Progress, conflict counts and cancellation during actual data transfer remain unverified.

Identity columns now retain exhaustion across failed inserts, rollback, reopen and compact. Changing an exhausted int column to bigint can resume generation. Invalid definitions and out-of-range inserts report provider errors.

ALTER COLUMN permits dropping trailing spaces from character data and trailing zero bytes from binary data. Removing other content from these columns raises error 25920. Changing a character column directly to binary or varbinary raises 25947. Scalar CAST and CONVERT retain their own truncation rules.

Schema changes, index rebuilds, enhanced verification and compact preserve numeric values beyond the range of System.Decimal. The cross-provider test converts text to numeric(38,30), creates an index, compacts the database and converts the column back to text. Values below one use the SQL CE spelling without a leading zero. Forward heap scans and streaming table-direct index readers preserve all 38 digits through GetSqlDecimal. GetDecimal and GetValue can throw OverflowException when a value cannot fit System.Decimal. Other columns remain accessible. Filtered and sorted queries retain wide numeric values until the caller requests a CLR decimal.

GetChars and GetBytes read directly from the requested field. A null destination reports the total length. Reading beyond the end returns zero and a short final chunk returns its actual length. A database null raises SqlNullValueException.

On a forward-only snapshot scan or an indexed table-direct reader outside a transaction, external image and ntext fields retain validated page references. Length checks and IsDBNull do not load the payload. Partial reads fetch the relevant pages, including adjacent UTF-16 units when a slice splits a surrogate pair. GetString and GetValue still return the entire value. Queries that materialize rows for filtering, sorting or updates can load the entire field earlier.

For simple forward reads outside transactions, a query such as `SELECT Notes FROM Parts WHERE Id = @id AND Flag = @flag` checks the filter before loading output fields. This applies to scans, ranges and lists of keys, including tables with only inline columns. When a record spans pages, the scan keeps its current page and uses a separate buffer for the remaining fragments. Direct `IS NULL`, `IS NOT NULL` and `ISNULL(Picture)` filters use the null bitmap. Filters and sort expressions can also use the stored byte length for DATALENGTH or read just the pages needed for SUBSTRING. A predicate that uses the contents of a field can still load its entire value. The reader buffers the matching rows with references to external values, so memory use depends on the number of matches and referenced pages. Repeated scalar lookups rebind the parameter and return the full selected value without loading unrelated image or ntext columns.

### Typed record writes

The [shared cursor tests](../tests/ReaderStateTests.cs) exercise 24 typed setters on 18 column types for both a new record and an editable result set. A mismatched setter throws `ArgumentException` before replacing a field or clearing its default flag. For example, use `SetInt64` for bigint. `SetValue` accepts convertible CLR values, including text containing an integer. It uses the current culture. An oversized `SetValues` array fails before assigning any fields. If an individual conversion fails, earlier assignments remain.

For numeric(8,2), both `SetDecimal` and `SetSqlDecimal` round 1.245 to 1.25. Only the latter retains the declared precision in `GetSqlDecimal`. A value that rounds outside the column precision throws `SqlTruncateException`. A boxed decimal passed to `SetValue` keeps its scale in the record. For money, `SetDecimal` checks the currency range but keeps extra fractional digits until the write.

Use `ResultSetOptions.Updatable | ResultSetOptions.Scrollable` for a SQL cursor that needs `DbInsertOptions.PositionOnInsertedRow`. A forward-only SQL cursor returns error 25593 before inserting. A table-direct cursor supports positioning without the scrollable flag. The tests verify cursor position and stored row counts for 36 combinations of command type, scrolling and insert flags.

### Generated fields and repeated updates

Leave identity and rowversion fields unset on editable cursors. The [generated field tests](../tests/CursorRefreshTests.cs) cover 40 insert and update combinations. Explicit assignments, including the original value or SetDefault, fail on write. SQL cursors report error 25588 with the projected name. TableDirect reports 25004 with the column name. An initial CLR null leaves the field unset. DBNull.Value is an explicit assignment, although TableDirect accepts it for rowversion.

A successful `Update()` retains assigned values until navigation. Calling it again reapplies those fields, even if another connection has changed them. For example, a boxed decimal 1.235 remains visible in the cursor after updating numeric(8,2). Reading the row again returns the stored 1.24.

The tests compare 12 sequences of updates against CE 4. A cursor that has only read data leaves rowversion alone on Update. Calling a setter, even one that throws, or inspecting `IsSetAsDefault` opens the edit buffer. Subsequent Update calls can advance rowversion even after navigation clears the assigned values. Avoid calling Update after a rejected assignment unless a write is intended.

### Concurrent cursor writes

A direct `SqlCeResultSet.Update()` applies the fields assigned through the cursor to the latest version of the bookmarked row. An edit to a different column by another connection survives. If both cursors assign the same column, the last successful update wins. A delete can remove a row changed by a second cursor. To detect competing edits, use an explicit rowversion predicate and check the affected row count. Bound row views keep their optimistic concurrency checks.

After a successful `Delete()`, the cursor has no current row. A second `Delete()` or `Update()` throws `InvalidOperationException` until navigation succeeds. Setters can still buffer values, which navigation discards. The tests cover 24 combinations of first, middle and last row deletion, direction and distance across scrollable SQL and unindexed table-direct cursors.

The [cursor tests](../tests/CursorRefreshTests.cs) compare 20 two-connection cases across SQL and table-direct cursors with and without scrolling. Two more cases check that a 9,000-character ntext update survives commit and rollback of a separate ReadCommitted transaction.

Updating or deleting a removed row raises `SqlCeException` with native error 0 and HRESULT 0x80040E23. **One deliberate difference remains.** When a deletion was followed by an insert, CE 4 could apply an old cursor edit to the new row, even with a different primary key. Managed keeps insertion identities separate and rejects that edit.

### Text and binary buffers

**Use `SetString`, `SetBytes` or `SetObjectRef` to store buffer contents.** Passing a boxed `SqlChars` or `SqlBytes` to `SetValue` stores SQL NULL in CE 4, even when the wrapper contains data and the column has a default. The managed provider follows that behavior. If you have a wrapper, pass its contents explicitly.

```csharp
record.SetString(textOrdinal, new string(sqlChars.Value));
record.SetValue(binaryOrdinal, sqlBytes.Value);
```

`SetObjectRef` keeps a reference to a `char[]` or `byte[]` until the write. Changes made to that array before Insert or Update are visible to the database. A SetBytes patch within the existing array changes that array in place. Extending it allocates a new array. SetChars on a referenced character array throws InvalidCastException. Edit the array directly or assign a string first.

For a result set, repeated GetValue calls on an inline binary field share a buffer for the current row. An image field returns a separate copy on each call. Use GetBytes for slices. Mutating a returned buffer alone does not mark the field for update. Moving to another row discards pending edits. The [buffer tests](../tests/ReaderStateTests.cs) check the stored values after closing and reopening the database.

On an updatable record, GetChars reads a slice of a stored string or referenced character array without copying the whole field. SetChars and SetBytes use the available part of the source buffer when the requested length exceeds it. A write beyond the current end fills the gap with zeros. Passing a null source sets the field to SQL NULL.

For example, `SELECT TOP (1) Picture FROM Parts ORDER BY Flag DESC` can find the first result in one pass, keeping the first row when keys tie. This applies to simple forward reads outside transactions with one direct sort key. Specify a unique tie breaker for deterministic results. For a single int or bigint sort key, a forward snapshot can reuse the incoming order or reverse a strictly opposite sequence. Mixed input uses a stable sort. General sorts buffer candidates but can retain references to external values for direct column projections, including queries with multiple sort keys, filters and paging. A direct `ORDER BY DATALENGTH(Picture)` uses the stored byte length. Other expressions that inspect the contents can load the entire field.

CE 4 rejects image and ntext sort keys with error 25534, including aliases and keys in UNION ALL results. LEN on either type raises error 25922. Use DATALENGTH for bytes or convert to a bounded type before sorting.

Simple forward reads outside transactions can evaluate `SELECT DATALENGTH(Picture), SUBSTRING(Picture, @start, @count) FROM Parts` using the external field descriptor and the pages that contain the requested slice. These projections can include direct columns, ISNULL and nested length or slice expressions. DATALENGTH counts bytes. SUBSTRING starts at 1 and counts bytes for binary fields or UTF-16 code units for text.

CE clips a slice to the available data before enforcing the result width. In a direct projection, a text slice longer than 4,000 code units or a negative text length returns an empty string. Binary results above 8,000 bytes raise error 25901. A negative binary length raises error 25922. For a simple projected slice the reader reports these errors when the field is accessed, so the caller can still read other columns and advance to the next row. In filters on external fields, excessive text widths and negative lengths instead raise errors 25901 and 25922 during Read. Recovery after a failed Read can depend on the sort plan.

The [shared slice filter tests](../tests/SliceFilterTests.cs) exercise a single indexed sort key. When the requested order runs against the index direction and the first Read fails, subsequent reads repeat the error. After a successful read, the reader can advance past a failed row. In the index's own direction, the reader can also advance past an initial error. Avoid relying on predicate order to guard invalid SUBSTRING arguments. Index bounds can eliminate a row before the filter runs.

Simple forward SELECT readers over a committed base table decode projected columns directly from the current page. They retain the committed snapshot while later writers publish changes. TOP, SingleRow, KeyInfo and partial binary reads are covered. Predicates, ordered queries, computations, explicit transactions and updatable result sets can still materialize rows. A malformed record can now fail on Read instead of ExecuteReader. Opening reads the entire file. A [bounded cache](storage.md#snapshot-cache) serves committed heap and large value pages and uses temporary storage when the data exceeds the configured budget. Writers copy shared pages before modification.

Tests compare all bytes of three native files before opening and after closing. These cover an integer primary key, records spanning pages and an encrypted file. The tests compare the results of range queries and aggregates against the streamed keys. They exercise reads only. Physical comparisons for writes have separate coverage and exclusions.

A SELECT can narrow a heap scan using an integer, GUID, numeric, money or datetime column at the start of an index. Eligible predicates start with a comparison to a constant or parameter, two adjacent bounds on the same column, or BETWEEN. Equality on a nonunique key or the leading column of a composite index selects the entire matching range. The reader returns candidate records in heap order and checks the full predicate. A disjunction outside the bounds, pending inserts or a wide range can cause a scan. UPDATE and DELETE still require a unique equality predicate for point writes.

Quoted literals can affect both the comparison and index use. With an int column, `Id = '1e1'` compares against 10 and `Id = '10.25'` raises SQL CE error 25955. An integer literal in quotes outside the column's range can cause a text comparison. For example, `Id < '2147483648'` excludes 3 but includes 10. Use parameters of the column's type for numeric comparisons.

When the index range covers the entire WHERE clause, an ungrouped COUNT(*) can count matching slots on the boundary pages and add the counts of intervening leaves. COUNT of the filtered column or a required column and COUNT_BIG use the same path. MIN and MAX of the filtered column read the records at the range edges. For example, `SELECT COUNT(*), MIN(Id), MAX(Id) FROM Items WHERE Id BETWEEN 10 AND 500` can use a nonunique index starting with Id in either direction. A remaining condition such as `AND Status = 1` requires row evaluation.

For GROUP BY on one int or bigint column, the provider can update counts and integer MIN or MAX values while reading records. It retains one set of totals per group. An exact index range also tracks visited record pointers to detect duplicates. HAVING and ORDER BY operate on the completed groups. Computed keys, additional row filters and order-sensitive aggregates use the general grouping path.

With competing indexes the provider compares matching row counts to choose the group input order for readers and result sets. On a 10 × 10 grid with indexes on (A,B) and (B,A), both providers chose the narrower range and favored the first grouping index on ties. The [shared tests](../tests/IndexAggregateTests.cs) check both predicate orders, with and without TOP, using a reader and two result set modes.

CE 4 can choose a different order when the two ranges have similar sizes. In the 2,000-row Entries fixture, `SELECT TOP (1) Bucket FROM Entries WHERE Bucket<=2 AND Id<550 GROUP BY Bucket` returned 1 on CE 4 and 2 on the managed provider. CE 4 switched to 2 at an upper bound of 580. This boundary varies with the fixture size. Specify ORDER BY to make the groups deterministic, especially with TOP.

For a conjunction of simple comparisons, the reader can use a later key. For example, `WHERE Status = 1 AND Id = @id` can seek a unique Id even when many rows share the same Status. When several ranges qualify, the reader compares their candidate counts and checks the full predicate on the selected rows. A range that covers only part of the predicate cannot supply a final aggregate count.

For `Id IN (@a, @b, 7)` or `Id = @a OR Id = @b`, a SELECT can search the same leading index column for all values in one traversal. It sorts encoded keys and skips subtrees outside the requested values. Repeated values and literals that round to the same key return each matching row once, including rows that share a nonunique key. The search follows index order, including descending key components. Use ORDER BY with TOP when the application requires a particular order.

Even without an index, IN and NOT IN can build a lookup set once per execution for longer lists of the same type or an uncorrelated subquery. A NULL in the list makes a miss UNKNOWN, so `Id NOT IN (1, NULL)` selects no rows. An empty subquery is different. NOT IN then selects every row, including a NULL Id. Correlated subqueries and row-dependent operands are evaluated for each row.

In a read-only SELECT, a subquery can seek a local index before expanding references to outer rows. For example, `WHERE Id IN (SELECT ParentId FROM Children WHERE ChildId BETWEEN 10 AND 20)` can use both the ChildId index and an index on the outer Id. For a selective result with compatible types, the outer lookup restores table order before applying TOP. Wide results can use a scan. UPDATE and DELETE keep the original subquery snapshot so changes to earlier rows cannot affect later matches.

For `WHERE EXISTS (SELECT 1 FROM Children c WHERE c.ParentId = p.Id)`, the provider can seek the ParentId index with each current parent ID. Either side of the equality can hold the outer reference. This optimization requires matching column types supported by index lookups. A NULL parent ID cannot match by equality. Additional conditions still run on the candidate rows.

Repeated equality probes can reuse the compared key prefixes from one compressed index leaf during the query. A search at a page boundary checks for earlier duplicates before evaluating additional filters. When a filter needs table columns, consecutive probes can also reuse the current data page. Both buffers belong to the statement snapshot.

When a single index covers the entire WHERE condition, a simple EXISTS or NOT EXISTS can check the first matching index leaf without loading table rows or sorting duplicate matches. This also applies to constant ranges.

With an additional filter such as `c.ParentId = p.Id AND c.Status IS NULL`, the provider can visit index leaves incrementally and read just the referenced columns from candidate rows. The first qualifying row ends the search. A miss can still require checking every candidate. Grouping, paging and expressions that could raise row-dependent conversion errors keep their usual evaluation order.

An index starting with `(CategoryId, ItemId)` can answer `EXISTS (SELECT 1 FROM Items i WHERE i.CategoryId = 3 AND i.ItemId = p.Id)` with a two-column seek. If CategoryId has a range instead, the provider can compare ItemId directly in the compressed index leaves. This avoids reading table rows even on a miss. A separate unique lookup can take precedence over a long range scan. These paths require compatible fixed-width index keys and a predicate covered by the two conditions.

The same index can answer `EXISTS (SELECT 1 FROM Items i WHERE i.CategoryId = p.Id AND i.ItemId >= @min)` and its NOT EXISTS counterpart. Each outer ID fixes the leading key. The search applies the second bound while traversing the index, including when either component sorts in descending order. An upper bound alone excludes NULL item IDs.

Exact aggregate ranges also support `numeric`, `money` and `datetime` keys. Scans and index lookups use the same comparison precision. For example, a comparison with `1.235` on a `numeric(12,2)` column matches `1.24`. A decimal parameter compared to `money` drops digits after the fourth decimal place, while an unquoted decimal literal rounds to the nearest even value at a midpoint.

Quoting a number can change the comparison. For a `numeric(4,2)` column, `N < 100` includes every non-NULL value. With `N < '100'`, CE converts each value to text with room for three characters. A value that needs more space raises error 25920 on `Read()`. The next call can return a shorter value. This comparison requires row evaluation.

The order of conditions in SQL does not guarantee their evaluation order. For example, `N < '100' AND Id = 4` tests the integer equality before converting N. Rows with other IDs cannot cause a truncation error in that query. An index can also narrow the rows that reach a conversion, so adding an index can change which errors a reader observes.

Unfiltered scalar aggregates can use a table's row count for COUNT(*) and COUNT of a required column. For a nullable leading index column, COUNT and COUNT_BIG seek to the NULL boundary and subtract the NULL entries using leaf counts. This works with ascending and descending indexes, including composite keys. A pending batch or an unsupported index layout uses a scan.

When the entire WHERE clause tests a single column for IS NULL or IS NOT NULL, the same counts can answer queries such as `SELECT COUNT(*), COUNT(N) FROM Entries WHERE N IS NULL`. The first result counts the missing values and the second is zero. Parentheses and NOT preserve this optimization. Additional predicates, computed arguments or counts of another nullable column require row evaluation.

MIN and MAX can follow an index on an integer, money, numeric, real, float, datetime, uniqueidentifier or fixed binary field (up to 448 bytes for binary). **MIN and MAX on uniqueidentifier are managed extensions.** Microsoft SQL CE 4 returns error 25922 for both. MIN can seek past NULL entries spanning multiple leaves in either index direction. An all-NULL column returns DBNull for MIN and MAX and zero for COUNT(column). The [index aggregate tests](../tests/IndexAggregateTests.cs) check the results after reopening the file and bound managed allocations for nullable and range queries.

A pending insert batch uses its current in-memory rows. Text and varbinary extrema, computed arguments or an unsupported aggregate in the same group can require a scan. For varbinary, MIN and MAX compare values with zero padding. If `0x02` and `0x0200` tie, the returned bytes depend on which representation the scan encounters first. Tests cover a heap scan and ascending, descending and composite covering indexes. These shortcuts do not validate unrelated records. Use SqlCeEngine.Verify for integrity checks.

A single insert can promote both the primary and secondary roots or split both rightmost leaves. The physical comparison covers new and repeated secondary keys, checks the first and last duplicate with Seek, and verifies a regular append to a two-level index. A point delete test starts from a native file with statistics already created by a predicate query. It checks the sorted free-space list, both index leaves, the primary branch and the unchanged secondary branch. On a cold file CE 4 also created catalog statistics for this predicate. Managed SELECT, UPDATE and DELETE can [refresh existing integer index statistics](#automatic-statistics-refresh). In a separate CE 4 probe, the primary key already had a statistics header before the first lookup. An unindexed integer lookup did not add a catalog entry in the tested files.

The append writer compresses existing entries on a full index leaf before requesting another page. Physical comparisons start with 369, 466 and 500 native rows to exercise three compression passes. Files with a single integer primary key and 501 or 1,001 rows exercise root promotion and a rightmost child split. Both splits run under autocommit and immediate commit. The tests compare the new pages, both allocation maps, unused bytes and the previous generation with and without encryption. The existing header exclusions still apply. More complex splits can still rebuild the index with a different layout.

A shared ReadCommitted transaction test creates and drops tables, adds a column with a default, drops an index, creates ordinary and unique indexes, inserts rows and updates an existing row. Both providers expose the changes inside the transaction. Explicit rollback and disposal of an unfinished transaction restore the original catalog and data, including the contents of the dropped table. Immediate commit preserves the changed state. Tests check all three outcomes both before and after reopening the file.

ALTER TABLE supports ADD CONSTRAINT and DROP CONSTRAINT for primary, unique and foreign keys. A cross-provider test adds a primary key, a composite unique key and a cascading foreign key to populated tables. Each provider creates a file and the other verifies the indexes, rejects duplicate and orphan rows, rolls back cascaded deletes and constraint removal, then drops the constraints and writes previously excluded rows. A separate index survives the change. The tests check native error codes and HRESULTs for selected DDL failures, including a nullable primary key column, an existing primary key, duplicate values, a missing candidate key and removal of a referenced key.

Foreign keys require matching types and declared lengths for each pair of columns. Numeric precision and scale must also match. Both `CREATE TABLE` and `ALTER TABLE ... ADD CONSTRAINT` report native error 25084 for a mismatch. A failed addition leaves the table without the rejected constraint. The [comparison tests](../tests/AlterConstraintTests.cs) also cover matching `decimal` and `numeric` declarations.

`ALTER TABLE ... ADD` can append an integer or bigint identity column, including an inline primary or unique key. Existing rows consume values from the requested sequence in heap order. An empty table leaves `@@IDENTITY` unchanged. Overflow rejects the schema change with error 25081 and leaves the last generated value visible in the current scope. A rollback removes the new column and its counter. A required integer column without a default or a generator is rejected even on an empty table.

ALTER TABLE DROP COLUMN removes a single column and its default. Index and foreign key dependencies prevent removal. The writer preserves column IDs, shifts subsequent key ordinals and copies the surviving fields and large-value descriptors into the new row layout. File exchange tests cover both providers creating and modifying populated tables, rollback, immediate commit, adding a new column under the old name, identity generation and foreign key enforcement. The tests verify schema and data across providers. They do not establish identical physical layouts for DDL.

### ALTER COLUMN conversions

ALTER COLUMN accepts a type with optional NULL or NOT NULL, SET DEFAULT and DROP DEFAULT. The file exchange tests convert text to integers, widen text and identity columns, convert bit to int and nvarchar to ntext, and replace defaults. They check rollback, immediate commit, subsequent inserts and column removal. Existing ntext and image columns cannot change type.

When the type, width, precision and scale stay the same, omitting NULL or NOT NULL preserves the previous nullability. For example, `ALTER TABLE T ALTER COLUMN Id int` keeps an existing int primary key non-nullable. Explicit NULL on that key returns 25584. Changing the width of an ordinary non-key column without a nullability clause can make it nullable. Specify NOT NULL when widening a required column.

The [conversion test](../tests/AlterConversionMatrix.cs) compares 1,773 ALTER statements against [Microsoft SQL CE 4.0.8876.1 results](../tests/SqlCe4.alter). It tries all pairs of 17 source and target declarations with a sample value and NULL, then exercises 1,195 additional cases. Both providers returned 866 matching non-null values and 190 NULLs. They rejected 711 conversions with matching native error numbers and HRESULTs. After each rollback the test checks the original value and CLR type. Windows CI runs the same test with the Microsoft provider.

The 101 additional date cases include month names next to digits (`1Jan2020`), omitted days (`Jan 2020` becomes January 1), time before date and rounding across midnight. A missing minute in `12:` returns 25939. A missing second in `12:30:` returns 25940.

Six overflow cases intentionally differ. The managed provider rejects them with error 25901 before writing. The reference file records the managed error in a third field for these rows.

- In five cases, CE accepts a text conversion whose rounded value exceeds the numeric precision. Reading the result then throws `OverflowException`. Examples include `'9.995'` converted to numeric(3,2) and `'999.99999'` converted to numeric(6,3).
- Converting `'922337203685477.58075'` from nvarchar(21) to money wraps to the minimum negative money value in CE.
- Numeric-to-money conversions round ties to even. For text, a fifth fractional digit of 5 or more adds 0.0001 to the signed value truncated to four places. For example, `'-0.12345'` in nvarchar(8) converts to -0.1233. Check negative amounts before migrating. Other collations and currency formats need separate coverage.
- Schema changes have different conversion rules from scalar CAST. For example, CE rejects changing a datetime column to int or binary with error 25947. A short character target can take a prefix of the formatted date.
- The integer day offset for 1753-01-01 is valid when the source column is bigint. An int source at the same offset returns 25933. Six-digit date strings use a 2049 cutoff for two-digit years.
- Declared width matters for text-to-money changes. A value of `'123'` in nvarchar(3) converts successfully. The same value in nvarchar(5) returns 25906. Test representative data before applying a migration.

### Converting money to other types

The [money column tests](../tests/MoneyColumnWriteTests.cs) compare 276 INSERT SELECT and UPDATE outcomes across six numeric and Boolean targets. An amount of 2.5 becomes 2 for tinyint, smallint and int, but 3 for bigint. Negative money fails with error 25953 for tinyint before rounding. A numeric target with fewer than four fractional digits truncates the extra digits, so 1.235 becomes 1.23 in numeric(12,2).

The [floating-point comparisons](../tests/MoneyFloatingTests.cs) check 288 results bit for bit across CAST, INSERT SELECT, UPDATE, declared money parameters and addition with a floating-point zero on either side. The CE 4 x64 engine converts the stored integer to double before dividing by 10,000 and narrows the result for real. The x86 engine on x64 Windows matches division with a 64-bit significand followed by rounding to the destination precision. This can change the last bit for large amounts. The managed provider uses this extended calculation for Windows x86 processes except under ARM64 emulation, where the x86 reference matched the x64 results. Other platforms follow the x64 model.

Another 144 predicates check equality in both directions against real and float casts, plus BETWEEN and IN with real operands. CE promotes the money value to the floating-point type for these comparisons. For example, a row with money value 0.0001 satisfies `V = CAST(V AS real)` even though single precision cannot represent that decimal exactly.

A fixed-width nchar field right-aligns the formatted amount. A small negative amount such as -0.0001 formats as -0.00 with the default style. A scalar cast to a text field too short to hold the formatted amount returns an empty string. A column write fails instead. Converting money to datetime uses days relative to January 1, 1900. Out-of-range amounts raise 25926.

### Parameterized writes

The [floating-point parameter tests](../tests/FloatingMoneyParameterTests.cs) compare 224 writes to money. Declared Real and Float parameters round the stored binary value to four decimal places, with exact ties rounded to even. For example, 0.00005 becomes zero through Real and 0.0001 through Float. With AddWithValue, the CLR value converts to decimal first and truncates to four places. A declared Float containing 0.09375 stores 0.0938, while an inferred Double stores 0.0937.

The [floating-point column tests](../tests/FloatingMoneyWriteTests.cs) compare another 340 outcomes across CAST, CONVERT, INSERT SELECT, UPDATE and ALTER COLUMN. The same binary rounding applies to all five. At the upper boundary, a float of 922337203685477.5 fits, while 922337203685477.625 raises error 25901. Both inputs produce the same smaller real value because real has fewer significant bits.

The [SqlDecimal reference](../tests/SqlCe4.wide-writes) records 676 INSERT and UPDATE outcomes across 13 target types, 13 values and two binding modes. Declaring a decimal parameter with precision 38 preserves its SQL scale. For example, writing -0.99999 to money gives -1 with a declared decimal parameter and -0.9999 with AddWithValue. An inferred SqlDecimal with scale 30 can throw OverflowException where the declared parameter succeeds.

The [column write tests](../tests/WideWriteTests.cs) compare 162 INSERT SELECT and UPDATE outcomes for money, int and bigint. Numeric-to-money conversion first reduces the magnitude to 96 bits and the scale to at most 28. When reduction is needed, CE discards up to nine fractional digits together, then individual digits until the value fits. The final rounding to four decimal places uses ties to even. For example, at scale 30, 0.000050000000000000001 becomes 0.0001 but 0.0000500000000000000001 becomes zero.

The [AddWithValue test](../tests/ParameterWriteMatrix.cs) writes 46 values to 13 column types using both INSERT and UPDATE under en-US culture. Each operation runs in a separate transaction. It reads back successful writes and compares rejected writes by CLR exception type or by native error and HRESULT. The [Microsoft SQL CE 4.0.8876.1 reference](../tests/SqlCe4.parameter-writes) contains 598 pairs of outcomes.

**1,194 of 1,196 outcomes match the local CE 4 reference exactly.** For the string `12345678901234567890.123456789012345678` in a float column, even Microsoft CE returned adjacent doubles on different Windows hosts. The Windows CI reference matched the managed result on both INSERT and UPDATE. The test requires the exact bit pattern returned by the host CLR's double parser on both operations.

Direct parameters follow different rules from SQL expressions. For an int destination, decimal parameters `1.5m` and `2.5m` both produce 2. A money destination truncates `-1.23456m` to -1.2345. Numeric text parameters pass through CLR decimal precision. Use a typed `SqlDecimal` to preserve more than 29 significant digits in managed numeric columns. This comparison does not cover every explicit parameter declaration or regional format.

### Parameter widths

The [width comparison](../tests/SqlCe4.width-writes) matched Microsoft SQL CE 4.0.8876.1 on 1,516 INSERT and UPDATE outcomes. The [test](../tests/ParameterWriteMatrix.cs) covers inferred parameters and explicit nchar, nvarchar, binary and varbinary parameters. Destinations include three-unit fixed and variable columns plus ntext and image. It checks padding, truncation, NULL, empty values and markers at and beyond the parameter limits.

- With AddWithValue, a string or byte array longer than the short destination throws InvalidOperationException, even for excess spaces or zero bytes. The managed error omits the input text to keep parameter values out of logs.
- With explicit types, Size can shorten the input before assignment. Fixed-width parameters pad with spaces or zero bytes. If the destination is still too short, CE discards excess padding but reports error 25920 for excess data.
- For ntext and image destinations, an inferred parameter preserved 4,001 UTF-16 code units or 8,001 bytes. A short SQL parameter type with Size zero rejected those inputs. With an explicit positive Size, the short types capped the input at 4,000 code units or 8,000 bytes. Use an appropriate large-value binding for longer data.

[Separate tests](../tests/LargeParameterTests.cs) bind explicit NText and Image parameters with Size zero to their matching column types. Both providers preserve NULL, empty values and payloads up to 16,385 characters or bytes through INSERT, UPDATE, immediate commit, rollback and reopen. A Windows reference process terminated during a separate NText trial with Size 4,000. Positive Size behavior for these declarations remains unverified.

### Explicit parameter types

[All 5,808 typed writes](../tests/SqlCe4.typed-writes) matched Microsoft SQL CE 4.0.8876.1 in the local comparison. The [test](../tests/ParameterWriteMatrix.cs) covers 22 inputs, 11 explicit parameter types, 12 destination declarations and both INSERT and UPDATE. It compares stored values, CLR exceptions and SQL CE error codes including HRESULT. It uses en-US, decimal(5,2) and three-unit string and binary parameters. This leaves other sizes, cultures, dates and GUID declarations outside this matrix.

The declared type affects the value before the destination column does. For example, binding 42 as `SqlDbType.Bit` writes 1 to an int column. Binding 12345 as `SqlDbType.NVarChar` with `Size = 3` writes 123. A money parameter of 2.5 rounds to 2 in an int column and 3 in a bigint column.

SQL CE rejects nvarchar parameters for varbinary columns and varbinary parameters for real or float columns, even for NULL. The native error is 25947 for both commands. INSERT returns HRESULT -2147217891 and UPDATE returns -2147467259.

### Date and GUID parameter conversions

The [date and GUID matrix](../tests/SqlCe4.date-guid-writes) compares 7,400 INSERT and UPDATE outcomes with Microsoft SQL CE 4.0.8876.1. All matched locally. It covers 37 inputs, 10 destination types and 10 binding choices including AddWithValue. The [test](../tests/ParameterWriteMatrix.cs) uses en-US and checks returned values, CLR exception types, native errors and HRESULTs.

- A datetime parameter rounds to the SQL CE time grid before SQL converts it to text. For example, 2020-02-29 at 23:59:59.999 becomes midnight on March 1. Passing `DateTime.MaxValue` returns error 25933.
- An explicit nvarchar parameter assigned to uniqueidentifier accepts the 36-character hyphenated GUID or its 38-character braced form. SQL CE consumes that prefix even when more text follows. It rejects the compact 32-digit form with error 26306. For strict input validation, use `Guid.TryParseExact` before binding.
- A datetime parameter cannot be assigned directly to a varbinary column. A uniqueidentifier parameter can. Unsupported type pairs return error 25947 even for NULL.

### Text to numeric

Text conversions to numeric count up to 38 digits before rounding to the destination scale. Leading integer zeroes do not count toward that limit. Fractional zeroes do. The parser accepts a leading sign, a decimal point and surrounding spaces. A grouping comma or exponent produces error 26306. Empty text produces error 25906. Use `GetSqlDecimal` to read the declared precision and scale, including values outside the CLR decimal range.

The [numeric test](../tests/TextConversionMatrix.cs) compares 129 strings across six declarations through CAST, CONVERT, ALTER COLUMN, INSERT, UPDATE and INSERT SELECT. The [SQL CE 4.0.8876.1 reference](../tests/SqlCe4.numeric-text) stores one expected outcome per input and type because all six operations agreed. Of 4,644 comparisons, 1,626 matched on value, precision and scale. Another 3,006 matched on native error and HRESULT.

In the 12 remaining cases, rounding `'9.995'` or `'-9.995'` to numeric(3,2) exceeds the declared precision. Microsoft accepts the conversion and throws `OverflowException` on read. Managed rejects the conversion with error 25901 before storing an unreadable value. Two of these cases also appear in the ALTER COLUMN comparison. Direct parameter binding and implicit predicate conversions are outside this test.

For mixed arithmetic, the schema can describe a larger numeric type than the row value. In `CAST(1 AS bigint) / CAST(1.23 AS numeric(12,2))`, the schema reports numeric(38,16), while `GetSqlDecimal` returns 0.813008 with precision 9 and scale 6. The [372-expression comparison](../tests/NumericComparison.cs) checks numeric value precision and scale separately from schema metadata.

### Text to floating point

The [floating-point comparison](../tests/TextConversionMatrix.cs) covers 336 inputs converted to real and float through CAST, CONVERT, ALTER COLUMN, INSERT, UPDATE and INSERT SELECT. The reader preserves negative zero, including through typed getters. For real, the provider parses a double before narrowing it to single precision.

The two [Microsoft SQL CE 4.0.8876.1 runs](../tests/SqlCe4.floating) produced different results on 294 of 4,032 cases. Both used the x86 provider. The tests compare the managed provider in both cultures on each platform.

| Reference environment | Identical IEEE 754 bits | Matching native error and HRESULT | Differences |
| --- | ---: | ---: | ---: |
| Windows build 26100, x64, en-US | 2,832 | 1,200 | 0 |
| Windows build 26200, ARM64, de-DE | 2,802 | 1,068 | 162 |

The parser tries US English number syntax first, then the current culture. The 132 cases marked `de-DE` include euro signs and separators accepted by the German fallback. Direct parameter binding and other regional settings need separate comparisons.

The 162 cases marked `alternate` involve extreme exponents. The second Microsoft run returned a tiny nonzero number for 90 conversions of zero, reported overflow for another 36 and rounded 36 results near `1e-307` or `2e-307` one representable double away from the first run. The reason for the difference between hosts is unconfirmed. Managed preserves signed zero and uses CLR rounding on both. The native test checks the entire set of 162 against one observed behavior per run.

### Text to integers

The target type determines which text SQL CE accepts. For example, `CAST('1e2' AS int)` returns 100 and `CAST('25e-1' AS smallint)` rounds to 2. A decimal point causes a conversion error even for `'1.0'`. The bigint conversion rejects exponents but accepts a sign alone as zero. For bit, `'2'` is true while `'-1'` raises error 26306. For tinyint, `'-1'` raises the sign mismatch error 25953.

The [text conversion test](../tests/TextConversionMatrix.cs) covers 205 strings, five targets (bit, tinyint, smallint, int and bigint) and six operations (CAST, CONVERT, ALTER COLUMN, INSERT, UPDATE and INSERT SELECT). Across 6,150 comparisons against the [Microsoft SQL CE 4.0.8876.1 reference](../tests/SqlCe4.integers), both providers returned 2,052 matching values and CLR types. They rejected 4,098 inputs with matching error codes and HRESULTs. The write tests reuse the ALTER result for each input because Microsoft returned the same HRESULT on those four paths. CAST and CONVERT can return a different HRESULT for the same native error.

Use ASCII digits for portable imports. For example, both providers convert the fullwidth digit one (U+FF11) to 65249 when targeting bigint. The tests cover selected Unicode inputs and exponent boundaries. They do not establish parity for every locale, high-precision exponent or direct parameter conversion.

### Text to money

Use a typed money parameter for monetary amounts. SQL CE interprets `'1,5'` as 15, even on a system where the decimal separator is a comma. A period separates the fractional part. A leading symbol such as `€`, `£` or `¥` is accepted without converting currencies. A trailing symbol, a trailing sign or parentheses around a negative amount produce error 25906. Text with more than four decimal places follows the signed rounding rule described [above](#alter-column-conversions).

The [money test](../tests/TextConversionMatrix.cs) compares 244 strings through CAST, CONVERT, ALTER COLUMN, INSERT, UPDATE and INSERT SELECT. With nchar(50) as the source column, both providers returned 864 matching amounts and rejected 600 inputs with matching native errors and HRESULTs. The [reference](../tests/SqlCe4.money) uses U+ labels for non-ASCII and control characters.

Whitespace handling depends on position. Before the amount only ASCII spaces are skipped. After the amount CE accepts tabs and nonbreaking spaces, including U+180E in its whitespace set while excluding U+0085 and U+200B.

The second pass uses nvarchar(50) and updates from a column. Each sample is shorter than the declared width. For example, `INSERT INTO Prices SELECT V FROM Samples` can fail with error 25906 where inserting the same text as a literal succeeds. Both providers returned 288 matching amounts and 1,176 matching errors. The two passes share the CAST and INSERT literal cases. Direct parameter coercion and other database locales are outside this comparison.

### Other DDL and query forms

The reference rejected the tested CHECK constraint, TRUNCATE TABLE and ALTER TABLE RENAME TO syntax with error 25501.

Parentheses group UNION operations at the start of a statement, between branches and inside IN or EXISTS. The managed parser limits nesting to 64 levels. Trailing ordering and paging apply to the complete expression. Tests check the placement of duplicate removal and reject an ORDER BY inside a grouped branch.

Derived tables support nested SELECT, JOIN, GROUP BY, TOP, paging and UNION. The shared tests check missing and duplicate column names, required aliases, base column metadata, an update through reordered columns and a parameterized delete followed by rollback. Correlated derived tables inherit outer values on each evaluation. Writable joins, more complex cursor shapes and metadata across multiple base tables remain open.

UNION and UNION ALL support up to 1,024 SELECT branches with a nesting limit of 64. Shared tests cover mixed operators, multiple columns, case-insensitive duplicates, NULL, empty inputs, integer, bigint, text and decimal conversion, trailing ordering and paging, IN, correlated EXISTS, cursor restrictions and atomic INSERT SELECT. The managed provider uses the first projection for names and converts rows before duplicate removal. Additional type combinations, expression ordering and collation-specific differences remain open. The display label generated for an unnamed expression is not an alias.

For an unordered UNION ALL, a forward reader converts projected fields to the common result type when accessed. A caller can skip a failing field and continue reading. IsDBNull also accesses the field. Sorting and duplicate removal require conversion before the first row can be returned. Shared tests check the timing of conversion errors and compare schema, row count and error codes for 722 combinations over 19 column declarations.

With ExecuteResultSet and ResultSetOptions.None, an unordered UNION ALL also converts fields on access. Insensitive and scrollable cursors fetch the first row at open and convert subsequent rows during navigation. If Read encounters an invalid conversion, the current values become unavailable. The next Read can advance to the following row. Rebinding clears the managed cursor's previous rows and field values. In reuse tests, CE 4 sometimes repeated cached field values.

In mixed chains, duplicate removal requires conversion of its own inputs. For example, in `A UNION B UNION ALL C`, an invalid value in C can still be skipped by a forward reader. A final ORDER BY requires conversion across the entire chain. The Windows comparison exercises 640 four-branch cases with different groupings, error positions and cursor options.

An outer query can skip unused UNION ALL fields and filter rows before converting the selected values. For example, `COUNT(*)` can succeed where `SUM(d.v)` encounters a conversion error. A forward reader can resume after a failed filter or scalar aggregate input. An INSERT SELECT must convert every selected value before publishing any rows. Shared tests cover atomic failure and 180 comparisons of projections, filters, joins, ordering and aggregates. The timing of errors in more complex join plans and repeated navigation failures still needs verification.

For an ungrouped aggregate such as `SELECT COUNT(*), SUM(10/V) FROM Items`, a forward reader reports input failures through Read. On recovery CE restarts all running totals from the first accepted input. For example, reading 5, 2, 0, 1 in that order raises a division error and then returns a count of 2 and a sum of 12. The contribution from the second input is lost. ExecuteResultSet reports the first failure when opening the cursor. The [aggregate tests](../tests/AggregateTests.cs) cover computed inputs, conversions, running totals, multiple failures and an empty set of accepted rows.

For `SELECT G, SUM(10/Id), COUNT(*) FROM Items GROUP BY G`, the same restart rule applies within a group. Before any group completes, Read can skip failing inputs and even an entire group with no accepted inputs. Once a group completes, a failure on the first input of the following group repeats on every Read.

A separate sort can surface the error before the first result. An index on `G DESC` can let CE return groups in descending order and report an error as the reader reaches the affected group. Tests cover forward readers and result sets with both index directions.

With an index on `(G DESC, Id)`, the tested queries group by either `G, Id` or `Id, G` in descending G and ascending Id order. When grouping by G alone, the trailing Id key can change which input fails first. Comparisons include equality and range filters, a covering index and an aggregate over a column outside the index.

The [competing index tests](../tests/AggregateTests.cs) cover integer, nchar, nvarchar, numeric (including precision 35), real, float, datetime and varbinary range bounds. For example, with `(G)` created before `(G DESC, Id)`, CE used the first index for an unfiltered grouping and the second for `WHERE G >= 2`. When the indexes start with different columns, the managed provider compares range bounds with available index extrema to choose a scan. This approximates the observed plans. Other data distributions, column types and uncommitted batches can produce different choices. Use an explicit ORDER BY when the application requires a particular output order. Absolute cursor navigation and the GROUP_CONCAT extension need separate validation.

Command preparation checks for an open connection. CE 4 defers validation of empty text, mixed parameter styles and missing tables until execution. The managed provider caches tokens after successful tokenization, scoped to one command. Changing the command text or type discards the tokens. Each execution binds the current parameters, resolves the current schema and starts with a new ordinal and timestamp. This cache does not store a compiled query plan.

Shared command tests cover defaults, zero-only timeouts, unsupported command types, invalid update row sources, late validation, named and positional parameter changes, switching from direct access to SQL text, and reading an open cursor after command disposal.

On little-endian runtimes with hardware acceleration, checksums for page payloads and index keys from 128 through 4,096 bytes use vector arithmetic. Remaining bytes and other input sizes use the scalar calculation. The managed test compares random and all-ones inputs at each length from 0 through 4,098 with an independent weighted sum. Run `dotnet run -c Release --project tests -- --checksum` for this check alone.

The new heap extension comparison starts with 155 native rows and a cleared free-page hint. An immediate transaction appends row 156. The test compares the resulting physical pages, including the new heap page, allocation maps and previous generation, with the same header exclusions as the other physical comparisons. It runs with and without encryption.

Plain and encrypted autocommit tests append 16 rows to a 2 MiB file with unused extents. The narrow case fits on one page. A second case starts with 35 wide rows and requires an additional page per insert in a heap with a bitmap directory. A second connection checks the row count after every insert. An index reader opened before the inserts can still seek the original last key and cannot see the new keys. A fresh reader on the same connection can seek the final inserted key. A new connection using the wrong password fails with error 25028 while the encrypted database is still open. After the first insert each call must allocate less than the file size on the calling thread. The test closes both connections and verifies every key after reopening. The bulk benchmark separately compares 2,000 inserts from identical starting files with final close included.

### Locking reads

[Two-connection tests](../tests/LockHintTests.cs) select row 1 by integer primary key in an explicit transaction. Both providers allow a plain read and an update to row 2 with `UPDLOCK`, `ROWLOCK, UPDLOCK`, `HOLDLOCK` or `XLOCK`. An update to row 1 times out with error 25090. Two update reservations conflict. A shared HOLDLOCK can coexist with an update reservation. TABLOCK or PAGLOCK with UPDLOCK blocks both updates in this two-row test. Managed treats page hints conservatively as table scope. Complex predicates and forced indexes can also widen the lock.

Microsoft CE 4 rejects the following [managed extensions](../README.md#reserving-work-across-connections).

| Read | Conflict handling |
| --- | --- |
| `FOR UPDATE` | Wait up to Default Lock Timeout, then fail with 25090. |
| `FOR UPDATE NOWAIT` or `WITH (UPDLOCK, NOWAIT)` | Fail immediately on conflict without partially reserving the result. |
| `FOR UPDATE SKIP LOCKED` or `WITH (UPDLOCK, READPAST)` | Skip other writers and update or exclusive reservations, then reserve the selected rows together. |
| `WITH (READPAST)` | Skip busy rows without reserving them. |
| `WITH (NOWAIT)` | Fail immediately on a conflicting writer or exclusive reservation. Compatible update reservations allow a plain read. |

Use ExecuteReader or ExecuteScalar with a single base table and a single INT or BIGINT primary key. Direct columns, WHERE, ORDER BY and TOP are supported. Skipping can buffer all candidates even for TOP (1). A table-wide update reservation can leave no eligible rows. A reservation does not guarantee a later write can proceed if another transaction holds a shared lock or a conflicting index lock.

Reservations require an explicit ReadCommitted transaction. Plain NOWAIT and READPAST also work in autocommit. Use either the suffix or table hints. The hints allow ROWLOCK and optional UPDLOCK. Combining NOWAIT with skipping is invalid. Joins, subqueries, computed projections, grouping, windows, DISTINCT, OFFSET and updatable result sets are outside this scope. Coordination is process-local and adds no SDF metadata.

### Lock escalation

[LockEscalationTests.cs](../tests/LockEscalationTests.cs) runs the same two-connection transactions against Microsoft CE 4 and the managed provider. The first open sets `Default Lock Escalation` even if the second connection requests a different value. Each table has its own count. These are the first accesses that blocked a disjoint peer operation in the tested schemas.

| Access within a transaction | Threshold 50 | Default 100 |
| --- | ---: | ---: |
| RepeatableRead by successive integer primary keys | 47 | 97 |
| Updates by successive integer primary keys | 47 | 97 |
| RepeatableRead forward scan, rows fetched | 48 | 98 |
| Unfiltered COUNT(*) on a table with a primary key, rows in table | 47 | 97 |

Repeated hits on one key do not accumulate separate locks. Missing keys do not count. A mix of reads and updates can trigger an exclusive table lock. If another reader prevents escalation, the tested writer continues with individual locks and retries after 71 more keys. A shared table lock blocks inserts. Upgrading it to an exclusive lock can time out with native error 25090 until another reader releases its locks.

The comparison covers INT and BIGINT primary keys, rollback, commit, blocked promotion and retry. Broader predicates, joins, index hints and cursor operations can take coarser locks.

### Parallel updates

[ParallelUpdateTests](../tests/ParallelUpdateTests.cs) runs the same two-connection scenarios against Microsoft CE 4 and the managed provider. Two transactions update different integer primary keys on the same page. Each sees its own changes and the committed values for other keys. The tests cover both commit orders, a same-key timeout, a peer autocommit followed by rollback, and reopening the file. On an encrypted table with BIGINT keys, two text updates succeed concurrently. Adding a secondary index on the text produces a timeout on the tested index page. The second update succeeds after the first commit.

The managed provider allows overlapping SQL updates with one simple non-key assignment and an equality filter on every part of a primary key made up of INT, BIGINT, NVARCHAR or UNIQUEIDENTIFIER columns. Use Guid parameters for UNIQUEIDENTIFIER columns. The shared tests for single NVARCHAR and UNIQUEIDENTIFIER keys cover child inserts, peer writes, commit replay and RepeatableRead. They include an escaped apostrophe and case-insensitive text matching. It uses a per-session list of encoded row changes. When another session commits, it looks up each row again, checks the previous bytes and applies the saved replacement to the latest image. Publication stays serialized. Managed tests also exercise simultaneous commits, rolling back to a savepoint after a peer commit and switching to a table-wide update.

A transaction can also delete a different key after a peer has staged a simple update. Both commit orders preserve the change and the deletion. In the reverse sequence, Microsoft blocks the update on the index page touched by the delete. The managed provider reserves the entire primary index against subsequent writers until the deleting transaction ends. This can cause extra waits on multi-page indexes.

A single-row `INSERT ... VALUES` can follow a pending update or overlap an insert into another eligible table. Both commit orders preserve the insert and the update. Inserting a key that a peer is updating returns duplicate key error 25016. Once an insert has reserved the primary index, another insert or update on the same table waits. As with deletes, this reservation covers every page of the index. Databases with the managed view or trigger catalog use the exclusive writer for inserts.

The two-connection tests include INT and descending BIGINT identity columns. When a transaction holds the index after generating an identity, a competing single-row SQL insert can reserve its value before waiting. With seed 11 and increment 3 the first writer gets 11, the waiter reserves 14 and the first writer gets 17 on its next insert. The waiter uses 14 after the commit and the next insert receives 20. Both providers expose the reserved value through `@@IDENTITY` even after a lock timeout. A rollback keeps consumed numbers and preserves other sessions’ commits. A managed savepoint test also checks that rollback cannot reclaim another session’s reservation. The comparison covers index contention between ordinary inserts. Other lock types, reseeding during contention and abandoned sessions remain unverified.

The managed test inserts 9,000 rows, observes three commits on another table and rolls back an extra insert to a savepoint. After an immediate commit, both providers perform enhanced verification and check every key and value in the resulting file. The transaction retains the encoded rows for replay, sharing the packed blocks used for large batches. SQL expressions and defaults are evaluated only once.

Tables with secondary indexes support the same operations. A point update compares the encoded index keys before and after the assignment and reserves only indexes with changed keys. Different rows can be updated through different secondary indexes in either commit order. An unchanged key such as `SET X=X` leaves its index available. Single-row SQL inserts and deletes by primary key check the secondary index ranges already held by peer updates. The provider compares the encoded values to account for column conversions and padding.

The shared test covers a unique index and a descending composite index. When two sessions assign the same unique value to different rows, the second waits for the first to commit and then reports duplicate key error 25016. Both providers seek the new keys and check that the old keys are absent. Microsoft also checks the final rows and runs enhanced verification on the managed file. For updates, the provider reserves the leaf ranges covering the old and new index keys. The ranges use encoded separator keys so that a peer commit can rebuild the tree without invalidating the lock identities. A key equal to a separator can reserve both neighboring ranges. After an insert or delete takes the primary index lock, later writers can be blocked even on distant keys.

The [4,096-row test](../tests/ParallelUpdateTests.cs) builds the primary and unique secondary indexes after inserting the data. A change at one end of the secondary index permits updates at the other end. Moving a key across the tree blocks updates at both ends while permitting a peer to commit in the middle. Both providers check commit order, rollback, and the absence of stale keys. Microsoft CE also seeks the managed file after enhanced verification.

The order of operations affects the outcome. On that same table, a pending delete or insert blocks a distant update and delete. Starting with a secondary index update instead permits an insert or delete on a distant leaf while an overlapping operation times out. Both autocommit and explicit inserts can wait for a unique value that another transaction is releasing. The provider checks uniqueness against the newly committed image while retaining the original encoded row. Native checks seek the reassigned keys and confirm the deleted key is absent.

The access plan matters. In a separate Microsoft CE run with the primary key defined before loading the same rows, an update blocked even a distant writer with a table lock. The managed provider does not reproduce every optimizer decision or physical split boundary.

A foreign key does not by itself require an exclusive writer. Two sessions can change ordinary columns on different parent and child rows, even with ON UPDATE CASCADE. For a single INT or BIGINT foreign key referencing the primary key, an insert into a child table or a change to the reference protects the new parent row. A concurrent update of that parent waits. The old parent remains available, and assigning NULL takes no new parent lock. An explicit transaction holds the lock until commit or rollback. An autocommit statement releases it when the statement ends.

The two-connection comparison covers concurrent changes to parent and child rows, a child insert, reassignment, rollback, timeout in both directions and rejection of an unknown parent with error 25026. A subsequent parent key change cascades to the merged rows. Microsoft reads the resulting join from the managed file.

The shared tests also cover a two-column foreign key referencing a unique pair. The provider looks up the pair in the parent index and locks the matching BIGINT primary key. A partially NULL pair requires no lookup. When the foreign key references a composite primary key directly, both the parent update and the child reference use the encoded primary index key to identify the lock. A hash collision can cause an extra wait. The provider uses the full key and original row bytes to validate a change during replay. For a reference through an alternate unique index, the provider follows the index pointer and decodes only the primary key columns. The shared tests cover a unique INT reference to a parent with an NVARCHAR and BIGINT primary key. They verify reassignment, insert rollback, both directions of lock conflict and independent updates. Unsupported key types and unknown text sort weights can still require a shared table lock.

For a primary key on (Area NVARCHAR, N INT), the same tests run on both providers. A child reassignment to ('North', 2) blocks an update to ('NORTH', 2) in the default case-insensitive database but permits an update to ('North', 1). A parent update also blocks a competing child reference. The tests check parameter truncation, reversed predicate order, partial keys, OR predicates, rollback, peer commits, RepeatableRead and rejection of a missing pair. Only equalities joined by AND that cover every key column exactly once qualify for this narrower lock. Other predicates can lock the entire table.

Two rows in a self-referencing table can point to the same parent concurrently. The comparison includes a row referencing itself and a second insert referencing an earlier row in the same transaction. Both providers read back the links after a peer commit. Inserts into a parent with external dependents, self inserts referencing an alternate key and wide numeric references still use the exclusive writer.

#### Concurrent cascades

For a single INT or BIGINT primary key or a supported composite primary key, a point update or delete with direct CASCADE, SET NULL or SET DEFAULT relationships can run alongside writes to unrelated tables. The parent index remains protected until transaction completion. The provider replays the original encoded parent edit and its referential actions on the latest committed image, preserving independent writes without evaluating the SQL assignment again.

For an update with an unindexed foreign key and an integer child primary key, only matching child rows need write locks below the escalation threshold. A peer can update an unrelated child value or insert a NULL reference. A non-NULL reference waits for the parent change. After commit the new key is available and the retired key fails with error 25026. A cascading delete with matching children reserves the child table. When ON DELETE uses SET NULL or SET DEFAULT, the child rows remain in the table and receive new foreign key values. On an unindexed foreign key, unrelated child rows can still be updated. Tests cover a literal integer default, NULL, rollback and both commit orders.

The two-connection tests compare both commit orders, rollback, competing parent and child writes, a waiting insert and a waiting reassignment with Microsoft CE 4. Native verification reads the surviving children and the unrelated table from the managed file. Tests also cover a three-table chain where the middle table uses its foreign key as its primary key. Deleting the parent with SET DEFAULT changes that key and triggers ON UPDATE CASCADE in the last table. Unrelated rows there remain writable.

The [two-connection tests](../tests/ParallelUpdateTests.cs) also cover a primary key on (Area NVARCHAR, N INT). Updating either part or both parts in one SET clause with ON UPDATE CASCADE protects matching children. The tests change both parts in opposite assignment orders and verify the resulting pair after commit and rollback. A child update can assign an ordinary column and both parts of the foreign key together. The lock check uses the final pair. Other children remain writable when they share only one part or have a partially NULL reference. The provider compares the complete encoded foreign key using the parent index collation. A competing reference waits for the parent transaction. After commit, the new pair is accepted and the retired pair fails with error 25026. ON DELETE CASCADE blocks writes to the whole child table while unrelated tables remain writable. Both providers verify commit, rollback and reversed predicate order.

A child table can have separate foreign keys to different parents. The two-connection test changes a team key with ON UPDATE CASCADE. Another session can reassign the site of an unaffected row while a site change on the cascading row times out with error 25090. A single UPDATE assigning both foreign keys protects both new parent rows and leaves the previous site writable. The test also covers ON DELETE SET NULL, both commit orders and rollback.

The [shared foreign key tests](../tests/SharedForeignKeyTests.cs) cover two references that use the same child column. When ON UPDATE CASCADE moves a matching child, both providers protect the new key in the second parent table. The previous key remains writable. A missing second parent causes error 25026 and leaves the original rows intact. With no matching child the second parent stays writable. The tests also cover a shared pair of columns referenced in reverse order.

The concurrent point writer requires equality predicates on every primary key column. Nested scalar assignments such as `SET Label=UPPER(SUBSTRING(Label,2,3)), V=(V+?)*2 WHERE Id=?` can run alongside changes to another row. Subqueries in assignments still use the general writer.

The [partial overlap test](../tests/PartialReferenceTests.cs) updates a team ID referenced by both Team and (Team, Site). The provider combines the new team ID with each affected child's site. It protects the two matching destination pairs while a third site remains writable. A NULL site skips the pair lookup, but the child row still receives the new team ID. If one destination pair is missing, the entire statement fails with error 25026. The managed provider scans the protected children again after evaluating the assignment, reusing a single row buffer.

The [alternate key test](../tests/AlternateReferenceTests.cs) references a second parent by a UNIQUE column. A reference to RefNo 9 protects the row with primary key 104, which owns that value. A peer can still update the row with primary key 9. Both providers check the conflict in either order, rollback, commit and release.

The [alternate key cascade test](../tests/AlternateOriginTests.cs) updates a UNIQUE column by primary key. While that value moves, the other session can edit ordinary columns on a different parent or an unaffected child. A new non-NULL reference waits for the move to finish, including when it requests a different value. After commit a waiting assignment to the new value succeeds and one to the retired value fails with error 25026. A cascading DELETE reserves both tables but still allows unrelated writes.

The [unchanged key tests](../tests/UnchangedKeyTests.cs) compare 48 paired commits across eight SET forms, two transaction orders and three competing writes. A point update first protects its parent row. Once the assignment is evaluated, the managed provider compares the encoded index keys. An unchanged alternate key does not reserve the child rows. The comparison also changes a separate indexed column, checks conflicts on the same parent and verifies rollback.

The [two-reference test](../tests/MultiplePathTests.cs) uses two foreign keys from one child table to the same parent key. Both providers reject two ON UPDATE CASCADE paths with error 25083. With one ON UPDATE CASCADE and one NO ACTION constraint, the latter can prevent the parent update with error 25025. An unaffected child remains writable when the move is allowed.

The [indexed cascade test](../tests/IndexedCascadeTests.cs) updates a parent with two matching children. Both providers allow changes to ordinary columns on other child rows and block changes to the foreign key index, including inserts and deletes. When no children match, a peer can insert and delete a row with a NULL reference. The test reopens the file and seeks the old and new index keys.

The [index leaf test](../tests/CascadeLeafTests.cs) uses 4,200 child rows. A direct ON UPDATE CASCADE from 100 to 40001 protects both the source and destination index ranges. A competing delete in the middle succeeds. A change to NULL can conflict with the first leaf even if the previous key was on a distant leaf. Both providers reopen the file, check all child rows and seek the affected index keys. The [SET NULL and SET DEFAULT tests](../tests/DefaultLeafTests.cs) check the same behavior when deleting a parent. With a default of 40000, the destination conflicts near 40000 and a NULL insert succeeds. SET NULL protects the first leaf instead.

The [three-table test](../tests/IndirectLeafTests.cs) propagates a changed integer key through a middle table whose primary key is also its foreign key. A delete on a distant leaf succeeds in either order. The reverse order optimization applies to a single indexed point delete in an explicit transaction. Mixed writes, generated defaults and unknown destinations can still require broader locks.

The [duplicate-key test](../tests/DuplicateLeafTests.cs) moves 1,601 of 5,800 rows sharing one key with lock escalation set to 20,000. Both providers block distant index edits while allowing unrelated data updates. Managed conservatively reserves the affected indexes for more than 677 matches when all affected index keys consist solely of the same integer foreign key. This is a leaf capacity bound, not a measured Microsoft escalation threshold. Page splits and smaller duplicate groups can still produce different conflicts.

Concurrent cascades across shared columns require a direct ON UPDATE CASCADE and a child primary key separate from the shared columns. Schemas with tracking, computed columns, rowversion or large values can still require exclusive writes.

The provider uses one writer per file for other statements and for tables with large-value columns or rowversion. Change tracking also disables concurrent writes. These restrictions can block independent writers that Microsoft would allow.

## 0.1.0-preview.5

A shared test runs on CE 4 and the managed provider with both the default and an explicit Flush Interval. It checks bounds, visibility across two connections, rollback, an empty immediate transaction, a writing immediate commit, final close and a timed flush. The timer test opens the file with a one-second interval and writes through a second connection requesting 60 seconds. It closes the first connection and checks that the original schedule remains in effect. Windows tests compare file fingerprints while the database is open. A managed Windows test blocks replacement at final close and verifies recovery on retry. Another test blocks a background write, observes FlushFailure, commits a new value through a peer and checks the automatically retried image on disk. A process termination test confirms that a deferred commit can be visible in memory and still be lost before publication. The managed SynchronousWrites switch provides the previous per-commit publication behavior.

The plain and encrypted point-write tests check reads on the same connection after rollback. For ten indexed updates or deletes against the 2,000-row fixture, allocations must stay below twice the file size per statement. This includes the encoded copy and excludes commit. The Windows publication test modifies the last byte of a staged image with a partial final read block and checks rejection and cleanup.

Indexed DELETE tests remove adjacent keys through the primary and descending secondary indexes of a 2,000-row table. Six logical pages change in this fixture. CE 4 verifies both plain and encrypted files, checks every remaining row, reinserts both keys and verifies the result. Managed tests reopen both files.

Physical comparisons start both providers with copies of native eight-row and 156-row files. Two deletes in one transaction remove a duplicate secondary key and then a distinct one, using either Immediate or Deferred commit. Immediate updates replace a text field with an equal, shorter or longer value or clear it to NULL. On the denser file, tests force compaction, move a second record after the first moved out of slot order, and split a growing record across two existing pages. Immediate inserts append a key, repeat a nonunique secondary key, insert before the first primary key, or append two rows in one transaction. Another test inserts one row without an explicit transaction. Each of the fourteen cases runs on plain and encrypted files.

The multi-map tests create 6,400 indexed rows with 980 Unicode characters each. Eleven transactions cover updates within one map, immediate and deferred updates across three maps, repeated writes to one page, deletes and an append. Two successive updates free either 62 or 64 bytes to check the free-space directory threshold. Other cases shorten a continuation, collapse a row into its head or delete a row spanning two full pages. The test independently resolves all map addresses, checks the changed page count, runs enhanced verification and reads every ID and value in both generations.

The tests compare every physical page including the active and inactive copies, both levels of allocation maps and the header. The only exclusions are the header checksum and the four-byte counters at offsets 512, 520, 524, 528, 532, 536, 544, 548, 552, 556, 560, 584 and 588. These native activity counters differ and affect the checksum. The tests verify the published file and read the row by indexed ID. They also restore the old header over the new image, run enhanced verification and read all original rows. This simulates the state before switching maps. A separate [interrupted header test](storage.md#interrupted-headers) compares open, verification and repair across six byte boundaries. General whole-file equality remains unverified.

Shared binary literal tests cover empty, odd-length and mixed-case hex input, metadata, concatenation, numeric arithmetic, LEN, DATALENGTH, SUBSTRING, defaults, inserts, updates and oversized writes. The conversion tests feed known bytes directly into CAST and CONVERT, including negative numbers, GUIDs, zero-terminated Unicode, numeric sign and scale, and invalid datetime ticks.

With the tested CE 4 table, a scan matches both 0xDEAD and 0xDEAD00 for equality and IN against 0xDEAD. Adding an index on that varbinary column reduces both counts to one. The inequality predicate still excludes both. The managed provider uses the leading index column to distinguish those cases. This approximation does not model every native plan choice, including joins, composite indexes, and filters on expressions. Binary inputs to other text functions and malformed numeric byte strings still need broader comparisons.

Indexed UPDATE tests create a 2,000-row table with an integer primary key and a descending unique bigint index. They check additional predicates, missing keys, key changes, duplicate rejection, growth to a spanning row and rollback. Updating two neighboring rows through different indexes must change exactly one logical 4 KiB heap page. CE 4 verifies the encrypted and plain files, checks every row in descending order and performs another update. Managed tests reopen both files. A separate allocation check compares ten parameterized updates using Id with the equivalent scan using Id + 0. It repeats the comparison with ten updates to a single 2,900-character Unicode value spanning multiple pages. Both comparisons exclude commit time and require fewer allocations for indexed updates.

With synchronous publication enabled, the append test starts with 2,000 rows, an identity primary key and a descending unique index. It compares twelve individual inserts against the same operations in separate transactions on a copy reopened before each insert. The transaction path decodes all existing records to validate unique keys. On Windows the files are compared after every insert. All platforms compare both files after close. The test repeats with encryption, measures managed allocations, exercises an out-of-order key and checks duplicate rejection, identity consumption and a concurrent connection's intervening delete. Elapsed time is diagnostic only. The native interop suite verifies and extends a multi-level index after individual inserts.

A SELECT can seek a single-column unique integer or GUID index for a positive equality with a non-null constant or parameter. The query rechecks the full predicate on selected records. Simple read-only subqueries can use the same path. Result sets, joins, INSERT SELECT and tables with staged inserts retain the scan path. The SQL allocation regression test rebinds a parameter over a table with 768,000 bytes of text and checks that average allocations stay below 384,000 bytes per lookup.

Simple forward reads such as `SELECT Id, Label FROM Parts WHERE Id >= @lo AND Id < @hi` can reuse a column binding for the same database snapshot. Each execution reads both bounds again and creates an independent reader. The cache holds one binding per snapshot and does not store parameter values. Changing the projection, comparison operators or table definition requires a new binding. After dropping and recreating a table, the managed provider also refreshes the original command. In the CE 4 comparison that command retained the old field type and reported a missing index on read. Creating a fresh command after DDL works with both providers.

CAST and CONVERT share target type parsing with table definitions. Both participate in nested expressions, grouping, filters and writes. The shared suite compares integer, real, float, numeric, money, bit, datetime, GUID, Unicode and binary conversions with CE 4. It checks sizes, precision, scale, NULL propagation, rounding, integer truncation, parameter inference, byte order, fixed-width padding and conversion errors. Gregorian date tests include styles 103, 104, 109, 112, 121 and 126.

The binary conversion suite checks 816 exact byte sequences against the same vectors on both providers. It covers 17 input expressions converted to binary and varbinary at every length from 1 through 24. Examples include integer 16909060 (01 02 03 04), Unicode A followed by Greek omega and a CJK character (41 00 A9 03 2D 4E), signed numerics, datetime and GUIDs. An independent test inserts raw bytes through parameters and converts the stored columns to int, nvarchar and numeric. These rules describe SQL expressions. The SDF row format has its own encodings.

Coverage does not extend to every source and target pair. In particular, long values, malformed binary input, culture-dependent parsing, two-digit year cutoffs, non-Gregorian styles, extreme numeric precision and provider-specific parameter types need further comparisons. Unknown datetime output styles currently produce an empty string. Implicit conversions outside CAST and CONVERT follow the rules of the enclosing expression.

The [money tests](../tests/MoneyFloatingTests.cs) compare 231 results from SQRT, SIN, COS, ATN2 (both argument positions), LOG, LOG10, TAN, ATAN and COT with the same expressions after an explicit cast to float. The tests compare the bits on the same host because math libraries can differ across platforms.

Another 72 checks cover POWER with exponent one, RADIANS and DEGREES. These functions return money for a money input. The tests compare the result in units of 0.0001 or check overflow 25901 against an explicit conversion back to money. For example, DEGREES applied to 0.1000 radians returns 5.7296.

The shared math suite checks 22 functions in projections, filters, aggregate arguments and updates. It compares CLR result types, numeric precision and scale, nullable inputs, bigint values beyond exact double precision, integer and decimal powers, rounding and truncation. It also checks conversion, domain, division by zero, overflow and binding errors. SQL CE 4 rejects SQUARE, CEIL and ATAN2. Use POWER, CEILING and ATN2.

Seeded RAND tests compare reference sequences, including zero and negative seeds, with a tolerance of 1e-13. Unseeded RAND uses a managed initial seed and caches each occurrence for the statement. Sequence equality across separate statements, evaluation order in complex queries and bitwise agreement for transcendental functions are unverified. Extreme floating-point rounding lengths and conversions near money and bigint limits need further comparisons.

Shared tests compare scientific notation in projections, arithmetic, date expressions, column defaults, inserts, updates and predicates. A missing exponent after E or its sign is treated as zero. Overflow reports error 25509 with the unsigned literal. The tests distinguish ORDER BY column numbers (25547) from constant expressions (25637) and check the position of the offending expression. Floating-point parsing uses the CLR and has not been compared across all subnormal values or rounding boundaries.

### Datetime conversions

Shared CE 4 tests cover DATEPART, DATENAME, DATEADD and DATEDIFF, including date part aliases, datetime precision, month ends, grouping, parameter binding, writes and errors. Coverage focuses on English names and Gregorian US and ISO input. Numeric literals use the 1900 epoch. Both engines convert -0.25 to 1899-12-31 17:59:59.997. Tests also compare integer and decimal range checks. Direct parameters use the inferred argument type, so passing a Double as a date raises InvalidCastException.

The [text write test](../tests/TextConversionMatrix.cs) also checks 110 date strings across six operations, including ALTER COLUMN, INSERT, UPDATE and INSERT SELECT. All 384 returned dates and 276 errors matched. Its CAST cases overlap the following comparison.

The [datetime test](../tests/DateConversionMatrix.cs) runs 1,409 CAST and CONVERT expressions against [SQL CE 4.0.8876.1 reference results](../tests/SqlCe4.dates). Both providers returned the same 784 values and rejected the same 625 inputs with matching native error numbers and HRESULTs. The test covers 40 style codes in both directions, including rejected formats. For example, style 1 reads `03/04/49` as March 4, 2049 and style 3 reads it as April 3, 2049. Two-digit years use the 1950–2049 window.

The style argument also has a type. For example, numeric 103.9 selects style 103, while money 103.9 selects style 104. An invalid style string gives an empty string when the target is nvarchar and error 26306 when it is datetime. The managed TRY_CONVERT extension returns NULL for failed style conversions.

The numeric cases cover scales 0 through 38. Both providers convert `0.5` to noon and `0.500000000` to 11:59:59.997 on January 1, 1900. At scale 9, CE discards the fractional tick. At higher scales the intermediate product can overflow even if the date fits. Use an explicit datetime parameter when the scale of a numeric expression is uncertain. Other languages, calendar settings and untested input combinations may differ.

### Table-direct readers

Transactional table-direct readers follow staged inserts and deletes during navigation. A shared test compares row order, SingleRow seeks, deletion after a successful seek, the HRESULT raised by the getter, subsequent navigation and rollback.

A shared suite compares 36 combinations of explicit transaction completion and cursor lifetime. Both commit overloads, rollback and transaction disposal reject live cursors. This includes empty and exhausted readers, schema-only commands and result sets. Tests retry with a second reader, check the stored value after closing both and verify connection-driven rollback. Reusing a closed result set in a different transaction is covered only by a managed test because the native reference process crashed in this scenario.

For an ambient transaction the coordinator closes the cursors when the transaction ends. Native and managed tests compare TransactionScope commit and rollback with two open cursors, with and without CommandBehavior.CloseConnection. Tests check stored values, command reuse, rejection of explicit enlistment over an active reader, retry after closing it and rejection of command transaction changes. Managed tests also roll back a CommittableTransaction on another thread with a reader open.

ExcludeNulls tests compare composite keys in both directions, leading NULLs, partial Match and Prefix bounds, invalid bounds and first/last seeks. Indexed readers can use key markers to test NULL without decoding the record.

Table-direct SetRange scans now resolve matching records directly from index pointers. The allocation test reads one of 128 rows containing 6,000 bytes of text each. After warm-up, it checks that both ExecuteReader and scrollable ExecuteResultSet allocate less than half the table's text size per lookup. Open time still scales with file size. The same allocation budget applies to an unbounded indexed ExecuteReader followed by Seek. The test also covers transactions and ExcludeNulls. Result sets still materialize the selected rows. Indexed readers support SingleRow after a seek, including another successful seek after reaching the end.

Indexed table-direct result sets retain the original navigation position after a key edit or deletion. The shared cursor suite covers 70 combinations of changes through the cursor or a second command in the same transaction, movement inside and outside the selected range, forward and backward steps, and restarting the scan. It also checks unsuccessful seeks before relative movement.

Catalog and user indexes now use prefix compression on both leaf and branch pages. A Windows round trip covers a 241-column table with long identifiers, transactional CREATE and DROP, and indexed seeks over 20 groups of four identical text keys.

Multi-level index tests use 230 distinct 463-byte keys. Each provider creates a database, reads the other provider’s ordered rows, seeks keys across branch boundaries, scans a bounded range and inserts another row. The managed writer collapses the tree after deleting 228 rows.

Checksummed keys are covered by native and managed tests for ascending, descending and composite indexes, exact and partial seeks, a 512-byte boundary case, prefix ranges, duplicate rejection, foreign key acceptance and 128-character table and column names.

Windows process tests terminate a writer before commit, during a blocked rename and after an acknowledged immediate commit. The tests verify the encrypted database and check the exact rows after reopening. A changed temporary image now raises DBConcurrencyException before replacement. These tests do not simulate power loss or guarantee atomicity against competing path changes.

In-place commits and engine rewrites now transfer Windows file access rules to the staged image. Local Windows tests verify a protected DACL across database writes and engine operations and a permission change during a blocked commit. Linux and macOS tests verify owner-only creation and separate copies, plus group read access after in-place compaction. These changes are subsequent to preview 4.

## 0.1.0-preview.4

The public contract matches 712 of 849 entries with 137 missing and no extras. The new Remote Data Access signatures cover local configuration, disposal and request validation. Configured Pull, Push and SubmitSql requests cannot communicate with a server and throw NotSupportedException. The comparison tests use no server. They check defaults, local connection string conversion, ordered validation errors, transport option limits and an invalid URL.

Paging tests compare named and positional parameters, constant arithmetic, DISTINCT, grouped results, subqueries, invalid counts and updates through a scrollable page.

Scalar tests cover literal SELECT statements, nested text functions, NULL propagation, same-type COALESCE, generated dates and GUIDs, and mixed writable cursors. Remaining gaps include locale-specific casing and search, binary inputs to text functions, implicit conversions between unrelated types and untested precision and scale combinations.

Grouped queries can combine scalar functions and arithmetic with aggregates in the SELECT list and HAVING clause. Computed grouping keys are matched by expression structure and resolved column identity. Tests cover multiple keys, equivalent qualified references, NULL keys, repeated columns and rejected partial matches. The differential tests cover NULL inputs, empty groups, explicit ALL, grouped columns inside functions, and errors for nested aggregates and aggregates in WHERE.

EXISTS tests cover correlated filters without FROM, ignored scalar projections, TOP, ordered OFFSET, grouping, HAVING, an implicit group over empty input and writes filtered by nested queries. Name resolution tests compare CE error numbers, HRESULTs and parameter arrays for invalid SQL targets.

INSERT SELECT tests create encrypted files with each provider and reopen them with the other. They compare self-copies, positional mapping, paging, identity allocation across failed statements, rollback, defaults and a 17,003-byte IMAGE after deleting its source row. The managed provider buffers the source query in memory.

A shared test exercises DataDirectory expansion for CreateDatabase, Open, Verify and Compact with both providers.

## Earlier previews

The preview.3 API comparison matches 665 of 849 entries with 184 missing and no extras. Those missing entries covered replication and remote data access. UpgradePublicTracking, SqlCeTransactionInProgressException and its serialization override are present. Synthetic error 25126 selects that exception in both providers. A live operation that produces this error remains unverified.

An unchanged Framework-compiled client exercises overlapping local transactions on one connection under .NET 10. The tests cover isolation from autocommit commands, out-of-order completion, rollback, schema visibility, command reuse and close. See [parallel updates](#parallel-updates) for writer restrictions.

Preview 2 added primary-key and GUID tracking and matched 662 entries. Preview 1 covered 626 entries. The counts measure public signatures, not behavioral equivalence.

## Preview 5 verification

The reference provider is Microsoft SQL Server Compact 4.0.8876.1. The package supplies `lib/net8.0/System.Data.SqlServerCe.dll`. Assembly identity: System.Data.SqlServerCe, Version=4.0.0.0, Culture=neutral, PublicKeyToken=null.

| Host | Runtime | Verification | Result |
| --- | --- | --- | --- |
| Windows ARM64 | .NET 8.0.34 | Isolated package client and managed interoperability suite | Passed |
| Windows ARM64 | .NET 10.0.15 | Isolated package client and unchanged Framework-compiled client | Passed |
| Windows x64 process on ARM64 | .NET 8.0.34 and 10.0.15 | Isolated package client | Passed |
| Windows x86 process | Original CE 4 runtime | Native verification and mutation of generated files, followed by managed reopen | Passed |
| Linux | .NET 8 and 10 | CI job configured | Pending |
| macOS | .NET 8 and 10 | CI job configured | Pending |
| .NET Framework runtime | Managed provider | Outside the package target | Unsupported |

The isolated client covers encrypted creation, transactional DDL, parameterized insert and update, INSERT SELECT, self-copy, immediate commit, verification, grouped and correlated readback, localized index seeks, overlapping local transactions and tracked deletion. A passing row covers only the indicated test suite. See the [migration guide](migration.md) for reproduction steps and the [main README](../README.md) for native comparison commands.

| Area | Tested subset | Remaining gaps |
| --- | --- | --- |
| API contract | 849 of 849 reference entries, no extra entries. All 791 binary references resolved on Windows, Linux and macOS with .NET 8 and 10. | Other custom assembly loaders, strong-name enforcement and behavior of unexercised members |
| Replication and Remote Data Access | Local configuration, validation, disposal and asynchronous replication errors | Subscription storage, remote operations, progress and conflicts |
| Change tracking | Enable and disable, context, change columns, tombstones, overlapping commits, retention cleanup, public tracking upgrades, compaction and appended columns | Other legacy tracking modes and keys on internal columns |
| Storage | CE 4 plain, AES-128/SHA-256 and AES-256/SHA-512, selected CE 3.5 SP2 upgrades, multi-page rows and large values | Other format versions, encryption modes, collations and damaged catalogs |
| Writes | SQL and cursor writes, INSERT SELECT, primary and unique keys, foreign key actions, identity columns, defaults and selected schema changes | Additional DDL, crash recovery and cross-process contention |
| Queries | Parameters, filters, selected joins and subqueries, UNION and UNION ALL, scalar expressions, paging and grouped aggregates and scrollable cursors | General expressions, writable joins, query-plan-dependent cursor behavior |
| Transactions | Local rollback and commit, read isolation, overlapping local transactions and local System.Transactions scopes | General concurrent writes, distributed promotion, native lock and flush timing |
| Deployment | One managed library, no package dependencies, namespace and assembly name retained | Strong-name enforcement, additional consumer binaries and release qualification |

Run `dotnet run -c Release --project tests -- --contract` for the current member-level difference. A matching signature alone does not establish matching runtime behavior.

## Window functions

SQL CE Managed extends the SELECT list with window functions. Microsoft SQL CE 4 cannot execute this syntax. Applications can persist the results in ordinary CE 4 columns. See the [SDF limits](storage.md#sdf-read-and-write-limits).

```sql
SELECT Id, Team,
       ROW_NUMBER() OVER (PARTITION BY Team ORDER BY Points DESC, Id) AS Position,
       SUM(Points) OVER (PARTITION BY Team ORDER BY Id
                         ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS LastTwo
FROM Scores
ORDER BY Team, Position
```

- Ranking includes ROW_NUMBER, RANK, DENSE_RANK and NTILE with a positive integer bucket count. PERCENT_RANK and CUME_DIST return Double. Add a unique final sort key when row order matters.
- LAG and LEAD take an optional nonnegative integer offset and a fallback expression. FIRST_VALUE and LAST_VALUE use the current frame.
- COUNT, SUM, AVG, MIN and MAX support whole partitions and running aggregates. With ORDER BY the default frame includes all ties up to the current sort key. Without ordering the default covers the whole partition.
- ROWS supports numeric PRECEDING and FOLLOWING offsets, CURRENT ROW and unbounded endpoints. RANGE supports peer and unbounded boundaries. NTH_VALUE uses a positive one-based position and returns NULL outside the frame.
- Multiple expressions can share a named WINDOW definition after HAVING and before ORDER BY. Definitions can inherit another window without overriding its partition, order or frame. Exclusion clauses and nested window expressions are unsupported.
- Windows are top-level SELECT expressions. Use a derived table to filter a computed rank. The engine buffers the filtered rows and sorts each partition in memory. Large windows can require substantial memory. The result is read-only.

The [tests](../tests/WindowTests.cs) cover ties, nulls, paging, grouping, aggregate frames, offset functions and saving results with INSERT SELECT.

### SQL savepoints

Inside an explicit transaction, run `SAVEPOINT stage`, `ROLLBACK TO stage` and `RELEASE stage` as separate commands bound to that transaction. These managed SQL extensions keep the CE 4 file format. They do not change the public SqlCeTransaction API. Rollback restores the pending schema, rows, generated counters and tracking context. The named point stays active and newer points are discarded. Release discards the named point and all nested points without committing. Duplicate names resolve to the most recent matching point. Close transaction cursors before changing savepoints. Full transaction rollback still uses CE identity reservation rules.

### Filtered and expression indexes

Use a single non-unique key, optionally followed by ASC or DESC. The key can be a deterministic expression over physical columns. A WHERE clause restricts membership to rows for which the predicate is TRUE. Use `DROP INDEX Items.IX_Live` to remove the definition. Creation and removal participate in transactions. Drop dependent indexes before changing a referenced column.

- **Storage.** A permanent definition uses an INDEX row in `SqlCeManagedDefinitions`. When this table is absent, creating it for an index requires `AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateIndexMetadata", true)`. The default is off. Local tables store definitions privately. Ordinary unfiltered column indexes still use native CE pages.
- **Planning.** For a single-table SQL SELECT, use the same expression on the left of `=`, `<`, `<=`, `>` or `>=`, with a literal or parameter on the right. Include the exact filter with AND, in either order. The filter alone can scan index members. Other spellings, qualified references, extra conditions and OR can fall back to a scan. Inspect `EXPLAIN QUERY PLAN` for `SEARCH` or `SCAN` with `USING MANAGED INDEX`. The provider rechecks the full predicate on candidate rows.
- **Lifetime.** CREATE validates the expression against existing rows. The first matching read per committed snapshot builds a sorted array of keys and row pointers. Later lookups on that snapshot binary-search the array. Budget memory proportional to the indexed rows and key sizes. Frequent commits can make rebuilding more expensive than scanning. Mutable snapshots and local tables do not share cached keys.
- **Interoperability.** Native CE sees no additional physical index. In the file exchange test, Microsoft CE changed Points from 20 to 30. After reopening, the row matched both `Points * 2 = 60` and the filtered index for `Points >= 25`. Only the managed provider evaluates expressions. Use a native index for uniqueness, composite keys, TableDirect or cursor seeks. Binary and large-object keys, volatile functions, subqueries and parameters in the definition are unsupported.

### Virtual computed columns

Use `Total AS (Qty * Price)` in CREATE TABLE or `ALTER TABLE OrderLines ADD Total AS (Qty * Price)`. The provider infers the type from the expression. Drop it with `ALTER TABLE OrderLines DROP COLUMN Total`. DDL participates in transactions. Local tables store their expressions in the connection's private catalog.

For permanent columns, the provider uses `SqlCeManagedDefinitions`. If it is absent, allow creation with `AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateComputedMetadata", true)`. The switch defaults to off and controls only creation of the metadata table. Each expression is stored as a COMPUTED row. A native CE 4 test changed Points from 20 to 30. A fresh managed connection returned 60 for `Doubled AS (Points * 2)`. Native schema inspection confirmed that Doubled was absent from the physical table.

- Use deterministic scalar expressions over physical columns. Computed columns cannot depend on each other. Subqueries, parameters, aggregates and volatile functions are unsupported. PERSISTED and indexes on virtual columns are unsupported.
- SQL text exposes virtual columns after physical columns in SELECT *. Use them in projections, joins, filters, UPDATE expressions and DELETE predicates. INSERT and UPDATE can assign only physical columns. Drop dependent expressions before renaming, dropping or changing the type of a source column.
- TableDirect, updatable result sets, physical schema views and DML output expose only stored columns. The virtual projection can scan rows and evaluate every expression even for queries selecting a subset. Use ordinary physical tables for row reservations and indexed point queries.

### CHECK constraints

Use a column or table CHECK in CREATE TABLE or add one with `ALTER TABLE Prices ADD CONSTRAINT CK_Price CHECK (Price >= 0)`. Adding a rule checks all existing rows before publication. A failing predicate raises `System.Data.ConstraintException`. FALSE rejects a row. TRUE and UNKNOWN pass, so use NOT NULL when a missing value must fail. Evaluation uses the stored value after type conversion and rounding.

- The provider binds deterministic row predicates. Parameters, subqueries, random values, clocks and generated GUIDs are rejected. Tests cover multi-row statements, prepared inserts, cursor updates and transactional DDL rollback. Names are unique across managed definitions. Use explicit names to simplify later changes.
- Use `ALTER TABLE Prices DROP CONSTRAINT CK_Price` before changing a referenced column. Dropping the target table removes its rules. Local table rules stay inside the connection.
- For a permanent table, CHECK can use an existing `SqlCeManagedDefinitions` table. To let CHECK create it, enable `AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateCheckMetadata", true)`. The process-wide switch defaults to off. Switching it off does not disable enforcement.
- Microsoft SQL CE 4.0.8876.1 successfully inserted a negative value into a table with a managed positive-value rule. The managed provider reopened the file and detected that row with `ALTER TABLE Ranked CHECK CONSTRAINT CK_Positive`. After correcting the row, validation passed. Use `ALTER TABLE Ranked CHECK CONSTRAINT ALL` to check every managed rule on that table. Ordinary reads do not perform this scan. Keep the definition table intact.

### Connection-local tables

In SQL text, an unquoted `#name` selects a private in-memory catalog with the database's locale and case sensitivity. Use `CREATE TABLE` or `SELECT INTO` to populate it. Local tables can participate in joins and `INSERT … SELECT` with permanent tables. Closing the connection discards its local catalog. Other connections can independently use the same local names.

- Quoting a name as `[#name]` or `"#name"` selects the permanent catalog, including for writes and drops. The SDF schema views list permanent objects only.
- An explicit transaction stages local changes from its first local write. Savepoints and rollback restore local schema and data. Concurrent writers on the same connection share one version for all local tables. A stale commit raises `DBConcurrencyException` before publishing permanent changes, even when the transactions changed different local tables. Roll back and retry the transaction.
- Local scans use memory. Keep intermediate results small. Use SQL commands for local tables. TableDirect and updatable result sets do not provide local cursors. Global `##` names, cross-catalog foreign keys and renames, local `IDENTITY_INSERT`, and stored views or triggers referencing local tables are unsupported.

### Managed query extensions

The [four-provider probes](features.csv) test individual statements. SQL CE 4 applications can read the stored values, but SQL text using extensions must run in the managed engine.

- SELECT INTO materializes the query and publishes the new table and its data together. Rowversion bytes become ordinary binary values. The native verification suite checks a managed copy with Microsoft CE and updates a copied row.
- TOP WITH TIES compares every ORDER BY key at the cutoff, including direction and text collation. It requires ORDER BY and cannot be combined with OFFSET, LIMIT or the managed locking reads.
- A derived VALUES source requires a table alias and an explicit list of unique column names. It buffers non-correlated tuples and resolves a common type for each column. It can supply a CROSS JOIN or MERGE.
- MERGE accepts conditional matched UPDATE or DELETE, NOT MATCHED BY TARGET INSERT and NOT MATCHED BY SOURCE UPDATE or DELETE. It buffers source rows and plans changes from the original target rows. Ambiguous updates and constraint failures discard the statement. MERGE does not accept TOP or OUTPUT.
- SELECT supports FULL OUTER JOIN, INTERSECT, EXCEPT, LIMIT with optional OFFSET, and single-column scalar subqueries in projections. UPDATE assignments can use scalar subqueries, including correlated references to the original target rows. No rows produce NULL. Multiple rows cause an error and discard the statement. Clients expecting Microsoft error 25501 for this syntax will see different behavior.
- [Joined writes](../README.md#joined-writes-and-output) require the target as the first FROM table. An UPDATE rejects multiple matches per target. DELETE removes each target once. The engine buffers matched rows before applying changes. These statements can require a table lock and additional memory. TOP (n) limits affected rows without guaranteeing their order.
- OUTPUT accepts qualified columns, optional AS aliases and qualified wildcards. INSERT VALUES can return INSERTED, DELETE can return DELETED, and UPDATE can return both. OUTPUT INTO, expressions in OUTPUT and combining OUTPUT with ON CONFLICT are unsupported. The returned values describe the statement and can still be rolled back.
- WITH materializes named SELECT results. WITH RECURSIVE supports a SELECT seed followed by UNION or UNION ALL and a recursive SELECT. The recursive step reads the previous generation. The limit is 1,000 steps. Memory use grows with the rows produced.
- GROUP_CONCAT skips NULL values and accepts an optional separator. JSON_EXTRACT reads a single path with object members and zero-based array indexes. It returns text, including for numbers, and SQL NULL for a missing member or JSON null. Use an explicit cast for numeric operations.
- ISJSON accepts objects and arrays by default. Its optional type constraint is VALUE, ARRAY, OBJECT or SCALAR. JSON_VALUE returns scalar text up to 4,000 UTF-16 code units. JSON_QUERY returns objects and arrays. Missing paths, wrong result shapes and oversized scalars yield SQL NULL in lax mode and an error in strict mode. Invalid JSON raises an error during extraction.
- JSON_MODIFY accepts a single path. SQL NULL removes a property in lax mode and writes JSON null for an existing property in strict mode. Array slots retain their positions. Use an append path for an existing array. Pass JSON_QUERY directly as the new value to embed a fragment. Ordinary strings are escaped. Wildcards and automatic creation of missing parent objects are unsupported.
- STRING_SPLIT takes one nonzero UTF-16 separator character. A literal third argument of 1 enables a one-based bigint ordinal. NULL and empty input yield no tokens. Repeated separators yield empty tokens. Use ORDER BY ordinal for deterministic output. DATEFROMPARTS and EOMONTH return midnight within the CE datetime range from 1753 through 9999.
- VALUES accepts multiple tuples in one atomic statement. ON CONFLICT targets the columns of a unique index and supports DO NOTHING or DO UPDATE SET with excluded values. INSERT VALUES, UPDATE and DELETE can return a list of columns or * with RETURNING.
- ALTER TABLE RENAME COLUMN preserves the column ordinal, key membership and default. Disable tracking before renaming a tracked column.
- CREATE TABLE IF NOT EXISTS leaves an existing table unchanged even if the requested columns differ. DROP TABLE IF EXISTS skips a missing table. ALTER TABLE RENAME TO preserves indexes, identity counters, defaults and incoming and outgoing foreign keys. Disable tracking first. The engine rejects renames when a stored definition references the old identifier. This conservative check can also match a column or alias with the same name.
- EXPLAIN QUERY PLAN returns a flat list of operations with id, parent, notused and detail columns. The binder can inspect catalog and index pages. Aggregate range candidates can change at execution time. The command accepts a single read-only SELECT over base tables and excludes subqueries, views, set operators, table hints and locking reads. See [plan tests](../tests/ExplainTests.cs).

### Stored SQL definitions

The first managed view, trigger, opted-in permanent CHECK, computed column or managed index creates `SqlCeManagedDefinitions` with the columns ObjectName, ObjectKind, TableName and DefinitionSql. Treat this visible CE table as schema metadata. Definitions participate in DDL rollback and persist across connections. Ordinary CE clients can open the same SDF, read the rows and modify base tables without invoking any managed rule.

```sql
CREATE VIEW OpenItems AS SELECT Id, Qty FROM Items WHERE Qty > 0
CREATE TRIGGER Adjust AFTER INSERT ON Items BEGIN UPDATE Items SET Qty=NEW.Qty+1 WHERE Id=NEW.Id; END
```

Execute each definition separately. Views are read-only named SELECT queries. AFTER INSERT, AFTER UPDATE and AFTER DELETE run per row for managed SQL changes, including MERGE. Use semicolon-separated INSERT, UPDATE or DELETE statements inside BEGIN and END. OLD and NEW values are bound as typed parameters. INSERT exposes NEW, DELETE exposes OLD and UPDATE exposes both. A failed action discards the entire statement. RETURNING and OUTPUT describe values before the actions. Nested triggers skip an already active trigger and allow up to 16 levels.

Native clients, cursor writes and foreign-key cascades do not fire managed triggers. Managed DROP TABLE rejects a table with an attached trigger. CREATE TABLE rejects names already used by a managed view or trigger. Drop dependent definitions before changing other referenced tables or columns. Native DDL cannot enforce these checks.
