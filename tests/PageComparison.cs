using MapOperation = MapParityTests.Operation;
using Operation = PageParityTests.Operation;
using System.Data.SqlServerCe;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class PageComparison
{
    // Resolve active physical addresses independently of the provider.
    static Dictionary<int, ReadOnlyMemory<byte>> ReadPages(byte[] file)
    {
        int Address(int physical, int i) =>
            (int)(ReadUInt64LittleEndian(file.AsSpan(physical * 4096 + 16 + i / 3 * 8)) >> (20 * (i % 3))) & 0xfffff;
        int root = ReadInt32LittleEndian(file.AsSpan(44)) & 0xfffff;
        var pages = new Dictionary<int, ReadOnlyMemory<byte>>();
        for (int group = 0; group < 1025; group++)
        {
            int map = Address(root, group);
            if (map == 0) continue;
            for (int i = 0; i < 1527; i++)
            {
                int physical = Address(map, i);
                if (physical != 0) pages.Add(1027 + group * 1527 + i, file.AsMemory(4096 * physical, 4096));
            }
        }
        return pages;
    }

    internal static void CheckChanges(byte[] original, byte[] current, int count)
    {
        var before = ReadPages(original);
        var after = ReadPages(current);
        if (before.Count != after.Count || before.Count(pair => !pair.Value.Span.SequenceEqual(after[pair.Key].Span)) != count)
            throw new Exception($"Expected {count} changed logical pages.");
    }

    static void CheckPreviousGeneration(byte[] before, byte[] published, string copy, bool encrypted, Operation operation)
    {
        int rows = PageParityTests.InitialRows(operation);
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
        string original = PageParityTests.IsWide(operation) ? new string('\u754c', 3000) : new string('Z', 60);
        int missing = PageParityTests.MissingId(operation);
        for (int id = 1; id <= rows; id++)
            if (!reader.Read() || reader.GetInt32(0) != (missing != 0 && id >= missing ? id + 1 : id) || reader.GetString(1) !=
                (id == 5 && PageParityTests.HasFragments(operation) ? original : "ABC"))
                throw new Exception("Mixed generations before header publication.");
        if (reader.Read()) throw new Exception("Extra row in previous generation.");
    }

    static bool InsertsRow(Operation operation) => PageParityTests.IsAppend(operation) ||
        operation is Operation.AutoInsert or Operation.DuplicateKey or Operation.InsertFirst or Operation.AppendPair;

    static void CheckPublished(string path, bool encrypted, Operation operation)
    {
        string cs = "Data Source=" + path + (encrypted ? ";Password=Pages123;Encrypt Database=True" : "");
        using var engine = new SqlCeEngine(cs);
        if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception($"Invalid file after {operation}.");
        using var db = new SqlCeConnection(cs);
        db.Open();
        using var command = new SqlCeCommand("SELECT Label FROM Entries WHERE Id=5", db);
        if (InsertsRow(operation))
        {
            int id = operation == Operation.InsertFirst ? 0 : operation == Operation.AppendPair ? 10 : PageParityTests.InitialRows(operation) + 1;
            if (PageParityTests.MissingId(operation) != 0) id = PageParityTests.MissingId(operation);
            command.CommandText = $"SELECT Label FROM Entries WHERE Id={id}";
            if (!Equals("ok", command.ExecuteScalar())) throw new Exception($"Missing row after {operation}.");
            if (operation is Operation.RepeatRoot or Operation.RepeatChild)
            {
                command.CommandType = System.Data.CommandType.TableDirect;
                command.CommandText = "Entries";
                command.IndexName = "IXCode";
                using var reader = command.ExecuteReader();
                foreach (var mode in new[] { DbSeekOptions.FirstEqual, DbSeekOptions.LastEqual })
                    if (!reader.Seek(mode, id - 1) || !reader.Read() ||
                        reader.GetInt32(0) != (mode == DbSeekOptions.FirstEqual ? id - 1 : id))
                        throw new Exception("Duplicate key lost during split.");
            }
            return;
        }
        if (operation == Operation.SecondaryDelete)
        {
            command.CommandText = "SELECT Id FROM Entries WHERE Code=900";
            if (command.ExecuteScalar() != null) throw new Exception("Secondary index retained deleted row.");
            return;
        }
        object? expected = operation switch
        {
            Operation.FragmentShrink => new string('Y', 55),
            Operation.FragmentGrow => new string('Y', 75),
            Operation.FragmentCollapse => "X",
            Operation.WideShrink => new string('\u754d', 2800),
            Operation.WideGrow => new string('\u754d', 3400),
            Operation.FragmentDelete => null,
            Operation.Delete => "ABC",
            Operation.Update => "DEF",
            Operation.Grow or Operation.MoveTwice => "LONGER",
            Operation.Shrink => "Q",
            Operation.Clear => DBNull.Value,
            Operation.Compact => new string('Z', 24),
            Operation.Split => new string('Z', 60),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        if (!Equals(expected, command.ExecuteScalar())) throw new Exception($"Invalid row after {operation}.");
    }

    internal static void Check(string path, bool encrypted, bool engineDefault = false)
    {
        PageParityTests.CheckImmediateHeader(path, encrypted);
        PageParityTests.CheckInterruptedHeader(path, encrypted);
        string copy = path + ".managed.sdf";
        var cases = Enum.GetValues<Operation>().Select(op => (op, CommitMode.Immediate))
            .Append((Operation.Delete, CommitMode.Deferred));
        foreach (var (operation, mode) in cases)
        {
            var before = File.ReadAllBytes(operation == Operation.SecondaryDelete ? path + ".stats" : PageParityTests.Source(path, operation));
            string suffix = mode == CommitMode.Deferred ? ".deferred.sdf" : $".{operation}.sdf";
            File.WriteAllBytes(copy, before);
            PageParityTests.Write(copy, encrypted, mode, operation);
            var actual = File.ReadAllBytes(copy);
            if (BitConverter.ToInt32(actual, 184) != (engineDefault ? 4 : encrypted ? 3 : 0))
                throw new Exception("Unexpected encryption mode.");
            var expected = File.ReadAllBytes(path + suffix);
            if (mode == CommitMode.Immediate && operation is Operation.Update or Operation.Delete)
            {
                var immediate = File.ReadAllBytes(path + suffix + ".committed");
                if (!actual.AsSpan().SequenceEqual(immediate))
                    throw new Exception($"Immediate {operation} differed before native close.");
            }
            int added = PageParityTests.AddedPages(operation);
            if (added != 0)
            {
                if (ReadPages(actual).Count != ReadPages(before).Count + added) throw new Exception("Missing new page.");
            }
            else if (PageParityTests.IsWide(operation)) CheckChanges(before, actual, 3);
            else if (PageParityTests.HasFragments(operation)) CheckChanges(before, actual, operation == Operation.FragmentDelete ? 5 : 2);
            else if (operation is Operation.SecondaryDelete or Operation.SecondaryAppend) CheckChanges(before, actual, 5);
            else CheckChanges(before, actual, operation == Operation.Delete || InsertsRow(operation)
                ? 4 : operation == Operation.Split ? 3 : 1);
            ComparePhysical(expected, actual, $"{mode}, {operation}");
            CheckPublished(copy, encrypted, operation);
            CheckPreviousGeneration(before, actual, copy + ".previous.sdf", encrypted, operation);
            string commit = PageParityTests.IsAuto(operation) ? "autocommit" : mode.ToString();
            Console.WriteLine($"Matched physical pages, {commit}, {operation}, encryption mode={BitConverter.ToInt32(actual, 184)}.");
        }
    }

    static void ComparePhysical(byte[] expected, byte[] actual, string label)
    {
        // CE records runtime activity counters starting at offset 512.
        // Compare all physical pages, including both maps and old copies.
        if (actual.Length != expected.Length) throw new Exception("File length mismatch.");
        for (int i = 4; i < actual.Length; i++)
        {
            if ((i & ~3) is 512 or 520 or 524 or 528 or 532 or 536 or 544 or 548 or 552 or 556 or 560 or 584 or 588)
                continue;
            if (expected[i] != actual[i])
                throw new Exception($"Physical difference at byte {i}, {label}.");
        }
    }

    internal static void CheckMaps(string path, bool encrypted)
    {
        byte[] before = File.ReadAllBytes(path);
        if (ReadPages(before).Keys.Select(id => (id - 1027) / 1527).Distinct().Count() != 3)
            throw new Exception("Expected three secondary maps.");
        string copy = path + ".managed.sdf";
        string cs = MapParityTests.Connection(copy, encrypted);
        foreach (var operation in Enum.GetValues<MapOperation>())
        {
            File.WriteAllBytes(copy, before);
            MapParityTests.Write(copy, encrypted, operation);
            var actual = File.ReadAllBytes(copy);
            var expected = File.ReadAllBytes(path + "." + operation + ".sdf");
            ComparePhysical(expected, actual, operation.ToString());
            CheckChanges(before, actual, operation switch
            {
                MapOperation.Middle or MapOperation.BelowLimit => 1,
                MapOperation.AtLimit => 2,
                MapOperation.SplitDelete => 5,
                MapOperation.Append or MapOperation.Delete => 4,
                _ => 3
            });
            CheckMapRows(cs, operation);
            before.AsSpan(0, 4096).CopyTo(actual);
            CheckChanges(before, actual, 0);
            File.WriteAllBytes(copy, actual);
            CheckMapRows(cs, null);
            Console.WriteLine($"Matched three-map file, {operation}, encryption mode={BitConverter.ToInt32(before, 184)}.");
        }
    }

    static void CheckMapRows(string cs, MapOperation? operation)
    {
        using var engine = new SqlCeEngine(cs);
        if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid multi-map database.");
        using var db = new SqlCeConnection(cs);
        db.Open();
        using var q = new SqlCeCommand("SELECT Id, Label FROM Entries ORDER BY Id", db);
        using var reader = q.ExecuteReader();
        bool multiple = operation is MapOperation.Reverse or MapOperation.Deferred or MapOperation.Revisit;
        int count = MapParityTests.Rows + (operation == MapOperation.Append ? 1 : 0);
        for (int id = 1; id <= count; id++)
        {
            if (id == 6300 && operation == MapOperation.SplitDelete) continue;
            if (id == 6299 && operation == MapOperation.Delete) continue;
            string label = id switch
            {
                4 when multiple => new string('\u754e', 980),
                3399 when operation == MapOperation.BelowLimit => new string('\u754e', 949),
                3399 when operation == MapOperation.AtLimit => new string('\u754e', 948),
                3400 when operation == MapOperation.TailShrink => new string('\u754e', 850),
                3400 when operation == MapOperation.Collapse => "abc",
                3399 when multiple || operation == MapOperation.Middle => new string('\u754f', 980),
                6299 when multiple => new string(operation == MapOperation.Revisit ? '\u7550' : '\u754d', 980),
                6401 => "new",
                _ => MapParityTests.Original
            };
            if (!reader.Read() || reader.GetInt32(0) != id || reader.GetString(1) != label)
                throw new Exception($"Invalid multi-map row {id} after {operation}.");
        }
        if (reader.Read()) throw new Exception("Extra multi-map row.");
    }
}
