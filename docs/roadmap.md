# Compatibility roadmap

Track storage interoperability, API shape and observable behavior separately. Check an item only when reproducible tests demonstrate it. Start with Microsoft.SqlServer.Compact 4.0.8876.1 and record version-specific differences explicitly.

## Current priority

1. Exercise parameterized reads, adapter fills, table-direct commands, updatable result sets, transactions and provider errors.
2. Round-trip bigint primary keys, unique constraints, composite keys, foreign keys with cascades and schema discovery.
3. Support password-protected CE 4 files, size options, image values, multi-page catalogs and larger indexes.
4. Compare schema migration, upgrade, joins and filtered updates with the reference engine.

## Performance targets

Preserve the SQL CE file format throughout optimization. Keep existing page layouts, checksums, encryption, transaction visibility and commit guarantees. Require native reopen and mutation checks for storage changes. Include page comparisons for each optimized write path. Record any remaining binary differences explicitly.

- [x] Establish a [four-provider baseline](../benchmarks/README.md#four-provider-sql-comparison) from 5,000 to one million rows. Verify inserted values and persisted changes.
- [ ] Match Microsoft SQL CE 4 median time for each comparable workload and size. Repeat measurements on the same host and architecture with equivalent transaction boundaries. Report the individual results and runtime differences.
- [x] Stream simple committed table scans without copying the heap. Check allocations, snapshot visibility, projected columns and unchanged native file bytes after reads.
- [x] Share validated unencrypted heap pages with the file image on open. Test allocations, corruption detection and isolation from later writes.
- [x] Keep cursor identities across merged deletion ranges without allocating an ID per surviving row. Test stale cursors against identical replacement rows.
- [x] Stream sparse replacements during full file publication. Bound immediate commit allocations and verify a deferred write followed by two immediate commits and reopen.
- [x] Reuse encoded page changes for eligible single-statement transactions. Test deferred commit allocations and retry an immediate commit after a failed file replacement.
- [x] Load and verify adjacent extents directly from private mappings. Check checksum failures, byte parity of exclusive shadow commits and native writes after reopen.
- [ ] Reduce the remaining cost of opening large files and flushing individual updates and deletes. Preserve file conflict checks, permissions and durable replacement.
- [ ] Compare against both SQLite providers on the same workloads and improve on their results while preserving the SDF format.

### .NET allocation and CPU review

- [x] Measure managed allocations and process memory in [all four providers](../benchmarks/README.md#memory-comparison). Record the baseline for inserts, reads and commits.
- [x] Remove unused nonquery tables, use spans for parameter names and bounded stack buffers for short records, and pack index keys from stable list storage.
- [x] [Compare dense integer batch keys and reused projection arrays](../benchmarks/README.md#integer-batch-comparison) on one million sequential inserts.
- [x] Measure live managed bytes before a million-row commit and allocations during immediate point writes. Exercise packed inserts, sorted integer indexes and directory changes under a live reader.
- [ ] Profile retained memory in large transactions with random keys, cached pages, rollback state and commit retries.
- [ ] Measure parsing, binding, projection, joins, grouping, windows, schema changes and change tracking. Include reader and cursor allocations.
- [ ] Compare scalar and SIMD paths for page checksums, key comparisons, encrypted pages and large values on x86 and ARM64. Test tails and unaligned inputs.
- [ ] Check Span and bounded stackalloc opportunities. Use CollectionsMarshal.AsSpan only while list storage is stable. Require measured gains and boundary tests before adopting unsafe code.

## 1. Reference and storage
- [x] Compile a .NET Framework client against CE 4 and run the unchanged executable on .NET 10 with the unsigned managed provider.
- [x] Compare public property accessors, events, field flags, layout flags and protected method signatures with CE 4. Exercise a precompiled result set subclass on .NET 10, including movement callbacks and invalid bookmarks.
- [x] Check design-time connection string construction and the provider-specific parameter type marker against both providers.
- [ ] Verify additional binary references, assembly loading policies and public type layouts.
- [x] Compare enum storage, designer attributes, default members and provider deprecations against a checked-in reference on each platform and a fresh CE 4 export on Windows.
- [ ] Inventory exported types, constructors, members, inheritance, enum values, attributes and overloads. Diff the managed assembly on every build.
- [x] Generate the Items fixture and verify native → managed → native → managed reads and writes.
- [ ] Expand native fixtures to multiple collations, versions, indexed schemas, large tables and encrypted files.
- [ ] Resolve active page maps and validate checksums, bounds and ownership. Exercise stale pages, corrupt files and large databases.
- [ ] Decode catalog, constraints, indexes, defaults, identities, schema changes and system tables.
- [x] Reassemble native rows split across pages and write a 3,500-character Unicode field verified by the native reader.
- [x] Read and write inline, direct and mapped IMAGE and NTEXT values, grow secondary maps and verify encrypted 7 MB payloads natively.
- [x] Check wide declarations, Latin-1 compression and native reads at the 8,060-byte row boundary. Reject one additional byte.
- [ ] Cover every SQL CE type, nulls, collation, variable lengths, numeric precision, chained rows and long values.
- [x] Verify managed and native reads and writes of password-protected CE 4 AES-128/SHA-256 files, including managed creation and invalid password errors.
- [x] Upgrade a CE 3.5 SP2 database in place and to an encrypted destination. Check native cascade behavior and source preservation on rejected schemas.
- [x] Check Engine Default mode 4 creation, read, update, shrink and compact in both directions. Compare the same physical page scenarios as mode 3 and unencrypted files.
- [ ] Support additional legacy encryption modes, format variants and upgrade paths.

## 2. Writes and recovery
- [x] Round-trip INSERT, UPDATE and DELETE on the single-page Items heap through native verification.
- [x] Grow an unindexed heap across extents and convert its inline page list into a bitmap. Verify all 1,102 rows by count and read the last value natively.
- [x] Repack multi-page catalogs, split a root into linked leaves, check native ordered scans and seek across page boundaries.
- [x] Read two-byte catalog prefix lengths and verify indexed punctuation keys with native queries and uniqueness checks.
- [x] Drop tables with owned pages, verify rollback and reject drops that would break references.
- [x] Compress common key prefixes on leaf and branch pages. Verify wide catalogs and duplicate seeks with CE 4.
- [ ] Allocate and release pages and extents, grow maps, maintain free space, split and merge indexes.
- [x] Create an empty, unencrypted CE 4 database and verify native DDL and DML on it.
- [x] Create simple tables transactionally, extend a native catalog and verify that the native provider can add a third table to a managed catalog.
- [x] Compare SQL GUID ordering and table-direct seeks for GUID, fixed and variable binary, floating-point, money, datetime, numeric, bit and character indexes. Rebuild a native typed database with Compact.
- [x] Create and drop standalone indexes on populated tables. Verify mixed sort directions, unique enforcement, rollback and compaction with the native provider.
- [x] Verify primary key ordering after managed edits and native duplicate rejection on managed primary and unique constraints.
- [x] Verify managed and native foreign key checks, nullable references, restricted deletion and ON DELETE CASCADE with transaction rollback.
- [x] Add multiple columns to populated tables transactionally, including indexed and encrypted tables. Verify native reads and writes after the layout change.
- [x] Generate int and bigint identities for SQL and cursor inserts. Verify transaction scope, gaps, negative increments, metadata and compacted counters with native inserts.
- [x] Apply literal, GETDATE() and NEWID() defaults in SQL, cursor writes and added columns. Verify CE 3.5 upgrade and CE 4 compaction with native inserts.
- [x] Support SET IDENTITY_INSERT for one table per session or explicit transaction. Verify native generation after explicit inserts.
- [x] Verify composite ON UPDATE and ON DELETE actions, downstream lock conflicts, rollback, compaction and native rejection of cascading self references and duplicate paths.
- [x] Compare mixed schema and data changes under ReadCommitted with explicit rollback, disposal and immediate commit on CE 4. Check the original rows and catalog after reopen.
- [x] Add and drop primary, unique and foreign keys on populated tables. Verify constraints, rollback and removal in files exchanged with CE 4.
- [x] Drop individual columns on populated tables, shift key ordinals, retain large values and verify rollback and file exchange.
- [x] Implement ALTER TABLE ALTER COLUMN and verify conversion, nullability, defaults and rollback on populated tables.
- [x] Check identity limits for both signed widths, rollback, narrowing, widening and compact with both engines.
- [x] Compare fixed and variable width narrowing, including trailing spaces, zero bytes, rejected truncation and conversion of integers, GUIDs and numerics to binary.
- [x] Preserve 38-digit numeric values during ALTER COLUMN, index creation, verification and compact. Check rounding, money truncation, nulls and overflow with both providers.
- [x] Compare 372 mixed numeric arithmetic and conversion expressions with CE 4, including result metadata and error numbers.
- [x] Test exact sliding decimal sums and averages, peer groups, NULL, overflow and native reads of persisted window results.
- [x] Compare indexed numeric(38,30) queries, parameter binding, aggregates, arithmetic, updates and writable cursors with CE 4.
- [ ] Compare remaining ALTER COLUMN conversions, wide numeric window functions, mixed expressions and precision boundaries.
- [x] Compare foreign key type, text and binary length, numeric precision and scale restrictions for CREATE and ALTER with CE 4.
- [x] Add inline primary and unique keys with new columns. Compare identity backfill, overflow, nullable declarations, defaults, rollback, compact and subsequent inserts in both providers.
- [x] Compare table-level defaults, constraint removal and rollback with CE 4 in both directions after compaction.
- [x] Compare primary-key changes under primary and GUID tracking, type changes, defaults, rollback and subsequent delete keys with CE 4.
- [x] Check autocommit stamps and tombstones before and after reopening a session that first enabled tracking.
- [x] Persist case sensitivity across create, reopen and compact and check text indexes in both providers.
- [ ] Implement remaining creation options, DDL, generated values and change tracking.
- [x] Batch 5,000 encrypted result-set inserts, check foreign keys and duplicates before commit, read pending changes and verify the resulting file natively.
- [x] Opt in to cursor insert batching without an explicit transaction, compare disk visibility with the default and verify all flush boundaries.
- [x] Share committed images across local connections, serialize publication per file and test lock timeouts, rollback and concurrent encrypted inserts.
- [x] Merge independent [primary-key updates](compatibility.md#parallel-updates) across sessions, including savepoint rollback and encrypted files.
- [x] Allow a primary-key delete alongside an earlier disjoint update and verify both commit orders.
- [x] Support single-row SQL inserts alongside updates or inserts into other eligible tables. Replay packed batches across peer commits and savepoint rollback.
- [x] Reserve changed secondary indexes independently and check unique conflicts after a competing commit.
- [x] Preserve INT and BIGINT identity counters across peer commits, rollback, index waits and timeouts for single-row SQL inserts.
- [x] Protect referenced rows for concurrent inserts and updates on simple integer foreign keys. Verify cascade results after merging peer changes.
- [x] Support concurrent child writes with composite foreign keys, alternate parent keys and shared self-references.
- [ ] Extend overlapping writes to cascading key changes and narrow parent table locks for composite primary keys.
- [ ] Match individual index page conflicts after writes and check identity allocation under other lock types and concurrent reseeding.
- [x] Persist managed views and AFTER INSERT updates on demand. Verify that native CE reads their definitions and writes independently.
- [x] Compare Unspecified, ReadCommitted, RepeatableRead and Serializable against native concurrent UPDATE and INSERT operations. Protect related tables on cascading deletes.
- [x] Support single-phase System.Transactions enlistment, early connection close and Enlist=false. Run the same scope checks with native CE and a precompiled client on .NET 10.
- [x] Support overlapping local transactions on one connection. Compare autocommit visibility, pending schema isolation, command reuse, commit, rollback and close with a precompiled client.
- [x] Compare updates on the same and a different integer primary key during RepeatableRead.
- [x] Compare lock escalation for integer primary keys, forward scans and COUNT with two connections, including conflict, retry and release.
- [ ] Match native lock granularity, concurrent writes to independent rows, commit modes and cross-process access.
- [x] Check read-only enforcement, Windows copy access, exclusive-mode rejection and retry after a transient sharing violation and unchanged database contents after retry exhaustion.
- [x] Preserve a protected Windows DACL across DDL, immediate commit, compact and shrink. Reject a concurrent DACL change during a blocked publication and verify cleanup.
- [ ] Verify owner-only Unix creation and separate copies plus mode preservation on Linux and macOS. Cover extended ACLs and ownership changes.
- [x] On Windows, terminate a writer before, during and after publication. Reject modified temporary images and verify the original survives.
- [x] Flush a single deferred generation through the exclusive page writer on timer or close. Verify byte parity, damaged page detection and fallback after a second commit.
- [x] Recover a verified shadow header prefix on opt-in exclusive open and compare the restored bytes with a complete commit.
- [x] Simulate partial writes to a full spill file, verify slot reuse and encrypted rollback, and retry an interrupted final flush.
- [ ] Test power loss, crash recovery, disk full, additional file permissions and cross-process access on all platforms.
- [x] Compact populated tables with mutual composite foreign keys and a three-table reference cycle. Verify constraints, update propagation and rollback in files exchanged with Microsoft SQL CE 4.
- [x] Compare automatic shrink thresholds on the same CE 4 file, verify relocated encrypted payloads and retry a blocked shrink with an older reader open.
- [x] Compact supported CE 4 tables, change encryption, relocate pages with Shrink and verify native cascade after reopening.
- [x] Decode table rows during enhanced verification.
- [x] Compare all three repair policies on a corrupt record, isolate a damaged IMAGE and rebuild a damaged index to an encrypted destination. Check native verification and subsequent writes.
- [x] Verify user index rows, key order and unique keys for supported layouts. Compare checksum-valid pointer and key damage with CE 4 and rebuild both with strict repair.
- [ ] Extend logical verification to additional collations and damaged key suffixes. Investigate relationship checks separately because CE 4 enhanced verification accepts a dangling foreign key in the current probe. Expand repair coverage for damaged maps, constraints and additional catalog layouts. Expand schema coverage for compact and upgrade.

## 3. Provider and query engine
- [x] Expose ten schema collections, verify restrictions, transaction visibility and database identifiers.
- [x] Bind InfoMessage and FlushFailure from a precompiled client. Test diagnostics after temporary and persistent Windows sharing failures.
- [x] Match the public transaction-in-progress exception, map synthetic CE error 25126 and compare the serialized error collection field.
- [x] Compare numeric option boundaries, Boolean aliases, invalid engine assignments and locale and case changes during compact with CE 4.
- [x] Match connection string builder behavior for boxed Boolean values, rejected numeric assignments, unchanged options after conversion failures and removal through aliases or unknown keys.
- [x] Compare temporary workspace limits for ORDER BY, DISTINCT and GROUP BY, first-open settings and error 25104 with CE 4.
- [ ] Extend temporary page accounting to concurrent operators, complex expressions, joins and windows. Bound resident memory for large sorts.
- [ ] Implement connection options, state transitions, pooling, events, metadata, exceptions and diagnostics.
- [x] Read numeric(38,30) through GetSqlDecimal on forward heap and table-direct index scans. Check partial text and binary reads after a decimal overflow, including nulls and buffer limits.
- [x] Test all 13 GetSql accessors on Mixed.sdf and compare selected schema metadata against the reference provider.
- [x] Compare GetSqlMetaData sizes for 15 fields on cursors and records. Test decimal rounding, type checking, padding and truncation.
- [x] Check enum and unsigned parameter metadata, decimal overrides, invalid collection elements, name prefixes and version validation against CE 4.
- [x] Bind positional and repeated named parameters. Check inference, cloning, ownership, size limits and missing parameter errors.
- [x] Generate insert, update and delete commands with KeyInfo. Exercise adapter events, original nulls and optimistic concurrency.
- [x] Compare command text and parameter metadata for five projections and test stale updates with CompareRowVersion and OverwriteChanges against CE 4.
- [x] Compare Prepare validation timing with CE 4, reuse SQL tokens on repeat execution and verify parameter rebinding, type changes and reader lifetime.
- [ ] Implement commands, parameters, conversions, preparation, cancellation and all reader behaviors.
- [x] Discover composite keys and foreign keys through INFORMATION_SCHEMA. Run the same join and nested IN query on both providers.
- [x] Test compound predicates for UPDATE and DELETE, qualified projections, aliases, DISTINCT and ORDER BY.
- [x] Compare LIKE patterns and escapes, BETWEEN, grouped negation and NULL membership with native SELECT, UPDATE and DELETE.
- [x] Compare correlated NOT EXISTS and LEFT OUTER JOIN on the same parent and child tables. Use EXISTS predicates in managed DML.
- [x] Compare correlated IN and NOT IN against native CE with nested scopes, NULLs, empty results and MAX.
- [x] Write Latin-1 and UTF-16 catalog names for tables, indexes, defaults and references. Check cascades and compaction across providers.
- [x] Check mixed Latin, Cyrillic and monotonic Greek keys in 29 locales with both providers and upgrade a Greek CE 3.5 SP2 database.
- [x] Match French secondary weights for accented words and extend locale-specific index tests.
- [x] Generate Latin text keys for German and US English. Compare accent ordering, expanded letters, exact seeks, prefix ranges, duplicate rejection and updates with the original runtime.
- [x] Compare Cyrillic U+0400 through U+045F in managed and native index lookups for German and US English databases.
- [x] Add SELECT window expressions and verify saved results with Microsoft SQL CE 4.
- [x] Run the [managed SQL extension probes](compatibility.md#managed-query-extensions) including joins, set operations, common tables, grouped text, JSON paths, 64-bit counts and date differences, conflict handling and returned rows.
- [x] Compare [isolation requests and peer writes](transactions.csv) across four providers. Test SQL savepoints with nested DDL and identity backfill.
- [ ] Extend window frames, composition and memory limits for large partitions.
- [ ] Extend metadata to generated columns and advanced indexes and compare collation behavior.
- [x] Read selective SQL ranges from leading integer or GUID index columns. Test open and closed bounds, BETWEEN, composite descending keys, nullable values, parameters and pending writes.
- [ ] Compare additional query plans for text ranges, joins, disjunctions and ordered TOP queries.
- [x] Answer unfiltered COUNT(*) and COUNT(non-nullable column) from table counts. Navigate index boundaries for simple MIN and MAX, including descending composite indexes. Verify rollbacks, pending inserts and nullable fallbacks.
- [x] Read bigint MAX using ExecuteScalarAsync and check empty sets, nullable MIN and COUNT(column).
- [x] Compare multi-column GROUP BY, HAVING, TOP, aggregate aliases and grouped IN queries with CE 4. Check SUM and AVG promotion, scale, NULLs and integer overflow.
- [x] Compare TOP parameters and OFFSET/FETCH with ordered groups, DISTINCT, IN subqueries, writable result sets and invalid row counts.
- [x] Compare scalar projections with and without FROM, text functions, nullable filters in UPDATE and DELETE, sorting and mixed writable cursors.
- [x] Compare hexadecimal literals, reverse binary conversions, substring, concatenation, defaults, writes and trailing-zero comparisons with CE 4.
- [x] Support explicit Flush Interval, peer visibility, timed publication, immediate writes and final-close retries.
- [x] Measure CE 4 mixed intervals and scheduling, verify background retries with a later peer write and terminate a managed writer after a deferred commit.
- [x] Match deferred publication when Flush Interval is omitted and retain a synchronous option for applications that copy open files.
- [ ] Compare native delayed failure events and process termination.
- [x] Reuse verified decoded pages in private write snapshots and compare complete publication images in larger blocks.
- [x] Delete single rows through unique indexes, preserve neighboring slots and verify reinsertion with CE 4.
- [x] Compare complete active table and index pages after two indexed deletes from identical plain and encrypted CE 4 files.
- [x] Preserve previous physical pages and compare allocation maps for immediate and deferred indexed deletes and immediate fixed-length updates.
- [x] Compare variable-length updates, retained NULL directories, physical compaction and a two-page record against plain and encrypted native files.
- [x] Allocate one more heap page on an eligible insert, compare inline directory growth with CE 4 and verify existing bitmap growth under an allocation budget.
- [x] Compare single and paired inserts, repeated secondary keys and new first keys against CE 4.
- [x] Compare leaf compression, root promotion and rightmost child splits for ascending integer primary keys against native plain and encrypted files.
- [x] Verify simultaneous primary and secondary index splits with new and repeated keys and check point deletes with existing statistics.
- [ ] Reproduce automatic catalog statistics creation on first predicate use where CE 4 creates statistics.
- [x] Compare updates to existing two-page and three-page rows and deletion of a two-page row, including recovery of the previous generation.
- [x] Check the free-space directory when updates cross the 64-byte threshold or remove existing continuation slots on full pages.
- [x] Compare immediate and deferred changes across three secondary maps, including repeated updates, deletes, appends and previous-generation visibility.
- [x] Compare interior primary key inserts into both halves of a full root and rightmost child and into an earlier compressed leaf.
- [ ] Extend physical comparisons to splits with a following sibling and cascading index splits, schema changes, fragment page allocation and removal, and header activity counters.
- [x] Compare six simulated header interruptions with CE 4 on plain and encrypted files. Check open, both verification modes and all repair policies.
- [x] Compare immediate images before close and inject short header writes and damaged inactive pages across all encryption settings.
- [ ] Compare deferred flush timing under sustained writes and hyphenated ORDER BY results against CE 4.0.8902.0 as well as 4.0.8876.1.
- [x] Terminate exclusive writers during inactive page and header writes and check all rows after reopen or explicit salvage across all three encryption settings.
- [ ] Verify automatic crash recovery across interrupted header and page writes before using incremental file publication. Explicit salvage alone cannot guarantee atomic commits.
- [x] Seek indexed SQL updates, preserve unchanged keys and slot numbers on dense pages, and verify encrypted and plain output with CE 4.
- [x] Append consecutive autocommit rows to packed heap and index pages when space and key order allow. Compare encrypted and plain output with full repacks and check allocations.
- [x] Reuse the validated catalog and untouched decoded pages on autocommit publication. Verify old and new index readers, peer visibility and password rejection.
- [x] Address pages beyond 2 GiB, share unchanged extents and verify a changed last page in a 4,091 MiB file with Microsoft CE 4.
- [x] Bound resident encoded extents with Max Buffer Size. Validate evictions, snapshot isolation, failed opens and memory retained by a dense native file.
- [x] Bound dirty extents and reuse encoded long-value pages in transactions. Test rejected inserts, unavailable temporary storage, rollback, and updates near the database size limit.
- [ ] Reduce temporary I/O on open and scans. Bound decoded index, row batch and full rewrite memory while preserving snapshot lifetime and conflict detection.
- [x] Keep immutable encoded page replacements for eligible autocommit writes and test allocation cost, peer visibility and durability after final close.
- [x] Measure SQL point queries, direct seeks and write modes with the same compiled client. Use unique integer and GUID indexes for eligible equality filters and limit per-query allocations.
- [x] Check exact binary and varbinary conversion bytes at widths 1 through 24 on both providers and decode independently supplied bytes.
- [x] Compare CAST and CONVERT in projections, filters, grouping and writes, including target metadata, typed parameters, date styles, binary layout and errors.
- [x] Compare 22 mathematical functions with CE 4, including numeric result types, rounding, seeded RAND sequences and error codes.
- [x] Compare exponent literals, decimal points, numeric assignments, predicate conversions and constant ORDER BY errors against CE 4.
- [x] Compare arithmetic and concatenation in SELECT, INSERT, UPDATE and DELETE, including simultaneous assignments and statement rollback on overflow.
- [x] Compare scalar inputs to aggregates, arithmetic on aggregate results, explicit ALL, grouped expressions in SELECT and HAVING, empty input and nested aggregate errors.
- [x] Compare computed GROUP BY keys, qualification, clause-specific errors and matching expressions across SELECT, HAVING and ORDER BY.
- [x] Compare SQL errors and parameter arrays for missing tables, unknown and ambiguous columns, and duplicate INSERT and UPDATE targets. Check that failed commands preserve rows.
- [x] Compare correlated EXISTS and NOT EXISTS with TOP, OFFSET, implicit and explicit groups, HAVING, filtered writes and trailing LIKE escapes after row removal.
- [x] Copy SELECT results into another table or the same table. Check encrypted IMAGE data, defaults, identity consumption, duplicate and foreign key failures, transaction rollback and native reopen.
- [x] Compare DATEPART, DATENAME, DATEADD and DATEDIFF against CE 4 for calendar boundaries, aliases, datetime precision and errors.
- [x] Compare UNION and UNION ALL chains, common type conversions, paging, subqueries, cursor restrictions and atomic inserts with CE 4.
- [x] Compare grouped UNION branches, derived tables in FROM and JOIN, alias errors, column origins, sorted cursor updates and filtered deletes with rollback.
- [x] Compare 722 ordered UNION and UNION ALL combinations over 19 column declarations with CE 4. Check schema, row counts, native errors and HRESULTs after reading each field. Verify fixed binary padding and incompatible expression ordinals.
- [x] Match deferred conversion failures in forward readers for unordered UNION ALL, including rowversion to numeric, invalid text and overflow. Check repeated Read failures for sorted and distinct results.
- [x] Compare UNION ALL conversion timing for forward, insensitive and scrollable result sets. Check first-row failures, navigation past rejected rows and cursor option errors for table and constant branches.
- [x] Compare conversion timing, projected values and cursor errors in 640 mixed UNION and UNION ALL cases with four branches and five grouping patterns.
- [x] Compare 180 derived UNION ALL query cases with CE 4. Check unused fields, filters, nested projections, join predicates, grouping, aggregate recovery and atomic INSERT SELECT failures.
- [ ] Extend comparisons to multi-table join plans, correlated projections, computed aggregate inputs and repeated conversion failures during absolute navigation.
- [ ] Extend UNION and derived table coverage to remaining type pairs, collations, cursor plans, ordering expressions and nested metadata.
- [x] Run the pinned LINQ to DB SQL CE fixtures and database setup with both providers and compare individual outcomes.
- [x] Check searched CASE, correlated CROSS APPLY and OUTER APPLY, parameter projections and table hints against native SQL CE 4.
- [ ] Resolve remaining differences in the full LINQ to DB SqlCe configuration, including tests outside the provider fixtures.
- [ ] Compare SQL grammar, expressions, functions, joins, aggregates, sorting, subqueries and query plans with native results.
- [x] Insert through an updatable table-direct result set, edit a filtered projection, commit and read back with an adapter and the reference engine.
- [x] Test typed record insertion, partial binary and text edits, navigation, detached enumeration, pending defaults and rollback.
- [x] Reuse result sets across projections and check the overload from a precompiled Framework client.
- [x] Bind scrollable result sets through IListSource, IBindingList and ITypedList. Exercise row edits, cancellation, insertion, deletion and stale view rejection.
- [x] Compare 80 cursor option cases across aggregates, schema views and DISTINCT projections. Update a composite key through a forward-only DISTINCT cursor.
- [x] Keep cursor bookmarks stable across committed deletes and reject stale edits on identical replacement rows.
- [x] Compare refresh of sensitive scrollable queries, insensitive snapshots, filtered forward scans and table-direct cursors across local sessions. Verify updates, insert visibility and deletion.
- [ ] Match plan-dependent refresh for ordered forward scans, joins, reused record slots and subquery inputs. Compare key movement in indexed cursors.
- [x] Compare six seek modes and a prefix range with native results for a composite key. Exercise insertion, key updates and boundary handling.
- [x] Traverse persisted index leaves for table-direct ranges and retain stored keys for seeks and refresh. Test later leaves, local key changes, unflushed inserts and native accented text.
- [x] Traverse, verify, rebuild and collapse multi-level indexes. Compare range scans, seeks and inserts with CE 4.
- [x] Match CE 4 storage of encoded keys at and above 512 bytes. Test identical prefixes, checksum collisions and maximum-length catalog names.
- [x] Compare forward, backward and absolute indexed cursor navigation after key changes, deletes and failed seeks against CE 4.
- [x] Follow stored pointers for table-direct ranges without materializing the full heap. Test allocations and updates spanning multiple pages.
- [x] Stream committed indexed table-direct readers without ExcludeNulls. Check unbounded Seek allocations and SingleRow after repositioning.
- [x] Stream ExcludeNulls index ranges and compare composite NULL filtering and seek behavior with CE 4.
- [x] Stream transactional index readers and test SingleRow, pending inserts, deletion between seek and read, and rollback.
- [x] Compare explicit transaction completion with open readers and result sets, retry after closing them and verify connection-driven rollback.
- [x] Compare ambient transaction completion, CloseConnection, explicit enlistment and command transaction changes with open cursors.
- [ ] Reduce memory use for unbounded result sets and avoid scanning table slot directories for each result set. Extend navigation coverage to duplicate keys and concurrent changes across connections.
- [ ] Implement remaining transactions, result sets and updatable records.
- [x] Compare forward, scrollable and table-direct reader states and verify schema-only DML and DDL leave the database unchanged.
- [x] Compare reader schema tables and projected keys for joins, grouping, aliases, derived queries and UNION. Verify AddWithKey using a projected unique column.
- [ ] Cover provider factory, adapters, command builder, data binding, schema discovery and provider registration.
- [x] Read native tracking options, transaction sequence and context. Verify composite tombstone key encoding and decoding against CE 4.
- [x] Enable and disable primary-key tracking, stamp transaction context, write tombstones and map out-of-order commits. Exercise rollback and native interchange.
- [x] Purge tombstones and transaction history by retention period or commit sequence. Test rollback, sequence boundaries and cleanup order.
- [x] Create and reopen ROWGUIDCOL tables and track GUID deletes. Verify mixed row layouts before and after enabling tracking with the original provider.
- [x] Compact CE 4 tracked tables and verify system flags, GUID keys, tombstones and out-of-order commit mappings against the original provider.
- [x] Disable tracking after adding fixed, variable and bit columns. Verify the surviving index and later nullable columns with both providers.
- [x] Migrate legacy public tracking after CE 3.5 SP2 file upgrade. Verify primary and GUID tombstones, repeat calls, read-only results and subsequent updates in both directions.
- [ ] Cover other legacy tracking modes and keys that reference tracking fields.
- [x] Compare local remote access settings, transport validation and error collections against CE 4.
- [ ] Implement Remote Data Access transport and verify Pull, Push and SubmitSql against a compatible server.
- [x] Match all 849 recorded CE 4 API entries and fail the test run on missing or extra declarations.
- [x] Compare replication configuration, validation, asynchronous error delivery and disposal with CE 4. Run the same code in a precompiled client.
- [ ] Read and persist native merge subscription metadata. Verify create, reinitialize and drop against the original provider.
- [ ] Implement server synchronization and verify data transfer, conflicts, progress and cancellation against a compatible endpoint.

## 4. Release gates
- [x] Compare public parameter names, flags, params arrays, type modifiers, introduced interfaces and method dispatch with the live CE 4 assembly. Verify command cloning and decimal parameter dispatch.
- [x] Publish .NET 8 and 10 clients with a transitive Microsoft.SqlServer.Compact dependency and verify a committed write from a precompiled .NET Framework library.
- [ ] Compile additional unchanged consumer projects and compare binary identity requirements, custom attributes and exceptions.
- [x] Run differential suites against the original provider on Windows. Reopen managed output natively, verify, mutate and read it back.
- [x] Compare seeded DML, pending and committed data, duplicate keys, rollbacks and cross-provider reopens with CE 4 on Windows.
- [ ] Run managed tests on Windows, Linux and macOS across x64 and Arm64. Include randomized, malformed-input and performance regression tests.
- [x] Build a managed-only NuGet preview. Verify isolated .NET 8 and 10 package clients under Windows ARM64 and x64. Provide a [migration guide](migration.md) and [versioned compatibility matrix](compatibility.md).
- [ ] Qualify the package on all target platforms, review remaining compatibility limitations and ship the release.

## Open reliability issues
- [x] Exercise a Windows reader blocking replacement for 850 ms and a competing writer changing the source during retry. Check the on-disk contents after both outcomes.
- [x] Guard replacement and reopen against cooperating processes. Check immediate and deferred writer handoff, a blocked Windows rename and writer termination.
- [ ] Stress-test file replacement under contention with external writers and alias paths. Windows access denied retries now check the file contents before retrying. The close/rename/reopen sequence still has a race window.
