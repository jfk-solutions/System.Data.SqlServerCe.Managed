using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Open reports CE storage errors. Verify and strict repair need the
    // underlying validation failure to apply their own failure policies.
    byte[] LoadMetadata(int id, int physical, int kind, string path)
    {
        try { return Load(id, physical, kind); }
        catch (InvalidDataException) when (committed != null)
        {
            string message = id == 0
                ? "The database file may be corrupted. Run the repair utility to check the database file."
                : "The database file is corrupted, possibly due to a file system issue.";
            throw new SqlCeException(new SqlCeError(id == 0 ? 25017 : 25156, -2147467259,
                $"{message} [ Database name = {Path.GetFullPath(path)} ]", [Path.GetFullPath(path), "", ""]));
        }
    }

    // Only explicit salvage may select a generation after a torn header.
    // Require two consecutive, independently readable maps. Never repair
    // the source buffer in place or infer lost encryption parameters.
    internal static Sdf OpenForRepair(PageImage bytes, SqlCeConnectionStringBuilder options, RepairOption policy)
    {
        var first = bytes.Length < Size ? default : bytes.ReadPage(0);
        bool erased = !first.IsEmpty && !first[..512].ContainsAnyExcept((byte)0);
        if (erased && options.Password.Length != 0)
        {
            string path = Path.GetFullPath(options.DataSource);
            throw new SqlCeException(new SqlCeError(25140, -2147467259,
                $"The password specified for the source database is incorrect. [ Data Source = {Path.GetFileName(path)} ]",
                [path, "", ""]));
        }
        if (policy == RepairOption.RecoverAllOrFail || first.IsEmpty ||
            !erased && (Int(first, 4) != 0 || Int(first, 16) != 4_000_000 || Int(first, 48) != 4 ||
                ReadUInt32LittleEndian(first) == Checksum(first)))
            return new Sdf(bytes, options, repair: policy);

        int newest = 0, prior = 0;
        long revision = -1, previous = -1;
        for (int physical = 1; physical < bytes.Length / Size; physical++)
        {
            var page = bytes.ReadPage(physical);
            if (Int(page, 4) != (1 << 20 | 1)) continue;
            long number = ReadInt64LittleEndian(page[8..]);
            if (number < 0 || ReadUInt32LittleEndian(page) != Checksum(page))
                throw new InvalidDataException("Invalid recovery root.");
            if (number > revision)
            {
                (prior, previous) = (newest, revision);
                (newest, revision) = (physical, number);
            }
            else if (number >= previous)
            {
                if (number == revision || number == previous)
                    throw new InvalidDataException("Ambiguous recovery roots.");
                (prior, previous) = (physical, number);
            }
        }

        long counter = ReadInt64LittleEndian(first[8..]);
        int address = Int(first, 44) & Mask;
        if (prior == 0 || revision - previous != 1)
            throw new InvalidDataException("No matching pair of recovery roots.");

        var candidate = bytes.Fork();
        uint SetSelector(int root, long version)
        {
            var header = candidate.WritePage(0);
            WriteInt64LittleEndian(header[8..], version);
            WriteInt32LittleEndian(header[44..], (Int(header, 44) & ~Mask) | root);
            return Checksum(header);
        }

        // If a torn field no longer names either generation, require the
        // original checksum to identify one complete reconstructed header.
        // Never infer encryption metadata or accept two possible matches.
        if (erased)
        {
            // No selector or locale remains. Use a fresh plaintext header
            // only for validation and rebuilding, never for opening the file.
            Empty(SqlCeEngine.CreationLocale(options), options).ReadPage(0).CopyTo(candidate.WritePage(0));
        }
        else if ((address != newest && address != prior) || (counter != revision && counter != previous))
        {
            uint stored = ReadUInt32LittleEndian(first);
            bool matchesPrior = stored == SetSelector(prior, previous);
            bool matchesNewest = stored == SetSelector(newest, revision);
            if (matchesPrior == matchesNewest)
                throw new InvalidDataException("No unique header checksum for recovery.");
        }

        Sdf ReadGeneration(int root, long version)
        {
            uint checksum = SetSelector(root, version);
            WriteUInt32LittleEndian(candidate.WritePage(0), checksum);
            var database = new Sdf(candidate, options);
            if (!database.pages.TryGetValue(1027, out var catalogRoot) || Int(catalogRoot, 4) >> 20 != 3 ||
                database.catalog.Count != Int(catalogRoot, 388))
                throw new InvalidDataException("Incomplete recovery catalog.");
            database.DirectoryBitmap(catalogRoot, database.Leaves(1027).ToList());
            database.VerifyRows(checkCounts: true);
            return database;
        }
        ReadGeneration(prior, previous);
        return ReadGeneration(newest, revision);
    }
}
