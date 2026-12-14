using static System.Buffers.Binary.BinaryPrimitives;

internal static class PageComparison
{
    // Resolve active physical addresses independently of the provider.
    static Dictionary<int, byte[]> ReadPages(string path)
    {
        byte[] file = File.ReadAllBytes(path);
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

    internal static void Check(string path, bool encrypted)
    {
        string copy = path + ".copy.sdf";
        var before = ReadPages(copy);
        PageParityTests.Delete(copy, encrypted);
        var actual = ReadPages(copy);
        var reference = ReadPages(path);
        int changed = 0;
        if (reference.Count != actual.Count) throw new Exception("Page count mismatch.");
        foreach (var (id, expected) in reference)
        {
            if (!expected.SequenceEqual(before[id])) changed++;
            if (!expected.SequenceEqual(actual[id]))
                throw new Exception($"Page {id} differs after indexed deletes.");
        }
        if (changed != 4) throw new Exception($"Expected four changed logical pages, got {changed}.");
        Console.WriteLine($"Matched {actual.Count} active table and index pages, encrypted={encrypted}.");
    }
}
