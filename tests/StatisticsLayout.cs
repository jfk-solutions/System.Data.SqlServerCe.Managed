using System.Data.SqlServerCe;
using System.Reflection;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class StatisticsLayout
{
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    delegate byte[] ReadPayload(ReadOnlySpan<byte> descriptor, HashSet<int>? visited);

    internal static SortedDictionary<string, byte[]> Read(string path) => ReadCatalog(path, null);

    static SortedDictionary<string, byte[]> ReadCatalog(string path, Dictionary<string, byte[]>? refreshed)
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
        int thresholds = 0, plans = 0;
        foreach (var row in catalog)
        {
            if (row[15] == 1 && (string?)name.Invoke(null, [row, 1]) == "Counters")
            {
                int id = ReadInt32LittleEndian(row.AsSpan(31));
                var table = (byte[])pages.GetType().GetProperty("Item", Instance)!.GetValue(pages, [id])!;
                int counter = ReadInt32LittleEndian(table.AsSpan(380));
                int previous = ReadInt32LittleEndian(table.AsSpan(384));
                if (counter != 24 || previous != 20)
                    throw new Exception($"Expected change counters 24/20, found {counter}/{previous}.");
            }
            if (row[15] != 2) continue;
            string key = name.Invoke(null, [row, 0]) + "." + name.Invoke(null, [row, 1]);
            int start = 93 + (ReadUInt16LittleEndian(row.AsSpan(81)) & 32767);
            int end = 93 + (ReadUInt16LittleEndian(row.AsSpan(83)) & 32767);
            var descriptor = row.AsSpan(start, end - start);
            read(descriptor, visited);
            var payload = read(descriptor, null);
            if (key.StartsWith("Refresh", StringComparison.Ordinal))
            {
                int i = int.Parse(key.AsSpan(7, key.IndexOf('.') - 7));
                thresholds++;
                refreshed?.Add(key, payload[8..]);
                int changes = ReadInt32LittleEndian(payload.AsSpan(24));
                int rows = ReadInt32LittleEndian(payload.AsSpan(8));
                var (kind, width) = IntegerStatisticsTests.RefreshType(i) switch
                {
                    System.Data.SqlDbType.TinyInt => (1, 1),
                    System.Data.SqlDbType.SmallInt => (2, 2),
                    System.Data.SqlDbType.BigInt => (3, 8),
                    System.Data.SqlDbType.Decimal => (12, 19),
                    System.Data.SqlDbType.UniqueIdentifier => (9, 16),
                    System.Data.SqlDbType.Bit => (4, 2),
                    System.Data.SqlDbType.Real => (5, 4),
                    System.Data.SqlDbType.Float => (6, 8),
                    System.Data.SqlDbType.Money => (10, 8),
                    System.Data.SqlDbType.DateTime => (11, 8),
                    _ => (0, 4)
                };
                if (ReadInt32LittleEndian(payload.AsSpan(44)) != kind ||
                    rows > 0 && ReadSingleLittleEndian(payload.AsSpan(28)) != width)
                    throw new Exception($"Incorrect histogram type for {key}.");
                if (changes != IntegerStatisticsTests.ExpectedChanges(i) || rows != IntegerStatisticsTests.ExpectedRows(i))
                    throw new Exception($"Refresh mismatch for {key} in {path}, got {changes} changes and {rows} rows.");
                continue;
            }
            if (key.StartsWith("Metric", StringComparison.Ordinal))
            {
                int i = int.Parse(key.AsSpan(6, key.IndexOf('.') - 6));
                int flag = key.Split('.')[1] switch { "IXId" => 1, "IXM" => 2, _ => throw new Exception(key) };
                int delta = (IntegerStatisticsTests.Plans[i].Mask & flag) != 0 ? 700 : 0;
                if (ReadInt32LittleEndian(payload.AsSpan(24)) != delta ||
                    ReadInt32LittleEndian(payload.AsSpan(8)) != 10 + delta)
                    throw new Exception($"Unexpected histogram for {key} in {path}, expected {10 + delta} rows.");
                plans++;
                continue;
            }
            if (key.StartsWith("Counters.", StringComparison.Ordinal))
            {
                int baseline = ReadInt32LittleEndian(payload.AsSpan(24));
                if (baseline != (key == "Counters.IXId" ? 0 : 10))
                    throw new Exception($"Unexpected change baseline {baseline} for {key}.");
                continue;
            }
            // The builds run at different times. Compare every other byte.
            payload.AsSpan(0, 8).Clear();
            result.Add(key, payload);
        }
        if (result.Count == IntegerStatisticsTests.HistogramCount && plans != 2 * IntegerStatisticsTests.Plans.Length)
            throw new Exception("Missing projection histograms.");
        if (result.Count == IntegerStatisticsTests.HistogramCount && thresholds != IntegerStatisticsTests.RefreshCount)
            throw new Exception("Missing refresh threshold cases.");
        if (visited.Count != ReadInt32LittleEndian(root.AsSpan(208)))
            throw new Exception("Unexpected catalog page ownership.");
        return result;
    }

    // For large sparse populations the two implementations choose different
    // boundaries. Check the actual rows represented by every bucket instead.
    static void CheckRanges(string name, byte[] payload)
    {
        var input = IntegerStatisticsTests.Values(TableNumber(name));
        var keys = input.Where(v => v != "NULL").Select(long.Parse).ToArray();
        bool wide = keys.Any(k => k < int.MinValue || k > int.MaxValue);
        int width = wide ? 32 : 24;
        int count = ReadUInt16LittleEndian(payload.AsSpan(20));
        if (count is < 2 or > 200 || payload.Length != 68 + count * width ||
            ReadInt32LittleEndian(payload.AsSpan(44)) != (wide ? 3 : 0) ||
            ReadInt32LittleEndian(payload.AsSpan(8)) != input.Length ||
            ReadInt32LittleEndian(payload.AsSpan(40)) != input.Length - keys.Length)
            throw new Exception($"Invalid histogram header for {name}.");
        if (wide && count != 200) throw new Exception($"Missing high-magnitude boundaries for {name}.");
        if (!wide && keys.Length > 0 && keys.Distinct().Count() == keys.Length && count > 32)
            throw new Exception($"Dense runs not compacted for {name}.");
        int pos = 0;
        for (int i = 0; i < count; i++)
        {
            var step = payload.AsSpan(68 + width * i);
            long key = wide ? ReadInt64LittleEndian(step[24..]) : ReadInt32LittleEndian(step[20..]);
            int start = pos;
            while (pos < keys.Length && keys[pos] < key) pos++;
            int rows = pos - start;
            int distinct = keys[start..pos].Distinct().Count();
            int boundary = pos;
            while (pos < keys.Length && keys[pos] == key) pos++;
            float average = ReadSingleLittleEndian(step[4..]);
            if (!float.IsFinite(average) || boundary == pos || (i == 0 && rows != 0) || ReadSingleLittleEndian(step) != rows ||
                ReadSingleLittleEndian(step[8..]) != pos - boundary ||
                Math.Abs(average - (rows == 0 ? 0f : (float)rows / distinct)) > 0.00001f)
                throw new Exception($"Wrong histogram frequencies in {name} at key {key}.");
        }
        if (pos != keys.Length) throw new Exception($"Missing rows in {name}.");
    }

    public static void CheckRefresh(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using var create = new SqlCeCommand("CREATE TABLE Probe (K int PRIMARY KEY)", db);
            create.ExecuteNonQuery();
            IntegerStatisticsTests.Populate(db, "Probe", 0, 626);
        }
        byte[] before = File.ReadAllBytes(path);
        void Probe(SqlCeConnection db, SqlCeTransaction? tx = null)
        {
            using var query = new SqlCeCommand("SELECT K FROM Probe WHERE K=18", db, tx);
            if (!Equals(query.ExecuteScalar(), 18)) throw new Exception("Stale statistics hid a key.");
        }
        void Unchanged()
        {
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(before))
                throw new Exception("Unexpected statistics publication.");
        }
        using (var db = new SqlCeConnection(cs + ";Mode=Read Only;Temp File Directory=" + Path.GetTempPath()))
        {
            db.Open();
            Probe(db);
        }
        Unchanged();
        using (var db = new SqlCeConnection(cs))
        using (var peer = new SqlCeConnection(cs))
        {
            db.Open();
            peer.Open();
            Probe(db);
            peer.Close();
            using (var duplicate = new SqlCeCommand("UPDATE Probe SET K=21 WHERE K=18", db))
            {
                try { duplicate.ExecuteNonQuery(); throw new Exception("Duplicate key accepted."); }
                catch (SqlCeException error) when (error.NativeError == 25016) { }
            }
            using var tx = db.BeginTransaction();
            Probe(db, tx);
            tx.Rollback();
            using var saved = db.BeginTransaction();
            using (var save = new SqlCeCommand("SAVEPOINT initial", db, saved)) save.ExecuteNonQuery();
            Probe(db, saved);
            using (var delete = new SqlCeCommand("DELETE FROM Probe WHERE K=18", db, saved))
                if (delete.ExecuteNonQuery() != 1) throw new Exception("Expected a delete before rollback.");
            using (var undo = new SqlCeCommand("ROLLBACK TO initial", db, saved)) undo.ExecuteNonQuery();
            saved.Commit();
            using var scan = new SqlCeCommand("SELECT K FROM Probe WHERE K+0=18", db);
            scan.ExecuteScalar();
        }
        Unchanged();
        void Search()
        {
            using var db = new SqlCeConnection(cs);
            db.Open();
            Probe(db);
        }
        Search();
        byte[] payload = Read(path).Single().Value;
        if (ReadInt32LittleEndian(payload.AsSpan(8)) != 626 || ReadInt32LittleEndian(payload.AsSpan(24)) != 626)
            throw new Exception("Missing statistics refresh.");
        before = File.ReadAllBytes(path);
        Search();
        Unchanged();
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            IntegerStatisticsTests.Populate(db, "Probe", 626, 783);
        }
        Search();
        payload = Read(path).Single().Value;
        if (ReadInt32LittleEndian(payload.AsSpan(24)) != 1409)
            throw new Exception("Failed to refresh external statistics.");
    }

    public static void CheckDrop(string path)
    {
        IntegerStatisticsTests.Verify(path);
        var before = Read(path);
        if (before.Count != IntegerStatisticsTests.HistogramCount) throw new Exception("Missing histograms.");
        foreach (var pair in before)
            if (IsSampled(pair.Key)) CheckRanges(pair.Key, pair.Value);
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

    static int TableNumber(string key) =>
        int.Parse(key.AsSpan("Histogram".Length, key.IndexOf('.') - "Histogram".Length));

    static bool IsSampled(string key) => IntegerStatisticsTests.IsSampled(TableNumber(key));

    public static void Compare(string managed, string native)
    {
        Dictionary<string, byte[]> managedRefresh = [], nativeRefresh = [];
        var actual = ReadCatalog(managed, managedRefresh);
        var expected = ReadCatalog(native, nativeRefresh);
        foreach (var pair in nativeRefresh)
            if (!managedRefresh[pair.Key].AsSpan().SequenceEqual(pair.Value))
                throw new Exception($"Refreshed histogram differs for {pair.Key}.");
        if (expected.Count != IntegerStatisticsTests.HistogramCount || actual.Count != expected.Count) throw new Exception("Wrong histogram count.");
        foreach (var pair in expected)
        {
            var bytes = actual[pair.Key];
            if (IsSampled(pair.Key))
            {
                CheckRanges(pair.Key, bytes);
                CheckRanges(pair.Key, pair.Value);
                continue;
            }
            if (!bytes.AsSpan().SequenceEqual(pair.Value))
                throw new Exception($"Histogram differs for {pair.Key} at byte {bytes.AsSpan().CommonPrefixLength(pair.Value)}.");
        }
    }
}
