using System;
using System.Data;
using System.Data.SqlServerCe;

public static class RowVersionTests
{
    static void Execute(SqlCeCommand command, string sql)
    {
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    static long Version(SqlCeCommand command, int id)
    {
        command.CommandText = "SELECT Revision, B, V FROM Details WHERE Id=" + id;
        using (var reader = command.ExecuteReader())
        {
            var field = reader.GetSchemaTable().Rows[0];
            if (reader.GetDataTypeName(0) != "RowVersion" ||
                ((SqlCeType)field["ProviderType"]).SqlDbType != SqlDbType.Timestamp ||
                !(bool)field["IsRowVersion"] || !(bool)field["IsReadOnly"] || (bool)field["IsAutoIncrement"])
                throw new Exception("Incorrect rowversion metadata.");
            if (!reader.Read() || BitConverter.ToString((byte[])reader[1]) != "01" ||
                BitConverter.ToString((byte[])reader[2]) != "00-00-01-02")
                throw new Exception("Incorrect binary assignment.");
            var bytes = (byte[])reader[0];
            if (bytes.Length != 8) throw new Exception("Incorrect rowversion width.");
            if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
            return BitConverter.ToInt64(bytes, 0);
        }
    }

    static long AppendedVersion(SqlCeCommand q, int id)
    {
        q.CommandText = "SELECT Stamp FROM ExistingRows WHERE N=" + id;
        var bytes = q.ExecuteScalar() as byte[];
        if (bytes == null) throw new Exception("Missing version.");
        if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
        return BitConverter.ToInt64(bytes, 0);
    }

    static void AddVersions(string path, SqlCeConnection connection, SqlCeCommand q)
    {
        Execute(q, "CREATE TABLE ExistingRows (N int)");
        Execute(q, "INSERT INTO ExistingRows VALUES(7)");
        Execute(q, "INSERT INTO ExistingRows VALUES(3)");
        connection.Close();
        int start = BitConverter.ToInt32(System.IO.File.ReadAllBytes(path), 24);
        connection.Open();
        Execute(q, "ALTER TABLE ExistingRows ADD Seq bigint IDENTITY(5,2), Stamp rowversion, Marker int");
        if (AppendedVersion(q, 7) != start + 3 || AppendedVersion(q, 3) != start + 4)
            throw new Exception("Incorrect backfilled versions.");
        connection.Close();
        if (BitConverter.ToInt32(System.IO.File.ReadAllBytes(path), 24) != start + 8)
            throw new Exception("Incorrect catalog counter after ALTER.");
        connection.Open();
        q.CommandText = "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='ExistingRows' AND COLUMN_NAME='Stamp'";
        if (!Equals(q.ExecuteScalar(), "NO")) throw new Exception("Nullable generated column.");
        try { Execute(q, "ALTER TABLE ExistingRows ADD Other timestamp"); throw new Exception("Accepted duplicate timestamp."); }
        catch (SqlCeException e) { if (e.NativeError != 25064) throw; }
        Execute(q, "INSERT INTO ExistingRows(N) VALUES(9)");
        if (AppendedVersion(q, 9) != start + 8) throw new Exception("Wrong next version.");
    }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var connection = new SqlCeConnection(cs))
        using (var q = connection.CreateCommand())
        {
            connection.Open();
            AddVersions(path, connection, q);
            Execute(q, "CREATE TABLE Parents (Id int NOT NULL IDENTITY PRIMARY KEY, Label nvarchar)");
            Execute(q, @"CREATE TABLE Details (
                Id int NOT NULL PRIMARY KEY CONSTRAINT FK_Parent -- inline reference
                REFERENCES Parents(Id) ON DELETE CASCADE,
                Revision timestamp NULL, B binary, V varbinary(4), Label nchar)");
            Execute(q, "INSERT INTO Parents(Label) VALUES ('-')");
            Execute(q, "INSERT INTO Parents(Label) VALUES ('*')");
            Execute(q, "INSERT INTO Details(Id,B,V) SELECT 1, /* literal */ 1,258 UNION ALL SELECT 2,1,258");
            long first = Version(q, 1);
            if (first <= 0 || Version(q, 2) != first + 1) throw new Exception("Invalid generated versions.");
        }
    }

    public static void Change(string path)
    {
        using (var connection = new SqlCeConnection("Data Source=" + path))
        using (var q = connection.CreateCommand())
        {
            connection.Open();
            if (AppendedVersion(q, 3) != AppendedVersion(q, 7) + 1 || AppendedVersion(q, 9) != AppendedVersion(q, 7) + 5)
                throw new Exception("Backfilled rowversion changed across providers.");
            long previous = Version(q, 2);
            Execute(q, "UPDATE Details SET Label='x' WHERE Id=1");
            if (Version(q, 1) != previous + 1 || Version(q, 2) != previous)
                throw new Exception("Incorrect rowversion after reopening and updating.");
            try { Execute(q, "UPDATE Details SET Revision=0x44"); }
            catch (SqlCeException e) { if (e.NativeError == 25546) return; throw; }
            throw new Exception("Explicit rowversion update accepted.");
        }
    }
}
