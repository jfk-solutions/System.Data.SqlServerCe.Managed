using System;
using System.Data.SqlServerCe;

public static class TrackingTests
{
    static void Check(bool success, string detail)
    {
        if (!success) throw new Exception(detail);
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
}
