using System;
using System.Data;
using System.Data.SqlServerCe;
using System.Text;

// Shared with the original provider on Windows.
public static class CatalogPrefixTests
{
    static readonly string Table = "Example" + new string('t', 94);
    static string Column(int i) { return "Field" + i.ToString("D3") + new string('x', 88); }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            var sql = new StringBuilder("CREATE TABLE " + Table + " (Id int");
            for (int i = 0; i < 240; i++) sql.Append(", " + Column(i) + " int");
            q.CommandText = sql.Append(")").ToString();
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO " + Table + " (Id," + Column(239) + ") VALUES (1,91)";
            q.ExecuteNonQuery();
            q.CommandText = "CREATE TABLE Labels (Id int, Label nvarchar(128))";
            q.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Labels VALUES (@id, @label)";
                q.Parameters.Add("@id", SqlDbType.Int);
                q.Parameters.Add("@label", SqlDbType.NVarChar, 128);
                for (int i = 0; i < 80; i++)
                {
                    q.Parameters[0].Value = i;
                    q.Parameters[1].Value = Table + (i / 4).ToString("D3");
                    q.ExecuteNonQuery();
                }
                tx.Commit();
            }
            q.Transaction = null;
            q.Parameters.Clear();
            q.CommandText = "CREATE INDEX IXLabel ON Labels(Label)";
            q.ExecuteNonQuery();
        }
        Verify(path);
    }

    public static void Verify(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid wide catalog.");
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
            using (var q = new SqlCeCommand("CREATE TABLE Scratch (Id int)", db, tx))
            {
                q.ExecuteNonQuery();
                q.CommandText = "DROP TABLE Scratch";
                q.ExecuteNonQuery();
                tx.Commit(CommitMode.Immediate);
            }
            using (var q = new SqlCeCommand("Labels", db) { CommandType = CommandType.TableDirect, IndexName = "IXLabel" })
            using (var rows = q.ExecuteReader())
            {
                for (int i = 0; i < 20; i++)
                {
                    string key = Table + i.ToString("D3");
                    if (!rows.Seek(DbSeekOptions.FirstEqual, key)) throw new Exception("Missing compressed key.");
                    int found = 0;
                    for (int j = 0; j < 4; j++)
                    {
                        if (!rows.Read() || rows.GetString(1) != key || rows.GetInt32(0) / 4 != i)
                            throw new Exception("Incorrect duplicate key.");
                        found |= 1 << (rows.GetInt32(0) % 4);
                    }
                    if (found != 15) throw new Exception("Missing duplicate row.");
                }
            }
            using (var q = new SqlCeCommand("SELECT * FROM " + Table, db))
            using (var rows = q.ExecuteReader())
            {
                if (rows.FieldCount != 241 || !rows.Read() || rows.GetInt32(240) != 91)
                    throw new Exception("Missing catalog column or row.");
                for (int i = 0; i < 240; i++)
                    if (rows.GetName(i + 1) != Column(i)) throw new Exception("Catalog name mismatch.");
            }
        }
    }
}
