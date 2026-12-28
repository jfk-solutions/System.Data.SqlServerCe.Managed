using System.Data.SqlServerCe;
using System.Reflection;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class StatisticsLayout
{
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    delegate byte[] ReadPayload(ReadOnlySpan<byte> descriptor, HashSet<int>? visited);

    internal static SortedDictionary<string, byte[]> Read(string path)
    {
        using var db = new SqlCeConnection("Data Source=" + path);
        db.Open();
        var sdf = db.GetType().GetField("database", Instance)!.GetValue(db)!;
        var type = sdf.GetType();
        var catalog = (List<byte[]>)type.GetField("catalog", Instance)!.GetValue(sdf)!;
        var pages = type.GetField("pages", Instance)!.GetValue(sdf)!;
        var root = (byte[])pages.GetType().GetProperty("Item", Instance)!.GetValue(pages, [1027])!;
        var lob = type.GetNestedType("LargeValues", BindingFlags.NonPublic)!;
        var owner = Activator.CreateInstance(lob, Instance, null, [sdf, root], null)!;
        var read = lob.GetMethod("Read", Instance)!.CreateDelegate<ReadPayload>(owner);
        var name = type.GetMethod("Name", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        HashSet<int> visited = [];
        foreach (var row in catalog)
        {
            if (row[15] != 2) continue;
            string key = name.Invoke(null, [row, 0]) + "." + name.Invoke(null, [row, 1]);
            int start = 93 + (ReadUInt16LittleEndian(row.AsSpan(81)) & 32767);
            int end = 93 + (ReadUInt16LittleEndian(row.AsSpan(83)) & 32767);
            var descriptor = row.AsSpan(start, end - start);
            read(descriptor, visited);
            var payload = read(descriptor, null);
            // The builds run at different times. Compare every other byte.
            payload.AsSpan(0, 8).Clear();
            result.Add(key, payload);
        }
        if (visited.Count != ReadInt32LittleEndian(root.AsSpan(208)))
            throw new Exception("Unexpected catalog page ownership.");
        return result;
    }

    public static void CheckDrop(string path)
    {
        IntegerStatisticsTests.Verify(path);
        var before = Read(path);
        if (before.Count != 64) throw new Exception("Missing histograms.");
        IntegerStatisticsTests.Drop(path, true);
        IntegerStatisticsTests.Verify(path);
        var after = Read(path);
        foreach (var pair in before)
            if (!after[pair.Key].AsSpan().SequenceEqual(pair.Value))
                throw new Exception("Rollback changed " + pair.Key);
        IntegerStatisticsTests.Drop(path, false);
        using var engine = new SqlCeEngine("Data Source=" + path);
        if (!engine.Verify(VerifyOption.Enhanced) || Read(path).Count != 0)
            throw new Exception("Catalog cleanup failed.");
    }

    public static void Compare(string managed, string native)
    {
        var actual = Read(managed);
        var expected = Read(native);
        if (expected.Count != 64 || actual.Count != expected.Count) throw new Exception("Wrong histogram count.");
        foreach (var pair in expected)
        {
            var bytes = actual[pair.Key];
            if (!bytes.AsSpan().SequenceEqual(pair.Value))
                throw new Exception($"Histogram differs for {pair.Key} at byte {bytes.AsSpan().CommonPrefixLength(pair.Value)}.");
        }
    }
}
