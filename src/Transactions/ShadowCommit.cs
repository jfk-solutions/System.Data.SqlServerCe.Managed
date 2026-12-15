using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection
{
    const int ShadowHeaderSize = 512;

    // An explicit request for replacement wins over any earlier page
    // writer setting, including a deferred commit waiting for its flush.
    static bool SafeFileReplacement =>
        AppContext.TryGetSwitch("System.Data.SqlServerCe.Managed.SafeFileReplacement", out bool safe) && safe;

    // Both generations are still intact. Restore only a provable partial
    // switch, never a complete commit or unrelated damage.
    static void RestorePartialHeader(FileStream stream, ReadOnlySpan<byte> prior, ReadOnlySpan<byte> header,
        Span<byte> current)
    {
        stream.Position = 0;
        stream.ReadExactly(current);
        int split = 0;
        while (split < 48 && current[split] == header[split]) split++;
        if (split is > 0 and < 48 && current[split..].SequenceEqual(prior[split..]) &&
            !current.SequenceEqual(prior) && !Sdf.ValidChecksum(current))
        {
            stream.Position = 0;
            stream.Write(prior[..ShadowHeaderSize]);
            stream.Flush(true);
            stream.Position = 0;
            stream.ReadExactly(current);
            if (!current.SequenceEqual(prior))
                throw new IOException("Previous header readback failed.");
        }
    }

    // Only the relocation planner can supply this generation's destinations.
    // The version also contains older patches, some of which are now live.
    // Never replay that accumulated set over the current root.
    static bool TryPublishShadow(string target, SharedFile shared, FileVersion original, FileVersion next,
        Dictionary<int, int> moved)
    {
        if (SafeFileReplacement) return false;
        const int pageSize = 4096;
        var stream = shared.Stream!;
        var path = new FileInfo(target);
        if (path.LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
        // Windows denies rename while the writer is open. Unix permits an
        // unlink or replacement even with a locked descriptor. Reject visible
        // path changes before writing through a potentially detached handle.
        if (!OperatingSystem.IsWindows() && (!path.Exists || path.Length != stream.Length ||
            path.LastWriteTimeUtc != File.GetLastWriteTimeUtc(stream.SafeFileHandle) ||
            path.CreationTimeUtc != File.GetCreationTimeUtc(stream.SafeFileHandle)))
            throw new DBConcurrencyException("Database path changed.");
        if (stream.Length != original.Base.Length) throw new DBConcurrencyException("Database size changed.");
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
            const int maxRun = 16;
            int capacity = Math.Min(maxRun, moved.Count - 1);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(capacity * pageSize);
            try
            {
                if (next.Base.Length > original.Base.Length)
                    stream.SetLength(next.Base.Length);
                Transfer(false);
                stream.Flush(true);
                Transfer(true);
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

            // The planner fills free addresses in order. Never span a gap:
            // a page between two runs may still belong to the live root.
            void Transfer(bool verify)
            {
                int first = 0, count = 0;
                foreach (int address in moved.Values)
                {
                    if (address == 0) continue;
                    if (count != 0 && (address != first + count || count == capacity))
                    {
                        TransferRun(first, count, verify);
                        count = 0;
                    }
                    if (count++ == 0) first = address;
                }
                if (count != 0) TransferRun(first, count, verify);
            }

            void TransferRun(int first, int count, bool verify)
            {
                stream.Position = (long)first * pageSize;
                var bytes = buffer.AsSpan(0, count * pageSize);
                if (verify) stream.ReadExactly(bytes);
                for (int i = 0; i < count; i++)
                {
                    var page = bytes.Slice(i * pageSize, pageSize);
                    var expected = next.Pages[first + i];
                    if (!verify) expected.CopyTo(page);
                    else if (!page.SequenceEqual(expected))
                        throw new IOException("Shadow page readback failed.");
                }
                if (!verify) stream.Write(bytes);
            }
            try
            {
                stream.Position = 0;
                stream.Write(header.AsSpan(0, ShadowHeaderSize));
                stream.Flush(true);
                stream.Position = 0;
                stream.ReadExactly(current);
                if (!current.SequenceEqual(header))
                    throw new IOException("Database header readback failed.");
            }
            catch (IOException failure)
            {
                try { RestorePartialHeader(stream, prior, header, current); }
                catch (Exception recovery) when (recovery is IOException or UnauthorizedAccessException or ObjectDisposedException)
                {
                    throw new IOException("Could not verify or restore the previous database header.",
                        new AggregateException(failure, recovery));
                }
                throw;
            }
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
