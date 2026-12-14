using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

// Implements the on-disk CE 4 AES-128/SHA-256 mode for interoperability.
internal sealed class PageCipher(string password)
{
    internal static PageCipher? Open(byte[] header, SqlCeConnectionStringBuilder options)
    {
        int mode = ReadInt32LittleEndian(header.AsSpan(184));
        if (mode == 0 && options.Password.Length == 0 && !options.Encrypt) return null;
        if (mode != 0 && (mode != 3 || ReadInt32LittleEndian(header.AsSpan(196)) != 0x800c ||
            ReadInt32LittleEndian(header.AsSpan(200)) != 0x660e))
            throw new NotSupportedException("Unsupported SQL CE encryption mode.");

        var cipher = new PageCipher(options.Password);
        Span<byte> expected = stackalloc byte[96];
        cipher.Verifier(header, expected);
        if (mode == 0 || options.Password.Length == 0 ||
            !CryptographicOperations.FixedTimeEquals(header.AsSpan(76, 96), expected))
            throw new SqlCeException(new SqlCeError(25028, -2147467259,
                "The specified password does not match the database password.",
                [Path.GetFileName(options.DataSource), "", ""]));
        return cipher;
    }

    internal void Initialize(byte[] header)
    {
        WriteInt32LittleEndian(header.AsSpan(184), 3);
        RandomNumberGenerator.Fill(header.AsSpan(188, 4));
        WriteInt32LittleEndian(header.AsSpan(196), 0x800c);
        WriteInt32LittleEndian(header.AsSpan(200), 0x660e);
        WriteInt32LittleEndian(header.AsSpan(204), 24);
        Encoding.Unicode.GetBytes("Microsoft Enhanced RSA and AES Cryptographic Provider", header.AsSpan(212));
        WriteInt32LittleEndian(header.AsSpan(508), 1);
        Verifier(header, header.AsSpan(76, 96));
    }

    void Verifier(byte[] header, Span<byte> destination)
    {
        Span<byte> block = stackalloc byte[96];
        block.Clear();
        try
        {
            Encoding.Unicode.GetBytes(password, block);
            Transform(header.AsSpan(188, 4), block, destination, true);
        }
        finally { CryptographicOperations.ZeroMemory(block); }
    }

    internal void Page(ReadOnlySpan<byte> source, Span<byte> destination, bool encrypt) =>
        Transform(source[..4], source[16..], destination[16..], encrypt);

    void Transform(ReadOnlySpan<byte> parameter, ReadOnlySpan<byte> input, Span<byte> output, bool encrypt)
    {
        Span<byte> material = stackalloc byte[84];
        Span<byte> digest = stackalloc byte[32];
        Span<byte> iv = stackalloc byte[16];
        iv.Clear();
        try
        {
            int length = Encoding.Unicode.GetBytes(password, material);
            parameter.CopyTo(material[length..]);
            SHA256.HashData(material[..(length + 4)], digest);
            using var aes = Aes.Create();
            var key = digest[..16].ToArray();
            try { aes.Key = key; }
            finally { CryptographicOperations.ZeroMemory(key); }
            if (encrypt) aes.EncryptCbc(input, iv, output, PaddingMode.None);
            else aes.DecryptCbc(input, iv, output, PaddingMode.None);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(digest);
        }
    }
}
