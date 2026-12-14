using System;
using System.Data.SqlServerCe;

public static class TrackingTests
{
    static void Check(bool success, string detail)
    {
        if (!success) throw new Exception(detail);
    }

    public static void Upgrade(string cs)
    {
        try { SqlCeChangeTracking.UpgradePublicTracking(cs); throw new Exception("Accepted a CE 3.5 file."); }
        catch (NullReferenceException) { }
        using (var engine = new SqlCeEngine(cs)) engine.Upgrade();
        string readOnly = cs + ";Mode=Read Only;Temp File Directory=" + System.IO.Path.GetTempPath();
        Check(!SqlCeChangeTracking.UpgradePublicTracking(readOnly), "Upgraded read-only metadata.");
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            {
                try { tracker.GetLastCommittedCsn(); throw new Exception("Accepted legacy tracking metadata."); }
                catch (InvalidOperationException) { }
            }
        }
        Check(SqlCeChangeTracking.UpgradePublicTracking(cs), "Upgrade public tracking.");
        Check(SqlCeChangeTracking.UpgradePublicTracking(cs), "Repeat tracking upgrade.");
        Check(SqlCeChangeTracking.UpgradePublicTracking(readOnly), "Read-only no-op upgrade.");
    }

    public static void CheckUpgrade(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) Check(engine.Verify(VerifyOption.Enhanced), "Upgraded file verification.");
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            using (var q = c.CreateCommand())
            {
                long before = tracker.GetLastCommittedCsn();
                Check(before >= 13, "Commit sequence reset.");
                foreach (string name in new[] { "T1", "T2" })
                {
                    TrackingOptions options;
                    Check(tracker.GetTrackingOptions(name, out options) && options == TrackingOptions.All,
                        "Missing upgraded options for " + name);
                    q.CommandText = "SELECT __sysRK,__sysDeleteTxBsn,__sysInsertTxCsn FROM __sysOCSDeletedRows " +
                        "WHERE __sysTName='" + name + "'";
                    using (var r = q.ExecuteReader())
                    {
                        Check(r.Read() && r.GetInt64(1) > r.GetInt64(2) && r.GetInt64(2) > 0, "Lost delete metadata.");
                        object key = tracker.UnpackTombstoneKey(name, (byte[])r[0])[0];
                        Check(name == "T1" ? object.Equals(key, 2) : key is Guid && (Guid)key != Guid.Empty,
                            "Incorrect upgraded key.");
                        Check(!r.Read(), "Unexpected tombstone.");
                    }
                    q.CommandText = "SELECT V,__sysInsertTxBsn FROM " + name + " WHERE Id=1";
                    using (var r = q.ExecuteReader())
                        Check(r.Read() && r.GetString(0) == "one" && r.GetInt64(1) > 0, "Lost existing tracking data.");
                    using (var tx = c.BeginTransaction())
                    {
                        q.Transaction = tx;
                        tx.TrackingContext = Context;
                        q.CommandText = "UPDATE " + name + " SET V='updated' WHERE Id=1";
                        Check(q.ExecuteNonQuery() == 1, "Update after upgrade.");
                        tx.Commit(CommitMode.Immediate);
                    }
                    q.Transaction = null;
                    q.CommandText = "SELECT __sysTrackingContext FROM " + name + " WHERE Id=1";
                    Check(object.Equals(q.ExecuteScalar(), Context), "Tracking context after upgrade.");
                }
                Check(tracker.GetLastCommittedCsn() > before, "Upgrade stopped change tracking.");
            }
        }
    }

    public static void CheckPlain(string cs)
    {
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            using (var tx = c.BeginTransaction())
            {
                Check(tx.TrackingContext == Guid.Empty && tx.CurrentTransactionBsn == 0, "Plain transaction state.");
                var id = Guid.NewGuid();
                tx.TrackingContext = id;
                Check(tx.TrackingContext == id && tracker.GetLastCommittedCsn() == 0, "Plain context.");
                tx.Rollback();
                try { tx.TrackingContext = Guid.Empty; throw new Exception("Completed context accepted."); }
                catch (InvalidOperationException) { }
            }
        }
    }

    public static void CheckTracked(string cs)
    {
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            {
                TrackingOptions options;
                Check(tracker.GetTrackingOptions("records", out options) && options == TrackingOptions.All,
                    "Tracking options.");
                Check(tracker.GetTrackingOptions("KeysOnly", out options) && options == TrackingOptions.Delete,
                    "Delete tracking.");
                Check(!tracker.GetTrackingOptions("Plain", out options) && options == TrackingOptions.None,
                    "Untracked table.");
                long csn = tracker.GetLastCommittedCsn();
                Check(csn > 0, "Missing commit sequence.");
                using (var q = c.CreateCommand())
                {
                    q.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE='SYSTEM TABLE'";
                    Check(object.Equals(q.ExecuteScalar(), 3), "System table metadata.");
                    q.CommandText = "SELECT __sysChangeTxBsn FROM Records WHERE Id=1";
                    Check(object.Equals(q.ExecuteScalar(), csn), "Persisted sequence number.");
                }
                using (var tx = c.BeginTransaction())
                using (var local = new SqlCeChangeTracking(tx))
                {
                    Check(tx.CurrentTransactionBsn > csn && local.GetLastCommittedCsn() == csn, "Transaction BSN.");
                    tx.Rollback();
                }
                Check(tracker.GetLastCommittedCsn() == csn, "Rollback advanced sequence.");
                var key = tracker.PackTombstoneKey("KeysOnly", new object[] { "Ab", -3L });
                Check(BitConverter.ToString(key) == "02-00-00-00-04-00-00-00-41-00-62-00-08-00-00-00-FD-FF-FF-FF-FF-FF-FF-FF",
                    "Composite key encoding.");
                var values = tracker.UnpackTombstoneKey("KeysOnly", key);
                Check((string)values[0] == "Ab" && (long)values[1] == -3L, "Composite key decoding.");
            }
        }
    }

    public static void Create(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            using (var q = c.CreateCommand())
            {
                foreach (var sql in new[] { "CREATE TABLE Records (Id int PRIMARY KEY, Payload int)",
                        "CREATE TABLE ByGuid (Id int, K uniqueidentifier ROWGUIDCOL NOT NULL)",
                        "INSERT INTO ByGuid(Id) VALUES(0)",
                        "CREATE TABLE Plain (Id int)", "CREATE TABLE KeysOnly (A bigint,B nvarchar(10),PRIMARY KEY(B,A))" })
                {
                    q.CommandText = sql;
                    q.ExecuteNonQuery();
                }
                tracker.EnableTracking("Records", TrackingKeyType.PrimaryKey, TrackingOptions.All);
                tracker.EnableTracking("ByGuid", TrackingKeyType.Guid, TrackingOptions.All);
                tracker.EnableTracking("KeysOnly", TrackingKeyType.PrimaryKey, TrackingOptions.Delete);
                using (var tx = c.BeginTransaction())
                {
                    q.Transaction = tx;
                    q.CommandText = "INSERT INTO ByGuid(Id,K) VALUES(1,@key)";
                    q.Parameters.AddWithValue("@key", Context);
                    q.ExecuteNonQuery();
                    q.Parameters.Clear();
                    q.CommandText = "INSERT INTO Records (Id,Payload) VALUES(1,10)";
                    q.ExecuteNonQuery();
                    tx.Commit(CommitMode.Immediate);
                }
            }
        }
    }

    static readonly Guid Context = new Guid("00112233-4455-6677-8899-aabbccddeeff");

    public static void Write(string cs)
    {
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = c.CreateCommand())
            using (var tracker = new SqlCeChangeTracking(c))
            {
                CommitOverlap(c, cs, "INSERT INTO ByGuid(Id) VALUES(5)", "INSERT INTO ByGuid(Id) VALUES(6)");
                long before = tracker.GetLastCommittedCsn();
                foreach (bool commit in new[] { false, true })
                using (var tx = c.BeginTransaction())
                {
                    tx.TrackingContext = Context;
                    q.Transaction = tx;
                    q.CommandText = "INSERT INTO Records(Id,Payload) VALUES(2,20)";
                    q.ExecuteNonQuery();
                    q.CommandText = "SELECT K FROM ByGuid WHERE Id=0";
                    object generated = q.ExecuteScalar() ?? DBNull.Value;
                    Check(generated is Guid && (Guid)generated != Guid.Empty, "Missing generated row GUID.");
                    q.CommandText = "DELETE FROM byguid WHERE Id=1";
                    Check(q.ExecuteNonQuery() == 1, "GUID delete.");
                    q.CommandText = "DELETE FROM Records WHERE Id=1";
                    Check(q.ExecuteNonQuery() == 1, "Tracked delete.");
                    if (commit) tx.Commit(CommitMode.Immediate);
                    else
                    {
                        tx.Rollback();
                        Check(tracker.GetLastCommittedCsn() == before, "Rolled back tombstone.");
                    }
                }
                using (var tx = c.BeginTransaction())
                {
                    tx.TrackingContext = Context;
                    q.Transaction = tx;
                    q.CommandText = "SELECT Id,Payload FROM Records";
                    using (var cursor = q.ExecuteResultSet(ResultSetOptions.Updatable))
                    {
                        Check(cursor.Read(), "Missing tracked cursor row.");
                        cursor.SetInt32(1, 21);
                        cursor.Update();
                    }
                    tx.Commit(CommitMode.Immediate);
                }
            }
        }
    }

    public static void Compact(string cs)
    {
        long before;
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c)) before = tracker.GetLastCommittedCsn();
        }
        using (var engine = new SqlCeEngine(cs)) engine.Compact(null);
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            using (var q = c.CreateCommand())
            {
                Check(before > 0 && tracker.GetLastCommittedCsn() == before, "Compact changed the commit sequence.");
                TrackingOptions options;
                Check(tracker.GetTrackingOptions("ByGuid", out options) && options == TrackingOptions.All,
                    "Compact lost GUID tracking.");
                q.CommandText = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE='SYSTEM TABLE'";
                Check(object.Equals(q.ExecuteScalar(), 3), "Compact changed system table metadata.");
                q.CommandText = "DELETE FROM __sysTxCommitSequence";
                try { q.ExecuteNonQuery(); throw new Exception("Compact made tracking metadata writable."); }
                catch (SqlCeException e) { Check(e.NativeError == 25544, "System delete error."); }
            }
        }
    }

    static long CommitOverlap(SqlCeConnection c, string cs, string earlySql, string lateSql)
    {
        using (var second = new SqlCeConnection(cs))
        {
            second.Open();
            using (var first = c.BeginTransaction())
            {
                long firstBsn = first.CurrentTransactionBsn;
                using (var later = second.BeginTransaction())
                using (var insert = new SqlCeCommand(lateSql, second, later))
                {
                    Check(later.CurrentTransactionBsn > firstBsn, "Duplicate BSN.");
                    insert.ExecuteNonQuery();
                    later.Commit(CommitMode.Immediate);
                }
                using (var insert = new SqlCeCommand(earlySql, c, first)) insert.ExecuteNonQuery();
                first.Commit(CommitMode.Immediate);
                return firstBsn;
            }
        }
    }

    static void Ddl(SqlCeCommand command, string sql, int expectedError = 0)
    {
        command.CommandText = sql;
        try { command.ExecuteNonQuery(); }
        catch (SqlCeException error)
        {
            if (expectedError != 0 && error.NativeError == expectedError && error.HResult == -2147467259) return;
            throw;
        }
        Check(expectedError == 0, "Accepted " + sql);
    }

    static void TrackedWrite(SqlCeConnection c, string sql)
    {
        using (var tx = c.BeginTransaction())
        using (var change = new SqlCeCommand(sql, c, tx))
        {
            Check(change.ExecuteNonQuery() == 1, sql);
            tx.Commit(CommitMode.Immediate);
        }
    }

    static void CheckAutocommit(SqlCeCommand q, bool active)
    {
        Ddl(q, "INSERT INTO ById(Id) VALUES(20)");
        Ddl(q, "UPDATE ById SET Payload=10 WHERE Id=20");
        q.CommandText = "SELECT __sysInsertTxBsn, __sysChangeTxBsn FROM ById WHERE Id=20";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read(), "Missing autocommit row.");
            if (active) Check(r.GetInt64(0) > 0 && r.GetInt64(1) > r.GetInt64(0), "Untracked autocommit.");
            else Check(r.IsDBNull(0) && r.IsDBNull(1), "Unexpected autocommit stamps.");
        }
        Ddl(q, "DELETE FROM ById WHERE Id=20");
        q.CommandText = "SELECT COUNT(*) FROM __sysOCSDeletedRows WHERE __sysTName='ById'";
        Check(object.Equals(q.ExecuteScalar(), active ? 2 : 0), "Autocommit delete tracking.");
    }

    static void ChangeKeys(SqlCeConnection c, SqlCeChangeTracking tracker, SqlCeCommand q)
    {
        foreach (var table in new[] { "ById", "ByTag" })
        {
            bool byId = table == "ById";
            string alter = "ALTER TABLE " + table + " ";
            Ddl(q, "CREATE TABLE " + table + " (Id int NOT NULL, Tag uniqueidentifier ROWGUIDCOL NOT NULL, " +
                "Payload int, CONSTRAINT PK_Id PRIMARY KEY(Id), CONSTRAINT DF_Value DEFAULT 7 FOR Payload)");
            tracker.EnableTracking(table, byId ? TrackingKeyType.PrimaryKey : TrackingKeyType.Guid, TrackingOptions.All);
            TrackedWrite(c, "INSERT INTO " + table + "(Id) VALUES(1)");
            if (byId)
            {
                Ddl(q, alter + "DROP CONSTRAINT PK_Id", 28605);
                Ddl(q, alter + "ADD CONSTRAINT PK_New PRIMARY KEY(Id)", 28605);
                Ddl(q, alter + "ADD OtherId int PRIMARY KEY", 28605);
            }
            else
            {
                Ddl(q, alter + "DROP CONSTRAINT PK_Id");
                Ddl(q, alter + "ADD CONSTRAINT PK_New PRIMARY KEY(Id)");
            }
            Ddl(q, alter + "DROP COLUMN Payload", 28605);
            Ddl(q, alter + "ALTER COLUMN Tag int", 25584);
            using (var tx = c.BeginTransaction())
            using (var change = new SqlCeCommand("", c, tx))
            {
                Ddl(change, alter + "DROP CONSTRAINT DF_Value");
                Ddl(change, alter + "ADD CONSTRAINT DF_New DEFAULT 8 FOR Payload");
                tx.Rollback();
            }
            Ddl(q, alter + "DROP CONSTRAINT DF_Value");
            Ddl(q, alter + "ALTER COLUMN Payload bigint");
            Ddl(q, alter + "ADD CONSTRAINT DF_New DEFAULT 9 FOR Payload");
            TrackedWrite(c, "INSERT INTO " + table + "(Id) VALUES(2)");
        }
    }

    static void CheckKeys(SqlCeConnection c, SqlCeCommand q)
    {
        using (var tracker = new SqlCeChangeTracking(c))
        foreach (var table in new[] { "ById", "ByTag" })
        {
            TrackingOptions options;
            Check(tracker.GetTrackingOptions(table, out options) && options == TrackingOptions.All, "Tracking lost.");
            Guid tag;
            q.CommandText = "SELECT Payload, Tag, __sysInsertTxBsn FROM " + table + " ORDER BY Id";
            using (var r = q.ExecuteReader())
            {
                Check(r.Read() && r.GetInt64(0) == 7 && !r.IsDBNull(1) && r.GetInt64(2) > 0, "Existing values after DDL.");
                Check(r.Read() && r.GetInt64(0) == 9 && !r.IsDBNull(1) && r.GetInt64(2) > 0, "New default after DDL.");
                tag = r.GetGuid(1);
                Check(!r.Read(), "Extra tracked rows.");
            }
            Ddl(q, "ALTER TABLE " + table + " DROP CONSTRAINT DF_New");
            TrackedWrite(c, "DELETE FROM " + table + " WHERE Id=2");
            q.CommandText = "SELECT COUNT(*) FROM " + table;
            Check(object.Equals(q.ExecuteScalar(), 1), "Delete after tracked DDL.");
            q.CommandText = "SELECT __sysRK FROM __sysOCSDeletedRows WHERE __sysTName='" + table + "'";
            var bytes = q.ExecuteScalar() as byte[];
            if (bytes == null) throw new Exception("Missing tombstone after DDL.");
            object key = tracker.UnpackTombstoneKey(table, bytes)[0];
            Check(table == "ById" ? object.Equals(key, 2) : object.Equals(key, tag), "Wrong key after DDL.");
        }
    }

    public static void ChangeSchema(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            using (var q = c.CreateCommand())
            {
                ChangeKeys(c, tracker, q);
                CheckAutocommit(q, false);
                q.CommandText = "CREATE TABLE History (Id int PRIMARY KEY, Title nvarchar(20))";
                q.ExecuteNonQuery();
                tracker.EnableTracking("History", TrackingKeyType.PrimaryKey, TrackingOptions.All);
                foreach (string sql in new[] {
                    "ALTER TABLE History ADD Priority int",
                    "ALTER TABLE History ADD Label nvarchar(20)",
                    "ALTER TABLE History ADD Ready bit",
                    "INSERT INTO History(Id,Title,Priority,Label,Ready) VALUES(1,'first',123,'kept',1)",
                    "CREATE INDEX IX_Priority ON History(Priority)" })
                {
                    q.CommandText = sql;
                    q.ExecuteNonQuery();
                }
                tracker.DisableTracking("History");
                q.CommandText = "ALTER TABLE History ADD Extra bigint";
                q.ExecuteNonQuery();
            }
        }
    }

    public static void CheckSchema(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) Check(engine.Verify(), "Schema change verification.");
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var q = c.CreateCommand())
            {
                CheckKeys(c, q);
                CheckAutocommit(q, true);
                q.CommandText = "SELECT * FROM History WHERE Priority=123 ORDER BY Priority";
                using (var r = q.ExecuteReader())
                    Check(r.FieldCount == 6 && r.Read() && r.GetInt32(2) == 123 && r.GetString(3) == "kept" &&
                        r.GetBoolean(4) && r.IsDBNull(5), "Lost appended columns.");
                q.CommandText = "SELECT ORDINAL_POSITION FROM INFORMATION_SCHEMA.COLUMNS " +
                    "WHERE TABLE_NAME='History' AND COLUMN_NAME='Priority'";
                Check(object.Equals(q.ExecuteScalar(), 3), "Column ordinal after disable.");
                q.CommandText = "UPDATE History SET Priority=124,Extra=9 WHERE Id=1";
                Check(q.ExecuteNonQuery() == 1, "Update after disable.");
                q.CommandText = "SELECT Extra FROM History WHERE Priority=124 ORDER BY Priority";
                Check(object.Equals(q.ExecuteScalar(), 9L), "Index after disable.");
            }
        }
    }

    public static void CheckOverlap(string cs)
    {
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            {
                long firstBsn = CommitOverlap(c, cs, "INSERT INTO Records(Id,Payload) VALUES(4,40)",
                    "INSERT INTO Records(Id,Payload) VALUES(3,30)");
                long csn = tracker.GetLastCommittedCsn();
                Check(csn > firstBsn, "Out-of-order CSN.");
                using (var q = c.CreateCommand())
                {
                    q.CommandText = "SELECT __sysTxCsn FROM __sysTxCommitSequence WHERE __sysTxBsn=" + firstBsn;
                    Check(object.Equals(q.ExecuteScalar(), csn), "Missing commit mapping.");
                    q.CommandText = "DELETE FROM Records WHERE Id=4";
                    q.ExecuteNonQuery();
                    q.CommandText = "SELECT __sysInsertTxCsn FROM __sysOCSDeletedRows WHERE __sysInsertTxCsn=" + csn;
                    Check(object.Equals(q.ExecuteScalar(), csn), "Tombstone retained the uncommitted BSN.");
                    q.CommandText = "SELECT COUNT(*) FROM __sysTxCommitSequence WHERE __sysTxBsn=" + firstBsn;
                    long deleted = tracker.GetLastCommittedCsn();
                    bool rejected = false;
                    try { tracker.PurgeTransactionSequenceData(PurgeType.CsnBased, deleted + 1); }
                    catch (InvalidOperationException) { rejected = true; }
                    Check(rejected, "Sequence cleanup ignored outstanding tombstones.");
                    tracker.PurgeTombstoneTableData("Records", PurgeType.CsnBased, csn);
                    tracker.PurgeTransactionSequenceData(PurgeType.CsnBased, csn - 1);
                    Check(object.Equals(q.ExecuteScalar(), 1), "Sequence entry purged before its CSN.");
                    tracker.PurgeTransactionSequenceData(PurgeType.CsnBased, csn);
                    Check(object.Equals(q.ExecuteScalar(), 0), "Sequence entry not purged at its CSN.");
                    q.CommandText = "SELECT COUNT(*) FROM __sysOCSDeletedRows WHERE __sysInsertTxCsn=" + csn;
                    tracker.PurgeTombstoneTableData("Records", PurgeType.TimeBased, 1);
                    tracker.PurgeTombstoneTableData("KeysOnly", PurgeType.CsnBased, deleted);
                    tracker.PurgeTombstoneTableData("Records", PurgeType.CsnBased, deleted - 1);
                    Check(object.Equals(q.ExecuteScalar(), 1), "Tombstone purged too soon.");
                    using (var tx = c.BeginTransaction())
                    using (var local = new SqlCeChangeTracking(tx))
                    {
                        local.PurgeTombstoneTableData("Records", PurgeType.CsnBased, deleted);
                        tx.Rollback();
                    }
                    Check(object.Equals(q.ExecuteScalar(), 1), "Purge escaped rollback.");
                    tracker.PurgeTombstoneTableData("Records", PurgeType.CsnBased, deleted);
                    Check(object.Equals(q.ExecuteScalar(), 0), "Tombstone not purged at its CSN.");
                }
            }
        }
    }

    public static void VerifyChanges(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) Check(engine.Verify(), "Tracked database verification.");
        using (var c = new SqlCeConnection(cs))
        {
            c.Open();
            using (var tracker = new SqlCeChangeTracking(c))
            using (var q = c.CreateCommand())
            {
                long last = tracker.GetLastCommittedCsn();
                q.CommandText = "SELECT __sysInsertTxBsn FROM ByGuid WHERE Id=5";
                long mapped = (long)(q.ExecuteScalar() ?? 0L);
                q.CommandText = "SELECT __sysTxCsn FROM __sysTxCommitSequence WHERE __sysTxBsn=" + mapped;
                long committed = (long)(q.ExecuteScalar() ?? 0L);
                Check(mapped > 0 && committed > mapped && committed < last, "Commit mapping lost during rebuild.");
                long inserted;
                q.CommandText = "SELECT Id,Payload,__sysChangeTxBsn,__sysInsertTxBsn,__sysTrackingContext FROM Records";
                using (var r = q.ExecuteReader())
                {
                    Check(r.Read() && r.GetInt32(0) == 2 && r.GetInt32(1) == 21 && r.GetGuid(4) == Context &&
                        r.GetInt64(2) == last, "Updated tracking columns.");
                    inserted = r.GetInt64(3);
                    Check(inserted < last && !r.Read(), "Inserted BSN.");
                }
                q.CommandText = "SELECT __sysRK,__sysDeleteTxBsn,__sysInsertTxCsn,__sysTrackingContext " +
                    "FROM __sysOCSDeletedRows WHERE __sysTName='Records'";
                using (var r = q.ExecuteReader())
                {
                    Check(r.Read() && r.GetInt64(1) == inserted && r.GetInt64(2) < inserted &&
                        r.GetGuid(3) == Context && BitConverter.ToString((byte[])r[0]) ==
                        "01-00-00-00-04-00-00-00-01-00-00-00" && !r.Read(), "Tombstone mismatch.");
                }
                q.CommandText = "SELECT __sysRK,__sysDeleteTxBsn,__sysTrackingContext " +
                    "FROM __sysOCSDeletedRows WHERE __sysTName='ByGuid'";
                using (var r = q.ExecuteReader())
                {
                    Check(r.Read() && r.GetInt64(1) == inserted && r.GetGuid(2) == Context, "GUID tracking context.");
                    byte[] key = (byte[])r[0];
                    Check(new Guid(key) == Context && !r.Read(), "GUID tombstone mismatch.");
                    Check((Guid)tracker.UnpackTombstoneKey("ByGuid", key)[0] == Context &&
                        new Guid(tracker.PackTombstoneKey("ByGuid", new object[] { Context })) == Context,
                        "GUID key codec.");
                }
                tracker.PurgeTombstoneTableData("ByGuid", PurgeType.CsnBased, last);
                tracker.DisableTracking("ByGuid");
                CheckOverlap(cs);
                tracker.DisableTracking("Records");
                TrackingOptions options;
                Check(!tracker.GetTrackingOptions("Records", out options), "Disable tracking.");
                q.CommandText = "SELECT * FROM Records WHERE Id=2";
                using (var r = q.ExecuteReader())
                    Check(r.FieldCount == 2 && r.Read() && r.GetInt32(1) == 21, "Disable lost data.");
            }
        }
    }
}
