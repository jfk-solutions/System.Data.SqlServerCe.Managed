# Storage experiments

The test fixture was created with Microsoft.SqlServer.Compact 4.0.8876.1 (x86) using SqlCeEngine.CreateDatabase and the following statements on a German Windows installation.

```sql
CREATE TABLE Items (Id int NOT NULL, Name nvarchar(60), Qty int, Extra nvarchar(10))
INSERT INTO Items VALUES(42,'hello',13,N'東京')
INSERT INTO Items VALUES(5,N'Grüße',NULL,NULL)
```

The active root map lives at the physical address in header offset 44. Each map packs three 20-bit addresses in eight bytes. Old physical copies remain in the file after commits. Scanning every physical page would expose stale data. The reader resolves logical page IDs through both maps and checks each active page's tag and checksum.

For the observed heap layout, the low 12 bits at offset 20 hold the slot count. Four-byte slots grow backwards from the page end. Records begin at offset 24 and contain a chain pointer, column count, null bitmap, fixed values and a variable-length directory. Each directory entry stores a payload-relative start and a compression flag. Uncompressed text uses little-endian UTF-16.

The writer repacks heap data pages and recomputes their checksums. It grows files by 64 KiB extents and updates the secondary page map and table directory. It cannot maintain indexes, handle concurrent users or guarantee recovery. All tests must work on copies.

## Multi-page tests

Chained.sdf contains the same Items schema with 160 copies of (1, REPLICATE('a',60), 10, NULL) inserted by the original provider. It includes records split across pages. Each chunk begins with a 32-bit pointer to the next chunk. The high 20 bits select the logical page and the low 12 bits select the slot. The reader rejects missing, reused and cyclic links.

The managed growth test begins with Items.sdf and inserts 1100 rows in a transaction. The native test checks the row count and final value, inserts a row and verifies the file before returning it to the managed reader.

When an inline directory fills, the table root switches to a type 8 bitmap page. The bitmap stores its count and logical page bounds at offsets 16, 18 and 20. The bit for a logical ID starts at byte 32 plus the ID divided by eight. The writer supports one such bitmap and allocates from the first secondary map.

## Wide records

Wide.sdf uses the Items schema with Name widened to nvarchar(3500). The native fixture has two rows with Id 1, Name consisting of 3,000 copies of U+6771, Qty 10 and Extra NULL. The managed test inserts 3,500 copies of U+754C and a trailing string into a new row. The original provider checks both fields, the original row count and database integrity.

When a record exceeds one page, the writer puts its continuation at slot zero of the next data page. Only the head carries the start flag. Each chunk has its own four-byte pointer. The final pointer is zero. This encoding handles inline variable-length values, including wide nvarchar columns. It does not implement the separate storage used by ntext or image.
