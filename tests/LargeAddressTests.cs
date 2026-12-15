using System.Data.SqlServerCe;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class LargeAddressTests
{
    // Move the native heap to the last page of a 4091 MiB database. Clear
    // its original location so truncating a byte address cannot pass the test.
    internal static void Run(string path)
    {
        const int size = 4096;
        const long length = 4091L * 1024 * 1024;
        const int high = (int)(length / size - 1);
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf"));
        int root = ReadInt32LittleEndian(file.AsSpan(44)) & 0xfffff;
        int map = (int)(ReadUInt64LittleEndian(file.AsSpan(root * size + 16)) & 0xfffff);
        var directory = file.AsSpan(map * size, size);
        uint original = 0;
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        {
            for (int i = 0; i < 1527; i++)
            {
                var slot = directory[(16 + i / 3 * 8)..];
                ulong packed = ReadUInt64LittleEndian(slot);
                int shift = 20 * (i % 3);
                int physical = (int)(packed >> shift) & 0xfffff;
                var page = file.AsSpan(physical * size, size);
                if (ReadInt32LittleEndian(page[4..]) >> 20 != 4 ||
                    (ReadInt32LittleEndian(page[16..]) & 0xfffff) == 1027) continue;
                stream.Position = (long)high * size;
                original = ReadUInt32LittleEndian(page);
                stream.Write(page);
                page.Clear();
                WriteUInt64LittleEndian(slot, (packed & ~(0xfffffUL << shift)) | ((ulong)high << shift));
                WriteUInt32LittleEndian(directory, ChecksumTests.Reference(directory[4..]));
                stream.Position = 0;
                stream.Write(file);
                break;
            }
            if (stream.Length != length) throw new Exception("Fixture heap not found.");
        }

        string cs = $"Data Source={path};Max Database Size=4091;Autoshrink Threshold=0";
        using var engine = new SqlCeEngine(cs);
        if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Large fixture verification failed.");
        using var db = new SqlCeConnection(cs);
        db.Open();
        using var read = new SqlCeCommand("SELECT Qty FROM Items WHERE Id=42", db);
        void Expect(int value)
        {
            if ((int)read.ExecuteScalar()! != value) throw new Exception($"Expected Qty={value}.");
        }
        Expect(13);
        foreach (bool commit in new[] { false, true })
        {
            using var tx = db.BeginTransaction();
            using var update = new SqlCeCommand("UPDATE Items SET Qty=14 WHERE Id=42", db, tx);
            if (update.ExecuteNonQuery() != 1) throw new Exception("Missing high page.");
            if (commit) tx.Commit(CommitMode.Immediate);
            else tx.Rollback();
            Expect(commit ? 14 : 13);
        }
        db.Close();
        if (new FileInfo(path).Length != length || !engine.Verify(VerifyOption.Enhanced))
            throw new Exception("Large commit verification failed.");
        using (var stream = File.OpenRead(path))
        {
            stream.Position = length - size;
            byte[] final = new byte[size];
            stream.ReadExactly(final);
            if (ReadUInt32LittleEndian(final) == original ||
                ReadUInt32LittleEndian(final) != ChecksumTests.Reference(final.AsSpan(4)))
                throw new Exception("Last physical page was not updated.");
        }
        db.Open();
        Expect(14);
        db.Close();
        Console.WriteLine("4091 MiB heap read, rollback, immediate commit, verification and reopen passed.");
    }
}
