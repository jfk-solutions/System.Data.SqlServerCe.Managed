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
    // Require two consecutive, independently readable maps and an intact
    // CE 4 format descriptor. Never repair the source buffer in place.
    internal static Sdf OpenForRepair(byte[] bytes, SqlCeConnectionStringBuilder options, RepairOption policy)
    {
        if (policy == RepairOption.RecoverAllOrFail || bytes.Length < Size || bytes.Length % Size != 0 ||
            Int(bytes, 4) != 0 || Int(bytes, 16) != 4_000_000 || Int(bytes, 48) != 4 ||
            ReadUInt32LittleEndian(bytes) == Checksum(bytes.AsSpan(0, Size)))
            return new Sdf(bytes, options, repair: policy);

        int newest = 0, prior = 0;
        long revision = -1, previous = -1;
        for (int physical = 1; physical < bytes.Length / Size; physical++)
        {
            var page = bytes.AsSpan(physical * Size, Size);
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

        long counter = ReadInt64LittleEndian(bytes.AsSpan(8));
        int address = Int(bytes, 44) & Mask;
        if (prior == 0 || revision - previous != 1 ||
            (address != newest && address != prior) || (counter != revision && counter != previous))
            throw new InvalidDataException("No matching pair of recovery roots.");

        var candidate = (byte[])bytes.Clone();
        Sdf ReadGeneration(int root, long version)
        {
            var header = candidate.AsSpan(0, Size);
            WriteInt64LittleEndian(header[8..], version);
            WriteInt32LittleEndian(header[44..], (Int(header, 44) & ~Mask) | root);
            WriteUInt32LittleEndian(header, Checksum(header));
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
