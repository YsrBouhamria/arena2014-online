#nullable disable
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Arena2014;

/// <summary>A Windows job whose processes end when its last handle closes: when this program ends, however it ends. For the
/// server: a launcher that crashed or was killed used to leave it running hidden, with its port open to the network.</summary>
internal static class Job
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Limits // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (winnt.h)
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; // IO_COUNTERS
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr security, string name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int what, ref Limits limits, int size);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    public static IntPtr Create()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        var limits = new Limits { LimitFlags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<Limits>()); // JobObjectExtendedLimitInformation
        return job;
    }

    /// <summary>False: Windows refused (the process then simply lives on as before).</summary>
    public static bool Add(IntPtr job, Process process)
    {
        try { return AssignProcessToJobObject(job, process.Handle); }
        catch (InvalidOperationException) { return false; } // (it ended already)
    }

    public static void Close(IntPtr job) => CloseHandle(job); // (tests: what the end of this program does)
}
