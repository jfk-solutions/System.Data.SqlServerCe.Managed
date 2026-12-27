using System;
using System.Data.SqlServerCe;
using System.Data.SqlTypes;

static class RecordBufferTests
{
    static void Check(bool success)
    {
        if (!success) throw new Exception("Unexpected partial record value.");
    }

    static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    internal static void CheckFields(SqlCeUpdatableRecord row, int text, int binary)
    {
        var chars = "XYZW".ToCharArray();
        var bytes = new byte[] { 8, 9, 10, 11 };
        row.SetString(text, "abcde");
        row.SetValue(binary, new byte[] { 1, 2, 3, 4, 5 });
        Check(row.GetChars(text, 3, null, 0, 0) == 5 && row.GetBytes(binary, 3, null, 0, 0) == 5);
        Check(row.GetChars(text, 6, chars, 0, 1) == 0 && row.GetBytes(binary, 6, bytes, 0, 1) == 0);
        Throws<ArgumentOutOfRangeException>(() => row.GetChars(text, 0, chars, 1, 4));
        Throws<ArgumentOutOfRangeException>(() => row.GetBytes(binary, 0, bytes, 4, 0));
        Throws<IndexOutOfRangeException>(() => row.SetChars(text, 1, chars, 0, -1));
        Throws<IndexOutOfRangeException>(() => row.SetBytes(binary, 1, bytes, 0, -1));
        row.SetChars(text, 0, chars, 1, 8);
        row.SetBytes(binary, 0, bytes, 1, 8);
        Check(row.GetString(text) == "YZWde");
        Check(row.GetBytes(binary, 0, bytes, 0, 4) == 4 && bytes[0] == 9 && bytes[2] == 11 && bytes[3] == 4);
        row.SetChars(text, 7, chars, 0, 1);
        Check(row.GetString(text) == "YZWde\0\0X");
        Check(row.GetChars(text, 6, chars, 1, 3) == 2 && chars[1] == 0 && chars[2] == 'X');
        row.SetChars(text, 0, null, 0, 0);
        row.SetBytes(binary, 0, null, 0, 0);
        Check(row.IsDBNull(text) && row.IsDBNull(binary));
        Throws<SqlNullValueException>(() => row.GetChars(text, 0, null, 0, 0));
        Throws<SqlNullValueException>(() => row.GetBytes(binary, 0, null, 0, 0));
        row.SetBytes(binary, 2, bytes, 0, 1);
        Check(row.GetBytes(binary, 0, bytes, 0, 3) == 3 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 9);
#if NET8_0_OR_GREATER
        row.SetString(text, "0123456789");
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1024; i++)
            Check(row.GetChars(text, i % 10, chars, 0, 1) == 1 && chars[0] == '0' + i % 10);
        if (GC.GetAllocatedBytesForCurrentThread() - start > 1024)
            throw new Exception("Partial string reads allocated temporary buffers.");
#endif
    }
}
