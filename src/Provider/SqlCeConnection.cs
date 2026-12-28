using System.Buffers;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection : DbConnection
{
    string connectionString = "";
    string path = "";
    SqlCeConnectionStringBuilder settings = new();
    string target = "";
    Session? file;
    internal int OpenGeneration { get; private set; }
    Sdf? database;
    bool autocommitTracking;
    SqlCeTransaction? transaction;
    // Explicit transactions have independent sessions. The public connection
    // remains the autocommit session, or participates in its ambient scope.
    readonly System.Collections.Concurrent.ConcurrentDictionary<SqlCeConnection, byte> locals = new();
    SqlCeConnection? parent;
    Sdf? pending;
    // A public connection and each explicit transaction have separate sessions.
    // Keep only weak references so the session does not root abandoned readers.
    internal readonly System.Runtime.CompilerServices.ConditionalWeakTable<SqlCeDataReader, object> Cursors = new();

    internal Sdf TrackingSnapshot(SqlCeTransaction? tx) => Snapshot(tx ?? transaction, false);
    internal long CommittedCsn => database!.LastCsn;

    internal long ReserveBsn()
    {
        RefreshCommitted();
        if (!database!.HasTable(Sdf.TrackingTable)) return 0;
        var shared = file!.Shared;
        lock (shared)
        {
            shared.LastBsn = checked(Math.Max(shared.LastBsn, database.LastCsn) + 1);
            return shared.LastBsn;
        }
    }
    object? deferredOwner;
    Sdf? deferred;

    public SqlCeConnection() { }
    public SqlCeConnection(string? connectionString) => ConnectionString = connectionString;

    [AllowNull]
    public override string ConnectionString
    {
        get => connectionString;
        set
        {
            if (file != null) throw new InvalidOperationException("Connection already open.");
            var options = new SqlCeConnectionStringBuilder(value ?? "");
            options.ValidateStorageOptions();
            settings = options;
            path = options.DataSource;
            connectionString = value ?? "";
        }
    }

    public override event StateChangeEventHandler? StateChange
    {
        add => base.StateChange += value;
        remove => base.StateChange -= value;
    }

    public override string DataSource => path;
    public override string Database => path;
    public override int ConnectionTimeout => 0;
    public override string ServerVersion => "4.0.8876.1";
    public override ConnectionState State => file == null ? ConnectionState.Closed : ConnectionState.Open;
    public override void ChangeDatabase(string value) => throw new NotSupportedException();
    public new SqlCeCommand CreateCommand() => new("", this);
    protected override DbCommand CreateDbCommand() => CreateCommand();
    protected override DbProviderFactory DbProviderFactory => SqlCeProviderFactory.Instance;

    bool ReadOnly => settings.FileMode == "Read Only";

    static bool SharingViolation(IOException error) =>
        OperatingSystem.IsWindows() ? (error.HResult & 0xffff) is 32 or 33 : error.HResult is 11 or 35;

    FileStream OpenFile(string filename) => OpenFile(filename, settings.FileMode, settings.FileAccessRetryTimeout);

    static FileStream OpenFile(string filename, string mode, int timeout)
    {
        // Windows CopyFile requests read access and shares existing writers.
        // On Unix keep the exclusive advisory lock for writable connections.
        var share = mode == "Read Only" ? FileShare.ReadWrite :
            OperatingSystem.IsWindows() && mode != "Exclusive" ? FileShare.Read : FileShare.None;
        long deadline = Environment.TickCount64 + timeout * 1000L;
        while (true)
        {
            try
            {
                using var gate = new PublicationGate(filename, (int)Math.Max(0, deadline - Environment.TickCount64));
                return new FileStream(filename, FileMode.Open, mode == "Read Only" ? FileAccess.Read : FileAccess.ReadWrite, share);
            }
            catch (IOException e) when (SharingViolation(e))
            {
                if (Environment.TickCount64 >= deadline)
                    throw SharingError(filename);
                Thread.Sleep(25);
            }
        }
    }

    public override void Open()
    {
        if (file != null || path == "") throw new InvalidOperationException();
        settings.CheckEncryptionPassword();
        if (ReadOnly && string.IsNullOrEmpty(settings.TempFilePath))
            throw new SqlCeException(new SqlCeError(25120, -2147467259,
                $"Opening a database as read-only requires a temp path to be specified. [ Db name = {path} ]",
                [path, "", ""]));
        var session = Attach();
        try
        {
            if (!settings.PersistSecurityInfo && settings.Password.Length != 0)
            {
                var visible = new SqlCeConnectionStringBuilder(connectionString);
                visible.Remove("Password");
                connectionString = visible.ConnectionString;
            }
            // CE initializes autocommit tracking when the session opens.
            // Explicit transactions acquire their own BSN when they begin.
            autocommitTracking = database!.HasTable(Sdf.TrackingTable);
            file = session;
            if (settings.Enlist && System.Transactions.Transaction.Current is { } scope)
                EnlistTransaction(scope);
        }
        catch
        {
            file = null;
            session.Dispose();
            database = null;
            DatabaseIdentifier = null;
            throw;
        }
        OpenGeneration++;
        OnStateChange(new(ConnectionState.Closed, ConnectionState.Open));
    }

    public override void Close()
    {
        lock (TransactionGate) CloseSession();
    }

    bool CloseCursors()
    {
        bool closeConnection = false;
        foreach (var cursor in Cursors)
        {
            closeConnection |= cursor.Key.ClosesConnection;
            cursor.Key.CloseFromConnection();
        }
        return closeConnection;
    }

    bool reportingCloseFailure;

    void CloseSession()
    {
        if (file == null || reportingCloseFailure) return;
        // A cursor batch still owns its writer. Keep both cursor and session
        // live until a retryable publication has actually succeeded.
        FlushDeferred();
        try
        {
            CloseCursors();
            if (!locals.IsEmpty)
            {
                Exception? failure = null;
                foreach (var local in locals.Keys)
                {
                    try { local.Close(); }
                    catch (Exception error) { failure ??= error; }
                }
                if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
            if (enlistment != null) enlistment.Detach();
            else
            {
                if (parent == null) transaction?.Rollback();
                else transaction?.CloseWithConnection();
            }
        }
        finally
        {
            parent?.locals.TryRemove(this, out _);
            try { file?.Dispose(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A failed last-session flush retains the pending image. Notify
                // outside the shared file lock, without recursively closing if
                // the application calls Close from its own failure handler.
                reportingCloseFailure = true;
                try { ReportWrite(error, recovered: false); }
                finally { reportingCloseFailure = false; }
                throw;
            }
            file = null;
            // Do not carry private writes into a later Open after a failed flush.
            transaction?.Detach();
            ResetTransaction();
            deferred = null;
            deferredOwner = null;
            database = null;
            temporary = null;
            sessionIdentity = null;
            sessionTarget = null;
            DatabaseIdentifier = null;
            OnStateChange(new(ConnectionState.Open, ConnectionState.Closed));
        }
    }

    public new void Dispose() => base.Dispose();

    protected override void Dispose(bool disposing)
    {
        if (disposing) Close();
        base.Dispose(disposing);
    }

    public new SqlCeTransaction BeginTransaction() => BeginTransaction(IsolationLevel.ReadCommitted);
    public new SqlCeTransaction BeginTransaction(IsolationLevel isolationLevel)
    {
        lock (TransactionGate)
        {
            if (file == null || transaction != null) throw new InvalidOperationException();
            if (isolationLevel is not (IsolationLevel.Unspecified or IsolationLevel.ReadCommitted or
                IsolationLevel.RepeatableRead or IsolationLevel.Serializable))
                throw new ArgumentException($"The IsolationLevel value {isolationLevel} is invalid.");
            FlushDeferred();
            RefreshCommitted();
            var local = new SqlCeConnection
            {
                parent = this, database = database, settings = settings, target = target, path = path
            };
            lock (file.Shared) local.file = new Session(file.Shared, target, settings.FileMode);
            try
            {
                local.transaction = new SqlCeTransaction(local, isolationLevel, this);
                locals.TryAdd(local, 0);
                return local.transaction;
            }
            catch
            {
                local.file.Dispose();
                throw;
            }
        }
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => BeginTransaction(isolationLevel);

    void CheckTransaction(SqlCeTransaction? tx)
    {
        if (file == null || database == null || transaction != tx)
            throw new InvalidOperationException("Check connection and transaction.");
    }

    void EnsureWritable()
    {
        if (ReadOnly) throw new SqlCeException(new SqlCeError(0, -2147217911, "Permission denied.", ["", "", ""]));
    }

    // Optional cursor batching has no public transaction. Its image is private
    // to the inserting cursor until a read, command or close publishes it.
    internal void FlushDeferred(object? owner = null)
    {
        if (deferred == null) return;
        if (deferredOwner == null) throw new InvalidOperationException("Cursor publication in progress.");
        if (owner != null && deferredOwner != owner) return;
        var batch = deferredOwner;
        deferredOwner = null;
        try
        {
            deferred.FlushInserts();
            CheckSize(deferred.Length);
            var ready = deferred.CommitImage(settings);
            try
            {
                // The opt-in cursor batch promises disk publication at its boundary.
                Publish(ready, CommitMode.Immediate);
            }
            catch (Exception error) when ((error is IOException or UnauthorizedAccessException) &&
                file is { Shared.Faulted: false })
            {
                // Only retry a complete image on a still-valid session. A failed
                // insert flush or an uncertain on-disk generation cannot be replayed.
                deferredOwner = batch;
                throw;
            }
        }
        finally
        {
            if (deferredOwner == null)
            {
                deferred = null;
                file?.Release();
            }
        }
    }

    internal Sdf ForInsert(SqlCeTransaction? tx, object? owner = null)
    {
        CheckTransaction(tx);
        EnsureWritable();
        if (tx != null)
        {
            pending ??= WritableCopy(database!);
            pending.WriteContext = tx.TrackingContext;
            return pending;
        }
        if (owner == null) return Snapshot(null, true);
        if (deferredOwner != owner)
        {
            FlushDeferred();
            deferred = WritableCopy(database!);
            deferredOwner = owner;
        }
        return deferred!;
    }

    internal Sdf Snapshot(SqlCeTransaction? tx, bool write)
    {
        CheckTransaction(tx);
        FlushDeferred();
        RefreshUpdates();
        var current = pending ?? database!;
        if (!write) return current;
        EnsureWritable();
        current.FlushInserts();
        return WritableCopy(current);
    }

    internal int Insert(Sdf db, Heap heap, byte[] row, object[]? values)
    {
        if ((CheckSecondary && ReserveIndexes(heap.Name!, db.SecondaryLocks(heap, heap.Decode(row)))) || ParentChanged)
        {
            // Validate uniqueness against the image published during the wait.
            // Keep the original defaults and identity instead of evaluating twice.
            string name = heap.Name!;
            var generated = Array.Find(heap.Columns, c => c.Identity != null);
            IdentityCounter? next = generated == null ? null : IdentityCounter.Read(heap.Root!, generated.Code);
            if (transaction != null) RefreshUpdates();
            db = ForInsert(transaction);
            heap = transaction != null ? db.InsertTable(name) : db.Table(name, true, pointWrite: true);
            next?.Write(heap.Root!);
        }
        CheckSize(db.Length);
        if (transaction != null || db == deferred)
        {
            db.StageInsert(heap, row, values);
            if (PointWriter) heap.RecordInsert(edits, row);
            db.AcceptTrackedInsert(heap);
            return heap.RowCount - 1;
        }
        db.AcceptTrackedInsert(heap);
        int ordinal = db.SaveInsert(heap, row);
        IdentityCounter? counter = PointWriter && Array.Find(heap.Columns, c => c.Identity != null) is { } identity
            ? IdentityCounter.Read(heap.Root!, identity.Code) : null;
        Apply(db, PointWriter ? new SingleInsert(heap.Name!, row, counter) : null);
        return ordinal;
    }

    void CheckSize(long length)
    {
        int limit = file?.Shared.DatabaseLimit ?? settings.MaxDatabaseSize;
        const int mb = 1024 * 1024;
        if (length <= (long)limit * mb) return;
        long required = 1 + (length - 1) / mb;
        throw SqlCeException.Capacity(required > limit + 4 ? 0 : (int)required);
    }

    internal void Apply(Sdf next, IRowEdit? edit = null)
    {
        CheckSize(next.Length);
        if (PointWriter && edit == null) throw new DBConcurrencyException("Missing row change.");
        if (transaction == null) Publish(next.CommitImage(settings), consume: true, edit: edit);
        else
        {
            if (edit != null) edits.Add(edit);
            pending = next;
        }
    }

    internal void Finish(SqlCeTransaction tx, bool commit, CommitMode mode)
    {
        if (commit && temporaryChange != null) CommitWithTemporaryTables(tx, mode, temporaryChange);
        else FinishDatabase(tx, commit, mode);
    }

    void FinishDatabase(SqlCeTransaction tx, bool commit, CommitMode mode)
    {
        if (transaction != tx) throw new InvalidOperationException();
        if (commit && file == null) throw new InvalidOperationException("Connection is closed.");
        if (PointWriter && reserved.Count != 0)
            file!.Shared.Locks.FinishIdentities(this, commit ? TableLocks.CounterBoundary.Commit : TableLocks.CounterBoundary.Rollback);
        if (commit && pending == null && requestedStatistics != null) CommitStatistics();
        if (commit && pending != null)
        {
            pending.FlushInserts();
            CheckSize(pending.Length);
            Publish(pending.CommitImage(settings), mode);
        }
        if (!commit && reserved.Count != 0 && file != null)
        {
            var restored = database!.CopyForWrite(settings);
            if (restored.RestoreCounters(reserved)) Publish(restored, edit: new CounterEdit(reserved));
        }
        ResetTransaction();
        if (parent != null)
        {
            parent.locals.TryRemove(this, out _);
            file?.Dispose();
            file = null;
            database = null;
        }
    }

    void ResetTransaction()
    {
        savepoints.Clear();
        requestedStatistics = null;
        statisticsSource = null;
        temporaryChange = null;
        edits.Clear();
        reserved.Clear();
        reseeded.Clear();
        transactionIdentity = null;
        transactionTarget = null;
        pending = null;
        transaction = null;
        file?.Release(endTransaction: true);
    }

    internal static bool MatchesImage(FileStream stream, FileVersion image)
    {
        if (stream.Length != image.Base.Length) return false;
        // A commit checks the staged, original and reopened files. Read
        // multiple pages per request and return no database bytes to the pool.
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(image.Base.Length, 512 * 1024));
        try
        {
            foreach (var segment in image.Segments())
            {
                var remaining = segment.Span;
                while (!remaining.IsEmpty)
                {
                    var block = buffer.AsSpan(0, Math.Min(buffer.Length, remaining.Length));
                    stream.ReadExactly(block);
                    if (!block.SequenceEqual(remaining[..block.Length])) return false;
                    remaining = remaining[block.Length..];
                }
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    // Both commits and engine rewrites release their source handle before the
    // rename. Recheck the original bytes on every attempt, including retries.
    internal static Exception? ReplaceFile(DatabaseImageFile replacement, FileVersion expected, int timeoutSeconds)
    {
        Exception? retry = null;
        // The default connection timeout is zero. File publication still needs a
        // bounded grace period for Windows readers that do not share delete access.
        long deadline = Environment.TickCount64 + (timeoutSeconds == 0 ? 2000L : timeoutSeconds * 1000L);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                replacement.Publish(expected);
                return retry;
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && Environment.TickCount64 < deadline &&
                (e is UnauthorizedAccessException || e is IOException io && SharingViolation(io)))
            {
                // A concurrent file copy can prevent replacement for a short time.
                retry = e;
                Thread.Sleep(10 << Math.Min(attempt, 4));
            }
        }
    }

    void Publish(Sdf next, CommitMode mode = CommitMode.Deferred, bool consume = false, IRowEdit? edit = null)
    {
        CheckSize(next.Length);
        var session = file!;
        next = next.PublishSnapshot(database!, mode, settings, consume, session.Shared.ShrinkThreshold, session.Shared.DatabaseLimit, out var moved);
        if (!session.Writing) throw new InvalidOperationException("Missing write lock.");
        Exception? retry;
        try
        {
            lock (session.Shared)
            {
                var baseline = database!;
                if (session.PointWriter && session.Shared.Version != baseline.Version)
                {
                    if (edit != null)
                    {
                        // Autocommit and counter-only rollback never need to
                        // reconstruct a transaction's abandoned private rows.
                        baseline = Sdf.OpenSession(session.Shared.Version, settings);
                        next = WritableCopy(baseline);
                        edit.Replay(next);
                    }
                    else
                    {
                        RefreshUpdates();
                        baseline = database!;
                        next = pending!;
                    }
                    CheckSize(next.Length);
                    next = next.PublishSnapshot(baseline, mode, settings, consume,
                        session.Shared.ShrinkThreshold, session.Shared.DatabaseLimit, out moved);
                }
                retry = PublishLocked(session.Shared, baseline.Version, next, mode, moved);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportWrite(error, recovered: false);
            throw;
        }
        if (retry != null) ReportWrite(retry, recovered: true);
    }

    Exception? PublishLocked(SharedFile shared, FileVersion expected, Sdf next, CommitMode mode, Dictionary<int, int>? moved)
    {
        if (shared.Faulted || shared.Version != expected)
            throw new DBConcurrencyException("Database changed during write.");

        // Shared sessions publish under the same file lock and retain
        // immutable snapshots. Only the current generation can be relocated.
        bool shadow = moved != null && settings.FileMode is ("Exclusive" or "Read Write") &&
            (!AppContext.TryGetSwitch("System.Data.SqlServerCe.Managed.InPlaceShadowCommits", out bool enabled) || enabled);
        Exception? retry = null;
        if (mode == CommitMode.Deferred && shared.FlushSeconds != 0)
        {
            if (new FileInfo(target).LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
            if (shared.PendingFlush == null)
                shared.PendingFlush = new DeferredFlush(shared, this, shadow && !SafeFileReplacement ? moved : null);
            else shared.PendingFlush.RequireFullImage();
            shared.Version = next.Version;
        }
        else if (shadow && shared.PendingFlush == null &&
            TryPublishShadow(target, shared, shared.Version, next.Version, moved!))
            shared.Version = next.Version;
        else retry = PersistLocked(shared, next.Version, target, settings.FileMode, settings.FileAccessRetryTimeout);
        database = next;
        if (parent?.file is { } session && session.Shared == shared)
            Volatile.Write(ref session.LocalCommit, next);
        return retry;
    }
}

public enum CommitMode { Deferred = 0, Immediate = 1 }

public sealed class SqlCeTransaction : DbTransaction
{
    internal SqlCeTransaction(SqlCeConnection owner, IsolationLevel isolationLevel, SqlCeConnection? connection = null)
    {
        this.owner = owner;
        publicConnection = connection ?? owner;
        IsolationLevel = isolationLevel;
        CurrentTransactionBsn = owner.ReserveBsn();
    }
    readonly SqlCeConnection publicConnection;
    SqlCeConnection? owner;
    internal SqlCeConnection? ActiveSession => owner;
    bool closed;
    internal void CloseWithConnection()
    {
        try { Rollback(); }
        finally { closed = true; }
    }
    Guid context;
    public long CurrentTransactionBsn { get; }
    public Guid TrackingContext
    {
        get { EnsureActive(); return context; }
        set { EnsureActive(); context = value; }
    }

    internal void EnsureActive()
    {
        if (closed) throw new ObjectDisposedException(nameof(SqlCeTransaction));
        if (owner == null) throw new InvalidOperationException("This SqlCeTransaction has completed; it is no longer usable.");
    }
    internal void Detach() => owner = null;
    protected override DbConnection DbConnection => publicConnection;
    public override IsolationLevel IsolationLevel { get; }
    public new void Dispose() => base.Dispose();
    public override void Commit() => Finish(true);
    public void Commit(CommitMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Finish(true, mode);
    }
    public override void Rollback() => Finish(false);
    void Finish(bool commit, CommitMode mode = CommitMode.Deferred)
    {
        var session = owner;
        EnsureActive();
        lock (session!.TransactionGate)
        {
            EnsureActive();
            if (session != publicConnection && session.Cursors.Any())
            {
                string action = commit ? "committed" : "aborted";
                string operation = commit ? "committing" : "aborting";
                throw new InvalidOperationException($"The transaction can not be {action} if there are any opened cursors " +
                    $"in the scope of this transaction. Make sure all data readers / result sets are explicitly closed before {operation} the change. ");
            }
            session.Finish(this, commit, mode);
            owner = null;
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && owner != null)
        {
            Rollback();
            closed = true;
        }
        base.Dispose(disposing);
    }
}

public sealed class SqlCeProviderFactory : DbProviderFactory, IServiceProvider
{
    public static readonly SqlCeProviderFactory Instance = new();
    public SqlCeProviderFactory() { }

    // The .NET Framework Entity provider is a separate assembly. No
    // additional provider services are registered by this managed package.
    object? IServiceProvider.GetService(Type serviceType) => null;
    public override DbConnection CreateConnection() => new SqlCeConnection();
    public override DbDataAdapter CreateDataAdapter() => new SqlCeDataAdapter();
    public override DbCommandBuilder CreateCommandBuilder() => new SqlCeCommandBuilder();
    public override DbCommand CreateCommand() => new SqlCeCommand();
    public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new SqlCeConnectionStringBuilder();
    public override DbParameter CreateParameter() => new SqlCeParameter();
}
