using System;
using System.Data.SqlServerCe;
using System.IO;

// Synthetic credentials and files shared with the CE 4 comparison runner.
public static class EncryptionModeTests
{
    static string Connection(string path)
    {
        return "Data Source=" + path + ";Password=CipherTest123";
    }

    static void CheckHeader(string path, int mode)
    {
        byte[] image = File.ReadAllBytes(path);
        if (BitConverter.ToInt32(image, 184) != mode ||
            BitConverter.ToInt32(image, 196) != (mode == 4 ? 0x800e : 0x800c) ||
            BitConverter.ToInt32(image, 200) != (mode == 4 ? 0x6610 : 0x660e))
            throw new Exception("Unexpected encryption header.");
    }

    public static void Create(string path)
    {
        var settings = new SqlCeConnectionStringBuilder();
        settings.EncryptionMode = "eNGINE Default";
        if (settings.EncryptionMode != "Engine Default") throw new Exception("Mode normalization.");
        try { settings.EncryptionMode = "unknown"; throw new Exception("Invalid encryption mode accepted."); }
        catch (ArgumentException) { }
        using (var engine = new SqlCeEngine("Data Source=" + path + ";Encryption Mode=Platform Default"))
        {
            try { engine.CreateDatabase(); throw new Exception("Missing password accepted."); }
            catch (SqlCeException e) { if (e.NativeError != 25079) throw; }
        }
        if (File.Exists(path)) throw new Exception("Failed encrypted creation left a file.");
        using (var engine = new SqlCeEngine(Connection(path) + ";Encryption Mode=Engine Default"))
            engine.CreateDatabase();
        using (var db = new SqlCeConnection(Connection(path)))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "CREATE TABLE CipherData (Id int PRIMARY KEY, V nvarchar(40))";
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO CipherData VALUES(1,'first')";
            q.ExecuteNonQuery();
        }
        CheckHeader(path, 4);
    }

    public static void Change(string path)
    {
        using (var invalid = new SqlCeConnection("Data Source=" + path + ";Password=Wrong"))
        {
            try { invalid.Open(); throw new Exception("Wrong password accepted."); }
            catch (SqlCeException e) { if (e.NativeError != 25028) throw; }
        }
        // Opening an existing file uses its header, even with a different
        // creation mode in the supplied connection string.
        using (var db = new SqlCeConnection(Connection(path) + ";Encryption Mode=Platform Default"))
        using (var q = db.CreateCommand())
        {
            db.Open();
            if (db.GetDatabaseInfo().Find(p => p.Key == "Encryption Mode").Value != "Engine Default")
                throw new Exception("Incorrect mode reported.");
            q.CommandText = "SELECT V FROM CipherData WHERE Id=1";
            if (!Equals(q.ExecuteScalar(), "first")) throw new Exception("Encrypted read failed.");
            q.CommandText = "UPDATE CipherData SET V='second' WHERE Id=1";
            if (q.ExecuteNonQuery() != 1) throw new Exception("Encrypted update failed.");
        }
        using (var engine = new SqlCeEngine(Connection(path)))
        {
            engine.Shrink();
            CheckHeader(path, 4);
            engine.Compact(Connection(path + ".copy") + ";Encryption Mode=Engine Default");
        }
        CheckHeader(path + ".copy", 4);
    }

    public static void Verify(string path)
    {
        foreach (var file in new[] { path, path + ".copy" })
        {
            CheckHeader(file, 4);
            using (var engine = new SqlCeEngine(Connection(file)))
                if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Encrypted verification failed.");
            using (var db = new SqlCeConnection(Connection(file)))
            using (var q = new SqlCeCommand("SELECT V FROM CipherData WHERE Id=1", db))
            {
                db.Open();
                if (!Equals(q.ExecuteScalar(), "second")) throw new Exception("Missing encrypted update.");
            }
        }
        using (var engine = new SqlCeEngine(Connection(path) + ";Encryption Mode=Engine Default"))
        {
            engine.Compact(null);
            CheckHeader(path, 3);
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Compact verification failed.");
        }
    }
}
