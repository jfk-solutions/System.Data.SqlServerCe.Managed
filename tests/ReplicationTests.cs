using System;
using System.Data.SqlServerCe;
using System.Threading;

// Also compiled against the CE 4 assembly and executed with both providers.
// No configured subscription is opened and no server is contacted.
public static class ReplicationTests
{
    static void Check(bool success, string detail)
    {
        if (!success) throw new Exception("Replication mismatch in " + detail);
    }

    static void Invalid(Action operation, params string[] names) { Invalid(operation, false, names); }

    static void Invalid(Action operation, bool progress, params string[] names)
    {
        try { operation(); }
        catch (SqlCeException e)
        {
            Check(e.HResult == -2147024809 && e.Errors.Count == names.Length + (progress ? 2 : 1), "validation count");
            for (int i = 0; i < names.Length; i++)
                Check(e.Errors[i].NativeError == 28644 && e.Errors[i].ErrorParameters[0] == names[i] &&
                    e.Errors[i].Source == "Microsoft SQL Server Compact", names[i]);
            Check(e.Errors[names.Length].NativeError == 28582, "validation trailer");
            if (progress) Check(e.Errors[names.Length + 1].NativeError == 28540, "progress trailer");
            return;
        }
        throw new Exception("Missing replication error.");
    }

    static void Limit(Action<string> set, Func<string> get, int limit)
    {
        string value = new string('a', limit);
        set(value);
        Check(get() == value, "limit");
        try { set(value + "x"); throw new Exception("Overlength option accepted."); }
        catch (SqlCeException e)
        {
            Check(e.NativeError == 28548 && e.HResult == -2147024809 && get() == value &&
                e.Errors[0].NumericErrorParameters[0] == limit + 1 &&
                e.Errors[0].NumericErrorParameters[1] == limit, "length error");
        }
    }

    static void Disposed(Action operation)
    {
        try { operation(); throw new Exception("Disposed instance accepted a call."); }
        catch (ObjectDisposedException e) { Check(e.ObjectName == "SqlCeReplication", "disposed"); }
    }

    static void AsyncValidation(bool progress)
    {
        using (var r = new SqlCeReplication())
        using (var done = new ManualResetEvent(false))
        {
            var state = new object();
            int callbacks = 0, events = 0;
            string failure = "";
            AsyncCallback callback = delegate(IAsyncResult result)
            {
                try
                {
                    Interlocked.Increment(ref callbacks);
                    Check(result.AsyncState == state && !result.CompletedSynchronously, "callback state");
                    Invalid(() => r.EndSynchronize(result), progress, "SubscriberConnectionString", "Publisher",
                        "PublisherDatabase", "Publication", "Subscriber");
                }
                catch (Exception e) { failure = e.ToString(); }
                finally { done.Set(); }
            };
            IAsyncResult pending = progress ? r.BeginSynchronize(callback,
                (ar, name) => Interlocked.Increment(ref events), (ar, name) => Interlocked.Increment(ref events),
                (ar, percent) => Interlocked.Increment(ref events), state) : r.BeginSynchronize(callback, state);
            Check(done.WaitOne(10000) && pending.AsyncWaitHandle.WaitOne(10000), "callback timeout");
            Check(pending.IsCompleted && callbacks == 1 && events == 0 && failure == "", "completion " + failure);
        }
    }

    public static void Run()
    {
        using (var r = new SqlCeReplication())
        {
            Check(r.SubscriberConnectionString == null && r.Publisher == null && r.ProfileName == "DEFAULT" &&
                r.DistributorSecurityMode == SecurityType.DBAuthentication &&
                r.PublisherSecurityMode == SecurityType.DBAuthentication &&
                r.ExchangeType == ExchangeType.BiDirectional && r.Validate == ValidateType.NoValidation &&
                (int)r.SnapshotTransferType == 99 && r.LoginTimeout == 15 && r.QueryTimeout == 300 &&
                r.CompressionLevel == 1 && r.ConnectionRetryTimeout == 120 && r.ReceiveTimeout == 60000 &&
                !r.ConnectionManager && r.ConnectTimeout == 0 && r.SendTimeout == 0 &&
                r.PublisherChanges == 0 && r.SubscriberChanges == 0 && r.SubscriberConflicts == 0 &&
                r.PublisherConflicts == 0, "defaults");
            try { r.PostSyncCleanup = 5; throw new Exception("Invalid cleanup accepted."); }
            catch (SqlCeException e) { Check(e.NativeError == -1 && e.HResult == -1 && e.Errors.Count == 0, "empty error"); }
            r.CancelSynchronize();
            Invalid(r.Synchronize, "SubscriberConnectionString", "Publisher", "PublisherDatabase", "Publication", "Subscriber");
            Invalid(() => r.AddSubscription(AddOption.ExistingDatabase), "SubscriberConnectionString");
            Invalid(() => r.AddSubscription(AddOption.CreateDatabase), "SubscriberConnectionString");
            r.SubscriberConnectionString = "";
            Check(r.SubscriberConnectionString == "data source=;", "empty connection");
            r.Publisher = "server";
            Invalid(r.Synchronize, "PublisherDatabase", "Publication", "Subscriber");
            Limit(v => r.Publisher = v, () => r.Publisher ?? "", 128);
            Limit(v => r.InternetUrl = v, () => r.InternetUrl ?? "", 255);
            Limit(v => r.ProfileName = v, () => r.ProfileName ?? "", 127);
            r.PostSyncCleanup = -1;
            Check(r.PostSyncCleanup == -1, "negative cleanup");
            r.PostSyncCleanup = 4;
            try { r.PostSyncCleanup = 5; throw new Exception("Invalid cleanup accepted."); }
            catch (SqlCeException e)
            {
                Check(e.NativeError == 28548 && e.Errors.Count == 1 && r.PostSyncCleanup == 4, "cleanup error");
            }
            r.Dispose();
            Disposed(() => r.Publisher = "new");
            Disposed(() => GC.KeepAlive(r.PublisherChanges));
            Disposed(r.Synchronize);
            Disposed(() => r.DropSubscription(DropOption.LeaveDatabase));
            Disposed(() => r.ReinitializeSubscription(false));
            Disposed(() => r.LoadProperties());
            Disposed(r.SaveProperties);
            Disposed(r.CancelSynchronize);
        }
        const string cs = "Max Database Size=200;Data Source=test.sdf";
        using (var r = new SqlCeReplication("url", "user", "example", "server", "db", "pub", "sub", cs))
        {
            Check(r.PublisherSecurityMode == SecurityType.NTAuthentication && r.PublisherLogin == null &&
                r.SubscriberConnectionString == "data source=test.sdf;ssce:max database size=200;" &&
                r.Publisher == "server" && r.PublisherDatabase == "db" && r.Publication == "pub" &&
                r.Subscriber == "sub" && r.InternetLogin == "user", "integrated constructor");
        }
        using (var r = new SqlCeReplication("url", "user", "example", "server", "db", "login", "sample", "pub", "sub", cs))
            Check(r.PublisherSecurityMode == SecurityType.DBAuthentication && r.PublisherLogin == "login" &&
                r.PublisherPassword == "sample" && r.InternetPassword == "example", "database constructor");
        AsyncValidation(false);
        AsyncValidation(true);
    }
}
