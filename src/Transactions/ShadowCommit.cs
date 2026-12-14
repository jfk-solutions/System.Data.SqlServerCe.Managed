namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection
{
    // Only the relocation planner can supply this generation's destinations.
    // The version also contains older patches, some of which are now live.
    // Never replay that accumulated set over the current root.
    bool TryPublishShadow(SharedFile shared, FileVersion next, Dictionary<int, int> moved)
    {
        const int pageSize = 4096, headerSize = 512;
        var stream = shared.Stream!;
        if (new FileInfo(target).LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
        if (stream.Length != next.Base.Length) throw new DBConcurrencyException("Database size changed.");
        var header = next.Pages[0];
        var prior = shared.Version.Pages.TryGetValue(0, out var patch)
            ? patch.AsSpan() : shared.Version.Base.ReadPage(0);
        if (!header.AsSpan(headerSize).SequenceEqual(prior[headerSize..])) return false;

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
            stream.Position = 0;
            stream.Write(header.AsSpan(0, headerSize));
            stream.Flush(true);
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
