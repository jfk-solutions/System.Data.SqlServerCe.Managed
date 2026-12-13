# Storage experiments

The test fixture was created with Microsoft.SqlServer.Compact 4.0.8876.1 (x86) using SqlCeEngine.CreateDatabase and the following statements on a German Windows installation.

```sql
CREATE TABLE Items (Id int NOT NULL, Name nvarchar(60), Qty int, Extra nvarchar(10))
INSERT INTO Items VALUES(42,'hello',13,N'東京')
INSERT INTO Items VALUES(5,N'Grüße',NULL,NULL)
```

The active root map lives at the physical address in header offset 44. Each map packs three 20-bit addresses in eight bytes. Old physical copies remain in the file after commits. Scanning every physical page would expose stale data. The reader resolves logical page IDs through both maps and checks each active page's tag and checksum.

For the observed heap layout, the low 12 bits at offset 20 hold the slot count. Four-byte slots grow backwards from the page end. Records begin at offset 24 and contain a chain pointer, column count, null bitmap, fixed values and a variable-length directory. Each directory entry stores a payload-relative start and a compression flag. Uncompressed text uses little-endian UTF-16.

The writer currently repacks one data page and recomputes its checksum. It cannot allocate pages, maintain indexes, handle concurrent users or guarantee recovery. All tests must work on copies.
