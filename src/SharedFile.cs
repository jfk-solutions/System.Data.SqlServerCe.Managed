using System.Collections.Concurrent;
using System.Runtime.Serialization;

namespace System.Data.SqlServerCe;

[Serializable]
public class SqlCeLockTimeoutException : SqlCeException
{
    internal SqlCeLockTimeoutException(SqlCeError error) : base(error) { }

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
        internal readonly SemaphoreSlim Writer = new(1, 1);
        internal FileStream? Stream;
        internal volatile byte[] Image = [];
        internal int Users, Writers, SessionNumber;
        internal string? WriterMode;
        internal volatile bool Faulted;
    }

    sealed class Session : IDisposable
    {
        internal readonly SharedFile Shared;
        internal readonly int Number;
        readonly string path;
        readonly bool writable;
        internal bool Writing;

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

        internal void Release()
        {
            if (!Writing) return;
            Writing = false;
            Shared.Writer.Release();
        }

        ~Session() => Dispose();

        public void Dispose()
        {
            GC.SuppressFinalize(this);
            Release();
            lock (Shared)
            {
                if (writable && --Shared.Writers == 0) Shared.WriterMode = null;
                if (--Shared.Users == 0)
                {
                    Shared.Stream?.Dispose();
                    files.TryRemove(path, out _);
                }
            }
        }
    }

    Session Attach()
    {
        target = Path.GetFullPath(path);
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
                        var bytes = new byte[checked((int)shared.Stream.Length)];
                        shared.Stream.ReadExactly(bytes);
                        shared.Image = bytes;
                    }
                    CheckSize(shared.Image.Length);
                    var snapshot = new Sdf(shared.Image, settings);
                    if (!ReadOnly && !shared.Stream!.CanWrite)
                    {
                        shared.Stream.Dispose();
                        try
                        {
                            shared.Stream = OpenFile(target);
                            if (!MatchesImage(shared.Stream, shared.Image))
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
        var image = shared.Image;
        if (database!.Image == image) return;
        CheckSize(image.Length);
        database = new Sdf(image, settings);
    }

    // Writer ownership belongs to the session, not a thread. A transaction
    // may start and finish on different threads. Readers use the last commit.
    internal WriteScope BeginWrite(SqlCeTransaction? tx, string table, object? owner = null)
    {
        CheckTransaction(tx);
        EnsureWritable();
        if (owner == null || owner != deferredOwner) FlushDeferred();
        var session = file!;
        if (!session.Writing)
        {
            if (!session.Shared.Writer.Wait(settings.DefaultLockTimeout))
            {
                var error = new SqlCeError(25090, -2147467259,
                    $"SQL Server Compact timed out waiting for a lock. [ Table name = {table} ]",
                    [table, "write lock", "database"]);
                error.NumericErrorParameters[0] = session.Number;
                error.NumericErrorParameters[1] = Environment.CurrentManagedThreadId;
                error.NumericErrorParameters[2] = Environment.ProcessId;
                throw new SqlCeLockTimeoutException(error);
            }
            session.Writing = true;
            try { RefreshCommitted(); }
            catch { session.Release(); throw; }
        }
        return new(this);
    }

    internal readonly struct WriteScope(SqlCeConnection owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner.pending == null && owner.deferred == null) owner.file?.Release();
        }
    }
}
