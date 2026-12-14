using Operation = PageParityTests.Operation;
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
        for (int id = 1; id <= rows; id++)
            if (!reader.Read() || reader.GetInt32(0) != id || reader.GetString(1) !=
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
            // CE records runtime activity counters starting at offset 512.
            // Compare all physical pages, including both maps and old copies.
            if (actual.Length != expected.Length) throw new Exception("File length mismatch.");
            for (int i = 4; i < actual.Length; i++)
            {
                if ((i & ~3) is 512 or 520 or 524 or 528 or 532 or 536 or 544 or 548 or 552 or 556 or 560 or 584 or 588)
                    continue;
                if (expected[i] != actual[i])
                    throw new Exception($"Physical difference at byte {i}, {mode}, {operation}.");
            }
            CheckPublished(copy, encrypted, operation);
            CheckPreviousGeneration(before, actual, copy + ".previous.sdf", encrypted, operation);
            string commit = PageParityTests.IsAuto(operation) ? "autocommit" : mode.ToString();
            Console.WriteLine($"Matched physical pages, {commit}, {operation}, encryption mode={BitConverter.ToInt32(actual, 184)}.");
        }
    }
}
