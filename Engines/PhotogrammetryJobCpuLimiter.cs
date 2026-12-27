using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines;

/// <summary>
/// Applies a Windows Job Object hard CPU-rate cap to the external photogrammetry
/// launcher. Descendant processes (including COLMAP started through cmd.exe) inherit
/// job membership, so the cap covers the complete process tree.
/// </summary>
internal sealed class PhotogrammetryJobCpuLimiter : IDisposable
{
    private const int JobObjectCpuRateControlInformationClass = 15;
    private const uint JobObjectCpuRateControlEnable = 0x1;
    private const uint JobObjectCpuRateControlHardCap = 0x4;
    private readonly SafeFileHandle _job;
    public int AssignedDescendants { get; }
    public int FailedDescendantAssignments { get; }

    private PhotogrammetryJobCpuLimiter(SafeFileHandle job, int assignedDescendants, int failedDescendantAssignments)
    {
        _job = job;
        AssignedDescendants = assignedDescendants;
        FailedDescendantAssignments = failedDescendantAssignments;
    }

    public static PhotogrammetryJobCpuLimiter? TryAssign(Process process, out string status)
    {
        status = "CPU hard cap unavailable; process affinity and worker-thread limits remain active.";
        if (!OperatingSystem.IsWindows())
            return null;

        SafeFileHandle job = CreateJobObject(IntPtr.Zero, null);
        if (job == null || job.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            job?.Dispose();
            status += " CreateJobObject failed: " + error.ToString();
            return null;
        }

        try
        {
            bool balanced = AppSettingsManager.Current.Hce600BalancedModeEnabled;
            int rate = Hce600LaptopComputePolicy.GetJobCpuRateLimit(Environment.ProcessorCount, balanced);
            var information = new JobObjectCpuRateControlInformation
            {
                ControlFlags = JobObjectCpuRateControlEnable | JobObjectCpuRateControlHardCap,
                CpuRate = (uint)rate
            };
            uint size = (uint)Marshal.SizeOf<JobObjectCpuRateControlInformation>();
            if (!SetInformationJobObject(job, JobObjectCpuRateControlInformationClass,
                    ref information, size))
            {
                int error = Marshal.GetLastWin32Error();
                job.Dispose();
                status += " SetInformationJobObject failed: " + error.ToString();
                return null;
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                int error = Marshal.GetLastWin32Error();
                job.Dispose();
                status += " AssignProcessToJobObject failed: " + error.ToString();
                return null;
            }

            // A batch launcher can spawn COLMAP just before it is assigned to the job.
            // Attach all descendants already visible in the process snapshot; future
            // descendants inherit job membership from the now-assigned root process.
            int assignedDescendants = 0;
            int failedDescendants = 0;
            foreach (int processId in ProcessTreeResourceLimiter.GetProcessTreeIds(process.Id))
            {
                if (processId == process.Id)
                    continue;
                try
                {
                    using Process child = Process.GetProcessById(processId);
                    if (child.HasExited)
                        continue;
                    if (AssignProcessToJobObject(job, child.Handle))
                        assignedDescendants++;
                    else if (!child.HasExited)
                        failedDescendants++;
                }
                catch (ArgumentException)
                {
                    // The process ID disappeared between the process-tree snapshot and attachment.
                }
                catch (InvalidOperationException)
                {
                    // Process exited while its state/handle was being inspected.
                }
                catch
                {
                    failedDescendants++;
                }
            }

            string profileName = balanced ? "Balanced" : "Laptop Safe";
            status = $"Windows Job Object hard CPU cap active: {rate / 100.0:F2}% of total machine capacity ({profileName}); existing descendants assigned={assignedDescendants}, assignment failures={failedDescendants}; future descendants inherit job membership.";
            return new PhotogrammetryJobCpuLimiter(job, assignedDescendants, failedDescendants);
        }
        catch (Exception ex)
        {
            job.Dispose();
            status += " " + ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    public void Dispose() => _job.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectCpuRateControlInformation
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateJobObjectW")]
    private static extern SafeFileHandle CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref JobObjectCpuRateControlInformation information, uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}
