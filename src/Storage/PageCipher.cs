using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

// The file header determines the cipher when reading. A connection
// string selects the mode only when creating a new image.
internal sealed class PageCipher(string password, bool engineDefault)
{
    internal string Mode => engineDefault ? "Engine Default" : "Platform Default";
    int HashId => engineDefault ? 0x800e : 0x800c;
    int CipherId => engineDefault ? 0x6610 : 0x660e;

    internal static PageCipher? Open(byte[] header, SqlCeConnectionStringBuilder options)
    {
        int mode = ReadInt32LittleEndian(header.AsSpan(184));
        if (mode == 0 && options.Password.Length == 0 && !options.Encrypt) return null;
        var cipher = new PageCipher(options.Password, mode == 4);
        if (mode != 0 && (mode is not (3 or 4) || ReadInt32LittleEndian(header.AsSpan(196)) != cipher.HashId ||
            ReadInt32LittleEndian(header.AsSpan(200)) != cipher.CipherId))
            throw new NotSupportedException("Unsupported SQL CE encryption mode.");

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
        WriteInt32LittleEndian(header.AsSpan(184), engineDefault ? 4 : 3);
        RandomNumberGenerator.Fill(header.AsSpan(188, 4));
        WriteInt32LittleEndian(header.AsSpan(196), HashId);
        WriteInt32LittleEndian(header.AsSpan(200), CipherId);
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
        Span<byte> digest = stackalloc byte[64];
        Span<byte> iv = stackalloc byte[16];
        iv.Clear();
        try
        {
            int length = Encoding.Unicode.GetBytes(password, material);
            parameter.CopyTo(material[length..]);
            if (engineDefault) SHA512.HashData(material[..(length + 4)], digest);
            else SHA256.HashData(material[..(length + 4)], digest);
            using var aes = Aes.Create();
            var key = digest[..(engineDefault ? 32 : 16)].ToArray();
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
