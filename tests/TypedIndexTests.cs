using System;
using System.Data;
using System.Data.SqlServerCe;

public static class TypedIndexTests
{
    static readonly string[] Names = { "G", "B", "V", "F", "R", "M", "D", "N", "T", "C", "A" };
    static readonly object[][] Values = {
        new object[] { new Guid("00112233-4455-6677-8899-aabbccddeeff"), new byte[] { 1, 2, 0 },
            new byte[] { 1, 2, 0 }, 1.25d, 1.25f, 1.25m, new DateTime(2000, 1, 2, 12, 0, 0),
            1.25m, true, "Ab", "Ab" },
        new object[] { new Guid("11223344-5566-7788-99aa-001122334455"), new byte[] { 0 },
            new byte[] { 1, 2 }, -2.5d, -2.5f, -2.5m, new DateTime(1899, 12, 31, 12, 0, 0),
            -2.5m, false, " ", " " }
    };

    public static void Create(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = c.CreateCommand())
            {
                q.CommandText = "CREATE TABLE Samples (Id int, G uniqueidentifier NOT NULL, B binary(12), " +
                    "V varbinary(12), F float, R real, M money, D datetime, N numeric(10,3), T bit, " +
                    "C nchar(6), A nvarchar(6), CONSTRAINT IXG PRIMARY KEY(G))";
                q.ExecuteNonQuery();
                for (int i = 1; i < Names.Length; i++)
                {
                    q.CommandText = "CREATE INDEX IX" + Names[i] + " ON Samples(" + Names[i] + ")";
                    q.ExecuteNonQuery();
                }
                for (int i = 0; i < Values.Length; i++)
                {
                    q.CommandText = "INSERT INTO Samples VALUES(" + i + ",@G,@B,@V,@F,@R,@M,@D,@N,@T,@C,@A)";
                    q.Parameters.Clear();
                    for (int j = 0; j < Names.Length; j++) q.Parameters.AddWithValue("@" + Names[j], Values[i][j]);
                    q.ExecuteNonQuery();
                }
            }
        }
    }

    public static readonly int[] Locales = { 1026, 1030, 1031, 1032, 1033, 1035, 1036, 1039, 1040, 1043,
        1044, 1046, 1049, 1053, 1058, 1059, 2055, 2057, 2060, 2068, 2070, 2077, 3079, 3081, 3084,
        4105, 4108, 5132, 6156 };

    public static void CreateLocalized(string cs, int locale)
    {
        using (var engine = new SqlCeEngine(cs + ";Locale Identifier=" + locale)) engine.CreateDatabase();
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = c.CreateCommand())
            {
                foreach (string sql in new[] {
                    "CREATE TABLE [Ger\u00e4te_\u0141] ([Schl\u00fcssel] int NOT NULL, [Gr\u00f6\u00dfe] int DEFAULT 7, " +
                        "CONSTRAINT [PK_\u010c] PRIMARY KEY ([Schl\u00fcssel]))",
                    "CREATE TABLE [St\u00e4dte] ([Ort] int, CONSTRAINT [FK_\u010c] FOREIGN KEY ([Ort]) " +
                        "REFERENCES [Ger\u00e4te_\u0141]([Schl\u00fcssel]) ON DELETE CASCADE)",
                    "CREATE INDEX [IX_\u0141] ON [Ger\u00e4te_\u0141]([Gr\u00f6\u00dfe])",
                    "CREATE TABLE [\u0422\u0435\u0441\u0442] ([\u0418\u043c\u044f] nvarchar(10) NOT NULL PRIMARY KEY)",
                    "CREATE TABLE Labels (Title nvarchar(32), CONSTRAINT IXLabel PRIMARY KEY(Title))",
                    "INSERT INTO Labels VALUES('\u0391\u03b8\u03ae\u03bd\u03b1')", "INSERT INTO Labels VALUES('\u03ba\u03cc\u03c3\u03bc\u03bf\u03c2')",
                    "INSERT INTO Labels VALUES('\u0390\u03b0\u0387')", "INSERT INTO Labels VALUES('\u03aa\u03ab')",
                    "INSERT INTO Labels VALUES('\u0386\u0388\u0389\u038a\u038c\u038e\u038f')", "INSERT INTO Labels VALUES('Zebra')", "INSERT INTO Labels VALUES('Bravo')",
                    "INSERT INTO Labels VALUES('\u00c4pfel')", "INSERT INTO Labels VALUES('Caf\u00e9')",
                    "INSERT INTO Labels VALUES('r\u00f4le')", "INSERT INTO Labels VALUES('rol\u00e9')",
                    "INSERT INTO Labels VALUES('r\u00f4l\u00e9')", "INSERT INTO Labels VALUES('r\u0153\u00e9')",
                    "INSERT INTO Labels VALUES('\u0439\u043e\u0434')", "INSERT INTO Labels VALUES('\u0438\u044e\u043d\u044c')",
                    "INSERT INTO Labels VALUES('\u0451\u0436\u0438\u043a')", "INSERT INTO Labels VALUES('\u0457\u0436\u0430\u043a')",
                    "INSERT INTO Labels VALUES('Stra\u00dfe')", "INSERT INTO Labels VALUES('\u00dcbergr\u00f6\u00dfe')",
                    "INSERT INTO Labels VALUES('\u0141\u00f3d\u017a')", "INSERT INTO Labels VALUES('Apfel')" })
                {
                    q.CommandText = sql;
                    q.ExecuteNonQuery();
                }
                if (Nordic(locale) || locale == 1039)
                {
                    foreach (string value in new[] { "nZ", "n\u00c5", "n\u00c4", "n\u00d6", "n\u00c6", "n\u00d8", "nAa", "n\u00c1\u00d0\u00c9\u00cd\u00d3\u00da\u00dd\u00de", "n\u0150\u0170" })
                    {
                        q.CommandText = "INSERT INTO Labels VALUES('" + value + "')";
                        q.ExecuteNonQuery();
                    }
                }
                // French compares accents from the end. Icelandic \u00c9 is a separate letter.
                bool firstCircumflex = (locale & 1023) == 12 || locale == 1039;
                q.CommandText = "SELECT Title FROM Labels WHERE Title >= 'rol' AND Title < 'rom' ORDER BY Title";
                using (var rows = q.ExecuteReader())
                    if (!rows.Read() || rows.GetString(0) != (firstCircumflex ? "r\u00f4le" : "rol\u00e9") ||
                        !rows.Read() || rows.GetString(0) != (firstCircumflex ? "rol\u00e9" : "r\u00f4le") ||
                        !rows.Read() || rows.GetString(0) != "r\u00f4l\u00e9" || rows.Read())
                        throw new Exception("Accent order for locale " + locale);
                bool shortI = locale == 1026 || locale == 1049 || locale == 1058;
                q.CommandText = "SELECT Title FROM Labels WHERE Title >= '\u0438' AND Title < '\u043a' ORDER BY Title";
                using (var rows = q.ExecuteReader())
                    if (!rows.Read() || rows.GetString(0) != (shortI ? "\u0438\u044e\u043d\u044c" : "\u0439\u043e\u0434"))
                        throw new Exception("Short I order for locale " + locale);
                for (int i = 0x400; i <= 0x42f; i++)
                {
                    q.CommandText = "INSERT INTO [\u0422\u0435\u0441\u0442] VALUES ('Z" + (char)i + "Z')";
                    q.ExecuteNonQuery();
                }
            }
        }
    }

    public static void CheckUpgrade(string cs, int rows, bool insert)
    {
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Upgraded index failed verification.");
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = new SqlCeCommand("Cities", c) { CommandType = CommandType.TableDirect, IndexName = "IXCities" })
            using (var r = q.ExecuteReader())
            {
                if (!r.Seek(DbSeekOptions.FirstEqual, "\u0391\u0398\u0389\u039d\u0391", 1) || !r.Read() ||
                    ((byte[])r.GetValue(2))[9000] != 71) throw new Exception("Upgraded composite key or image.");
            }
            using (var q = c.CreateCommand())
            {
                if (insert)
                {
                    q.CommandText = "INSERT INTO Cities (Title) VALUES ('\u03a0\u03ac\u03c4\u03c1\u03b1')";
                    q.ExecuteNonQuery();
                }
                q.CommandText = "SELECT MAX(Id) FROM Cities";
                if (!object.Equals(q.ExecuteScalar(), rows)) throw new Exception("Upgraded identity.");
            }
        }
    }

    static bool Nordic(int locale)
    {
        return locale == 1030 || locale == 1035 || locale == 1044 || locale == 1053 || locale == 2068 || locale == 2077;
    }

    public static void CheckLocalized(string cs) { CheckLocalized(cs, 1033); }

    public static void CheckLocalized(string cs, int locale)
    {
        bool separateA = Nordic(locale);
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = new SqlCeCommand("Labels", c) { CommandType = CommandType.TableDirect, IndexName = "IXLabel" })
            {
                q.SetRange(DbRangeOptions.Default, new object[] { "A" }, new object[] { "D" });
                using (var r = q.ExecuteReader())
                {
                    if (!r.Read() || r.GetString(0) != "Apfel" ||
                        !separateA && (!r.Read() || r.GetString(0) != "\u00c4pfel") ||
                        !r.Seek(DbSeekOptions.FirstEqual, "Bravo") || !r.Read() || r.GetString(0) != "Bravo" ||
                        !r.Read() || r.GetString(0) != "Caf\u00e9" || r.Read())
                        throw new Exception("Localized index range or seek failed.");
                }
                q.SetRange(DbRangeOptions.Prefix, new object[] { "\u00c4p" }, null);
                using (var r = q.ExecuteReader())
                    if (!separateA && (!r.Read() || r.GetString(0) != "Apfel") ||
                        !r.Read() || r.GetString(0) != "\u00c4pfel" || r.Read())
                        throw new Exception("Accent prefix.");
                q.SetRange(DbRangeOptions.Default, null, null);
                using (var r = q.ExecuteReader())
                {
                    if (separateA || locale == 1039)
                    {
                        foreach (string key in new[] { "nA\u030a", "nA\u0308", "nO\u0308", "n\u00c6", "n\u00d8", "nAA",
                            "nA\u0301\u00d0E\u0301I\u0301O\u0301U\u0301Y\u0301\u00de", "nO\u030bU\u030b" })
                            if (!r.Seek(DbSeekOptions.FirstEqual, key) || !r.Read()) throw new Exception("Nordic seek " + key);
                    }
                    foreach (string key in new[] { "\u0391\u0398\u0389\u039d\u0391", "\u039a\u038c\u03a3\u039c\u039f\u03a3", "\u0390\u03b0\u0387", "\u03ca\u03cb", "\u03ac\u03ad\u03ae\u03af\u03cc\u03cd\u03ce",
                        "\u0418\u0306\u041e\u0414", "\u0418\u042e\u041d\u042c", "\u0415\u0308\u0416\u0418\u041a", "\u0406\u0308\u0416\u0410\u041a",
                        "RO\u0302LE", "ROL\u00c9", "R\u00d4L\u00c9", "ROE\u00c9",
                        "A\u0308pfel", "CAF\u00c9", "STRASSE", "\u00fcbergr\u00f6sse", "\u0142\u00f3d\u017a" })
                        if (!r.Seek(DbSeekOptions.FirstEqual, key) || !r.Read()) throw new Exception("Seek " + key);
                }
            }
            using (var q = c.CreateCommand())
            {
                for (int i = 0x400; i <= 0x42f; i++)
                {
                    char lower = (char)(i + (i < 0x410 ? 0x50 : 0x20));
                    q.CommandText = "SELECT [\u0418\u043c\u044f] FROM [\u0422\u0435\u0441\u0442] WHERE [\u0418\u043c\u044f]='z" + lower + "z'";
                    if (!object.Equals(q.ExecuteScalar(), "Z" + (char)i + "Z"))
                        throw new Exception("Cyrillic key mismatch for " + i);
                }
                q.CommandText = "INSERT INTO [Ger\u00e4te_\u0141] ([Schl\u00fcssel]) VALUES (42)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO [St\u00e4dte] VALUES (42)";
                q.ExecuteNonQuery();
                q.CommandText = "SELECT [Gr\u00f6\u00dfe] FROM [Ger\u00e4te_\u0141] WHERE [Schl\u00fcssel]=42";
                if (!object.Equals(q.ExecuteScalar(), 7)) throw new Exception("Localized default.");
                q.CommandText = "DELETE FROM [Ger\u00e4te_\u0141] WHERE [Schl\u00fcssel]=42";
                q.ExecuteNonQuery();
                q.CommandText = "SELECT COUNT(*) FROM [St\u00e4dte]";
                if (!object.Equals(q.ExecuteScalar(), 0)) throw new Exception("Localized cascade.");
                q.CommandText = "SELECT Title FROM Labels WHERE Title='STRASSE'";
                if (!object.Equals(q.ExecuteScalar(), "Stra\u00dfe")) throw new Exception("Expanded sharp S.");
                q.CommandText = "SELECT Title FROM Labels ORDER BY Title";
                using (var r = q.ExecuteReader())
                    if (!r.Read() || r.GetString(0) != "Apfel" || !r.Read() || r.GetString(0) != (separateA ? "Bravo" : "\u00c4pfel"))
                        throw new Exception("Accent ordering.");
                q.CommandText = "INSERT INTO Labels VALUES('STRASSE')";
                try { q.ExecuteNonQuery(); throw new Exception("Accepted a duplicate expanded key."); }
                catch (SqlCeException e) { if (e.NativeError != 25016) throw; }
                q.CommandText = "UPDATE Labels SET Title='M\u00fcnchen' WHERE Title='Zebra'";
                if (q.ExecuteNonQuery() != 1) throw new Exception("Localized update.");
                q.CommandText = "UPDATE Labels SET Title='Zebra' WHERE Title='M\u00dcNCHEN'";
                if (q.ExecuteNonQuery() != 1) throw new Exception("Localized lookup.");
            }
        }
    }

    public static void Check(string cs)
    {
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Typed index verification.");
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = new SqlCeCommand("SELECT Id FROM Samples ORDER BY G", c))
            using (var r = q.ExecuteReader())
                if (!r.Read() || r.GetInt32(0) != 1 || !r.Read() || r.GetInt32(0) != 0)
                    throw new Exception("SQL GUID order.");
            for (int j = 0; j < Names.Length; j++)
            using (var q = new SqlCeCommand("Samples", c) { CommandType = CommandType.TableDirect, IndexName = "IX" + Names[j] })
            using (var r = q.ExecuteReader())
            {
                for (int i = 0; i < Values.Length; i++)
                    if (!r.Seek(DbSeekOptions.FirstEqual, Values[i][j]) || !r.Read() || r.GetInt32(0) != i)
                        throw new Exception("Seek failed for " + Names[j] + " at " + i);
            }
        }
    }
}
