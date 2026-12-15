using System.Data.SqlServerCe;
using static System.Buffers.Binary.BinaryPrimitives;

static class RepairTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static int FindPage(byte[] image, int kind)
    {
        for (int i = 4096; i < image.Length; i += 4096)
        {
            int tag = ReadInt32LittleEndian(image.AsSpan(i + 4));
            if ((tag >> 20) != kind || (tag & 0xfffff) <= 1028) continue;
            if (kind == 4 && (ReadInt32LittleEndian(image.AsSpan(i + 16)) & 0xfffff) == 1027) continue;
            return i;
        }
        throw new Exception("Test page not found.");
    }

    static void CheckLogicalDamage(byte[] pristine, string source, string output, bool cleanup)
    {
        int index = FindPage(pristine, 6);
        Check((ReadInt32LittleEndian(pristine.AsSpan(index + 24)) & 4095) == 2, "Expected two index entries.");
        foreach (var (page, offset, suffix) in new[] {
            (index, 32, ".pointer.sdf"), (index, 40, ".key.sdf"), (FindPage(pristine, 3), 16, ".directory.sdf") })
        {
            // Damage a pointer, key or directory count without changing
            // the physical checksum result. Default verification should pass.
            var image = pristine.ToArray();
            image[page + offset] ^= 4;
            ulong sum = 0, weighted = 0;
            for (int i = 4; i < 4096; i += 2)
            {
                sum += ReadUInt16LittleEndian(image.AsSpan(page + i));
                weighted += sum;
            }
            WriteUInt32LittleEndian(image.AsSpan(page), (uint)(sum % 65535 * 65535 + weighted % 65535));
            File.WriteAllBytes(source, image);
            using var engine = new SqlCeEngine("Data Source=" + source);
            Check(engine.Verify() && !engine.Verify(VerifyOption.Enhanced), "Missed logical damage " + suffix);
            Check(image.SequenceEqual(File.ReadAllBytes(source)), "Verify modified its input.");
            if (suffix == ".directory.sdf") continue;
            if (!cleanup) File.Copy(source, output + suffix);
            engine.Repair(null, RepairOption.RecoverAllOrFail);
            Check(Count(engine.LocalConnectionString) == 2, "Failed to rebuild inconsistent index.");
        }
    }

    static int Count(string cs)
    {
        using var engine = new SqlCeEngine(cs);
        Check(engine.Verify(VerifyOption.Enhanced), "Repaired file did not verify.");
        using var db = new SqlCeConnection(cs);
        db.Open();
        using var cmd = new SqlCeCommand("SELECT COUNT(*) FROM Samples", db);
        return (int)cmd.ExecuteScalar()!;
    }

    static void CheckInterruptedUpdate(string source)
    {
        string cs = "Data Source=" + source;
        using var engine = new SqlCeEngine(cs);
        engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var cmd = db.CreateCommand())
        {
            db.Open();
            foreach (string sql in new[] {
                "CREATE TABLE Entries (Id int PRIMARY KEY, Label nvarchar(10))",
                "INSERT INTO Entries VALUES(5,'ABC')",
                "UPDATE Entries SET Label='DEF' WHERE Id=5" })
            {
                using var tx = db.BeginTransaction();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
                tx.Commit(CommitMode.Immediate);
            }
        }
        var torn = File.ReadAllBytes(source);
        int root = ReadInt32LittleEndian(torn.AsSpan(44)) & 0xfffff;
        int map = ReadInt32LittleEndian(torn.AsSpan(root * 4096 + 16)) & 0xfffff;
        torn[0] ^= 1;
        void Reject(byte[] damaged)
        {
            File.WriteAllBytes(source, damaged);
            try { engine.Repair(null, RepairOption.RecoverAllPossibleRows); throw new Exception("Unsafe recovery accepted."); }
            catch (InvalidDataException) { }
            Check(damaged.SequenceEqual(File.ReadAllBytes(source)), "Failed recovery changed the source.");
        }
        byte[] duplicate = new byte[torn.Length + 4096];
        torn.CopyTo(duplicate, 0);
        Array.Copy(torn, root * 4096, duplicate, torn.Length, 4096);
        Reject(duplicate);
        // Bad pointer and bad checksum together provide no evidence for
        // either candidate. An explicit salvage must leave this file alone.
        byte[] unknown = torn.ToArray();
        unknown[45] ^= 8;
        Reject(unknown);
        byte[] badMap = torn.ToArray();
        badMap[map * 4096] ^= 1;
        Reject(badMap);
        // Missing selectors are recoverable only when both generations can
        // still be independently validated. Never accept an ambiguous root.
        Array.Clear(duplicate, 0, 4096);
        Reject(duplicate);
        Array.Clear(badMap, 0, 512);
        Reject(badMap);
        Reject(new byte[torn.Length]);
        File.WriteAllBytes(source, torn);
        engine.Repair(null, RepairOption.RecoverAllPossibleRows);
        Check(engine.Verify(VerifyOption.Enhanced), "Repaired generation failed verification.");
        using var reopened = new SqlCeConnection(cs);
        reopened.Open();
        using var query = new SqlCeCommand("SELECT Label FROM Entries WHERE Id=5", reopened);
        Check(query.ExecuteScalar() is "DEF", "Recovered a stale generation.");
    }

    internal static void Run(string path, bool cleanup)
    {
        string source = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + source;
        try { CheckInterruptedUpdate(source); }
        finally { File.Delete(source); }
        string repaired = path + ".repair.sdf";
        string destination = "Data Source=" + repaired + ";Password=RoundTrip123";
        using var engine = new SqlCeEngine(cs);
        engine.CreateDatabase();
        try
        {
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using var cmd = new SqlCeCommand("CREATE TABLE Samples (Id int PRIMARY KEY, Payload image)", db);
                cmd.ExecuteNonQuery();
                cmd.CommandText = "INSERT INTO Samples VALUES (1,@data)";
                cmd.Parameters.AddWithValue("@data", new byte[6000]);
                cmd.ExecuteNonQuery();
                cmd.CommandText = "INSERT INTO Samples VALUES (2,NULL)";
                cmd.ExecuteNonQuery();
            }
            byte[] pristine = File.ReadAllBytes(source);
            CheckLogicalDamage(pristine, source, path, cleanup);
            int leaf = FindPage(pristine, 4);
            byte[] Damage(int offset)
            {
                var copy = pristine.ToArray();
                copy[offset] ^= 1;
                File.WriteAllBytes(source, copy);
                Check(!engine.Verify(), "Corruption undetected.");
                return copy;
            }

            var broken = Damage(0);
            try { engine.Repair(null, RepairOption.RecoverAllPossibleRows); throw new Exception("Ignored damaged header."); }
            catch (InvalidDataException) { }
            Check(broken.SequenceEqual(File.ReadAllBytes(source)), "Damaged header changed during repair.");
            // Open must check even an index leaf that no query has visited.
            foreach (int offset in new[] { FindPage(pristine, 6), leaf })
            {
                broken = Damage(offset);
                using var damaged = new SqlCeConnection(cs);
                try { damaged.Open(); throw new Exception("Open accepted a corrupt page at " + offset); }
                catch (InvalidDataException) { }
            }
            foreach (var target in new string?[] { null, destination })
            {
                try { engine.Repair(target, RepairOption.RecoverAllOrFail); throw new Exception("Strict recovery lost rows."); }
                catch (SqlCeException e) when (e.NativeError == 25142) { }
                Check(broken.SequenceEqual(File.ReadAllBytes(source)) && !File.Exists(repaired), "Failed repair published.");
            }
            engine.Repair(null, RepairOption.RecoverAllPossibleRows);
            Check(Count(cs) == 2, "Checksum-only damage lost readable rows.");
            Damage(leaf);
            engine.Repair(null, RepairOption.DeleteCorruptedRows);
            Check(Count(cs) == 0, "Kept rows on a rejected page.");
            Damage(leaf + 28); // Field count of the first row.
            engine.Repair(null, RepairOption.RecoverAllPossibleRows);
            Check(Count(cs) == 1, "Failed to isolate a corrupt record.");
            Damage(FindPage(pristine, 5));
            engine.Repair(null, RepairOption.DeleteCorruptedRows);
            Check(Count(cs) == 1, "Failed to isolate a damaged large value.");
            broken = Damage(FindPage(pristine, 6) + 16);
            engine.Repair(destination, RepairOption.RecoverAllOrFail);
            Check(Count(destination) == 2 && broken.SequenceEqual(File.ReadAllBytes(source)),
                "Rebuilding a damaged index modified source or lost rows.");
            try { engine.Repair(destination, RepairOption.RecoverAllOrFail); throw new Exception("Replaced destination."); }
            catch (SqlCeException e) when (e.NativeError == 25114) { }
            Check(Count(destination) == 2, "Existing destination was changed.");

            // This native fixture has its active data page at physical slot 9.
            byte[] native = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf"));
            Check(ReadInt32LittleEndian(native.AsSpan(9 * 4096 + 4)) == (4 << 20 | 1031), "Unexpected fixture page.");
            native[9 * 4096 + 28] ^= 1;
            File.WriteAllBytes(source, native);
            engine.Repair(null, RepairOption.RecoverAllPossibleRows);
            using var recovered = new SqlCeConnection(cs);
            recovered.Open();
            using var remaining = new SqlCeCommand("SELECT COUNT(*) FROM Items", recovered);
            Check(remaining.ExecuteScalar() is 1, "Native damaged row recovery.");
        }
        finally
        {
            File.Delete(source);
            if (cleanup) File.Delete(repaired);
        }
    }
}
