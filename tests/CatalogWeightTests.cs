using System.Data.SqlServerCe;
using static System.Buffers.Binary.BinaryPrimitives;

static class CatalogWeightTests
{
    internal static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Locale Identifier=1033";
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            void Execute(string sql)
            {
                using var db = new SqlCeConnection(cs);
                db.Open();
                using var q = new SqlCeCommand(sql, db);
                q.ExecuteNonQuery();
            }
            Execute("CREATE TABLE Items (Value1 int, Amount2 int, CONSTRAINT PK_Items18 PRIMARY KEY (Value1))");
            byte[] pristine = File.ReadAllBytes(path);
            foreach (var (version, weight, eight, valid) in new[] {
                (0x60502, 0x19, 0x20, false), (0x60101, 0x18, 0x20, false),
                (0x60101, 0x19, 0x21, false), (0x60101, 0x19, 0x20, true) })
            {
                byte[] image = pristine.ToArray();
                var header = image.AsSpan(0, 4096);
                WriteInt32LittleEndian(header[172..], version);
                WriteUInt32LittleEndian(header, ChecksumTests.Reference(header[4..]));
                int replaced = 0;
                for (int offset = 4096; offset < image.Length; offset += 4096)
                {
                    var page = image.AsSpan(offset, 4096);
                    if (ReadInt32LittleEndian(page[4..]) != (6 << 20 | 1028)) continue;
                    // Match the final primary weight and empty accent suffix.
                    int one = page.IndexOf((ReadOnlySpan<byte>)[0x0d, 0x1a, 1, 1, 1, 1, 0]);
                    int two = page.IndexOf((ReadOnlySpan<byte>)[0x0d, 0x1c, 1, 1, 1, 1, 0]);
                    if (one < 0 || two < 0) continue;
                    // A named primary key creates an index and a constraint with the same suffix.
                    ReadOnlySpan<byte> suffix = [0x0d, 0x1a, 0x0d, 0x28, 1, 1, 1, 1, 0];
                    for (int i = 0; i < 2; i++)
                    {
                        int start = page.IndexOf(suffix);
                        if (start < 0) throw new Exception("Missing catalog index or constraint name.");
                        page[start + 1] = 0x19;
                        page[start + 3] = (byte)eight;
                    }
                    page[one + 1] = (byte)weight;
                    page[two + 1] = 0x1a;
                    WriteUInt32LittleEndian(page, ChecksumTests.Reference(page[4..]));
                    replaced++;
                }
                if (replaced == 0) throw new Exception("Test catalog keys not found.");
                File.WriteAllBytes(path, image);
                try
                {
                    Execute("CREATE TABLE OtherTable (Id int)");
                    if (!valid) throw new Exception("Unexpected catalog encoding accepted.");
                }
                catch (NotSupportedException) when (!valid)
                {
                    if (!image.SequenceEqual(File.ReadAllBytes(path))) throw new Exception("Rejected DDL modified file.");
                }
            }
            Execute("INSERT INTO Items (Value1, Amount2) VALUES (10,20)");
            Execute("DROP TABLE OtherTable");
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Rebuilt catalog failed verification.");
        }
        finally { File.Delete(path); }
    }
}
