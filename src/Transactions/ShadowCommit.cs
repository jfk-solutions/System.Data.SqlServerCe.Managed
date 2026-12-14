using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection
{
    // Only the relocation planner can supply this generation's destinations.
    // The version also contains older patches, some of which are now live.
    // Never replay that accumulated set over the current root.
    static bool TryPublishShadow(string target, SharedFile shared, FileVersion original, FileVersion next,
        Dictionary<int, int> moved)
    {
        const int pageSize = 4096, headerSize = 512;
        var stream = shared.Stream!;
        if (new FileInfo(target).LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
        if (stream.Length != next.Base.Length) throw new DBConcurrencyException("Database size changed.");
        var header = next.Pages[0];
        var prior = original.Pages.TryGetValue(0, out var patch)
            ? patch.AsSpan() : original.Base.ReadPage(0);
        // Only the checksum, revision and root selector may change. In
        // particular a torn switch must not lose new tracking metadata.
        if (!header.AsSpan(4, 4).SequenceEqual(prior[4..8]) ||
            !header.AsSpan(16, 28).SequenceEqual(prior[16..44]) ||
            !header.AsSpan(48).SequenceEqual(prior[48..])) return false;
        long revision = ReadInt64LittleEndian(header.AsSpan(8));
        if (revision <= 0 || ReadInt64LittleEndian(prior[8..]) != revision - 1 ||
            ReadInt64LittleEndian(next.Pages[moved[1]].AsSpan(8)) != revision) return false;

        Span<byte> current = stackalloc byte[pageSize];
        stream.Position = 0;
        stream.ReadExactly(current);
        if (!current.SequenceEqual(prior)) throw new DBConcurrencyException("Database header changed.");

        // Write only inactive addresses and force them to stable storage
        // before selecting their root. A torn header sector can still require
        // repair on devices without power-safe sector writes.
        try
        {
            foreach (int address in moved.Values)
            {
                if (address == 0) continue;
                stream.Position = (long)address * pageSize;
                stream.Write(next.Pages[address]);
            }
            stream.Flush(true);
            // Detect incomplete writes visible through the file system
            // before switching roots. Readback cannot bypass device caches.
            foreach (int address in moved.Values)
            {
                if (address == 0) continue;
                stream.Position = (long)address * pageSize;
                stream.ReadExactly(current);
                if (!current.SequenceEqual(next.Pages[address]))
                    throw new IOException("Shadow page readback failed.");
            }
            stream.Position = 0;
            stream.Write(header.AsSpan(0, headerSize));
            stream.Flush(true);
            stream.Position = 0;
            stream.ReadExactly(current);
            if (!current.SequenceEqual(header))
                throw new IOException("Database header readback failed.");
            return true;
        }
        catch
        {
            // Even a failed write to free space invalidates the original
            // byte-for-byte image. Do not retry from the stale snapshot.
            shared.Faulted = true;
            throw;
        }
    }
}
