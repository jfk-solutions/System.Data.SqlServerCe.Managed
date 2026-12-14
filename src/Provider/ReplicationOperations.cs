namespace System.Data.SqlServerCe;

public sealed partial class SqlCeReplication
{
    // Validate before opening a database or contacting a server. AddSubscription
    // checks only the subscriber string at this stage.
    void ValidateRequest(bool synchronize, bool progress = false)
    {
        Check();
        var errors = new List<SqlCeError>();
        void Required(string name, string? value)
        {
            if (string.IsNullOrEmpty(value)) errors.Add(SqlCeRemoteDataAccess.InvalidArgument(name));
        }
        Required(nameof(SubscriberConnectionString), subscriberConnectionString);
        if (synchronize)
        {
            Required(nameof(Publisher), publisher);
            Required(nameof(PublisherDatabase), publisherDatabase);
            Required(nameof(Publication), publication);
            Required(nameof(Subscriber), subscriber);
        }
        if (errors.Count == 0) return;
        errors.Add(SqlCeRemoteDataAccess.InvalidArgument());
        var final = new SqlCeError(28540, -2147467259, "", ["", "", ""]) { Source = "Microsoft SQL Server Compact" };
        if (progress) errors.Add(final);
        var failure = new SqlCeErrorCollection(errors.ToArray());
        diagnostics = synchronize ? new([final]) : failure;
        throw new SqlCeException(failure);
    }

    NotSupportedException SubscriptionUnavailable()
    {
        Check();
        return new NotSupportedException("SQL CE merge subscription storage and server synchronization are unavailable.");
    }

    public void AddSubscription(AddOption addOption)
    {
        ValidateRequest(false);
        throw SubscriptionUnavailable();
    }

    public void DropSubscription(DropOption dropOption) => throw SubscriptionUnavailable();
    public void ReinitializeSubscription(bool uploadBeforeReinitialize) => throw SubscriptionUnavailable();
    public bool LoadProperties() => throw SubscriptionUnavailable();
    public void SaveProperties() => throw SubscriptionUnavailable();

    public void Synchronize() => Synchronize(false);

    void Synchronize(bool progress)
    {
        ValidateRequest(true, progress);
        throw SubscriptionUnavailable();
    }

    // CE calls the completion delegate before signalling the wait handle.
    // EndSynchronize must also work from inside that delegate.
    sealed class Operation(object? state) : IAsyncResult
    {
        readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Outcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public object? AsyncState => state;
        public WaitHandle AsyncWaitHandle => ((IAsyncResult)finished.Task).AsyncWaitHandle;
        public bool CompletedSynchronously => false;
        public bool IsCompleted => finished.Task.IsCompleted;

        internal void Complete(AsyncCallback? callback)
        {
            try { callback?.Invoke(this); }
            finally { finished.SetResult(); }
        }
    }

    readonly object gate = new();
    readonly HashSet<Operation> operations = [];

    public IAsyncResult BeginSynchronize(AsyncCallback? onSyncCompletion, object? state) =>
        BeginSynchronize(onSyncCompletion, null, null, null, state);

    public IAsyncResult BeginSynchronize(AsyncCallback? onSyncCompletion, OnStartTableUpload? onStartTableUpload,
        OnStartTableDownload? onStartTableDownload, OnSynchronization? onSynchronization, object? state)
    {
        bool progress = onStartTableUpload != null || onStartTableDownload != null || onSynchronization != null;
        var operation = new Operation(state);
        lock (gate)
        {
            Check();
            operations.Add(operation);
        }
        _ = Task.Run(() =>
        {
            try
            {
                if (!operation.Outcome.Task.IsCompleted) Synchronize(progress);
                operation.Outcome.TrySetResult();
            }
            catch (Exception e) { operation.Outcome.TrySetException(e); }
            finally
            {
                lock (gate) operations.Remove(operation);
                operation.Complete(onSyncCompletion);
            }
        });
        return operation;
    }

    public void EndSynchronize(IAsyncResult ar)
    {
        Check();
        ((Operation)ar).Outcome.Task.GetAwaiter().GetResult();
    }

    public void CancelSynchronize()
    {
        lock (gate)
        {
            Check();
            foreach (var operation in operations) operation.Outcome.TrySetCanceled();
        }
    }
}
