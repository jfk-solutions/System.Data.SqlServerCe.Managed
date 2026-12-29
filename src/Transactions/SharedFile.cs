using System.Collections.Concurrent;
using System.Runtime.Serialization;

namespace System.Data.SqlServerCe;

[Serializable]
public class SqlCeLockTimeoutException : SqlCeException
{
    internal SqlCeLockTimeoutException(SqlCeErrorCollection errors) : base(errors) { }

    [Obsolete("Formatter-based serialization is obsolete.")]
    protected SqlCeLockTimeoutException(SerializationInfo info, StreamingContext context)
        : base(info, context) { }

    [Obsolete("Formatter-based serialization is obsolete.")]
    public override void GetObjectData(SerializationInfo info, StreamingContext context) =>
        base.GetObjectData(info, context);
}

public sealed partial class SqlCeConnection
{
    // One OS handle per open path. Each connection parses its own snapshot,
    // including the password check. A committed image is never modified.
    static readonly ConcurrentDictionary<string, SharedFile> files = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    sealed class SharedFile
    {
        internal readonly string Identifier = Guid.NewGuid().ToString();
        internal readonly TableLocks Locks = new();
        internal FileStream? Stream;
        internal ExtentCache? Cache;
        internal volatile FileVersion Version = new(new PageImage(0));
        internal int Users, Writers, SessionNumber;
        internal long LastBsn;
        internal string? WriterMode;
        internal volatile bool Faulted;
        internal DeferredFlush? PendingFlush;
        internal int FlushSeconds, ShrinkThreshold, LockEscalation, TempFileLimit, DatabaseLimit;
    }

    sealed class Session : IDisposable
    {
        internal readonly SharedFile Shared;
        internal readonly int Number;
        readonly string path;
        readonly bool writable;
        internal bool Writing, PointWriter, CheckSecondary, MovingParent, PendingCascade;
        internal List<Sdf.ParentLink>? ParentLinks;
        // An explicit transaction publishes on a separate session. Leave its
        // immutable snapshot for this connection's next normal refresh.
        internal Sdf? LocalCommit;
        bool detached;

        internal Session(SharedFile shared, string path, string mode)
        {
            Shared = shared;
            this.path = path;
            writable = mode != "Read Only";
            Number = ++shared.SessionNumber;
            shared.Users++;
            if (writable)
            {
                shared.Writers++;
                shared.WriterMode = mode;
            }
        }

        internal void Release(bool endTransaction = false)
        {
            if (!Writing && !endTransaction) return;
            Shared.Locks.Release(Number, endTransaction);
            ParentLinks = null;
            Writing = PointWriter = CheckSecondary = MovingParent = PendingCascade = false;
        }

        ~Session()
        {
            try { Close(abandoned: true); }
            catch (Exception e) { System.Diagnostics.Trace.TraceError("Final flush failed: {0}", e.GetType()); }
        }

        public void Dispose()
        {
            Close(abandoned: false);
            GC.SuppressFinalize(this);
        }

        void Close(bool abandoned)
        {
            Release(endTransaction: true);
            lock (Shared)
            {
                if (detached) return;
                if (Shared.Users == 1 && Shared.PendingFlush != null)
                {
                    try { Shared.PendingFlush.Flush(); }
                    catch when (abandoned || Shared.Faulted)
                    {
                        Detach();
                        throw;
                    }
                }
                Detach();
            }
        }

        void Detach()
        {
            detached = true;
            if (writable && --Shared.Writers == 0) Shared.WriterMode = null;
            if (--Shared.Users == 0)
            {
                Shared.PendingFlush?.Cancel();
                Shared.Stream?.Dispose();
                Shared.Cache?.Dispose();
                files.TryRemove(path, out _);
            }
        }
    }

    Session Attach()
    {
        target = Path.GetFullPath(settings.ExpandedDataSource());
        string mode = settings.FileMode;
        while (true)
        {
            var shared = files.GetOrAdd(target, static _ => new SharedFile());
            lock (shared)
            {
                if (!files.TryGetValue(target, out var current) || current != shared) continue;
                if (shared.Users > 0 && (shared.Faulted || mode == "Exclusive" ||
                    shared.WriterMode == "Exclusive" || !ReadOnly && shared.Writers > 0 &&
                    (mode == "Shared Read" || shared.WriterMode == "Shared Read")))
                    throw SharingError(target);
                try
                {
                    if (shared.Users == 0)
                    {
                        shared.Stream = OpenFile(target);
                        CheckSize(shared.Stream.Length);
                        var image = PageImage.BeginRead(shared.Stream, settings);
                        shared.Cache = image.Cache;
                        shared.Version = new(image);
                        // CE binds the schedule to the first open, including
                        // writes made later by another session on this file.
                        bool synchronous = AppContext.TryGetSwitch(
                            "System.Data.SqlServerCe.Managed.SynchronousWrites", out bool enabled) && enabled;
                        shared.FlushSeconds = synchronous ? 0 : settings.FlushInterval;
                        shared.ShrinkThreshold = settings.AutoshrinkThreshold;
                        shared.LockEscalation = settings.DefaultLockEscalation;
                        shared.DatabaseLimit = settings.MaxDatabaseSize;
                        shared.TempFileLimit = string.IsNullOrEmpty(settings.TempFilePath) ? 0 : settings.TempFileMaxSize;
                    }
                    Sdf snapshot;
                    try { snapshot = Sdf.OpenSession(shared.Version, settings); }
                    catch (SqlCeException error) when (error.NativeError == 25017 && shared.Users == 0 &&
                        mode == "Exclusive" && AppContext.TryGetSwitch(
                            "System.Data.SqlServerCe.Managed.RecoverShadowCommits", out bool recover) && recover)
                    {
                        var image = Sdf.TryRecoverShadow(shared.Version.Base, settings);
                        if (image == null) throw;
                        var recovered = new FileVersion(image);
                        snapshot = new Sdf(recovered, settings);
                        // Preserve the damaged source until the complete replacement
                        // has been flushed, checked and matched against our input.
                        PersistLocked(shared, recovered, target, mode, settings.FileAccessRetryTimeout);
                    }
                    if (shared.Users == 0 && !ReadOnly) shared.Version.Base.FinishRead();
                    if (!ReadOnly && !shared.Stream!.CanWrite)
                    {
                        if (shared.Stream.Length != shared.Version.Base.Length)
                            throw new DBConcurrencyException("Database size changed while opening a writer.");
                        shared.Version.Base.CompleteForWriter();
                        shared.Stream.Dispose();
                        try
                        {
                            shared.Stream = OpenFile(target);
                            if (!MatchesImage(shared.Stream, shared.Version))
                                throw new DBConcurrencyException("Database changed while opening a writer.");
                        }
                        catch
                        {
                            shared.Stream.Dispose();
                            try { shared.Stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); }
                            catch { shared.Faulted = true; }
                            throw;
                        }
                    }
                    database = snapshot;
                    DatabaseIdentifier = shared.Identifier;
                    return new Session(shared, target, mode);
                }
                catch
                {
                    if (shared.Users == 0)
                    {
                        shared.Stream?.Dispose();
                        shared.Cache?.Dispose();
                        files.TryRemove(target, out _);
                    }
                    throw;
                }
            }
        }
    }

    static SqlCeException SharingError(string filename) => new(new SqlCeError(25035, -2147467259,
        $"There is a file sharing violation. A different process might be using the file. [ {filename} ]",
        [filename, "", ""]));

    void RefreshCommitted()
    {
        var shared = file!.Shared;
        if (shared.Faulted) throw new DBConcurrencyException("Database must be reopened.");
        var version = shared.Version;
        if (database!.Version == version) return;
        CheckSize(version.Base.Length);
        var local = Interlocked.Exchange(ref file.LocalCommit, null);
        database = local?.Version == version ? local : Sdf.OpenSession(version, settings);
    }

    // Writer ownership belongs to the session, not a thread. A transaction
    // may start and finish on different threads. Readers use the last commit.
    internal WriteScope BeginWrite(SqlCeTransaction? tx, string table, object? owner = null,
        bool insert = false, bool delete = false, bool ddl = false, bool maintenance = false, PointLock? point = null,
        bool singleInsert = false)
    {
        CheckTransaction(tx);
        EnsureWritable();
        if (owner == null || owner != deferredOwner) FlushDeferred();
        file!.Shared.Locks.Write(this, table, insert, delete, point, singleInsert);
        var scope = new WriteScope(this);
        try
        {
            if (!maintenance && table.StartsWith("__", StringComparison.Ordinal))
                (pending ?? database!).CheckSystemWrite(table, insert, delete, ddl);
            return scope;
        }
        catch { scope.Dispose(); throw; }
    }

    internal readonly struct WriteScope(SqlCeConnection owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner.pending != null || owner.deferred != null || owner.file is not { } session) return;
            // An autocommit child statement can hold parent read locks.
            session.Release(endTransaction: owner.transaction == null && session.ParentLinks != null);
        }
    }
}
