namespace System.Data.SqlServerCe;

internal readonly record struct WorkLimit(int Megabytes, int Reserved);

internal sealed partial class Sdf
{
    internal int ActivePageCount => pages.Count;
}

public sealed partial class SqlCeConnection
{
    internal WorkLimit WorkSpace(Sdf snapshot)
    {
        var fileSettings = file!.Shared;
        return fileSettings.TempFileLimit > 0
            ? new(fileSettings.TempFileLimit, 4)
            : new(fileSettings.DatabaseLimit, snapshot.ActivePageCount);
    }
}

internal sealed partial class Statement
{
    // Account for CE work rows while the managed sort or hash operator
    // materializes its keys. The SDF snapshot cache is a separate resource.
    sealed class WorkTable(WorkLimit limit)
    {
        const int Payload = 4096 - 24;
        int pages = limit.Megabytes * 256 - limit.Reserved;
        int remaining;

        internal static long Width(object? value) => value switch
        {
            null or DBNull => 0,
            byte or bool => 1,
            short => 2,
            int or float => 4,
            long or double or DateTime => 8,
            Guid => 16,
            decimal => 19,
            Sdf.LargeValues.Field field => 2L + field.DescriptorSize,
            byte[] binary => 2L + binary.Length,
            string text => 2L + (text.AsSpan().ContainsAnyExceptInRange((char)0, (char)255)
                ? 2L * text.Length : text.Length),
            _ => 19
        };

        internal void Add(long bytes, int count)
        {
            // Row header, null bitmap and page slot.
            bytes += 12 + (count + 7) / 8;
            if (bytes > remaining)
            {
                long needed = (bytes + Payload - 1) / Payload;
                if (needed > pages) throw SqlCeException.Capacity(limit.Megabytes + 1);
                pages -= (int)needed;
                remaining = (int)(needed * Payload - bytes);
            }
            else remaining -= (int)bytes;
        }

        internal object[] Track(object[] values)
        {
            long bytes = 0;
            foreach (object value in values) bytes += Width(value);
            Add(bytes, values.Length);
            return values;
        }
    }
}
