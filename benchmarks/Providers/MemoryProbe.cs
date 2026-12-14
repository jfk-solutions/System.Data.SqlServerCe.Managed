using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

// This Windows-only diagnostic is compiled into the benchmark executables.
// No profiler or native dependency is added to the managed provider.
public static partial class Program
{
    static MemoryProbe memory;

    sealed class MemoryProbe
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Counters
        {
            public uint Size, Faults;
            public UIntPtr PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged,
                Pagefile, PeakPagefile, PrivateBytes;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        static extern bool GetProcessMemoryInfo(IntPtr process, ref Counters counters, uint size);

        [StructLayout(LayoutKind.Sequential)]
        struct Summary
        {
            public uint Size;
            public UIntPtr Allocated, Committed, Reserved, MaxReserve;
        }

        [DllImport("kernel32.dll")]
        static extern IntPtr GetProcessHeap();

        [DllImport("kernel32.dll")]
        static extern bool HeapSummary(IntPtr heap, uint flags, ref Summary summary);

#if !NATIVE
        [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
        static extern long sqlite3_memory_highwater(int reset);
#endif
        static long? SqlitePeak()
        {
#if !NATIVE
            if (!Ce) return sqlite3_memory_highwater(1);
#endif
            return null;
        }

        static long? DefaultHeap()
        {
            try
            {
                var summary = new Summary { Size = (uint)Marshal.SizeOf(typeof(Summary)) };
                if (HeapSummary(GetProcessHeap(), 0, ref summary)) return (long)summary.Allocated.ToUInt64();
            }
            catch (EntryPointNotFoundException) { }
            return null;
        }

        // Framework attributes allocation blocks to the AppDomain. Its
        // delta can be zero between small operations. Use caller bytes for
        // comparisons across runtimes and retain both counters in the CSV.
        static long AllManaged()
        {
#if NATIVE
            return AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
#else
            return GC.GetTotalAllocatedBytes(true);
#endif
        }

        readonly object gate = new object();
        readonly uint size = (uint)Marshal.SizeOf(typeof(Counters));
        bool active;
        int samples;
        long peakPrivate, peakWorking, currentPrivate, currentWorking;

        internal MemoryProbe()
        {
#if NATIVE
            AppDomain.MonitoringIsEnabled = true;
#endif
            new Thread(Poll) { IsBackground = true }.Start();
        }

        void Poll()
        {
            while (true)
            {
                lock (gate) if (active) Sample();
                Thread.Sleep(1);
            }
        }

        void Sample()
        {
            var c = new Counters { Size = size };
            if (!GetProcessMemoryInfo(new IntPtr(-1), ref c, size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            currentPrivate = (long)c.PrivateBytes.ToUInt64();
            currentWorking = (long)c.WorkingSet.ToUInt64();
            peakPrivate = Math.Max(peakPrivate, currentPrivate);
            peakWorking = Math.Max(peakWorking, currentWorking);
            samples++;
        }

        internal void Measure(string name, Action action)
        {
            long startPrivate, startWorking;
            var heapBefore = DefaultHeap();
            SqlitePeak();
            lock (gate)
            {
                samples = 0;
                peakPrivate = peakWorking = 0;
                Sample();
                startPrivate = currentPrivate;
                startWorking = currentWorking;
                active = true;
            }

            long all = AllManaged();
            long caller = GC.GetAllocatedBytesForCurrentThread();
            try { action(); }
            finally
            {
                caller = GC.GetAllocatedBytesForCurrentThread() - caller;
                all = AllManaged() - all;
                lock (gate)
                {
                    active = false;
                    Sample();
                }
            }

            var sqlite = SqlitePeak();
            var heapAfter = DefaultHeap();
            if (run == 0) return;
            if (caller < 0 || all < 0 || peakPrivate <= 0 || peakWorking <= 0 ||
                (!Ce && name == "Insert" && !(sqlite > 0)))
                throw new InvalidOperationException("Missing memory counters for " + provider);
            Console.WriteLine(string.Join(",", new object[] { provider, rows, run, name, caller, all,
                startPrivate, peakPrivate, currentPrivate, startWorking, peakWorking, currentWorking,
                samples, heapBefore, heapAfter, sqlite }));
        }
    }
}
