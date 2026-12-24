using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace ExpertNormCAD.Engines;

/// <summary>
/// Re-applies CPU affinity and priority to the complete external process tree.
/// Child processes created by cmd.exe wrappers must receive the same adaptive budget.
/// </summary>
internal static class ProcessTreeResourceLimiter
{
    public static int Apply(Process root, long affinityMask, ProcessPriorityClass priority)
    {
        if (root == null || !OperatingSystem.IsWindows())
            return 0;

        int[] processIds = GetProcessTreeIds(root.Id);
        int applied = 0;
        foreach (int processId in processIds)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                if (process.HasExited)
                    continue;
                process.ProcessorAffinity = new IntPtr(affinityMask);
                process.PriorityClass = priority;
                applied++;
            }
            catch
            {
                // Processes may exit between the snapshot and opening their handles.
            }
        }
        return applied;
    }

    internal static int[] GetProcessTreeIds(int rootProcessId)
    {
        IntPtr snapshot = CreateToolhelp32Snapshot(0x00000002, 0);
        if (snapshot == new IntPtr(-1))
            return new[] { rootProcessId };

        try
        {
            var parents = new Dictionary<int, int>();
            var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (Process32First(snapshot, ref entry))
            {
                do
                {
                    parents[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
                }
                while (Process32Next(snapshot, ref entry));
            }

            var tree = new HashSet<int> { rootProcessId };
            bool changed;
            do
            {
                changed = false;
                foreach (var pair in parents)
                {
                    if (!tree.Contains(pair.Key) && tree.Contains(pair.Value))
                        changed |= tree.Add(pair.Key);
                }
            }
            while (changed);

            return tree.ToArray();
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
