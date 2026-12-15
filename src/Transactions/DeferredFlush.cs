namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection
{
    // One deadline per open file. The base image stays fixed until the
    // replacement succeeds, even when several connections commit in turn.
    sealed class DeferredFlush
    {
        readonly SharedFile shared;
        readonly string target, mode;
        readonly int timeout, interval;
        readonly Timer timer;
        readonly WeakReference<SqlCeConnection> owner;
        internal readonly FileVersion Original;

        Dictionary<int, int>? moved;

        internal DeferredFlush(SharedFile shared, SqlCeConnection writer, Dictionary<int, int>? moved)
        {
            this.shared = shared;
            Original = shared.Version;
            this.moved = moved;
            target = writer.target;
            mode = writer.settings.FileMode;
            timeout = writer.settings.FileAccessRetryTimeout;
            // Schedule from the first dirty commit. Rounding to the old CE
            // polling cadence can add two seconds to the requested delay.
            interval = shared.FlushSeconds * 1000;
            owner = new(writer.parent ?? writer);
            // Do not keep a caller's ambient transaction alive until the timer fires.
            using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
            timer = new Timer(static state => ((DeferredFlush)state!).Tick(), this, interval, Timeout.Infinite);
        }

        // The second generation can reuse pages still live under the on-disk
        // root. Its relocation list is only valid against the first generation.
        internal void RequireFullImage() => moved = null;

        internal void Cancel() => timer.Dispose();

        internal Exception? Flush()
        {
            if (shared.Faulted) throw new DBConcurrencyException("Database must be reopened.");
            if (moved != null && TryPublishShadow(target, shared, Original, shared.Version, moved))
            {
                Cancel();
                shared.PendingFlush = null;
                return null;
            }
            return PersistLocked(shared, shared.Version, target, mode, timeout);
        }

        void Tick()
        {
            Exception? error;
            bool recovered = false;
            lock (shared)
            {
                if (shared.PendingFlush != this || shared.Users == 0) return;
                try
                {
                    error = Flush();
                    recovered = true;
                }
                catch (Exception failure)
                {
                    error = failure;
                    if (!shared.Faulted && shared.PendingFlush == this)
                        timer.Change(interval, Timeout.Infinite);
                }
            }
            // Never call application code under the publication lock.
            if (error != null && owner.TryGetTarget(out var connection) && connection.file?.Shared == shared)
                connection.ReportWrite(error, recovered);
        }
    }

    static Exception? PersistLocked(SharedFile shared, FileVersion next, string target, string mode, int timeout)
    {
        var original = shared.PendingFlush?.Original ?? shared.Version;
        if (new FileInfo(target).LinkTarget != null) throw new NotSupportedException("Cannot replace symbolic links.");
        using var replacement = new DatabaseImageFile(target, next, shared.Stream!);
        using var gate = new PublicationGate(target, timeout * 1000);
        // Windows requires closing the target handle before replacing the file.
        shared.Stream!.Dispose();
        try
        {
            var retry = ReplaceFile(replacement, original, timeout);
            shared.PendingFlush?.Cancel();
            shared.PendingFlush = null;
            shared.Version = next;
            original = next;
            return retry;
        }
        finally
        {
            FileStream? reopened = null;
            try
            {
                reopened = OpenFile(target, mode, timeout);
                if (!MatchesImage(reopened, original))
                    throw new DBConcurrencyException("Database changed during replacement.");
                shared.Stream = reopened;
            }
            catch
            {
                reopened?.Dispose();
                shared.Faulted = true;
                throw;
            }
        }
    }
}
