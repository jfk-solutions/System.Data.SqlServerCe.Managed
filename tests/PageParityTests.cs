using System;
using System.Data.SqlServerCe;
using System.IO;

// Compiled against each provider. Both transactions start from the same
// native bytes, including encryption salt, page counters and free space.
public static class PageParityTests
{
    static string Connection(string path, bool encrypted)
    {
        return "Data Source=" + path + (encrypted ? ";Password=Pages123;Encrypt Database=True" : "");
    }

    public enum Operation { Delete, Update, Shrink, Grow, Clear, Compact, Split, MoveTwice, Append, DuplicateKey, InsertFirst, AppendPair, AutoInsert, Extend, Compress, Recompress, CompressOne, RootSplit, RightSplit, AutoRootSplit, AutoRightSplit,
        BothRoots, BothChildren, RepeatRoot, RepeatChild, SecondaryAppend, SecondaryDelete,
        FragmentShrink, FragmentGrow, FragmentCollapse, FragmentDelete, WideShrink, WideGrow,
        RootLeft, RootRight, EarlierLeaf, ChildLeft, ChildRight }

    public static int MissingId(Operation operation)
    {
        switch (operation)
        {
            case Operation.EarlierLeaf:
            case Operation.RootLeft: return 101;
            case Operation.RootRight: return 401;
            case Operation.ChildLeft: return 601;
            case Operation.ChildRight: return 951;
            default: return 0;
        }
    }

    public static bool IsWide(Operation operation)
    {
        return operation == Operation.WideShrink || operation == Operation.WideGrow;
    }

    public static bool HasFragments(Operation operation)
    {
        return IsWide(operation) || (operation >= Operation.FragmentShrink && operation <= Operation.FragmentDelete);
    }

    public static void Prepare(string path, bool encrypted)
    {
        Prepare(path, encrypted, false);
    }

    public static void Prepare(string path, bool encrypted, bool engineDefault)
    {
        Create(path, encrypted, 8, true, engineDefault);
        foreach (Operation operation in Enum.GetValues(typeof(Operation)))
        {
            string target = path + "." + operation + ".sdf";
            string source = Source(path, operation);
            if (!File.Exists(source))
            {
                Create(source, encrypted, InitialRows(operation), HasSecondary(operation), engineDefault, IsWide(operation), MissingId(operation));
                if (IsWide(operation))
                    Write(source, encrypted, CommitMode.Immediate, Operation.Split, true);
            }
            File.Copy(source, target);
            if (operation == Operation.SecondaryDelete)
            {
                // Isolate index and heap changes from CE's first-use statistics creation.
                using (var db = new SqlCeConnection(Connection(target, encrypted)))
                using (var query = new SqlCeCommand("SELECT Id FROM Entries WHERE Id=900", db))
                {
                    db.Open();
                    if (!object.Equals(query.ExecuteScalar(), 900)) throw new Exception("Missing delete candidate.");
                }
                File.Copy(target, path + ".stats");
            }
            Write(target, encrypted, CommitMode.Immediate, operation, false,
                operation == Operation.Update || operation == Operation.Delete);
        }
        File.Copy(path, path + ".deferred.sdf");
        Write(path + ".deferred.sdf", encrypted, CommitMode.Deferred, Operation.Delete);
    }

    public static void CheckImmediateHeader(string path, bool encrypted)
    {
        CheckLostHeader(path, encrypted);
        CheckImmediateHeader(path, encrypted, Operation.Update);
        CheckImmediateHeader(path, encrypted, Operation.Delete);
    }

    // Before last close only the checksum, revision and root selector
    // change. Each changed byte gives one distinct prefix interruption.
    static void CheckImmediateHeader(string path, bool encrypted, Operation operation)
    {
        byte[] before = File.ReadAllBytes(path);
        byte[] after = File.ReadAllBytes(path + "." + operation + ".sdf.committed");
        bool deleted = operation == Operation.Delete;
        string label = deleted ? "ABC" : "DEF";
        if (before.Length != after.Length) throw new Exception("Unexpected growth.");
        for (int i = 0; i < 4096; i++)
            if (i >= 4 && (i < 8 || i >= 16) && (i < 44 || i >= 48) && before[i] != after[i])
                throw new Exception("Unexpected immediate header change at " + i);
        string input = path + ".immediate.sdf";
        string output = path + ".immediate-repair.sdf";
        string cs = Connection(input, encrypted);
        try
        {
            var prefixes = new System.Collections.Generic.List<int> { 0 };
            for (int i = 0; i < 48; i++)
                if (before[i] != after[i]) prefixes.Add(i + 1);
            int complete = prefixes.Count - 1;
            if (prefixes[complete] <= 44) throw new Exception("Expected a new root address.");
            prefixes.Add(48);
            prefixes.Add(512);
            int extra = deleted ? 0 : 5;
            for (int test = 0; test < prefixes.Count + extra; test++)
            {
                byte[] mixed = (byte[])after.Clone();
                if (test < prefixes.Count)
                {
                    int split = prefixes[test];
                    Array.Copy(before, split, mixed, split, 4096 - split);
                }
                else switch (test - prefixes.Count)
                {
                    case 0: Array.Copy(before, mixed, 4); break;
                    case 1: Array.Copy(before, 8, mixed, 8, 8); break;
                    case 2: mixed[45] ^= 8; break;
                    case 3: mixed[9] ^= 4; break;
                    case 4: mixed[45] ^= 8; mixed[9] ^= 4; break;
                }
                File.WriteAllBytes(input, mixed);
                using (var engine = new SqlCeEngine(cs))
                {
                    bool valid = test == 0 || test >= complete && test < prefixes.Count;
                    if (engine.Verify(VerifyOption.Enhanced) != valid)
                        throw new Exception(operation + " immediate verification case " + test);
                    if (valid)
                    {
                        CheckLabel(cs, test == 0 ? "ABC" : label, deleted && test != 0);
                        continue;
                    }
                    CheckOpenFailure(cs, input, 25017);
                    string destination = Connection(output, encrypted);
                    if (test < prefixes.Count)
                    {
                        try
                        {
                            engine.Repair(destination, RepairOption.RecoverAllOrFail);
                            throw new Exception("Strict recovery accepted a partial header.");
                        }
                        catch (SqlCeException e) { if (e.NativeError != 25142) throw; }
                        if (File.Exists(output)) throw new Exception("Strict recovery published a file.");
                    }
                    engine.Repair(destination, RepairOption.RecoverAllPossibleRows);
                    CheckLabel(destination, label, deleted);
                    File.Delete(output);
                    byte[] source = File.ReadAllBytes(input);
                    if (source.Length != mixed.Length) throw new Exception("Source length changed.");
                    for (int i = 0; i < source.Length; i++)
                        if (source[i] != mixed[i]) throw new Exception("Recovery touched source.");
                }
            }
        }
        finally { File.Delete(input); File.Delete(output); }
    }

    public static void CheckLostHeader(string path, bool encrypted)
    {
        string input = path + ".empty-header.sdf";
        string output = path + ".empty-header-recovered.sdf";
        string cs = Connection(input, encrypted);
        string destination = Connection(output, encrypted);
        try
        {
            foreach (int length in new[] { 512, 4096 })
            {
                byte[] damaged = File.ReadAllBytes(path + ".Update.sdf.committed");
                Array.Clear(damaged, 0, length);
                File.WriteAllBytes(input, damaged);
                CheckOpenFailure(cs, input, length == 512 ? 25017 : 25127);
                using (var engine = new SqlCeEngine(cs))
                {
                    if (engine.Verify(VerifyOption.Enhanced)) throw new Exception("Verified an erased header.");
                    foreach (var policy in new[] { RepairOption.RecoverAllOrFail,
                        RepairOption.RecoverAllPossibleRows, RepairOption.DeleteCorruptedRows })
                    {
                        int expected = encrypted ? 25140 : policy == RepairOption.RecoverAllOrFail ? 25142 : 0;
                        try
                        {
                            engine.Repair(destination, policy);
                            if (expected != 0) throw new Exception("Accepted lost metadata.");
                        }
                        catch (SqlCeException error)
                        {
                            if (expected == 0 || error.NativeError != expected || File.Exists(output)) throw;
                            continue;
                        }
                        using (var result = new SqlCeEngine(destination))
                            if (!result.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid recovered file.");
                        CheckLabel(destination, "DEF");
                        File.Delete(output);
                    }
                }
                byte[] source = File.ReadAllBytes(input);
                if (source.Length != damaged.Length) throw new Exception("Recovery changed file length.");
                for (int i = 0; i < damaged.Length; i++)
                    if (source[i] != damaged[i]) throw new Exception("Lost header recovery modified the source.");
            }
        }
        finally { File.Delete(input); File.Delete(output); }
    }

    // Mix a prefix of the committed CE header with the preceding generation.
    // Always use disposable copies because native opens can update counters.
    public static void CheckInterruptedHeader(string path, bool encrypted)
    {
        byte[] before = File.ReadAllBytes(path);
        byte[] after = File.ReadAllBytes(path + ".Update.sdf");
        string input = path + ".torn.sdf";
        string output = path + ".salvage.sdf";
        string cs = Connection(input, encrypted);
        string destination = Connection(output, encrypted);
        foreach (int prefix in new[] { 0, 4, 44, 48, 512, 1024 })
        {
            byte[] mixed = (byte[])after.Clone();
            Array.Copy(before, prefix, mixed, prefix, 4096 - prefix);
            File.WriteAllBytes(input, mixed);
            bool valid = prefix == 0 || prefix == 1024;
            using (var engine = new SqlCeEngine(cs))
            {
                if (engine.Verify() != valid || engine.Verify(VerifyOption.Enhanced) != valid)
                    throw new Exception("Verification mismatch at header prefix " + prefix);
                if (valid)
                {
                    CheckLabel(cs, prefix == 0 ? "ABC" : "DEF");
                    continue;
                }
                CheckOpenFailure(cs, input, 25017);
                try
                {
                    engine.Repair(destination, RepairOption.RecoverAllOrFail);
                    throw new Exception("Strict recovery accepted a torn header.");
                }
                catch (SqlCeException e) { if (e.NativeError != 25142) throw; }
                if (File.Exists(output)) throw new Exception("Strict recovery published a file.");
                foreach (var policy in new[] { RepairOption.DeleteCorruptedRows, RepairOption.RecoverAllPossibleRows })
                {
                    try
                    {
                        engine.Repair(destination, policy);
                        CheckLabel(destination, "DEF");
                    }
                    finally { File.Delete(output); }
                }
                byte[] source = File.ReadAllBytes(input);
                if (source.Length != mixed.Length) throw new Exception("Source length changed.");
                for (int i = 0; i < source.Length; i++)
                    if (source[i] != mixed[i]) throw new Exception("Source changed during recovery.");
            }
        }
        int root = BitConverter.ToInt32(after, 44) & 0xfffff;
        int map = BitConverter.ToInt32(after, root * 4096 + 16) & 0xfffff;
        foreach (var address in new[] { root, map })
        {
            byte[] invalid = (byte[])after.Clone();
            invalid[address * 4096] ^= 1;
            File.WriteAllBytes(input, invalid);
            CheckOpenFailure(cs, input, 25156);
        }
        File.Delete(input);
    }

    static void CheckLabel(string cs, string expected, bool deleted = false)
    {
        using (var db = new SqlCeConnection(cs))
        using (var q = new SqlCeCommand("SELECT Label FROM Entries WHERE Id=5", db))
        {
            db.Open();
            if (!object.Equals(q.ExecuteScalar(), expected)) throw new Exception("Incorrect recovered generation.");
            q.CommandText = "SELECT Id, Code, Label FROM Entries ORDER BY Id";
            using (var rows = q.ExecuteReader())
            {
                for (int id = 1; id <= 8; id++)
                {
                    if (deleted && (id == 3 || id == 4)) continue;
                    if (!rows.Read() || rows.GetInt32(0) != id || rows.GetInt32(1) != (id == 3 ? 2 : id) ||
                        rows.GetString(2) != (id == 5 ? expected : "ABC"))
                        throw new Exception("Incorrect recovered row " + id);
                }
                if (rows.Read()) throw new Exception("Extra recovered row.");
            }
        }
    }

    static void CheckOpenFailure(string cs, string path, int code)
    {
        using (var db = new SqlCeConnection(cs))
        {
            try { db.Open(); throw new Exception("Corrupt metadata opened."); }
            catch (SqlCeException e)
            {
                if (e.NativeError != code || e.HResult != -2147467259 ||
                    e.Errors[0].ErrorParameters[0] != Path.GetFullPath(path) ||
                    db.State != System.Data.ConnectionState.Closed) throw;
            }
        }
    }

    public static string Source(string path, Operation operation)
    {
        if (MissingId(operation) != 0) return path + "." + operation + ".seed";
        if (IsWide(operation)) return path + ".wide";
        if (HasFragments(operation)) return path + ".Split.sdf";
        int count = InitialRows(operation);
        return count == 8 ? path : path + "." + count + (HasSecondary(operation) ? ".ix" : "");
    }

    static bool HasSecondary(Operation operation)
    {
        return MissingId(operation) == 0 && operation != Operation.RootSplit && operation != Operation.RightSplit &&
            operation != Operation.AutoRootSplit && operation != Operation.AutoRightSplit;
    }

    public static bool IsAuto(Operation operation)
    {
        return operation == Operation.AutoInsert || operation == Operation.AutoRootSplit || operation == Operation.AutoRightSplit;
    }

    public static int AddedPages(Operation operation)
    {
        switch (operation)
        {
            case Operation.BothRoots:
            case Operation.RepeatRoot: return 4;
            case Operation.BothChildren:
            case Operation.RepeatChild:
            case Operation.RootLeft:
            case Operation.RootRight:
            case Operation.AutoRootSplit:
            case Operation.RootSplit: return 2;
            case Operation.ChildLeft:
            case Operation.ChildRight:
            case Operation.AutoRightSplit:
            case Operation.RightSplit:
            case Operation.Extend: return 1;
            default: return 0;
        }
    }

    public static bool IsAppend(Operation operation)
    {
        return operation == Operation.EarlierLeaf || AddedPages(operation) != 0 || operation == Operation.Append ||
            operation == Operation.SecondaryAppend || operation == Operation.Compress || operation == Operation.Recompress || operation == Operation.CompressOne;
    }

    public static int InitialRows(Operation operation)
    {
        switch (operation)
        {
            case Operation.RootLeft:
            case Operation.RootRight:
            case Operation.AutoRootSplit:
            case Operation.BothRoots:
            case Operation.RepeatRoot:
            case Operation.RootSplit: return 501;
            case Operation.ChildLeft:
            case Operation.ChildRight:
            case Operation.AutoRightSplit:
            case Operation.BothChildren:
            case Operation.RepeatChild:
            case Operation.SecondaryDelete:
            case Operation.EarlierLeaf:
            case Operation.RightSplit: return 1001;
            case Operation.SecondaryAppend: return 700;
            case Operation.Compress: return 369;
            case Operation.Recompress: return 466;
            case Operation.CompressOne: return 500;
            case Operation.Extend: return 155;
            default: return IsDense(operation) ? 156 : 8;
        }
    }

    static bool IsDense(Operation operation)
    {
        return HasFragments(operation) || operation == Operation.Compact || operation == Operation.Split || operation == Operation.MoveTwice;
    }

    static void Create(string path, bool encrypted, int count, bool secondary, bool engineDefault, bool wide = false, int missing = 0)
    {
        string cs = Connection(path, encrypted) + (engineDefault ? ";Encryption Mode=Engine Default" : "");
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var command = db.CreateCommand())
        {
            db.Open();
            command.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Code int NOT NULL, Label nvarchar(" + (wide ? 3500 : 80) + "))";
            command.ExecuteNonQuery();
            if (secondary)
            {
                command.CommandText = "CREATE INDEX IXCode ON Entries(Code)";
                command.ExecuteNonQuery();
            }
            for (int i = 1; i <= count; i++)
            {
                int id = missing != 0 && i >= missing ? i + 1 : i;
                command.CommandText = "INSERT INTO Entries VALUES (" + id + "," + (id == 3 ? 2 : id) + ",'ABC')";
                command.ExecuteNonQuery();
            }
        }
    }

    public static void Write(string path, bool encrypted, CommitMode mode, Operation operation, bool seedWide = false, bool captureCommit = false)
    {
        using (var db = new SqlCeConnection(Connection(path, encrypted)))
        {
            db.Open();
            if (IsAuto(operation))
            {
                int id = InitialRows(operation) + 1;
                using (var insert = new SqlCeCommand("INSERT INTO Entries VALUES (" + id + "," + id + ",'ok')", db))
                    if (insert.ExecuteNonQuery() != 1) throw new Exception("Missing autocommit insert.");
                return;
            }
            using (var tx = db.BeginTransaction())
            using (var command = new SqlCeCommand("", db, tx))
            {
                if (IsAppend(operation))
                {
                    int id = MissingId(operation) != 0 ? MissingId(operation) : InitialRows(operation) + 1;
                    int code = operation == Operation.RepeatRoot || operation == Operation.RepeatChild ? id - 1 : id;
                    command.CommandText = "INSERT INTO Entries VALUES (" + id + "," + code + ",'ok')";
                }
                else if (operation == Operation.DuplicateKey) command.CommandText = "INSERT INTO Entries VALUES (9,2,'ok')";
                else if (operation == Operation.InsertFirst) command.CommandText = "INSERT INTO Entries VALUES (0,3,'ok')";
                else if (operation == Operation.AppendPair)
                {
                    command.CommandText = "INSERT INTO Entries VALUES (9,9,'ok')";
                    if (command.ExecuteNonQuery() != 1) throw new Exception("Missing first insert.");
                    command.CommandText = "INSERT INTO Entries VALUES (10,10,'ok')";
                }
                else if (operation == Operation.SecondaryDelete) command.CommandText = "DELETE FROM Entries WHERE Id=900";
                else if (operation == Operation.FragmentDelete) command.CommandText = "DELETE FROM Entries WHERE Id=5";
                else if (operation == Operation.Delete)
                {
                    command.CommandText = "DELETE FROM Entries WHERE Id=3";
                    if (command.ExecuteNonQuery() != 1) throw new Exception("Missing duplicate.");
                    command.CommandText = "DELETE FROM Entries WHERE Id=4";
                }
                else
                {
                    string value;
                    int id = 5;
                    switch (operation)
                    {
                        case Operation.FragmentShrink: value = "'" + new string('Y', 55) + "'"; break;
                        case Operation.FragmentGrow: value = "'" + new string('Y', 75) + "'"; break;
                        case Operation.FragmentCollapse: value = "'X'"; break;
                        case Operation.Update: value = "'DEF'"; break;
                        case Operation.Shrink: value = "'Q'"; break;
                        case Operation.Clear: value = "NULL"; break;
                        case Operation.Compact: value = "'" + new string('Z', 24) + "'"; break;
                        case Operation.WideShrink: value = "'" + new string('\u754d', 2800) + "'"; break;
                        case Operation.WideGrow: value = "'" + new string('\u754d', 3400) + "'"; break;
                        case Operation.Split: value = "'" + (seedWide ? new string('\u754c', 3000) : new string('Z', 60)) + "'"; break;
                        case Operation.MoveTwice:
                            command.CommandText = "UPDATE Entries SET Label='LONGER' WHERE Id=5";
                            if (command.ExecuteNonQuery() != 1) throw new Exception("Missing initial update.");
                            id = 7;
                            value = "'LONGERRRRRR'";
                            break;
                        default: value = "'LONGER'"; break;
                    }
                    command.CommandText = "UPDATE Entries SET Label=" + value + " WHERE Id=" + id;
                }
                if (command.ExecuteNonQuery() != 1) throw new Exception("Missing row.");
                tx.Commit(mode);
                // The native last close persists additional runtime counters.
                // Capture the bytes visible immediately after Commit returns.
                if (captureCommit)
                {
                    using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var output = new FileStream(path + ".committed", FileMode.CreateNew, FileAccess.Write))
                        file.CopyTo(output);
                }
            }
        }
    }
}
