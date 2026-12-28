# Storage experiments

## SDF read and write limits

Version 1 keeps the SQL CE 4 file format. An extension such as `ROW_NUMBER()` computes values in the managed query engine. Saving the result to a table writes ordinary SQL CE column data. The [native check](../tests/VerifyNative.ps1) runs enhanced verification, reads the saved rank and updates it with Microsoft SQL CE 4.

| Area | What works | Current boundary |
| --- | --- | --- |
| File version | Open and update CE 4 files, including both CE 4 password modes | CE 3.5 SP2 needs a [supported upgrade](#legacy-upgrade). Other header versions and cipher combinations are rejected. |
| Row decoding | Ordinary records, spanning rows, inline and external values | Unknown record flags, column arrangements or catalog layouts can prevent reads. |
| File size | Tested an active heap page at the end of a 4,091 MiB SDF with both providers | `Max Database Size` defaults to 256 MiB and accepts 16 through 4,091 MiB. Writable opens read the full file. Read-only opens can skip unallocated extents. Allow temporary disk space when the data exceeds the [cache budget](#snapshot-cache). |
| Heap and large values | Inline directories and multiple bitmap groups, including empty leading slots | A single IMAGE or NTEXT descriptor covers 93 maps of 1,527 pages each. [IMAGE boundary tests](#image-boundary) match Microsoft at 579,404,880 bytes. Memory and file limits may apply earlier. |
| Index maintenance | Common multi-level indexes and supported column combinations | Unknown tree layouts, null policies, separator sizes and unrecognized index descriptors may prevent writes. |
| Index statistics | Single-column tinyint, smallint, int, bigint, bit, money, datetime, real, float, numeric and uniqueidentifier indexes in both directions, including duplicate keys, gaps and NULL. Up to four 40-byte steps, five 32-byte steps or seven 24-byte steps fit inline. Larger histograms use catalog pages. | The writer keeps up to 200 steps. For large distributions, [range boundaries](compatibility.md#integer-index-statistics) can differ from CE 4. [Automatic refresh](compatibility.md#automatic-statistics-refresh) covers selected SELECT, UPDATE and DELETE plans on a single writable connection. Writes sample the index before changing rows. Other plans can differ. See [numeric comparisons](compatibility.md#parameters-on-numeric-and-money-columns). |
| Collation | Printable ASCII plus tested Latin, Greek and Cyrillic weights in 29 locales | Indexed text and catalog identifiers need an encodable sort key. Other scripts or locale-specific weights may prevent a change even when a scan works. Ordinary unindexed Unicode text does not require an index key. |
| Schema and rebuilds | Supported defaults, keys, [mutual foreign keys](#foreign-key-cycles), identity, rowversion and tracked tables | Unknown generated columns, unsupported constraints or an incomplete system catalog can block writes. |

Use a copy to test the operations your application needs, including updates to indexed values, commit, close and reopen. A read-only scan cannot validate the write path. These limits describe the current implementation and can change as new native fixtures become available.

## Foreign key cycles

`Compact` normally copies parent tables before their children. When every remaining table depends on another pending table, the provider copies one table with its keys and rows and defers the references to missing parents. After copying all tables it installs those references using the same checks as `ALTER TABLE ... ADD CONSTRAINT`. A failed check prevents publication. This ordering is internal to the rebuild. Ordinary writes still enforce foreign keys immediately.

The [cross-provider tests](../tests/AlterConstraintTests.cs) compact populated databases with two tables referencing each other through composite keys and a three-table cycle with one `ON UPDATE CASCADE` edge. They check constraint names, invalid inserts, restricted deletes, a cascaded update and rollback. A cycle of references does not permit a loop of cascading updates or deletes.

## Native fixture

The test fixture was created with Microsoft.SqlServer.Compact 4.0.8876.1 (x86) using SqlCeEngine.CreateDatabase and the following statements on a German Windows installation.

```sql
CREATE TABLE Items (Id int NOT NULL, Name nvarchar(60), Qty int, Extra nvarchar(10))
INSERT INTO Items VALUES(42,'hello',13,N'東京')
INSERT INTO Items VALUES(5,N'Grüße',NULL,NULL)
```

The active root map lives at the physical address in header offset 44. Each map packs three 20-bit addresses in eight bytes. Old physical copies remain in the file after commits. Scanning every physical page would expose stale data. The reader resolves logical page IDs through both maps and checks each active page's tag and checksum.

### Snapshot cache

### Reading active pages

Both connection modes use the allocation maps to find neighboring active 64 KiB blocks. Once the resident cache fills, the loader can fetch up to 16 adjacent blocks in one read outside the directly mapped prefix. A gap in the known active blocks ends the request. The loader still checks the identity and checksum of each active page. It returns the pooled buffer after validation and retains the encoded blocks in the snapshot cache.

The [active extent test](../tests/ExtentCacheTests.cs) builds a 384-row table with a 256 KiB cache and appends 4 MiB of unused space to a copy. It compares all requested offsets with an independent reading of the allocation maps. In the test, 25 active blocks required six stream reads for plain files and both CE 4 encryption modes. The test also corrupts a page inside the largest request and checks that opening fails. Read counts depend on the layout, cache settings and short reads from storage.

### Read-only opens

With `Mode=Read Only` and a `Temp File Directory`, the first connection reads the header, the active allocation maps and every 64 KiB extent containing an active page. It validates the active pages on open. It leaves other extents on disk, including free space at the end of a file. This helps sparse files. A densely populated database can still require reading every extent.

The first writable connection completes the snapshot using the original read handle before switching handles. It checks the file size and compares the complete image against the newly opened file. Changes to previously captured bytes prevent the writer from attaching. Unused extents enter the comparison baseline when first captured. A failed attachment leaves existing readers on their original snapshot. A writable first connection still captures the full file on open.

The [extent tests](../tests/ExtentCacheTests.cs) cover plain and encrypted files, external truncation, a same-size modification, retry, an outstanding reader and preservation of unused bytes after commit.

### Writable opens

After checking active pages, a writer captures the remaining bytes for conflict detection. For runs of four or more unread extents it requests up to 1 MiB per read. An all-zero extent shares a zero buffer. Consecutive nonzero extents that exceed the memory budget can share a temporary file write. Each extent still has its own checksum and cache entry. The pooled read buffer is cleared before reuse.

The [read-count test](../tests/ExtentCacheTests.cs) uses a contiguous run of 35 complete extents and a final 4 KiB page. The loader makes three stream reads when each request completes in full. A second case limits each read to 37,001 bytes and checks the partial tail. The [temporary storage test](../tests/StorageFailureTests.cs) interrupts a batched write and retries the writer attachment with a reader still open. These checks cover the remaining bytes after active page validation.

### Cache configuration

The first connection to a file sets the shared cache size and temporary directory until the last connection closes. `Max Buffer Size` accepts 256 through 262,140 KiB and defaults to 4,096 KiB. The managed cache uses whole 64 KiB extents and rounds the budget down. For example, this connection allows 32 MiB of cached encoded data.

```csharp
using var db = new SqlCeConnection("Data Source=sample.sdf;Max Buffer Size=32768");
db.Open();
```

Opening validates the password, allocation maps and active page checksums. For files that exceed the resident cache, the provider can read up to 64 MiB of complete extents directly into private mappings in 4 MiB batches after the first extent. For files larger than 64 MiB, the loader checks for a root in the first extent and ten consecutive allocation maps before reserving this space. This limits read-ahead on sparse files. Beyond that prefix, the loader reuses a 64 KiB buffer for isolated extents and a pooled buffer of up to 1 MiB for adjacent active extents. Scoped handles keep each mapping alive while the loader validates it. On multicore machines, up to four workers read disjoint chunks of an unencrypted snapshot and check page checksums. Workers also record the page tag, heap owner and row count for validated heap pages and identify index leaves. On Windows they touch the private destination pages before reading. The temporary metadata covers only the complete extents filled by the workers. The allocation map still determines which pages are active. The loader checks page identity and type and verifies any remaining checksums, including encrypted pages after decryption. The regular loader visits active extents first and shares an all-zero buffer for empty extents. Both paths capture all bytes before returning a writable connection so staged publication can detect changes to inactive pages. Small databases fit in memory.

Beyond the resident cache, immutable encoded extents use temporary storage. When the cache is at least 4 MiB and no temporary directory is specified, the provider uses private anonymous memory mappings in 4 MiB chunks. These can add up to 64 MiB per open database, subject to a shared limit of 128 MiB or one sixteenth of the memory available to the runtime, whichever is smaller. Mappings use OS paging and can increase process memory. A cold point lookup copies just its 4 KiB page from a mapping.

If the limit is reached, mapping fails, the cache is smaller or a temporary directory is specified, the provider uses a private temporary file. Each reload from this file checks the extent's SHA-256 digest. Heap and large value page views retain addresses, so an old reader can retrieve its original data even after another connection replaces the SDF. Encrypted pages stay encrypted in temporary storage. The cache file is exclusive and uses delete-on-close on Windows. On Unix the provider removes its directory entry before writing data.

Use `Temp File Directory` to choose the location. Otherwise the system temporary directory is used. Plan for space for the nonzero extents, extra versions held by readers and a separate staged file when publishing. Old slots become reusable after their last reference is collected. The provider releases the cache on final close. A larger budget can avoid temporary I/O for repeated scans.

Staging and comparison consume adjacent anonymous extents directly while the mapping is held. For file-backed storage the provider reads runs of four or more complete spilled extents in batches of up to 16. It reuses up to 1 MiB of private scratch space per pass. These reads use resident data when available and avoid filling the query cache with sequential misses. Each reload from the spill file checks SHA-256, with up to four workers checking independent buffers. The staged, original and reopened files still undergo complete byte comparisons. [Publication tests](../tests/PublicationTests.cs) cover inactive extents across multiple batches and, on Windows, changes to the middle and end of the staged file.

The budget applies to cached encoded extents. Page directories, indexes, query results, decoded values, pending writes and buffers still in use take additional memory. Full rewrites and large transactions can still require substantial working space. The [cache tests](../tests/ExtentCacheTests.cs) use 256 KiB with plain files and both CE 4 encryption modes. They exercise rollback, immediate commit, several heap rewrites, an older reader, verification and shrink. The [large directory test](../tests/VerifyLargeDirectories.ps1) checks retained managed memory separately from cumulative allocations.

### Temporary query space

The first open of an SDF establishes two size settings. Both default to 256 MiB and accept 16 through 4,091 MiB. A later connection shares the limits until the final session closes.

- With `Temp File Directory`, `Temp File Max Size` supplies the query workspace limit. An SDF larger than this value can still open and scan. The managed provider reserves four 4 KiB pages and accounts for work rows in the remaining pages.
- Without that directory, the managed provider subtracts active database pages from the `Max Database Size` budget. The separate temporary size option has no effect in this case.
- Error 25104 reports insufficient space. A failed query leaves the connection usable.

[The shared test](../tests/TempFileLimitTests.cs) creates 5,600 rows with wide Unicode values. At 16 MiB, both providers sort 4,092 of these keys and reject 4,093. At 17 MiB the boundary moves to 4,348. Shortening a sort key from 1,009 to 1,008 UTF-16 characters lets two records fit per page in this projection. An indexed ordering and a plain scan succeed at the smaller limit. The comparison also covers DISTINCT, grouping, successful reads after failure and conflicting settings on a second connection.

Managed queries account for logical pages per operation while using in-memory collections. They do not write query rows to an SDF or grow the source file for a sort. The snapshot cache has its own backing store. Neither the cache size nor working set is bounded by the query limit. Exact space requirements may differ for multiple simultaneous operations, compound or computed keys, long values, joins, windows and plans that choose a different index.

### Automatic shrink

The first connection to a file sets `Autoshrink Threshold` for the shared session. The default is 60 percent. Zero disables automatic shrinking. A threshold of 100 cannot be reached while any page is in use. Opening and closing a file without writing leaves its size unchanged.

The managed calculation reserves 16 pages (64 KiB) beyond the live page count. When the remaining free space meets the threshold, the writer rounds the required size up to a whole extent. A shorter image shares untouched extents with the previous generation. The writer copies active pages beyond the new end into vacant addresses, updates the affected maps and checksums, and keeps logical page IDs and encrypted payloads intact. Publication uses full file replacement even when shadow commits are enabled. Deferred commits publish to other local connections first and persist the shorter image at flush. This can change the physical addresses of pages and the amount of unused space in a database.

[Cross-provider tests](../tests/AutoShrinkTests.cs) use copies of a Microsoft-created file with two 1 MiB values. With 269 active pages out of 544 after a deletion, both providers shrink at 47 percent and retain the original length at 48 percent. They also agree at 0 and 100. Further checks cover rollback, the first connection's setting, a deferred commit, an encrypted file spanning multiple maps and Microsoft enhanced verification. The managed tests keep an older reader open and exercise a blocked immediate commit on Windows. The reserve reflects observed thresholds. Exact final file sizes and page placement can differ from Microsoft CE.

### Large writes and unchanged payloads

For tables without long-value columns, a pending insert batch keeps its first 2,048 new rows as separate records. Further records go into 64 KiB blocks with length prefixes. No record crosses a block boundary. Small records with identical headers and null masks share that prefix. The reader restores it in a reusable buffer. Saving the table and rebuilding its indexes can read these blocks sequentially. A consumer that needs a mutable list expands the packed suffix. This representation exists only in memory.

When repacking an indexed heap, the writer keeps the first row ordinal and physical slot for each page that starts a record. Each index walks these runs independently. The first row can start after a continuation slot. Existing heaps with gaps and catalog backlinks still use explicit slot lists.

When at least 1,024 rows are already ordered by a unique, non-null, single-column int or bigint key, the index builder plans leaf boundaries in one pass. A second pass packs one leaf at a time, keeping independent separator keys for the branch levels. New index leaves alternate between two construction buffers so each page can link to its successor. The heap writer also reuses completed page buffers and retains their logical IDs. Other orders use the general sorter. These paths preserve the CE key bytes and existing page layout.

A private working image can hold up to one additional `Max Buffer Size` window of modified 64 KiB extents. When the writer needs more space it copies an older extent to an anonymous mapping or the session's temporary file. Pages stay encoded, including encryption where applicable. Once the copy succeeds, the writer can reuse the buffer for another extent if no reader has borrowed it and no other snapshot shares it. The writer copies all 16 pages of the destination extent or clears the entire buffer for an empty extent. A storage failure while evicting a dirty extent makes the incomplete transaction ineligible for commit. Roll it back before retrying. Row buffers, indexes, query results, sparse page replacements and the application's input values require additional memory.

IMAGE and NTEXT inserts reuse a scratch page and retain page addresses once the contents have been encoded. Index construction and foreign key checks decode their key columns separately. An UPDATE preserves the existing long-value descriptor when the value is unchanged. The ownership check still verifies data and map page types, distinct references, lengths and map counts. Expressions such as `DATALENGTH(Payload)` can read the original value while a simultaneous assignment replaces it.

[LargeWriteTests.cs](../tests/LargeWriteTests.cs) inserts 24 one-MiB images with a 256 KiB cache and a 26 MiB database limit. It rejects a duplicate key and reads an evicted value inside the transaction. It then changes a separate integer on every row and through an updatable result set, and checks that the file length stays constant. A separate failure case compares the file byte for byte after a failed spill and rollback. Run the managed cases with the following command.

```sh
dotnet run -c Release --project tests -- --large-write
```

The test checks retained managed memory after collection before commit. Its 8 MiB regression threshold excludes the caller's preallocated input buffer and does not measure peak process memory. The Windows interoperability workflow also verifies both output files with Microsoft SQL CE 4 and compares all keys, marker values and payload hashes.

### Testing high page addresses

[LargeAddressTests.cs](../tests/LargeAddressTests.cs) moves a native heap page to the last physical page of a 4,091 MiB test file, clears the original location and recalculates the allocation map checksum independently. It checks rollback, immediate commit, the changed last page and its checksum, enhanced verification and reopening. The Windows script then verifies, reads and updates the file using Microsoft SQL CE 4 and reads that change with the managed provider. This test exercises the largest configured file size with a mostly empty database. It does not measure memory use for 4,091 MiB of populated rows.

Run in PowerShell 7 with the x86 Microsoft assembly next to its native dependencies and at least 9 GiB free for the file and its staged replacement.

```powershell
pwsh -NoProfile -File tests/VerifyLargeAddress.ps1 -Provider path/to/x86/System.Data.SqlServerCe.dll
```

Each page entry stores its physical address alongside the page buffer or view. Copying a page for editing preserves that address. A write starting from the connection’s committed snapshot clones the catalog and borrows verified decoded pages. For directories with at least 256 entries the writer shares the immutable base and copies only a bounded set of changes. When the set reaches 256 keys, the next edit creates a private directory. New pages join the same bounded set in insertion order. Removing an entry creates a private directory before the slot can be reused. Large snapshots cache the active address bitmap after the first point commit and adjust it for relocated pages. The writer copies each borrowed buffer on first mutable access. A later statement working on uncommitted changes reloads the encoded image and may inherit only buffers that remain immutable. For a write based on the committed snapshot that replaces individual pages without changing the catalog or encryption parameters, the publishing connection applies the same directory sharing rules and keeps the immutable catalog. It checks the relocated page tags and physical addresses against the updated maps. Plain pages share the immutable buffers sealed with checksums by the writer. Encrypted payload pages are decoded and their checksums verified again. This avoids scanning all map entries and comparing every unchanged page. An existing streaming reader keeps its previous directory. A new connection still validates the password and resolves its own page maps. Other writes use the regular image loader.

For eligible inserts, indexed updates and deletes the writer preserves the previous physical pages. It assigns new copies to the lowest free physical addresses, then places the affected secondary maps and finally the root map. The header selects the new root at offset 44. Deferred commits visit modified pages by logical ID. Immediate commits visit statements from newest to oldest, preserving the page order within each statement. A repeated page appears only at its most recent position. Secondary maps follow in reverse order of first encounter in that sequence. Each secondary map advances its counter by the number of relocated pages it covers. The root counter advances once per publication. Tests cover one and three secondary maps. The writer can add a heap page or new leaves from multiple indexes after checking the complete secondary map against the previous version with only the planned new entries. Unrecorded changes, other allocation tree changes or insufficient space for the extra copies trigger regular image publication.

Managed processes coordinate file opens and replacements with a named mutex derived from the absolute path. A writer holds it from before closing the original through reopening and checking the new image. An open attempt releases it before waiting on a sharing violation. In-place engine operations also participate. The publication tests cover immediate and deferred writer handoff, forced termination and a Windows reader blocking replacement while a second writer tries to open.

This coordination requires the same normalized path and a shared OS mutex namespace. Alternate paths, other hosts, independent mutex namespaces, older versions and applications that ignore the mutex can still race the final rename. Keep external writers away from open files.

For a staged replacement of at least 4 MiB on multicore Windows machines, the provider holds both files open against writers while comparing their bytes concurrently. It checks permissions and links before replacement and checks the published file again after reopening. Each retry repeats the comparisons. On systems with advisory sharing the target comparison stays last. The [commit measurements](../benchmarks/README.md#immediate-commit-costs) predate the final check of staged file permissions.

Before renaming a staged file, the provider checks its Windows DACL or Unix access bits again. A detected change raises `DBConcurrencyException` and discards the temporary file. The check and rename are separate operations. Use a directory where only trusted users can modify files. The check does not compare Unix extended ACLs or file ownership.

A primary-key delete needs the row position in heap order for existing cursor bookmarks. When loading an immutable heap page view, the provider counts slot flags equal to 2. Only those slots begin rows. The count fits alongside the 20-bit page address in the in-memory directory. A detached page no longer uses this count. The provider reads its current slots, and on the target page counts only slots before the deleted record. No counts are added to the SDF.

Several indexed updates or deletes in one explicit transaction can share the same committed page directory. Each statement starts from the original directory plus the encoded pages saved by earlier statements. Writes detach borrowed buffers, so rolling back to a savepoint restores its own version. Changes to allocation maps or the catalog use the full loader. A single commit can still require a staged replacement when the file has too few inactive pages for the changed rows, indexes and maps.

### Temporary storage failures

The [failure tests](../tests/StorageFailureTests.cs) impose a quota on a temporary stream. They interrupt a write after 53 bytes and check that a retry reuses the same 64 KiB slot within the quota. A second test interrupts an encrypted IMAGE insert, rolls back and verifies the entire 1,100,000-byte value after retry. A third test interrupts the read of a spilled extent during final close. It checks the original file, removal of the staging file, one FlushFailure notification and persistence after retrying Close. These tests simulate I/O errors and do not require filling a volume.

An additional Windows test holds a real file handle that blocks replacement of the SDF during an opt-in result set batch. It closes the cursor in one trial and the connection in another. Once the handle is released, repeating the close must publish the rows exactly once. The retry retains the writer slot and applies only after insert preparation succeeds and while the session is healthy.

## Safe file replacement

Set the switch once at process startup before opening connections. It defaults to off.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.SafeFileReplacement", true);
```

With this switch on, the provider writes a complete temporary SDF beside the database, flushes it, checks the staged and original files, replaces the original and verifies the reopened file. The active file header is never overwritten in place during commit. The SDF format is unchanged. Allow free space for the staged file. Even a one-row change can involve the entire database.

This policy applies to both `Mode=Read Write` and `Mode=Exclusive` and takes precedence over `InPlaceShadowCommits=true`. The older `System.Data.SqlServerCe.Managed.InPlaceShadowCommits` switch set to `false` at startup still forces replacement. Shared Read already uses replacement.

The switch controls publication, independently of transaction timing. A deferred commit still uses the flush interval (ten seconds by default). A deferred change queued with safe replacement enabled retains that requirement until flushed. Enabling the switch before a pending flush also forces replacement. Use `transaction.Commit(CommitMode.Immediate)` when the caller must wait for publication.

Replacement reduces exposure to a torn header. Power-loss behavior also depends on filesystem and device guarantees. Keep independent backups and close connections before copying an SDF. Enabling this policy does not repair existing damage or enable [automatic recovery](#opt-in-recovery-on-exclusive-open).

<a id="exclusive-shadow-commits"></a>

## Shadow commits

Both the default `Mode=Read Write` and `Mode=Exclusive` enable page-level publication for eligible writes. The shared writer serializes publication across connections in the same process. Existing readers can continue using their immutable snapshots. The commit schedule stays the same. `Commit()` uses deferred publication with a default flush interval of ten seconds. Use `Commit(CommitMode.Immediate)` to wait for publication.

```csharp
using var db = new SqlCeConnection("Data Source=working.sdf;Mode=Exclusive");
db.Open();
using var tx = db.BeginTransaction();
using var cmd = new SqlCeCommand("UPDATE Items SET V=1 WHERE Id=7", db, tx);
cmd.ExecuteNonQuery();
tx.Commit(CommitMode.Immediate);
```

Use [safe file replacement](#safe-file-replacement) to disable page-level publication. `Mode=Shared Read` always uses replacement. Keep external writers and replacements away from the open database. Windows permits concurrent raw readers in `Read Write`. A file copy during writes can mix different generations. Close all connections before copying a database. Unix locks are advisory. Length and timestamp checks can detect some path changes but cannot guarantee file identity. Page-level publication applies to eligible immediate writes and to one deferred generation flushed by the timer or the last close. A second commit before that flush may reuse pages still referenced by the on-disk root. The provider then stages the entire file. Page-level writes can append whole 64 KiB extents. Shrinks and full rewrites use staged publication. The fast path requires consecutive revisions, a matching new root revision and header changes confined to the checksum, revision and root address.

1. Compare file length and the current header with the committed snapshot.
2. Write data and maps to inactive pages, call `Flush(true)` and read each changed page back. A mismatch stops the commit while the old header still selects the previous generation.
3. Write the first 512 header bytes, call `Flush(true)` again and compare the entire 4 KiB header page with the expected image.

If the process is still running and readback proves a partial header switch, the writer attempts to restore, flush and verify the previous header. It leaves a complete new header or unrelated damage untouched. A write or readback failure still faults the session. Close it and check the file before reuse. **A power loss can still tear the header.** Caches can mask missing writes and a successful readback cannot establish sector atomicity. Keep an independent backup. [Tests](../tests/ShadowCommitTests.cs) inject a damaged page and a short header write in all three encryption settings. They also compare successful output with staged publication across repeated changes, rollback and deferred writes. Native CE verifies, reads and writes the results.

### Opt-in recovery on exclusive open

If a shadow commit stopped during its 512-byte header write, first preserve the file. Open an isolated copy in a dedicated recovery process with this switch enabled.

```csharp
AppContext.SetSwitch("System.Data.SqlServerCe.Managed.RecoverShadowCommits", true);
using var db = new SqlCeConnection("Data Source=working-copy.sdf;Mode=Exclusive");
db.Open();
```

**Opening the file can replace it and expose an unacknowledged transaction.** Check the affected rows before retrying the operation. The switch is process-wide, independent of the write switch and off by default. It applies to any exclusive open with error 25017. A CE file does not identify which provider wrote it.

Recovery requires a complete new checksum and a header matching a prefix of the newer generation followed by the remaining bytes of the previous generation. The two root revisions must be consecutive. The checksum must distinguish them. The provider validates both generations, including their catalog, row counts and indexes, before staging the complete file with only the header selector restored. This requires space for another copy of the database. A valid header always wins, even when a newer inactive root exists.

A missing checksum, ambiguous roots or failed validation leave the source untouched. Keep the original and consider explicit salvage to a separate file. The checksum detects many accidental changes but cannot prove the origin of the write. Arbitrary sector damage and storage devices that lose flushed data remain outside the tested cases.

### Process termination during publication

The [shadow worker](../tests/ShadowCommitTests.cs) pauses inside the file write and the parent kills the process before the transaction returns. Each test uses a new copy, reads every row after reopening and checks the resulting database with enhanced verification. Run `dotnet run -c Release --project tests -- --shadow` to repeat all four cases for plaintext and both encryption modes.

| Last bytes flushed before termination | Result for the 256-row fixture |
| --- | --- |
| First 256 bytes of an inactive page | Previous generation |
| All relocated pages, before the header switch | Previous generation |
| First four bytes of the new header | Default verification failed. Both explicit salvage and opt-in exclusive recovery recovered the update. |
| All 512 bytes of the header switch | Updated generation, even though the caller did not receive confirmation |

A caller that loses the connection during commit must check the data before retrying. These tests force specific bytes through the file system and terminate the writer process. They leave the OS and storage controller running.

## Interrupted headers

We captured Microsoft SQL CE 4 files immediately after `Commit(CommitMode.Immediate)` while the connection was still open. In a fixed-length update the previous data remained readable with the old header. The new image changed a data page, a secondary map and the root map. Only three header fields changed, the checksum at offset 0, the revision at 8 and the root address at 44. The final close changed activity counters starting at offset 512 and recomputed the checksum. These snapshots show file contents at each boundary. They cannot establish the order of device writes.

[Six comparisons](../tests/PageComparison.cs) matched every byte before close for an update and a delete on plain files and files with Platform Default or Engine Default encryption. The [interruption tests](../tests/PageParityTests.cs) overlay a prefix of each updated header on the previous header while keeping the new pages. Both providers gave the same results.

| Bytes from the new header | Immediately after commit | After final close |
| --- | --- | --- |
| 0 | Previous row | Previous row |
| 4 or 44 | Error 25017 | Error 25017 |
| 48 or 512 | Updated row | Error 25017 |
| 1,024 | Unchanged beyond byte 48 | Updated row |

Enhanced verification failed for the mixed headers that raised 25017. Neither provider automatically repaired them with default settings. The before-close tests also restored just the old checksum or revision and corrupted the address, revision or both. In each failing case, explicit `RecoverAllPossibleRows` recovered all eight rows including the update and left the source unchanged with a separate destination. For the four torn prefixes after close, strict repair reported 25142 and both salvage policies recovered the updated data. A damaged root or secondary map checksum raises 25156 on open.

For a torn selector the managed salvage path requires intact format and encryption metadata and two unambiguous consecutive root generations. If the address or revision matches neither generation, the stored checksum must identify exactly one reconstructed header. The provider verifies both maps, catalog, row counts and indexes using private header copies before rebuilding from the newer generation. Recovered changes may include a transaction that never finished publishing. Use a separate destination and compare with a trusted backup. These tests simulate damaged bytes, not an actual power cut.

### Erased header

When the first 512 bytes or the entire 4 KiB header page are zero, the original locale and encryption settings are lost. Opening the test files failed with 25017 and 25127 respectively. For plaintext files both providers recovered all eight rows from the newer generation with either salvage policy. Strict repair returned 25142. When supplied the password for either encrypted fixture, all three repair policies returned 25140. The password alone cannot restore the missing encryption metadata.

Managed salvage constructs a temporary plaintext header using the source connection's creation locale, then checks two consecutive generations before rebuilding. Set `Locale Identifier` on the destination if the original collation is known. A restored file can differ in locale and header counters. Keep the damaged original and validate a separate recovery copy. Recovery with only one readable root remains unsupported.

## Committed snapshots

For eligible autocommit writes and single-statement transactions the provider stores encoded pages by physical offset over an immutable base image. Each connection can read the latest committed version before the disk flush. Older snapshots keep their own page mappings. Replacing the same offset repeatedly leaves one entry for that offset in the current version. When staging a full file with up to 64 replaced pages, the writer streams the unchanged ranges and encoded replacements in physical order. The staged, original and reopened files are checked against the respective version in the same order. Larger change sets merge replacements into 64 KiB extents. Forking the image copies the extent directory. A write detaches a shared extent before changing it, so unchanged extents can serve several snapshots. An explicit commit reads the pending encoded pages at their original offsets and places them at new addresses in a separate directory. A failed replacement leaves those original offsets available for retry.

An explicit transaction has its own session. After a successful commit it offers the immutable snapshot to the parent session. The next refresh can reuse that snapshot only if the shared file still holds the exact same version. A newer peer commit forces a fresh load. Open readers retain their earlier snapshots.

Under the default deferred write policy, the shared file holds a committed version visible to readers and the original on-disk bytes used for publication checks. Further commits replace only the visible version until the timer fires, the last session closes or a synchronous writer publishes. The first session selects the interval until the last close. Native CE 4.0.8876.1 probes on Windows with intervals of 1, 2 and 3 seconds wrote at about three seconds. Intervals of 4 and 6 wrote at about six seconds, 7 at nine seconds and 10 at twelve seconds. The managed timer uses the requested seconds directly. The observed rounding in the older build is separate from the potentially missing flushes described by [Microsoft KB2979868](https://support.microsoft.com/en-us/servicing/sql/hotfix/kb2979868-fix-it-takes-longer-time-than-flush-interval-to-flush-committed-transactions-in-sql-server). We have not verified the timer cadence of the hotfix. A timer schedules an attempt and cannot guarantee completion by a particular time. A subsequent write does not restart the deadline. A successful replacement cancels the pending timer. A failed replacement that leaves the original intact can be retried. The file lock serializes timer callbacks and synchronous publication.

Full replacements check the staged, original and reopened files byte for byte. The comparison reads up to 512 KiB per block with a pooled buffer cleared on return. This reduces file read calls while preserving the original checks, including the last partial block.

For an indexed DELETE using a unique lookup, the writer prepares changes to every index before editing the heap. It decrements subtree counts along the primary index path and removes the matching row pointer from every index. A secondary branch remains unchanged when no separator moves. The writer adds the released heap page to the sorted free-space list if it has room and the page is absent. When the following key still has a valid prefix, the writer shifts encoded entries and their offsets without recompressing them. Otherwise it repacks the leaf. Separator changes and empty leaves use the full writer.

The heap slot becomes 0x01000000. The high 12 bits at offset 16 accumulate freed bytes. The low 12 bits at offset 20 exclude trailing unused slots. Neighboring slots retain their positions. The table row count at offset 388 decreases by one. On indexed tables the change counter at 380 increases by one per inserted or deleted row and once per updated row whose stored index keys change. Changing two keys on one row still counts once. Offset 384 retains the counter before the first change in the transaction. A fixed-width index histogram records the counter at payload offset 24 when built or refreshed. Steps start at payload offset 68. Bigint, money and float steps occupy 32 bytes with an eight-byte boundary at step offset 24. Datetime also uses 32 bytes, with time and day counts at offsets 20 and 24. The smaller integer types, bit and real use 24 bytes with a boundary at offset 20. A true bit is stored as 0xFFFF. Numeric steps occupy 40 bytes. The 19-byte boundary at offset 20 holds precision, scale, sign and a 16-byte little-endian magnitude. Each uniqueidentifier step occupies 40 bytes. Its 16-byte boundary starts at offset 20 in the same byte order as Guid.ToByteArray(). The writer reverses the index key permutation and removes the descending sort inversion before storing the boundary. Boundaries use little-endian storage. The array at 392 holds four-byte statistics indexed by catalog ordinal. For a nonunique index the writer decrements the distinct count only if the removed key has no other entry. The first count change in a transaction saves the original row count and index statistics at 1388. Later statements preserve these values. The heap and affected index pages advance their page counters at offset 8 before checksum calculation. The table root advances once for the row, once for each removed distinct nonunique key and once when a new page enters the free-space list. As in CE 4, discarded bytes may remain in free space.

For an eligible UPDATE, the unique index supplies a logical page and slot. The writer rechecks the full predicate and evaluates assignments against the original row. It encodes the replacement once and compares every old and new encoded index key. If the keys match, the writer checks slot bounds, overlap and the free-space counter. It replaces equal or shorter records at the old offset. A shorter record leaves the old suffix in free space. On a previously full page, shrinking a row can bring the total available space up to 64 bytes. At that threshold the writer registers the page in the sorted free-space directory if there is room. A page already above the threshold retains its existing membership. Releasing a continuation can register another page in the same statement. A longer record moves to the end of the used region when it fits. The entire previous record then counts as free space. Neither operation renumbers the slots.

When there is insufficient contiguous space, the writer packs the other records in physical order and appends the replacement. If necessary, it can store the remaining bytes in a continuation slot on the existing last data page. The first four bytes of the head record identify that slot. The continuation starts with a zero link. Index entries still point to the original head slot. The writer recalculates checksums and encrypts the changed pages where required.

For a new row with all variable fields NULL, CE omits the variable column directory. An update that clears the last non-NULL variable field retains an existing directory with zero offsets.

For existing multi-page rows, the writer validates all links, owners, slot flags and free-space counters before changing a page. An update keeps intermediate fragment lengths until the new payload ends. The final fragment can grow within its page. Shortening a row clears its last link and frees unused continuation slots. Deleting a row frees both the head and the continuations. The physical comparison covers shrinking, growing, collapsing and deleting two-page rows and resizing three-page Unicode rows.

A key change, repeated page in a chain, page removal or insufficient room for the continuation triggers the normal repack using the already evaluated replacement. Long columns, foreign key relationships and change tracking use the full write path from the start. Each statement works on a private copy. Eligible point writes use [shadow commits](#shadow-commits).

SQL and result-set inserts can use the existing final data page immediately after opening the database. The writer validates its owner, slot layout, scan position and available space. Transactional inserts still validate unique keys and references as they are staged. If all pending rows fit on the last page, the flush can use the same local writer. Long columns, foreign key relationships and change tracking use the full write path.

A single insert can extend a full heap without repacking existing rows. A cleared free-page hint also starts a fresh page even when the previous page has enough raw bytes left. The writer reserves a logical ID after the last heap page and a free physical slot within the file. It updates the inline directory or an existing bitmap and the secondary allocation map only after planning all index changes. Creating a new bitmap, adding another allocation map or moving existing index separators requires the full writer.

To locate the tail of a heap, the local writer reads owner IDs from validated page views and checks the headers of detached pages. This lets a single insert skip loading unrelated heap pages even when the table exceeds the cache. The local writer first plans changes to every affected index in private buffers. For one row it uses one scratch buffer per leaf to reconstruct compressed keys up to the insertion point and validates the remaining slot lengths. For multiple rows it decodes a list once and reuses it across the insertions. It places each new entry in key and pointer order, shifts the following entries and adjusts offsets while preserving existing encoded keys. A repeated nonunique key leaves the distinct count unchanged. For a single row the writer follows primary branch separators to the target leaf. A compressed successor keeps its prefix only when the inserted key shares it. Ordinary appends increment ancestor row counts on the primary index. Secondary branch counts stay unchanged, even for a unique secondary index. When an append would overflow a leaf, the writer first tries in-place prefix compression of existing entries. It retains existing compressed keys, leaves every 32nd slot as a restart when compressing new runs and stores the incoming key in full. Full rebuilds still use a separate packing algorithm. The physical comparison checks the first compression, a second pass and an append that only compresses one key, including the bytes left in free space.

A single ascending append can split a full root leaf or its rightmost child in several indexes at once. The previous maximum becomes the first key of the right leaf and its separator. Root promotion reserves two leaves and keeps the original page as the branch. A split below a branch reuses the left leaf and reserves one new page. The writer reserves distinct logical and physical addresses for all affected indexes before applying changes. A primary separator records both rows in the new child. A secondary separator starts at one, and splitting an existing right child decrements its former count by one. For an interior primary key in a full root or rightmost leaf, the writer splits the original entries in half and then inserts the key into the appropriate child. The first entry of the right child restarts prefix compression. A deeper split, a split with a following sibling, simultaneous heap growth and index splitting or a change to an existing separator uses the full writer. The physical comparison covers both split cases in autocommit and immediate transactions for plain and encrypted databases with an integer primary key.

For the observed heap layout, the low 12 bits at offset 20 hold the slot count. Four-byte slots grow backwards from the page end. Records begin at offset 24 and contain a chain pointer, column count, null bitmap, fixed values and a variable-length directory. Each directory entry stores a payload-relative start and a compression flag. Uncompressed text uses little-endian UTF-16.

The writer repacks heap data pages and recomputes their checksums. It grows files by 64 KiB extents and updates the secondary page map and table directory. The provider rebuilds supported indexes and serializes publication in the same process. [Independent point updates](compatibility.md#parallel-updates) can overlap before publication. Crash recovery remains unverified. All tests must work on copies.

## Column order after schema changes

Column ordinals select values and NULL bits. Fixed fields, bit fields and variable-length fields have separate physical offsets. CE 4 can move a converted column to the end of its section while preserving its ordinal. The reader validates that each section is contiguous. The writer emits variable fields in directory order, including when a later DROP COLUMN shifts the offsets of an earlier logical column.

## Identity counters

The table root stores the next value at offset 312, the seed at 320 and the increment at 328 as signed little-endian 64-bit integers. A separate 32-bit flag at 376 records exhaustion. Generating the last valid value succeeds and reserves the wrapped next value even on rollback. A later automatic insert raises error 25081. The numeric error parameter contains the low 32 bits of the counter.

For an int column, generation wraps at 32 bits. Narrowing a bigint column can leave the full next value in the root until compact writes the signed 32-bit value back. Widening an exhausted int column restores the next value using the direction of the increment. The cross-provider tests check both representations through AUTOINC_NEXT, insert failures and successful inserts after widening.

## Multi-page tests

Chained.sdf contains the same Items schema with 160 copies of (1, REPLICATE('a',60), 10, NULL) inserted by the original provider. It includes records split across pages. Each chunk begins with a 32-bit pointer to the next chunk. The high 20 bits select the logical page and the low 12 bits select the slot. The reader rejects missing, reused and cyclic links.

The managed growth test begins with Items.sdf and inserts 1100 rows in a transaction. The native test checks the row count and final value, inserts a row and verifies the file before returning it to the managed reader.

When an inline directory fills, the table root switches to indirect addressing. The field at byte 20 for heaps or 212 for long values is a flag. Each of the 33 packed slots points to a type 8 bitmap for a range of 32,512 logical pages. Zero slots represent empty ranges. Each bitmap stores its count and relative page bounds at offsets 16, 18 and 20. The bit for a relative page number starts at byte 32 plus that number divided by eight. The reader checks the bit count before using a map.

## Wide records

Wide.sdf uses the Items schema with Name widened to nvarchar(3500). The native fixture has two rows with Id 1, Name consisting of 3,000 copies of U+6771, Qty 10 and Extra NULL. The managed test inserts 3,500 copies of U+754C and a trailing string into a new row. A bounded indexed cursor reads this row and updates Qty to 77. The original provider checks the text fields, updated quantity, original row count and database integrity.

Open cursors identify rows by insertion number within the shared session. A deletion records a gap at the next surviving ordinal, including an empty tail after deleting the last row. Adjacent deletions merge. Two binary searches translate between current ordinals and insertion numbers in either direction. A single deletion in a fresh table uses one gap regardless of row count. The mapping is in memory only.

For SQL range queries, the reader groups matching slots by page and visits them in heap order. It reads a selected page once for ordinary rows and follows continuation pointers for spanning records. Simple forward reads outside a transaction with at most 4,096 index candidates can keep the projected rows directly. The provider evaluates filters and projections before returning the reader. Changes to parameters after execution leave the result intact.

Table-direct range scans check each selected pointer against the page type, owner, slot count, bounds and head flags. Continuation slots must belong to the same table and use fragment flags. Each chain is checked for cycles and excessive length. Scrollable and updatable result sets count record heads per page to translate physical pointers to the same bookmark ordinals as a full scan. An ordinary reader skips this step. Range scans do not validate unrelated subtrees or unselected records. Use enhanced verification to check the full table.

When a record exceeds one page, the writer puts its continuation at slot zero of the next data page. Only the head carries the start flag. Each chunk has its own four-byte pointer. The final pointer is zero. This encoding handles inline variable-length values, including wide nvarchar columns. IMAGE and NTEXT use the separate storage described below.

## Scalar types

Mixed.sdf was generated by SQL CE 4 with the following schema.

```sql
CREATE TABLE Mixed (A tinyint, B smallint, C int, D bigint, E real, F float,
    G uniqueidentifier, H varbinary(20), I bit, J money, K datetime, L nchar(8),
    M binary(9), N numeric(14,3), [a b] nvarchar(10))
```

The catalog stores the precise SQL type at row offset 45. The storage code at offset 27 is ambiguous for several pairs of types. Packed bit values follow the null bitmap. A row with all variable columns null can omit its variable directory. The test changes a smallint, bit and numeric field and checks the other values through the native provider.

## Creating tables

The catalog heap belongs to logical page 1027. Its type 6 index at 1028 contains row pointers and sorted keys for object type, owner and name. The index directory stores cumulative offsets shifted left by four bits. The writer emits primary sort weights measured from native CE 4 catalogs. Before extending a nonempty catalog it recomputes existing entries and compares their encoded keys, pointers and directory with the stored index. Unsupported layouts fail before publication.

The schema test creates Products and Order Details in a new file, exercises transactional DDL rollback, then uses the Microsoft provider to query both tables, insert into Products and create NativeExtension. The managed provider reopens the result and checks both changes.

## Index maintenance

Indexed.sdf contains T(Id int NOT NULL CONSTRAINT PK_T PRIMARY KEY, N nvarchar(10), B smallint). A native table-direct scan checks ordered keys and row pointers after managed insert, delete and update. The schema test also checks that the original engine rejects duplicates in managed primary and unique indexes with native error 25016. Repacking tracks the head slot of each row and rebuilds the supported indexes on the statement snapshot before publication. The writer packs linked leaves first, then builds successive branch levels until their separators fit in the original root. A branch stores its first child in the high 20 bits at offset 16. Each remaining child has an entry containing a row pointer, a count field, a page ID and a separator key. An in-order traversal yields one separator between adjacent leaves even across branch boundaries. Traversal rejects repeated children, unequal leaf depths and inconsistent leaf links. Rebuilds reuse existing branch pages and release unused pages when the tree shrinks.

## Password-protected files

Protected.sdf is a synthetic CE 4 database created by the original provider with the public test password RoundTrip123. The tests use companion files ending in `.secure.sdf` and `.newsecure.sdf`. They exercise native and managed creation, wrong-password rejection and read/write interoperability. The managed writer encrypts the page payload before storing it in the file image, including images used for transaction snapshots and temporary output. The CE 4 header selects the encryption mode and algorithm identifiers. The reader rejects unknown combinations.

| Connection option | Header mode | Hash | Cipher |
| --- | --- | --- | --- |
| Platform Default | 3 | SHA-256 (0x800c) | AES-128 (0x660e) |
| Engine Default | 4 | SHA-512 (0x800e) | AES-256 (0x6610) |

When creating a file, specifying a password alone selects Platform Default. An explicit mode requires a password. When opening a file, the stored mode wins even if a different mode is supplied. Both providers read, verify and modify synthetic mode 4 files created by the other provider. The physical comparison starts each writer from identical native files and checks 50 operations for each of the two encrypted modes and plain files. It excludes the header checksum and 13 runtime counters.

Shrink retains the existing encryption mode. Compact creates a new file image. With a null destination, SQL CE 4 uses Platform Default for a protected file, including an Engine Default source. Specify the destination password and Engine Default explicitly to retain AES-256.

## Foreign keys

Relations.sdf contains two native tables with bigint primary keys and a nullable foreign key from B.Ref to A.Id. The managed tests check error 25025 on restricted deletion and 25026 on orphan creation. For managed DDL, the Windows tests insert into a referenced table and verify ON DELETE CASCADE using the reference engine. The foreign key descriptor stores the delete rule at byte 65 and the update rule at byte 69 as little-endian integers (0 NO ACTION, 1 CASCADE, 2 SET NULL, 3 SET DEFAULT). Key updates capture the old parent keys before repacking records. SET NULL and SET DEFAULT can trigger downstream update actions even during a delete. Managed constraint checks operate on unpublished statement images, including changes in dependent tables. This implementation scans referenced tables during writes and currently requires supported indexes.

## Multi-page indexes

Split.sdf contains 950 native bigint keys. The managed test changes a key, inserts the original key again and rolls back a delete that collapses the tree. The Windows test traverses all 951 entries and seeks keys near branch boundaries. The schema test also adds 16 tables to force a multi-page catalog. The catalog writer checks existing leaf keys against the current row pointers, including native prefix compression, and updates table root backlinks when rows move.

## IMAGE and NTEXT

Payloads.sdf and Indirect.sdf contain synthetic binary and Unicode values written by the original CE 4 provider. The managed tests check lengths 0, 1, 247, 248, 249, 4079, 4080, 4081, 12345, 380000, 380001 and 500000. A descriptor starts with the byte length. Values through 248 bytes fit inline. External data pages carry 4080 payload bytes each. A row can point to 93 data pages directly. Beyond that limit, type 9 pages hold up to 1527 packed addresses each. The table root tracks both data and map pages in a separate directory at offset 208.

The writer checks ownership before mutation and releases obsolete pages in the statement image. The Windows interoperability test compares SHA-256 hashes for a 379441-byte image and an encrypted 7000000-byte image, replaces NTEXT using the native provider, then reads the result through the managed provider. Test outputs use the suffixes `.payloads.sdf` and `.large.sdf`.

[VerifyLargeDirectories.ps1](../tests/VerifyLargeDirectories.ps1) creates a native CE 4 file with 132 one-MiB images in one table, three in a second table and 33,000 wide rows in a third. The managed provider verifies the file, checks every payload, updates all three tables and creates a fourth table with new images. Microsoft SQL CE then runs enhanced verification and checks every key and SHA-256 digest. The Windows interoperability workflow runs this test. To run it locally, use PowerShell 7 on Windows with the x86 Microsoft assembly next to its native dependencies.

```powershell
dotnet build src -c Release
pwsh -NoProfile -File tests/VerifyLargeDirectories.ps1 -Provider path/to/x86/System.Data.SqlServerCe.dll
```

## Public sample databases

[PublicSamples.ps1](../tests/PublicSamples.ps1) checks 32 public SDF files, including schema variants and different revisions. The [manifest](../tests/PublicSamples.csv) records the source URL, byte length, SHA-256, preparation and Microsoft reference results for each file. The [Windows workflow](../.github/workflows/public-samples.yml) runs the full comparison on changes to the provider or tests. No external databases are bundled. Run it from the repository root in PowerShell 7.

```powershell
# Managed scans of the 26 files that need no native initialization
./tests/PublicSamples.ps1
# Optional live comparison on Windows with the x86 CE 4 runtime
./tests/PublicSamples.ps1 -Provider $provider
# Exercise managed changes followed by native writes and managed reopen
./tests/PublicSamples.ps1 -Provider $provider -RoundTrip
# Recheck the cursor length regression with a verified local download cache
./tests/PublicSamples.ps1 -Provider $provider -RoundTrip -Sample 19 -CacheDirectory $cache
```

| Upstream | Files | User tables | Rows |
| --- | ---: | ---: | ---: |
| [SQL CE Toolbox](https://github.com/ErikEJ/SqlCeToolbox/blob/b7317c7e7a00d04c11286db2e6c5a199e3fd9aa7/src/API/SqlCeScripting40/Tests/Northwind.sdf) including Northwind, composite keys and an empty add-in store | 3 | 15 | 3,309 |
| [LINQ to DB](https://github.com/linq2db/linq2db/blob/7277b667f76e8a9767fb043337cbc509b0aa6493/Data/TestData.sdf) revisions | 2 | 26 | 156 |
| [BLToolkit](https://github.com/igor-tkachev/bltoolkit/blob/f006d67db80a6de4958e2f2e46f44040a244b3f3/Data/BLToolkitData.sdf) revisions | 3 | 31 | 186 |
| [Chinook](https://downloads.slashdb.com/chinook/) with and without auto-increment keys | 2 | 22 | 31,214 |
| [MiniSqlQuery](https://github.com/ClusterReply/minisqlquery-old/tree/127cab76c1e81c53c05a3cdf495ee793d8515a31/trunk/TestDatabases) including a second Northwind schema and sqlce-test | 2 | 10 | 4,125 |
| [Depropanizer](https://github.com/jamestjat/sqlce/blob/c4362d519f8002d9b627f956f6b2fb60efedcbcc/data/Depropanizer.sdf) | 1 | 98 | 5,422 |
| WebMatrix [Movies](https://github.com/kazinoup/WebMatrixTutorial_Movies/blob/4fcabad5daf581c85733dafc31bd42023a073bbb/App_Data/movies.sdf) and [Movie List](https://github.com/zzhong1/MovieList/blob/3cd0d825212c54ac83eff1ea040dbfa6780e9f4b/App_Data/Movie%20List.sdf) | 2 | 2 | 11 |
| Umbraco databases and starter kits (16–19, 21–23) | 7 | 410 | 18,480 |
| Entity Framework Northwind (20) | 1 | 13 | 3,308 |
| SQL CE Code Generator (24, 26, 27) | 3 | 16 | 90 |
| LINQ to DB T4 models (25) | 1 | 10 | 64 |
| Bakery, logging, CRUD and add-in samples (28–32) | 5 | 4 | 8 |
| **Total including variants** | **32** | **657** | **66,373** |

Both providers passed enhanced verification and returned the same data across all 32 files. Eight files require CE 3.5 SP2 upgrades. Each provider upgrades a separate copy. Six CE 4 samples (16–19, 21 and 23) need a writable Microsoft open and close on a disposable copy before comparison. Those results cover the initialized copies. The script verifies the downloaded size and SHA-256 before preparation. It checks the input hash again after testing and never writes to the cached originals.

The [reader](../tests/PublicSample.cs) compares COUNT(*) with every full scan. It hashes table names, CLR types and values, including binary data, floating-point bits and date ticks. Sorting each table's row hashes preserves duplicates and ignores differences in unspecified scan order.

With `-RoundTrip`, the managed provider creates a helper table with a primary key on every copy and inserts a row. It updates existing rows where possible or inserts a marker in selected empty tables. It adds a non-nullable integer column with default 17 to the populated helper table, inserts three more rows and creates a unique composite index on `(Revision DESC, Id)`.

Both providers independently drop the index and column in a transaction, check their removal and roll back. After closing and reopening, each checks the column, the populated default, both index components, the four rows in index order and all four exact key seeks. Each compares a fresh full scan against its pre-rollback digest.

Microsoft CE 4.0.8876.1 must also read the same changed digest as the managed provider. It restores the original values and commits removal of the index, column and helper table. Both providers reopen the file and must match the initial digest. All 32 files passed this [schema and data comparison](https://github.com/jfk-solutions/System.Data.SqlServerCe.Managed/actions/runs/52284393723). The DDL runs on the helper table. These checks do not cover every possible change to the original schemas.

Samples 19, 21 and 24 exercise catalog growth into a recycled page. Microsoft scans the inline heap directory in ascending logical page order. Appending a lower page ID after higher IDs can hide tables or cause a cursor error. The writer inserts each address in order while preserving row pointers and the separate write cursor. The [offline regression](../tests/HeapDirectoryTests.cs) releases a lower page, forces its reuse and checks the packed directory. The Windows test also reads the rows with Microsoft CE. Sample 19 also exercises [cursor-written large values](#cursor-written-large-values).

The earlier LINQ to DB file and bakery sample 28 use US English with header value `0x60101` at offset 172. Older catalogs store primary weights `0D19`, `0D1A` and `0D20` for digits 1, 2 and 8. Current weights are `0D1A`, `0D1C` and `0D28`. The managed writer requires a complete match on the older column, index or constraint key before regenerating it. The [offline regression](../tests/CatalogWeightTests.cs) also rejects an unknown weight and a mismatched header.

## Randomized transaction comparison

After a Release build, run `./tests/RandomDml.ps1 -Provider $provider` on Windows with the x86 CE 4 assembly beside its native dependencies. The same compiled client replays parameterized writes on both engines, compares statements and transaction snapshots and reopens each file with the opposite provider. Windows CI uses seed 7729 with 3,000 operations. Local runs also covered seeds 67414 (5,000 operations) and 218731 (4,000 operations). The three runs produced 13,901 matching observations for 12,000 operations.

## IMAGE boundary

The managed and Microsoft CE 4 providers each inserted a 579,404,880-byte IMAGE parameter. Each provider read the other file, checked a marker every 4,080 bytes and the final byte, and ran enhanced verification. At 579,404,881 bytes both rejected the insert with HRESULT `0x80030070` and left the table empty. The test covers parameterized IMAGE inserts. NTEXT uses the same descriptor in the managed writer.

Run `dotnet run -c Release --project tests -- --image-boundary file.sdf write` with a fresh path. Use `read` on an existing test file or `reject` with a second fresh path. For Microsoft, compile [ImageBoundary.cs](../tests/ImageBoundary.cs) as an x64 .NET Framework executable referencing the CE 4 assembly and run it alongside the matching native libraries with the same path and action. Allow several GiB for memory and temporary files.

Enhanced verification checks the heap directory against the actual leaf pages and compares the large-value directory with the pages referenced by rows. This detects inconsistent directories even when page checksums are valid.

## Legacy upgrade

The Legacy.sdf fixture was generated using the [Microsoft SQL Server Compact 3.5 SP2 runtime](https://www.microsoft.com/en-us/download/details.aspx?id=5783) for x86 with LCID 1033. Its header contains 3505053 at offset 16 and 0x50003 at offset 48. The active maps, record layout and catalog descriptors for this example can be read using the shared page reader.

```sql
CREATE TABLE Groups (Id bigint PRIMARY KEY, Title nvarchar(32))
CREATE TABLE Entries (Id int PRIMARY KEY, GroupId bigint, Active bit,
    CONSTRAINT FK_Entries FOREIGN KEY(GroupId) REFERENCES Groups(Id) ON DELETE CASCADE)
INSERT INTO Groups VALUES (42, 'first')
INSERT INTO Entries VALUES (1,42,1)
```

Upgrade rebuilds the destination in dependency order, checks converted values, recreates keys and publishes a new image. The test verifies an encrypted copy and an in-place conversion. The CE 4 reference provider joins both tables and deletes the parent. The managed provider then checks the cascade after reopening.

LegacyGreek.sdf was created by the x86 CE 3.5 SP2 runtime with LCID 1032. The table Cities has Id int IDENTITY PRIMARY KEY, Title nvarchar(32) NOT NULL and Payload image. The unique index IXCities orders Title DESC, Id ASC. The test upgrades a row containing Αθήνα and a 9,001-byte image, seeks ΑΘΉΝΑ and checks the final byte. Microsoft CE 4 then inserts Πάτρα and the managed reader checks the identity after reopening.

LegacyGenerated.sdf was generated with the same runtime and locale using the statement below. The test checks that an invalid destination locale leaves the source unchanged. After a successful in-place upgrade, the managed and native providers each insert a row and check the identity, bit and text defaults.

The third variable field of a column descriptor contains its default expression, including quotes and a terminating zero. Bit 6 at byte 10 is clear when this field is present. A separate constraint of kind 3 references the column by name. These constraints do not appear in TABLE_CONSTRAINTS or KEY_COLUMN_USAGE.

```sql
CREATE TABLE Sample (Id int IDENTITY (1,1) PRIMARY KEY, Flag bit DEFAULT 1, N nvarchar(10) DEFAULT 'test')
```

## Cursor-written large values

CursorPayloads.sdf uses the Payloads schema and the native CE 4 updatable result set. It contains zero-filled IMAGE values of length 0, 1, 16, 248, 249 and 5000, inserted with CreateRecord, SetValue and Insert. Their descriptors repeat the byte length in both 32-bit words. Parameterized INSERT can leave the second word zero. Both layouts use the same eight-byte prefix before inline bytes or packed page addresses.

After SQL UPDATE, the first word contains the current length and the second can retain the original length. In sample 19 these were 1,092 and 848 bytes. The [native regression](../tests/LargeParameterTests.cs) reproduces the pair and exercises growth and shrinkage across page and inline boundaries. The reader bounds both lengths, uses the current length for data access and still verifies page types, ownership, uniqueness and directory coverage.

## Catalog compression and text keys

A streaming reader maps row ordinals to leaves using cumulative slot counts. Binary search reconstructs only the keys it compares. Starting at a selected slot, copy its suffix and walk backwards through predecessor slots until the entire inherited prefix is known. A sequential read can use the slot pointer directly. Errors in record payloads can therefore surface during Read rather than ExecuteReader.

The writer computes each leaf entry's size from the previous key on that page. It restarts with a full key when a split moves an entry to a new page. Bit zero of the starting slot marks a compressed key. The encoded prefix length follows the row pointer and, on branch pages, the child count and child page ID. Only the key bytes participate in compression. Equal keys can share all key bytes while retaining separate row pointers.

CE 4 stores a complete encoded key shorter than 512 bytes unchanged. For keys of 512 bytes or more, the stored value is the first 508 bytes followed by a four-byte little-endian checksum over the entire encoded key. Use the same checksum as for page bodies, with a zero high byte on a final odd byte. Apply descending transformations and concatenate all components before computing the checksum. Apply page prefix compression afterwards. The same rule covers catalog keys. A partial composite bound can compare only the first 508 bytes because it omits components needed to calculate the checksum.

LongKeyTests uses 300 copies of the letter a followed by either 323 or 242. These distinct strings have the same encoded prefix and checksum. Both engines match both values in an indexed range and reject the second value in a unique index. A foreign key referencing one also accepts the other. The 223 suffix provides a control with a different checksum.

Compressed.sdf was created with CE 4 on Windows. The table name consists of Example followed by 94 lowercase t characters. Its 25 nullable int columns are named Field1 through Field25. Consecutive index entries share more than 127 leading bytes. When the prefix length has its high bit set, use its remaining seven bits as the high part and consume one more byte for the low part.

To measure printable ASCII weights, insert each character between two letters into an indexed NVARCHAR column with a leading integer key identifying the character code. The tests check lookup and duplicate rejection in a native composite index after managed writes. Other character sets and locale-specific comparisons still need separate testing.

## CE 4 change tracking

The registry in `__sysOCSTrackedObjects` stores the table name, option bits shifted left by four, key type and zero-based ordinal of the first added column. Delete-only tracking uses ordinal zero. The system flag is bit 0 of catalog byte 13 for tables and columns. System index components carry bit 23 in the descriptor.

Primary-key tombstones contain a little-endian 32-bit component count followed by length-prefixed values in primary-key order. Strings use UTF-16LE. GUID tracking uses 16 bytes without a prefix. A varbinary index component starts with 45 71 hex, followed by padded eight-byte blocks. A ninth byte is 9 for continuation or the count of significant bytes in the last block. Empty binary values use 45 70 hex.

For the tested CE 4 files, the header at byte 176 contains the next commit sequence number. Commits with a begin sequence number below the next available commit number add a mapping to `__sysTxCommitSequence`. Reopening a managed file with CE 4 checks the stored context, sequence numbers and deleted key. The managed provider allocates local sequence numbers and does not reproduce gaps introduced by internal native transactions.

### GUID tracking

A uniqueidentifier column with ROWGUIDCOL has a 16-bit special column code of 1 at catalog offset 51. The column flags in INFORMATION_SCHEMA.COLUMNS include bit 256. The implicit GUID generator does not create a default constraint. A GUID tombstone contains the 16 bytes returned by Guid.ToByteArray() without the count and length prefixes used for primary keys.

Native files can mix row layouts after tracking is enabled. A record whose column count predates the three trailing tracking fields still has its original null bitmap, fixed data and variable directory. The reader expands that layout in memory before decoding values and keeps existing long-value pointers intact.

### Column positions after schema changes

The 16-bit value at catalog offset 25 is the zero-based column position used by index descriptors and row decoding. The value at offset 29 can retain gaps after disabling tracking. In native files a newly appended column can have a smaller value at offset 29 than an earlier column. INFORMATION_SCHEMA.COLUMNS reports the position at offset 25 plus one.

Disabling tracking removes three fixed-width fields. Later fixed offsets decrease by their combined width. Bit and variable positions do not move within their respective sections. Index and foreign key descriptors use the low 12 bits of each part for the column position. These positions change even for variable fields.

### Typed index keys

CE index keys sort as unsigned byte strings. GUIDs are ordered by the last six bytes first, then the clock sequence and the three remaining fields in reverse field order. This differs from Guid.CompareTo. Numeric keys use the declared scale, a sign byte and a big-endian magnitude. Negative magnitudes are complemented. Floating-point keys invert the sign bit for nonnegative values and complement negative values.

Fixed binary keys omit trailing zero padding. Variable binary keys preserve it. Both use blocks of eight bytes followed by a length or continuation byte. The empty key payload is encoded as 45 70 in hexadecimal. The typed index tests exercise actual table-direct seeks with both providers.

### Text index keys

The CE 4 header stores case sensitivity in bit 2 at offset `0x38`. Each index part also stores comparison flags at offset 8 within its descriptor. The tested values are `0x30000` for sensitive comparisons and `0x30001` for insensitive comparisons. Sensitive text keys add a case level after accents. Lowercase ASCII precedes uppercase when the primary and accent weights match. Prefix ranges use primary weights only. Catalog identifiers remain case-insensitive.

For LCIDs 1031, 1032, 1033, 1040, 1043, 1046, 2055, 2057, 2070, 3079, 3081, 4105 and 1059, the provider generates two-byte primary weights and a separate accent level. A plain letter has accent weight 2. Trailing plain weights are omitted. An expansion such as ß contributes two primary weights. Precomposed Ä and A followed by U+0308 produce the same key. Prefix bounds end before the accent level. The implementation uses explicit CE weights to keep output independent of host ICU and Windows versions.

[Cross-provider tests](../tests/TypedIndexTests.cs) cover mixed Latin strings, Cyrillic pairs and monotonic Greek, including final sigma, tonos and dialytika. Each provider creates databases for the other to query. French LCIDs 1036, 2060, 3084, 4108, 5132 and 6156 compare secondary weights from right to left. Bulgarian (1026), Russian (1049) and Ukrainian (1058) give Й a separate primary weight. Ukrainian also has distinct weights for Ї and Ь. Tests cover precomposed and decomposed forms, including Belarusian (1059) as a control. The tests distinguish rôle, rolé and rôlé and check decomposed accents and expanded letters. Other scripts and locale-specific tailoring still need comparison. LIKE uses a separate matcher.

The Nordic checks cover Danish (1030), Finnish (1035), Icelandic (1039), Norwegian (1044 and 2068) and Swedish (1053 and 2077). They include index seeks, ranges, catalog changes and precomposed and decomposed accents. In Danish and Norwegian the pairs AA, Aa and aa contribute a single primary weight related to Å, while aA remains two letters. The ASCII comparison shortcut is disabled for these two languages.

### Catalog text storage

Each variable catalog field tracks its own text encoding in the high bit of the corresponding directory entry. Latin-1 uses a set bit and a single zero terminator. UTF-16LE uses a clear bit and a two-byte terminator. Offsets count bytes from position 93. The same record can contain a wide owner name, a compressed column name and a wide default expression. Index constraints and foreign keys also carry encoded names in later fields.

### Public tracking upgrade

LegacyTracking.sdf is a synthetic CE 3.5 SP2 database with two tables, T1 and T2. Each contains an integer primary key Id, an nvarchar(10) field V and a non-null uniqueidentifier ROWGUIDCOL named G. Both had row 0 before tracking began. The original runtime enabled legacy tracking with option 15 using the primary key on T1 and the GUID on T2. Rows 1 and 2 were inserted and row 2 was deleted from each table.

The CE 4 file upgrade preserves the registry options. A separate public tracking upgrade changes __sysTrackOpt from 15 to 112 in __sysOCSTrackedObjects. Options 1 through 14 remained unchanged in a separate native comparison. This operation preserves the keys, tracking columns and tombstones. The managed writer rejects writes to tables with unsupported old tracking modes to avoid publishing untracked changes.
