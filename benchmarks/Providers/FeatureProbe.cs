using System;
using System.Data.Common;
using System.IO;
using System.Threading;

// Also compiled by the .NET Framework compiler for the reference provider.
public static partial class Program
{
    static void Execute(DbConnection db, string sql, DbTransaction tx = null)
    {
        using (var q = Query(db, sql, tx)) q.ExecuteNonQuery();
    }

    static object Scalar(DbConnection db, string sql, DbTransaction tx = null)
    {
        using (var q = Query(db, sql, tx)) return q.ExecuteScalar();
    }

    static void Feature(string name, Action test)
    {
        string outcome = "Passed";
        try { test(); }
        catch (DbException e) { outcome = e.GetType().Name; }
        catch (NotSupportedException) { outcome = "NotSupported"; }
        Console.WriteLine("{0},{1},{2}", provider, name, outcome);
    }

    static void CheckProbe(DbConnection db, string feature, string table)
    {
        Feature(feature, delegate {
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "CREATE TABLE " + table + " (V int, CONSTRAINT CK_Nonnegative CHECK (V >= 0))", tx);
                Execute(db, "INSERT INTO " + table + " VALUES (NULL)", tx);
                Execute(db, "INSERT INTO " + table + " VALUES (1)", tx);
                bool rejected = false;
                try { Execute(db, "UPDATE " + table + " SET V=-1 WHERE V=1", tx); }
                catch (DbException) { rejected = true; }
                catch (System.Data.ConstraintException) { rejected = true; }
                Check(rejected && Convert.ToInt32(Scalar(db, "SELECT SUM(V) FROM " + table, tx)) == 1);
                tx.Rollback();
            }
        });
    }

    static void ChangeProbe(DbConnection db, string name, string sql, int id, int? expected, params int[] output)
    {
        Feature(name, delegate {
            using (var tx = db.BeginTransaction())
            {
                using (var command = Query(db, sql, tx))
                {
                    if (output.Length == 0) Check(command.ExecuteNonQuery() == 1);
                    else using (var rows = command.ExecuteReader())
                    {
                        Check(rows.Read() && rows.FieldCount == output.Length);
                        for (int i = 0; i < output.Length; i++) Check(Convert.ToInt32(rows[i]) == output[i]);
                        Check(!rows.Read());
                    }
                }
                object result = Scalar(db, "SELECT Points FROM Scores WHERE Id=" + id, tx);
                Check(expected.HasValue ? Convert.ToInt32(result) == expected.Value : result == null);
                tx.Rollback();
            }
        });
    }

    static void TriggerProbe(DbConnection db, string name, string verb, string body, int expected)
    {
        Feature(name, delegate {
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "CREATE TABLE AuditLog (V int)", tx);
                Execute(db, "CREATE TRIGGER LogChange AFTER " + verb + " ON Entries BEGIN " + body + "; END", tx);
                Execute(db, verb == "UPDATE" ? "UPDATE Entries SET V=9 WHERE Id=1" : "DELETE FROM Entries WHERE Id=1", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(V) FROM AuditLog", tx)) == expected);
                tx.Rollback();
            }
        });
    }

    static void ProbeQueries(DbConnection db)
    {
        Execute(db, "CREATE TABLE Scores (Id int NOT NULL PRIMARY KEY, Team int NOT NULL, Points int NOT NULL)");
        Execute(db, "INSERT INTO Scores VALUES (1,1,10)");
        Execute(db, "INSERT INTO Scores VALUES (2,1,10)");
        Execute(db, "INSERT INTO Scores VALUES (3,1,20)");
        Execute(db, "INSERT INTO Scores VALUES (4,2,7)");
        const string ordered = " OVER (PARTITION BY Team ORDER BY Id)";
        const string peers = " OVER (PARTITION BY Team ORDER BY Points)";
        Series(db, "Window", "ROW_NUMBER()" + ordered, 1, 2, 3, 1);
        Series(db, "Rank", "RANK()" + peers, 1, 1, 3, 1);
        Series(db, "DenseRank", "DENSE_RANK()" + peers, 1, 1, 2, 1);
        Series(db, "Ntile", "NTILE(2)" + ordered, 1, 1, 2, 1);
        Series(db, "Lag", "LAG(Points,1,0)" + ordered, 0, 10, 10, 0);
        Series(db, "Lead", "LEAD(Points,1,0)" + ordered, 10, 20, 0, 0);
        Series(db, "FirstValue", "FIRST_VALUE(Points)" + ordered, 10, 10, 10, 7);
        Series(db, "LastValue", "LAST_VALUE(Points) OVER (PARTITION BY Team ORDER BY Id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING)", 20, 20, 20, 7);
        Series(db, "PartitionCount", "COUNT(*) OVER (PARTITION BY Team)", 3, 3, 3, 1);
        Series(db, "RunningSum", "SUM(Points) OVER (PARTITION BY Team ORDER BY Id ROWS UNBOUNDED PRECEDING)", 10, 20, 40, 7);
        Series(db, "PeerSum", "SUM(Points)" + peers, 20, 20, 40, 7);
        Series(db, "MovingSum", "SUM(Points) OVER (PARTITION BY Team ORDER BY Id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW)", 10, 20, 30, 7);
        Series(db, "Following", "SUM(Points) OVER (PARTITION BY Team ORDER BY Id ROWS BETWEEN CURRENT ROW AND 1 FOLLOWING)", 20, 30, 20, 7);
        Series(db, "PercentRank", "PERCENT_RANK()" + peers, 0, 0, 1, 0);
        Feature("CumeDist", delegate {
            double value = Convert.ToDouble(Scalar(db, "SELECT CUME_DIST()" + peers + " FROM Scores ORDER BY Id"));
            Check(Math.Abs(value - 2.0 / 3) < 1e-12);
        });
        Feature("NthValue", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT NTH_VALUE(Id,2) OVER (ORDER BY Id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM Scores ORDER BY Id")) == 2);
        });
        Feature("NamedWindow", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT SUM(Points) OVER w FROM Scores WINDOW w AS (PARTITION BY Team) ORDER BY Id")) == 40);
        });
        Feature("Recursive", delegate {
            Check(Convert.ToInt32(Scalar(db, "WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM seq WHERE x<3) SELECT SUM(x) FROM seq")) == 6);
        });
        Feature("RightJoin", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Entries a RIGHT JOIN Scores b ON a.Id=b.Id WHERE a.Id IS NULL")) == 3);
        });
        Feature("FullJoin", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Entries a FULL OUTER JOIN Scores b ON a.Id=b.Id+10")) == 5);
        });
        Feature("OuterApply", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Scores s OUTER APPLY (SELECT e.V FROM Entries e WHERE e.Id=s.Id) x WHERE x.V IS NULL")) == 3);
        });
        Feature("Exists", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Scores s WHERE EXISTS (SELECT 1 FROM Entries e WHERE e.Id=s.Id)")) == 1);
        });
        Feature("ScalarSubquery", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT (SELECT MAX(Points) FROM Scores) FROM Entries")) == 20);
        });
        Feature("UnionAll", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM (SELECT Id FROM Entries UNION ALL SELECT Id FROM Scores) u")) == 5);
        });
        Feature("Intersect", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT Id FROM Entries INTERSECT SELECT Id FROM Scores")) == 1);
        });
        Feature("Except", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM (SELECT Id FROM Scores EXCEPT SELECT Id FROM Entries) u")) == 3);
        });
        Feature("Top", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT TOP (1) Points FROM Scores ORDER BY Points DESC")) == 20); });
        Feature("TopWithTies", delegate {
            using (var command = Query(db, "SELECT TOP (1) WITH TIES Points FROM Scores WHERE Team=1 ORDER BY Points", null))
            using (var rows = command.ExecuteReader())
            {
                Check(rows.Read() && Convert.ToInt32(rows[0]) == 10);
                Check(rows.Read() && Convert.ToInt32(rows[0]) == 10);
                Check(!rows.Read());
            }
        });
        Feature("CrossJoinValues", delegate {
            Check(Convert.ToInt32(Scalar(db, "SELECT SUM(s.Points*v.Factor) FROM Scores s CROSS JOIN (VALUES (1),(2)) AS v(Factor)")) == 141);
        });
        Feature("SelectInto", delegate {
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "SELECT Id, Points AS Amount INTO ScoreCopy FROM Scores WHERE Team=1", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(Amount) FROM ScoreCopy", tx)) == 40);
                tx.Rollback();
            }
        });
        ChangeProbe(db, "Merge", "MERGE INTO Scores AS t USING (SELECT 1 AS Id, 25 AS Points) AS s ON t.Id=s.Id " +
            "WHEN MATCHED THEN UPDATE SET Points=s.Points WHEN NOT MATCHED THEN INSERT (Id,Team,Points) VALUES(s.Id,1,s.Points)", 1, 25);
        Feature("Limit", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT Points FROM Scores ORDER BY Points DESC LIMIT 1")) == 20); });
        Feature("OffsetFetch", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT Id FROM Scores ORDER BY Id OFFSET 1 ROWS FETCH NEXT 1 ROWS ONLY")) == 2); });
        Feature("Coalesce", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT COALESCE(NULL, NULL, 7)")) == 7); });
        Feature("Space", delegate { Check((string)Scalar(db, "SELECT SPACE(3)") == "   "); });
        Feature("Stuff", delegate { Check((string)Scalar(db, "SELECT STUFF('abc',2,1,'X')") == "aXc"); });
        Feature("CharIndex", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT CHARINDEX('b','abc')")) == 2); });
        Feature("DateAdd", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT DATEDIFF(day,'2026-01-01',DATEADD(day,2,'2026-01-01'))")) == 2); });
        Feature("BigInt", delegate { Check(Scalar(db, "SELECT CAST(4000000000 AS bigint)") is long &&
            Convert.ToInt64(Scalar(db, "SELECT CAST(4000000000 AS bigint)")) == 4000000000L); });
        Feature("DateDiffBig", delegate {
            Check(Object.Equals(Scalar(db, "SELECT DATEDIFF_BIG(ms,'1900-01-01','2020-01-01')"), 3786825600000L));
        });
        Feature("CountBig", delegate { Check(Object.Equals(Scalar(db, "SELECT COUNT_BIG(*) FROM Scores"), 4L)); });
        Feature("NullIf", delegate { Check(Scalar(db, "SELECT NULLIF(Points,10) FROM Scores WHERE Id=1") is DBNull); });
        Feature("Concat", delegate { Check((string)Scalar(db, "SELECT CONCAT('a',NULL,'b')") == "ab"); });
        Feature("Trim", delegate { Check((string)Scalar(db, "SELECT TRIM(' test ')") == "test"); });
        Feature("GetUtcDate", delegate { Check(Scalar(db, "SELECT GETUTCDATE()") is DateTime); });
        Feature("Iif", delegate { Check((string)Scalar(db, "SELECT IIF(Points=10,'yes','no') FROM Scores WHERE Id=1") == "yes"); });
        Feature("StringAgg", delegate { Check((string)Scalar(db, "SELECT STRING_AGG(Points, ',') FROM Scores WHERE Points=10") == "10,10"); });
        Feature("StringAggOrdered", delegate { Check((string)Scalar(db, "SELECT STRING_AGG(Points, ',') WITHIN GROUP (ORDER BY Id DESC) FROM Scores") == "7,20,10,10"); });
        Feature("CountDistinct", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(DISTINCT Points) FROM Scores")) == 3); });
        Feature("SumDistinct", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT SUM(DISTINCT Points) FROM Scores")) == 37); });
        Feature("AvgDistinct", delegate { Check(Convert.ToDouble(Scalar(db, "SELECT AVG(DISTINCT Points) FROM Scores WHERE Team=1")) == 15); });
        Feature("TryCast", delegate { Check(Scalar(db, "SELECT TRY_CAST('bad' AS int)") is DBNull); });
        Feature("TryConvert", delegate { Check(Scalar(db, "SELECT TRY_CONVERT(int,'bad')") is DBNull); });
        Feature("GroupConcat", delegate { Check((string)Scalar(db, "SELECT GROUP_CONCAT(Points, ',') FROM Scores WHERE Points=10") == "10,10"); });
        Feature("Json", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT json_extract('{\"v\":7}','$.v')")) == 7); });
        Feature("JsonValue", delegate { Check((string)Scalar(db, "SELECT JSON_VALUE('{\"a\":[7]}','$.a[0]')") == "7"); });
        Feature("IsJson", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT ISJSON('{\"v\":7}')")) == 1); });
        Feature("JsonQuery", delegate { Check((string)Scalar(db, "SELECT JSON_QUERY('{\"a\":[1]}','$.a')") == "[1]"); });
        Feature("JsonModify", delegate { Check((string)Scalar(db, "SELECT JSON_MODIFY('{\"v\":7}','$.v',8)") == "{\"v\":8}"); });
        Feature("DateFromParts", delegate { Check(Object.Equals(Scalar(db, "SELECT DATEFROMPARTS(2024,2,29)"), new DateTime(2024,2,29))); });
        Feature("Eomonth", delegate { Check(Object.Equals(Scalar(db, "SELECT EOMONTH('20240101',1)"), new DateTime(2024,2,29))); });
        Feature("StringSplit", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM STRING_SPLIT('a,b,c', ',')")) == 3); });
        Feature("Bitwise", delegate { Check(Convert.ToInt32(Scalar(db, "SELECT 5 & 3")) == 1); });

        ChangeProbe(db, "UpdateFrom", "UPDATE t SET Points=s.Points FROM Scores t JOIN Scores s ON s.Id=t.Id+2 WHERE t.Id=1", 1, 20);
        ChangeProbe(db, "DeleteFrom", "DELETE t FROM Scores t JOIN Scores s ON s.Id=t.Id+2 WHERE t.Id=1", 1, null);
        ChangeProbe(db, "UpdateSubquery", "UPDATE Scores SET Points=(SELECT MAX(s.Points) FROM Scores s WHERE s.Team=Scores.Team) WHERE Id=1", 1, 20);
        ChangeProbe(db, "UpdateTop", "UPDATE TOP (1) Scores SET Points=25 WHERE Id=1", 1, 25);
        ChangeProbe(db, "DeleteTop", "DELETE TOP (1) FROM Scores WHERE Id=1", 1, null);
        ChangeProbe(db, "OutputInsert", "INSERT INTO Scores OUTPUT INSERTED.Points VALUES(5,1,25)", 5, 25, 25);
        ChangeProbe(db, "OutputUpdate", "UPDATE Scores SET Points=25 OUTPUT DELETED.Points, INSERTED.Points WHERE Id=1", 1, 25, 10, 25);
        ChangeProbe(db, "OutputDelete", "DELETE FROM Scores OUTPUT DELETED.Points WHERE Id=1", 1, null, 10);
        Feature("CreateIfMissing", delegate {
            Execute(db, "CREATE TABLE IF NOT EXISTS Scores (Other int)");
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Scores")) == 4);
        });
        Feature("ExplainQueryPlan", delegate {
            using (var cmd = Query(db, "EXPLAIN QUERY PLAN SELECT Points FROM Scores WHERE Id=2"))
            using (var reader = cmd.ExecuteReader())
                Check(reader.FieldCount == 4 && reader.Read() && reader.GetString(3).Length != 0);
        });
        Feature("DropIfPresent", delegate {
            Execute(db, "DROP TABLE IF EXISTS AbsentTable");
        });
#if !NATIVE
        if (provider == "Managed") AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateCheckMetadata", true);
#endif
        CheckProbe(db, "CheckRule", "CheckedValues");
#if !NATIVE
        if (provider == "Managed") AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateCheckMetadata", false);
#endif
        CheckProbe(db, "LocalCheck", "#CheckedValues");
#if !NATIVE
        if (provider == "Managed") AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateIndexMetadata", true);
#endif
        Feature("FilteredIndex", delegate {
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "CREATE INDEX IX_Points ON Scores(Points) WHERE Team=1", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(Id) FROM Scores WHERE Points=10 AND Team=1", tx)) == 3);
                Execute(db, "UPDATE Scores SET Team=2 WHERE Id=2", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(Id) FROM Scores WHERE Points=10 AND Team=1", tx)) == 1);
                tx.Rollback();
            }
        });
        Feature("ExpressionIndex", delegate {
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "CREATE INDEX IX_Expression ON Scores(Points * 2)", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(Id) FROM Scores WHERE Points * 2=20", tx)) == 3);
                Execute(db, "UPDATE Scores SET Points=15 WHERE Id=1", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(Id) FROM Scores WHERE Points * 2=20", tx)) == 2);
                tx.Rollback();
            }
        });
#if !NATIVE
        if (provider == "Managed") AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateIndexMetadata", false);
#endif
        Feature("ComputedColumn", delegate {
#if !NATIVE
            if (provider == "Managed") AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateComputedMetadata", true);
#endif
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "CREATE TABLE OrderLines (Qty int, Price int, Total AS (Qty * Price))", tx);
                Execute(db, "INSERT INTO OrderLines (Qty, Price) VALUES (2,7)", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT Total FROM OrderLines", tx)) == 14);
                Execute(db, "UPDATE OrderLines SET Qty=3", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT Total FROM OrderLines", tx)) == 21);
                tx.Rollback();
            }
#if !NATIVE
            if (provider == "Managed") AppContext.SetSwitch("System.Data.SqlServerCe.Managed.CreateComputedMetadata", false);
#endif
        });
        Feature("LocalTemp", delegate {
            Execute(db, "CREATE TABLE #Batch (Id int PRIMARY KEY)");
            Execute(db, "INSERT INTO #Batch VALUES (1)");
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM #Batch")) == 1);
            Execute(db, "DROP TABLE #Batch");
        });
        Feature("TempCopy", delegate {
            Execute(db, "SELECT Id INTO #Copy FROM Scores WHERE Team=1");
            Check(Convert.ToInt32(Scalar(db, "SELECT SUM(s.Points) FROM Scores s JOIN #Copy b ON s.Id=b.Id")) == 40);
            Execute(db, "DROP TABLE #Copy");
        });
        Feature("RenameTable", delegate {
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "ALTER TABLE Scores RENAME TO RenamedScores", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(Points) FROM RenamedScores", tx)) == 47);
                tx.Rollback();
            }
        });
        Execute(db, "CREATE TABLE BatchRows (Id int NOT NULL PRIMARY KEY, V int NOT NULL)");
        Feature("InsertSelect", delegate {
            Execute(db, "INSERT INTO BatchRows (Id,V) SELECT Id,Points FROM Scores");
            Check(Convert.ToInt32(Scalar(db, "SELECT SUM(V) FROM BatchRows")) == 47);
        });
        Feature("MultiValues", delegate {
            Execute(db, "INSERT INTO BatchRows (Id,V) VALUES (10,3),(11,4)");
            Check(Convert.ToInt32(Scalar(db, "SELECT SUM(V) FROM BatchRows WHERE Id>=10")) == 7);
        });
        Feature("PreparedBatch", delegate {
            using (var tx = db.BeginTransaction())
            {
                using (var q = Query(db, "INSERT INTO BatchRows (Id,V) VALUES (@id,2)", tx))
                {
                    var id = Parameter(q, "@id", System.Data.DbType.Int32);
                    q.Prepare();
                    for (int i = 0; i < 128; i++) { id.Value = 100+i; q.ExecuteNonQuery(); }
                }
                tx.Commit();
            }
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM BatchRows WHERE Id>=100")) == 128);
        });
        if (Ce) Feature("ResultSetInsert", delegate {
            using (var tx = db.BeginTransaction())
            using (var q = (System.Data.SqlServerCe.SqlCeCommand)Query(db, "BatchRows", tx))
            {
                q.CommandType = System.Data.CommandType.TableDirect;
                using (var rs = q.ExecuteResultSet(System.Data.SqlServerCe.ResultSetOptions.Updatable))
                {
                    var record = rs.CreateRecord();
                    for (int i = 0; i < 128; i++)
                    {
                        record.SetInt32(0, 500+i);
                        record.SetInt32(1, i);
                        rs.Insert(record);
                    }
                }
                tx.Commit();
            }
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM BatchRows WHERE Id>=500")) == 128);
        });
    }

    static void Series(DbConnection db, string name, string expression, params int[] expected)
    {
        Feature(name, delegate {
            using (var q = Query(db, "SELECT " + expression + " FROM Scores ORDER BY Id"))
            using (var r = q.ExecuteReader())
            {
                foreach (int value in expected) Check(r.Read() && !r.IsDBNull(0) && Convert.ToInt32(r[0]) == value);
                Check(!r.Read());
            }
        });
    }

    static void ProbeTransactions(string root)
    {
        string path = Path.Combine(root, Guid.NewGuid() + (Ce ? ".sdf" : ".db"));
        using (var db = Connect(path))
        using (var peer = Connect(path))
        {
            if (Ce)
            {
                using (var engine = new System.Data.SqlServerCe.SqlCeEngine(db.ConnectionString)) engine.CreateDatabase();
                db.ConnectionString += ";Default Lock Timeout=200";
                peer.ConnectionString += ";Default Lock Timeout=200";
            }
            db.Open();
            Execute(db, "CREATE TABLE Entries (Id int NOT NULL PRIMARY KEY, V int NOT NULL)");
            Execute(db, "INSERT INTO Entries VALUES(1,7)");
            Execute(db, "INSERT INTO Entries VALUES(3,7)");
            peer.Open();
            if (Ce)
            {
                using (var typed = ((System.Data.SqlServerCe.SqlCeConnection)db).BeginTransaction())
                {
                    Console.WriteLine("{0},TypedDefault,{1},-,-,-", provider, typed.IsolationLevel);
                    typed.Rollback();
                }
            }
            foreach (string request in new[] { "Default", "Unspecified", "ReadCommitted", "RepeatableRead",
                                                "Serializable", "ReadUncommitted", "Snapshot", "Chaos" })
            {
                DbTransaction tx;
                try
                {
                    tx = request == "Default" ? db.BeginTransaction() :
                        db.BeginTransaction((System.Data.IsolationLevel)Enum.Parse(typeof(System.Data.IsolationLevel), request));
                }
                catch (Exception e)
                {
                    if (!(e is ArgumentException || e is NotSupportedException || e is DbException)) throw;
                    Console.WriteLine("{0},{1},{2},-,-,-", provider, request, e.GetType().Name);
                    continue;
                }
                using (tx)
                {
                    Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1", tx)) == 7);
                    string update = TryPeerWrite(peer, "UPDATE Entries SET V=8 WHERE Id=1");
                    string insert = TryPeerWrite(peer, "INSERT INTO Entries VALUES(2,9)");
                    string other = TryPeerWrite(peer, "UPDATE Entries SET V=9 WHERE Id=3");
                    Console.WriteLine("{0},{1},{2},{3},{4},{5}", provider, request, tx.IsolationLevel, update, insert, other);
                    tx.Rollback();
                }
                Execute(db, "UPDATE Entries SET V=7");
                Execute(db, "DELETE FROM Entries WHERE Id=2");
            }
        }
    }

    static string TryPeerWrite(DbConnection db, string sql)
    {
        using (var cmd = Query(db, sql))
        {
            if (!Ce) cmd.CommandTimeout = 1;
            try { Check(cmd.ExecuteNonQuery() == 1); return "Committed"; }
            catch (System.Data.SqlServerCe.SqlCeLockTimeoutException) { return "LockTimeout"; }
#if !NATIVE
            catch (Microsoft.Data.Sqlite.SqliteException e) { if (e.SqliteErrorCode != 5) throw; return "Busy"; }
            catch (System.Data.SQLite.SQLiteException e) { if ((int)e.ResultCode != 5) throw; return "Busy"; }
#endif
        }
    }

    static void ProbeFeatures(string root)
    {
        string path = Path.Combine(root, Guid.NewGuid() + (Ce ? ".sdf" : ".db"));
        using (var db = Connect(path))
        {
            if (Ce) using (var engine = new System.Data.SqlServerCe.SqlCeEngine(db.ConnectionString)) engine.CreateDatabase();
            db.Open();
            Feature("DataAdapter", delegate {
                var type = db.GetType();
                var adapter = type.Assembly.GetType(type.FullName.Replace("Connection", "DataAdapter"));
                if (adapter == null || !typeof(DbDataAdapter).IsAssignableFrom(adapter))
                    throw new NotSupportedException();
                using (var instance = (DbDataAdapter)Activator.CreateInstance(adapter)) Check(instance != null);
            });
            if (!Ce) Execute(db, "PRAGMA foreign_keys=ON");
            Execute(db, "CREATE TABLE Entries (Id int NOT NULL PRIMARY KEY, V int NOT NULL)");
            Execute(db, "INSERT INTO Entries (Id,V) VALUES (1,7)");
            Feature("Aggregate", delegate {
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(V) FROM Entries GROUP BY Id HAVING COUNT(*)=1")) == 7);
            });
            Feature("CaseJoin", delegate {
                Check(Convert.ToInt32(Scalar(db, "SELECT CASE WHEN b.Id IS NULL THEN 7 ELSE 0 END FROM Entries a LEFT JOIN Entries b ON a.Id=b.V")) == 7);
            });
            Feature("Apply", delegate {
                Check(Convert.ToInt32(Scalar(db, "SELECT b.V FROM Entries a CROSS APPLY (SELECT e.V FROM Entries e WHERE e.Id=a.Id) b")) == 7);
            });
            Feature("CTE", delegate {
                Check(Convert.ToInt32(Scalar(db, "WITH T AS (SELECT V FROM Entries) SELECT V FROM T")) == 7);
            });
            ProbeQueries(db);
            Feature("View", delegate {
                Execute(db, "CREATE VIEW EntryView AS SELECT V FROM Entries");
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM EntryView")) == 7);
                Execute(db, "DROP VIEW EntryView");
            });
            Feature("Trigger", delegate {
                Execute(db, "CREATE TRIGGER Echo AFTER INSERT ON Entries BEGIN UPDATE Entries SET V=9 WHERE Id=new.Id; END");
                Execute(db, "INSERT INTO Entries VALUES (2,1)");
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=2")) == 9);
                Execute(db, "DROP TRIGGER Echo");
                Execute(db, "DELETE FROM Entries WHERE Id=2");
            });
            TriggerProbe(db, "TriggerUpdate", "UPDATE", "INSERT INTO AuditLog VALUES (new.V-old.V)", 2);
            TriggerProbe(db, "TriggerDelete", "DELETE", "INSERT INTO AuditLog VALUES (old.V)", 7);
            TriggerProbe(db, "TriggerMultiple", "UPDATE", "INSERT INTO AuditLog VALUES (old.V); INSERT INTO AuditLog VALUES (new.V)", 16);
            Feature("ForeignKey", delegate {
                Execute(db, "CREATE TABLE Child (K int REFERENCES Entries(Id) ON DELETE CASCADE)");
                Execute(db, "INSERT INTO Entries VALUES (3,1)");
                Execute(db, "INSERT INTO Child VALUES (3)");
                Execute(db, "DELETE FROM Entries WHERE Id=3");
                Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Child")) == 0);
                Execute(db, "DROP TABLE Child");
            });
            Feature("Alter", delegate {
                Execute(db, "ALTER TABLE Entries ADD Extra int NULL");
                Execute(db, "ALTER TABLE Entries DROP COLUMN Extra");
            });
            Feature("Rename", delegate {
                Execute(db, "ALTER TABLE Entries RENAME COLUMN V TO Amount");
                Execute(db, "ALTER TABLE Entries RENAME COLUMN Amount TO V");
            });
            Feature("AlterType", delegate { Execute(db, "ALTER TABLE Entries ALTER COLUMN V bigint NOT NULL"); });
            Feature("Index", delegate {
                Execute(db, "CREATE INDEX IX_V ON Entries(V)");
                Execute(db, Ce ? "DROP INDEX Entries.IX_V" : "DROP INDEX IX_V");
            });
            Feature("RollbackDDL", delegate {
                using (var tx = db.BeginTransaction())
                {
                    Execute(db, "CREATE TABLE TempEntry (Id int)", tx);
                    Execute(db, "DROP TABLE Entries", tx);
                    tx.Rollback();
                }
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1")) == 7);
                Execute(db, "CREATE TABLE TempEntry (Id int)");
            });
            Feature("RollbackDML", delegate {
                using (var tx = db.BeginTransaction())
                {
                    Execute(db, "UPDATE Entries SET V=12 WHERE Id=1", tx);
                    Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1", tx)) == 12);
                    tx.Rollback();
                }
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1")) == 7);
            });
            Feature("Savepoint", delegate {
                using (var tx = db.BeginTransaction())
                {
                    Execute(db, "SAVEPOINT stage", tx);
                    Execute(db, "UPDATE Entries SET V=9 WHERE Id=1", tx);
                    Execute(db, "ROLLBACK TO stage", tx);
                    Execute(db, "RELEASE stage", tx);
                    Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1", tx)) == 7);
                    tx.Rollback();
                }
            });
            Feature("Upsert", delegate {
                Execute(db, "INSERT INTO Entries (Id,V) VALUES (1,9) ON CONFLICT(Id) DO UPDATE SET V=excluded.V");
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1")) == 9);
            });
            Feature("Returning", delegate {
                Check(Convert.ToInt32(Scalar(db, "UPDATE Entries SET V=7 WHERE Id=1 RETURNING V")) == 7);
            });
            if (!Ce)
            {
                Feature("Integrity", delegate { Check((string)Scalar(db, "PRAGMA integrity_check") == "ok"); });
                Feature("WAL", delegate { Check((string)Scalar(db, "PRAGMA journal_mode=WAL") == "wal"); });
                Feature("Backup", delegate {
                    using (var copy = Connect(path + ".copy"))
                    {
                        copy.Open();
#if !NATIVE
                        if (provider == "Microsoft.Data.Sqlite")
                            ((Microsoft.Data.Sqlite.SqliteConnection)db).BackupDatabase((Microsoft.Data.Sqlite.SqliteConnection)copy);
                        else
                            ((System.Data.SQLite.SQLiteConnection)db).BackupDatabase((System.Data.SQLite.SQLiteConnection)copy, "main", "main", -1, null, 0);
#endif
                        Check(Convert.ToInt32(Scalar(copy, "SELECT V FROM Entries WHERE Id=1")) == 7);
                    }
                });
            }
        }
        if (Ce) Feature("Integrity", delegate {
            using (var e = new System.Data.SqlServerCe.SqlCeEngine("Data Source=" + path)) Check(e.Verify());
        });
    }

    // Only the parent harness terminates this disposable writer, after the marker.
    static void CrashWriter(string path)
    {
        if (File.Exists(path)) throw new IOException("Expected a fresh database path.");
        using (var db = Connect(path))
        {
            if (Ce) using (var e = new System.Data.SqlServerCe.SqlCeEngine(db.ConnectionString)) e.CreateDatabase();
            db.Open();
            if (!Ce)
            {
                Check((string)Scalar(db, "PRAGMA journal_mode=DELETE") == "delete");
                Execute(db, "PRAGMA synchronous=FULL");
            }
            Execute(db, "CREATE TABLE Entries (Id int NOT NULL PRIMARY KEY)");
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "INSERT INTO Entries VALUES (1)", tx);
                Commit(tx);
            }
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "INSERT INTO Entries VALUES (2)", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Entries", tx)) == 2);
                File.WriteAllText(path + ".ready", "ready");
                Thread.Sleep(60000);
            }
        }
    }

    static void VerifyCrash(string path)
    {
        using (var db = Connect(path))
        {
            db.Open();
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Entries")) == 1);
            Check(Convert.ToInt32(Scalar(db, "SELECT Id FROM Entries")) == 1);
            Console.WriteLine("{0},WriterExit,Passed", provider);
        }
    }
}
