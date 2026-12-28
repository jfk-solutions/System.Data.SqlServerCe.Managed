using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

public static class PublicSample
{
    static bool IsLegacy(string path)
    {
        using (var input = new BinaryReader(File.OpenRead(path)))
        {
            input.BaseStream.Position = 16;
            return input.ReadInt32() == 3505053;
        }
    }

    public static string Scan(string path)
    {
        bool legacy = IsLegacy(path);
#if NET
        if (!legacy) return ReadTables(path, false);
#endif
        string copy = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(path, copy);
        try { return ReadTables(copy, legacy); }
        finally { File.Delete(copy); }
    }

#if NET
    public static string WriteCopy(string source, string destination)
    {
        File.Copy(source, destination);
        var cs = new SqlCeConnectionStringBuilder { DataSource = Path.GetFullPath(destination) }.ConnectionString;
        using (var engine = new SqlCeEngine(cs))
            if (IsLegacy(destination)) engine.Upgrade();
        Change(cs, false);
        return VerifyRollback(destination, cs);
    }
#else
    public static string Restore(string path, string expected)
    {
        string cs = new SqlCeConnectionStringBuilder { DataSource = Path.GetFullPath(path) }.ConnectionString;
        var scan = VerifyRollback(path, cs);
        if (scan != expected) throw new InvalidDataException("CE 4 read different values after managed commit. " + scan + " expected " + expected);
        Change(cs, true);
        return Scan(path);
    }
#endif

    static void CheckCount(SqlCeCommand q, string sql, int expected)
    {
        q.CommandText = sql;
        if (!object.Equals(q.ExecuteScalar(), expected))
            throw new InvalidDataException("Expected " + expected + " for " + sql);
    }

    static void CheckSchema(SqlCeCommand q, bool present)
    {
        CheckCount(q, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='RoundTripCheck' AND COLUMN_NAME='Revision'", present ? 1 : 0);
        CheckCount(q, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.INDEXES WHERE TABLE_NAME='RoundTripCheck' AND INDEX_NAME='IX_Revision'", present ? 2 : 0);
        CheckCount(q, "SELECT COUNT(*) FROM RoundTripCheck", 4);
        if (!present) return;
        CheckCount(q, "SELECT COUNT(*) FROM RoundTripCheck WHERE Revision=17", 1);
        q.CommandText = "SELECT Id FROM RoundTripCheck WHERE Revision=17";
        int key = Convert.ToInt32(q.ExecuteScalar());
        int[] ids = { key ^ 1, key ^ 2, key, key ^ 4 };
        if (ids[0] > ids[1]) Array.Reverse(ids, 0, 2);
        int[] revisions = { 23, 23, 17, -5 };
        using (var index = new SqlCeCommand("RoundTripCheck", q.Connection, q.Transaction))
        {
            index.CommandType = CommandType.TableDirect;
            index.IndexName = "IX_Revision";
            using (var r = index.ExecuteReader())
            {
                for (int i = 0; i < ids.Length; i++)
                    if (!r.Read() || r.GetInt32(0) != ids[i] || r.GetInt32(2) != revisions[i])
                        throw new InvalidDataException("Unexpected composite index order at " + i);
                if (r.Read()) throw new InvalidDataException("Extra index entry.");
                for (int i = 0; i < ids.Length; i++)
                    if (!r.Seek(DbSeekOptions.FirstEqual, revisions[i], ids[i]) || !r.Read() || r.GetInt32(0) != ids[i])
                        throw new InvalidDataException("Composite index seek failed at " + i);
            }
        }
    }

    static void RemoveSchema(SqlCeCommand q)
    {
        q.CommandText = "DROP INDEX RoundTripCheck.IX_Revision";
        q.ExecuteNonQuery();
        q.CommandText = "ALTER TABLE RoundTripCheck DROP COLUMN Revision";
        q.ExecuteNonQuery();
        CheckSchema(q, false);
    }

    static string VerifyRollback(string path, string cs)
    {
        var before = Scan(path);
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = db.CreateCommand())
            {
                q.Transaction = tx;
                CheckSchema(q, true);
                RemoveSchema(q);
                tx.Rollback();
            }
            db.Close();
            db.Open();
            using (var q = db.CreateCommand()) CheckSchema(q, true);
        }
        var after = Scan(path);
        if (after != before) throw new InvalidDataException("DDL rollback changed the database contents.");
        return after;
    }

    // Both clients use the same commands. Keep the original value alongside
    // the changed data so the second provider can restore the source rows.
    static void Change(string cs, bool restore)
    {
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = db.CreateCommand())
            {
                q.Transaction = tx;
                var tables = new List<string>();
                q.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE='TABLE'";
                using (var r = q.ExecuteReader()) while (r.Read()) tables.Add(r.GetString(0));
                string table = "", id = "", column = "";
                if (tables.Contains("StaffUnit")) { table = "Person"; id = "ID"; column = "Name"; }
                else if (tables.Contains("Person")) { table = "Person"; id = "PersonID"; column = "FirstName"; }
                else if (tables.Contains("Favorites")) { table = "Favorites"; id = "ID"; column = "Name"; }
                else if (tables.Contains("Artist")) { table = "Artist"; id = "ArtistId"; column = "Name"; }
                else if (tables.Contains("umbracoLanguage")) { table = "umbracoLanguage"; id = "id"; column = "languageCultureName"; }
                else if (tables.Contains("Funcionario")) { table = "Funcionario"; id = "Id"; column = "Nome"; }
                else if (tables.Contains("Contact"))
                {
                    // The two code generator samples share a schema. One has no rows.
                    q.CommandText = "SELECT COUNT(*) FROM Customer";
                    if (Convert.ToInt32(q.ExecuteScalar()) == 0) ChangeEmpty(q, restore, "Contact", "Name");
                    else { table = "Contact"; id = "Id"; column = "Name"; }
                }
                else if (tables.Contains("LogEntries")) ChangeEmpty(q, restore, "LogEntries", "Message");
                else if (tables.Contains("ErrorLog")) ChangeEmpty(q, restore, "ErrorLog", "Id");
                else if (tables.Contains("Products") && !tables.Contains("Categories"))
                {
                    table = "Products"; id = "Id"; column = "Name";
                }
                else if (tables.Contains("Products"))
                {
                    table = "Products";
                    q.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='Products' AND COLUMN_NAME='Product ID'";
                    bool spaced = Convert.ToInt32(q.ExecuteScalar()) == 1;
                    id = spaced ? "[Product ID]" : "ProductID";
                    column = spaced ? "Product Name" : "ProductName";
                    q.CommandText = "SELECT COUNT(*) FROM Products";
                    if (Convert.ToInt32(q.ExecuteScalar()) == 0)
                    {
                        table = "Categories"; id = "[Category ID]"; column = "Category Name";
                    }
                }
                else if (tables.Contains("Owner"))
                {
                    q.CommandText = "UPDATE Owner SET OwnerId1=OwnerId1" + (restore ? "-1" : "+1");
                    if (q.ExecuteNonQuery() != 1) throw new Exception("Expected one composite key change.");
                }
                else if (!tables.Contains("AutoStepDependency") && tables.Count != (restore ? 1 : 0)) throw new Exception("Unrecognized sample.");

                // Repacking the catalog can reuse a lower logical page number.
                // Both providers must enumerate the new table and all original tables.
                if (tables.Contains("RoundTripCheck") != restore) throw new Exception("Unexpected helper table state.");
                if (!restore)
                {
                    q.CommandText = "CREATE TABLE RoundTripCheck (Id int PRIMARY KEY, Original nvarchar(255))";
                    q.ExecuteNonQuery();
                }
                if (table != "")
                {
                    q.CommandText = "SELECT MIN(" + id + ") FROM [" + table + "]";
                    int key = Convert.ToInt32(q.ExecuteScalar());
                    q.Parameters.AddWithValue("@key", key);
                    string match = " FROM [" + table + "] WHERE " + id + "=@key";
                    q.CommandText = "SELECT [" + column + "]" + match;
                    string previous = Convert.ToString(q.ExecuteScalar()) ?? "";
                    const string marker = "CE interop";
                    if (restore)
                    {
                        if (previous.TrimEnd(' ') != marker) throw new Exception("Missing managed update.");
                        q.CommandText = "SELECT Original FROM RoundTripCheck WHERE Id=@key";
                        var old = q.ExecuteScalar();
                        if (!(old is string)) throw new Exception("Missing original value.");
                        previous = (string)old;
                    }
                    else
                    {
                        if (previous.TrimEnd(' ') == marker) throw new Exception("Update would leave the original row unchanged.");
                        q.CommandText = "INSERT INTO RoundTripCheck VALUES (@key,@value)";
                        q.Parameters.AddWithValue("@value", previous);
                        q.ExecuteNonQuery();
                        q.Parameters.RemoveAt("@value");
                    }
                    q.CommandText = "UPDATE [" + table + "] SET [" + column + "]=@value WHERE " + id + "=@key";
                    q.Parameters.AddWithValue("@value", restore ? previous : marker);
                    if (q.ExecuteNonQuery() != 1) throw new Exception("Expected a single text update.");
                    q.Parameters.Clear();
                }
                else if (!restore)
                {
                    q.CommandText = "INSERT INTO RoundTripCheck VALUES (1,'CE interop')";
                    q.ExecuteNonQuery();
                }
                if (!restore)
                {
                    q.CommandText = "ALTER TABLE RoundTripCheck ADD Revision int NOT NULL DEFAULT 17";
                    q.ExecuteNonQuery();
                    q.CommandText = "SELECT Id FROM RoundTripCheck";
                    int original = Convert.ToInt32(q.ExecuteScalar());
                    q.CommandText = "INSERT INTO RoundTripCheck (Id, Revision) VALUES (@id, @revision)";
                    for (int i = 0; i < 3; i++)
                    {
                        q.Parameters.AddWithValue("@id", original ^ (1 << i));
                        q.Parameters.AddWithValue("@revision", i < 2 ? 23 : -5);
                        if (q.ExecuteNonQuery() != 1) throw new Exception("Missing index test row.");
                        q.Parameters.Clear();
                    }
                    q.CommandText = "CREATE UNIQUE INDEX IX_Revision ON RoundTripCheck (Revision DESC, Id)";
                    q.ExecuteNonQuery();
                    CheckSchema(q, true);
                }
                else
                {
                    RemoveSchema(q);
                    q.CommandText = "DROP TABLE RoundTripCheck";
                    q.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
        }
    }

    static void ChangeEmpty(SqlCeCommand command, bool restore, string table, string column)
    {
        command.CommandText = restore
            ? "DELETE FROM [" + table + "] WHERE [" + column + "]='CE interop'"
            : "INSERT INTO [" + table + "] ([" + column + "]) VALUES ('CE interop')";
        if (command.ExecuteNonQuery() != 1) throw new Exception("Expected a single row change in " + table);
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
                // SQL does not prescribe scan order. Sort typed row hashes while retaining duplicates.
                output.Write(table);
                output.Write(count);
                var hashes = new List<string>();
                using (var r = q.ExecuteReader())
                using (var buffer = new MemoryStream())
                using (var row = new BinaryWriter(buffer))
                using (var sha = SHA256.Create())
                while (r.Read())
                {
                    seen++;
                    buffer.SetLength(0);
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        object value = r.GetValue(i);
                        row.Write(value.GetType().Name);
                        if (value is byte[])
                        {
                            var bytes = (byte[])value;
                            row.Write(bytes.Length);
                            row.Write(bytes);
                        }
                        else if (value is double) row.Write((double)value);
                        else if (value is float) row.Write((float)value);
                        else if (value is DateTime) row.Write(((DateTime)value).Ticks);
                        else row.Write(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
                    }
                    hashes.Add(Convert.ToBase64String(sha.ComputeHash(buffer.GetBuffer(), 0, (int)buffer.Length)));
                }
                hashes.Sort(StringComparer.Ordinal);
                foreach (string digest in hashes) output.Write(digest);
                if (seen != count) throw new InvalidDataException("Count mismatch in " + label);
                rows += seen;
            }
            return tables.Count + " " + rows + " " + BitConverter.ToString(hash.Hash ?? new byte[0]).Replace("-", "");
        }
    }
}
