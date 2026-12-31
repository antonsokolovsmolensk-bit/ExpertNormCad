using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Tracks every child process and active ground-photogrammetry operation.
    /// This lets the main window make an explicit keep-running/stop decision on exit.
    /// </summary>
    public static class GroundColmapProcessSupervisor
    {
        private static readonly ConcurrentDictionary<int, Process> Processes = new();
        private static readonly SemaphoreSlim HeavyOperationGate = new(1, 1);
        private static int _activeOperations;
        private static int _rejectFutureProcesses;

        public static int ActiveOperationCount => Math.Max(0, Volatile.Read(ref _activeOperations));
        public static int ActiveProcessCount => Processes.Count;
        public static bool IsBusy => ActiveOperationCount > 0 || ActiveProcessCount > 0;

        public static IDisposable BeginOperation()
        {
            // One heavy photogrammetry operation per workstation. Callers must enter
            // from a worker thread, never synchronously from the WPF dispatcher.
            HeavyOperationGate.Wait();
            Interlocked.Increment(ref _activeOperations);
            return new OperationLease();
        }

        public static void Register(Process process)
        {
            if (process == null) return;
            try
            {
                if (!process.HasExited)
                {
                    Processes[process.Id] = process;
                    // Closing can race with preparation of the next pipeline stage.
                    // If the user chose STOP, kill any process that starts afterward too.
                    if (Volatile.Read(ref _rejectFutureProcesses) != 0)
                    {
                        try { process.Kill(entireProcessTree: true); } catch { }
                        Unregister(process);
                    }
                }
            }
            catch { }
        }

        public static void Unregister(Process process)
        {
            if (process == null) return;
            try { Processes.TryRemove(process.Id, out _); } catch { }
        }

        /// <summary>Leaves child processes alive when the user explicitly chooses background mode.</summary>
        public static void DetachAll()
        {
            Processes.Clear();
        }

        /// <summary>Stops all tracked COLMAP/OpenMVS process trees before application exit.</summary>
        public static void StopAll(bool rejectFutureProcesses = false)
        {
            if (rejectFutureProcesses)
                Interlocked.Exchange(ref _rejectFutureProcesses, 1);

            foreach (var pair in Processes.ToArray())
            {
                var process = pair.Value;
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(3000);
                    }
                }
                catch { }
                finally
                {
                    Processes.TryRemove(pair.Key, out _);
                }
            }
        }

        private sealed class OperationLease : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref _activeOperations);
                    HeavyOperationGate.Release();
                }
            }
        }
    }
}
