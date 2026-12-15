using System.Security.Cryptography;
using System.Text;

namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection
{
    // File sharing protects an open handle, not the name between close and
    // rename. Cooperating processes also serialize that interval with opens.
    // Always release on the acquiring thread and never sleep between open
    // attempts with the gate held: the current writer may need it to close.
    internal sealed class PublicationGate : IDisposable
    {
        readonly Mutex mutex;

        internal PublicationGate(string path, int milliseconds)
        {
            string key = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? path.ToUpperInvariant() : path;
            string name = "SqlCeManaged-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            mutex = new Mutex(false, OperatingSystem.IsWindows() ? @"Global\" + name : name);
            try
            {
                if (!mutex.WaitOne(milliseconds)) throw SharingError(path);
            }
            catch (AbandonedMutexException)
            {
                // The caller owns the mutex now. Open and validate the on-disk
                // image just as after a normal handoff.
            }
            catch
            {
                mutex.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
