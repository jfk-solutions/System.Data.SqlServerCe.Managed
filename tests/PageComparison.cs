using System.Data.SqlServerCe;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class PageComparison
{
    // Resolve active physical addresses independently of the provider.
    static Dictionary<int, byte[]> ReadPages(byte[] file)
    {
        int Address(int physical, int i) =>
            (int)(ReadUInt64LittleEndian(file.AsSpan(physical * 4096 + 16 + i / 3 * 8)) >> (20 * (i % 3))) & 0xfffff;
        int root = ReadInt32LittleEndian(file.AsSpan(44)) & 0xfffff;
        int map = Address(root, 0);
        var pages = new Dictionary<int, byte[]>();
        for (int i = 0; i < 1527; i++)
        {
            int physical = Address(map, i);
            if (physical != 0) pages.Add(1027 + i, file.AsSpan(4096 * physical, 4096).ToArray());
        }
        return pages;
    }

    internal static void CheckChanges(byte[] original, byte[] current, int count)
    {
        var before = ReadPages(original);
        var after = ReadPages(current);
        if (before.Count != after.Count || before.Count(pair => !pair.Value.SequenceEqual(after[pair.Key])) != count)
            throw new Exception($"Expected {count} changed logical pages.");
    }

    static void CheckPreviousGeneration(byte[] before, byte[] published, string copy, bool encrypted)
    {
        // Simulate interruption after staging every new page except the
        // header. All previously reachable pages must still be readable.
        var staged = (byte[])published.Clone();
        before.AsSpan(0, 4096).CopyTo(staged);
        CheckChanges(before, staged, 0);
        File.WriteAllBytes(copy, staged);
        string cs = "Data Source=" + copy + (encrypted ? ";Password=Pages123;Encrypt Database=True" : "");
        using var engine = new SqlCeEngine(cs);
        if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Previous page map failed verification.");
        using var db = new SqlCeConnection(cs);
        db.Open();
        using var command = new SqlCeCommand("SELECT Id, Label FROM Entries ORDER BY Id", db);
        using var reader = command.ExecuteReader();
        for (int id = 1; id <= 8; id++)
            if (!reader.Read() || reader.GetInt32(0) != id || reader.GetString(1) != "ABC")
                throw new Exception("Mixed generations before header publication.");
        if (reader.Read()) throw new Exception("Extra row in previous generation.");
    }

    internal static void Check(string path, bool encrypted)
    {
        string copy = path + ".managed.sdf";
        var before = File.ReadAllBytes(path + ".copy.sdf");
        foreach (var (suffix, mode, update) in new[] {
            ("", CommitMode.Immediate, false),
            (".deferred.sdf", CommitMode.Deferred, false),
            (".update.sdf", CommitMode.Immediate, true) })
        {
            File.WriteAllBytes(copy, before);
            PageParityTests.Write(copy, encrypted, mode, update);
            var actual = File.ReadAllBytes(copy);
            var expected = File.ReadAllBytes(path + suffix);
            CheckChanges(before, actual, update ? 1 : 4);
            // CE records runtime activity counters starting at offset 512.
            // Compare all physical pages, including both maps and old copies.
            if (actual.Length != expected.Length) throw new Exception("File length mismatch.");
            for (int i = 4; i < actual.Length; i++)
            {
                if ((i & ~3) is 512 or 520 or 524 or 528 or 532 or 536 or 544 or 548 or 552 or 556 or 560 or 584 or 588)
                    continue;
                if (expected[i] != actual[i])
                    throw new Exception($"Physical difference at byte {i}, {mode}, update={update}.");
            }
            CheckPreviousGeneration(before, actual, copy + ".previous.sdf", encrypted);
            Console.WriteLine($"Matched physical pages, {mode}, update={update}, encrypted={encrypted}.");
        }
    }
}
