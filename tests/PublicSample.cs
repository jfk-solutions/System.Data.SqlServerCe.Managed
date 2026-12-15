using System;
using System.Collections.Generic;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

public static class PublicSample
{
    public static string Scan(string path)
    {
        bool legacy;
        using (var input = new BinaryReader(File.OpenRead(path)))
        {
            input.BaseStream.Position = 16;
            legacy = input.ReadInt32() == 3505053;
        }
#if NET
        if (!legacy) return ReadTables(path, false);
#endif
        string copy = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(path, copy);
        try { return ReadTables(copy, legacy); }
        finally { File.Delete(copy); }
    }

    static string ReadTables(string path, bool legacy)
    {
        var settings = new SqlCeConnectionStringBuilder { DataSource = Path.GetFullPath(path) };
        if (legacy)
            using (var upgrade = new SqlCeEngine(settings.ConnectionString)) upgrade.Upgrade();
        using (var engine = new SqlCeEngine(settings.ConnectionString))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new InvalidDataException("Enhanced verification failed.");
#if !NET
        // Some CE 4 installations need to initialize indexes on a disposable copy.
        using (var first = new SqlCeConnection(settings.ConnectionString)) first.Open();
#endif
        settings.FileMode = "Read Only";
        settings.TempFilePath = Path.GetTempPath();
        using (var db = new SqlCeConnection(settings.ConnectionString))
        using (var q = db.CreateCommand())
        using (var hash = SHA256.Create())
        {
            db.Open();
            var tables = new List<string>();
            q.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE='TABLE'";
            using (var r = q.ExecuteReader()) while (r.Read()) tables.Add(r.GetString(0));
            tables.Sort(StringComparer.Ordinal);
            long rows = 0;
            using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
            using (var output = new BinaryWriter(stream))
            foreach (string table in tables)
            {
                string label = "[" + table.Replace("]", "]]") + "]";
                q.CommandText = "SELECT COUNT(*) FROM " + label;
                int count = Convert.ToInt32(q.ExecuteScalar()), seen = 0;
                q.CommandText = "SELECT * FROM " + label;
                // Chinook has a composite key and different valid scan plans.
                if (table == "PlaylistTrack") q.CommandText += " ORDER BY PlaylistId, TrackId";
                output.Write(table);
                using (var r = q.ExecuteReader())
                while (r.Read())
                {
                    seen++;
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        object value = r.GetValue(i);
                        output.Write(value.GetType().Name);
                        if (value is byte[])
                        {
                            var bytes = (byte[])value;
                            output.Write(bytes.Length);
                            output.Write(bytes);
                        }
                        else if (value is double) output.Write((double)value);
                        else if (value is float) output.Write((float)value);
                        else if (value is DateTime) output.Write(((DateTime)value).Ticks);
                        else output.Write(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
                    }
                }
                if (seen != count) throw new InvalidDataException("Count mismatch in " + label);
                rows += seen;
            }
            return tables.Count + " " + rows + " " + BitConverter.ToString(hash.Hash ?? new byte[0]).Replace("-", "");
        }
    }
}
