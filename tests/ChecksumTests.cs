using System.Data.SqlServerCe;
using System.Reflection;

internal static class ChecksumTests
{
    delegate uint Checksum(ReadOnlySpan<byte> bytes);

    // Independent weighted sum, including an odd final byte as a zero-extended word.
    internal static uint Reference(ReadOnlySpan<byte> bytes)
    {
        ulong sum = 0, weighted = 0;
        for (int i = 0; i < bytes.Length; i += 2)
        {
            uint word = bytes[i];
            if (i + 1 < bytes.Length) word += (uint)bytes[i + 1] << 8;
            sum += word;
            weighted += word * (ulong)((bytes.Length - i + 1) / 2);
        }
        return (uint)((sum % 65535) * 65535 + weighted % 65535);
    }

    internal static void Run()
    {
        var checksum = typeof(SqlCeConnection).Assembly.GetType("System.Data.SqlServerCe.Sdf", true)!
            .GetMethod("ComputeChecksum", BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<Checksum>();
        var data = new byte[4099];
        new Random(7345).NextBytes(data);
        for (int pattern = 0; pattern < 2; pattern++)
        {
            if (pattern == 1) Array.Fill(data, byte.MaxValue);
            for (int length = 0; length <= 4098; length++)
            {
                var bytes = data.AsSpan(1, length);
                if (checksum(bytes) != Reference(bytes))
                    throw new Exception($"Checksum mismatch for pattern {pattern} at length {length}.");
            }
        }
        Console.WriteLine("Page and index checksums matched 8,198 independent vectors.");
    }
}
