using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Sift.VisualStudio.Core
{
    /// <summary>
    /// A Windows Job object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE. A process assigned to it dies
    /// when the job handle closes, which also happens when VS exits or crashes (the OS closes the
    /// handle), so the engine can never outlive VS. Off Windows (unit tests) it degrades to
    /// Process.Kill.
    /// </summary>
    internal sealed class ProcessTree : IDisposable
    {
        private IntPtr _job = IntPtr.Zero;

        private static bool IsWindows { get { return Environment.OSVersion.Platform == PlatformID.Win32NT; } }

        /// <summary>True when a job object was created and configured.</summary>
        public bool HasJob { get { return _job != IntPtr.Zero; } }

        public ProcessTree()
        {
            if (!IsWindows) return;
            try
            {
                IntPtr job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return;

                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                IntPtr ptr = Marshal.AllocHGlobal(length);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    if (SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)length))
                        _job = job;
                    else
                        CloseHandle(job);
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch { _job = IntPtr.Zero; }
        }

        public void Assign(Process p)
        {
            if (_job == IntPtr.Zero) return;
            try { AssignProcessToJobObject(_job, p.Handle); } catch { }
        }

        /// <summary>Kills the process (and anything in the job). Safe to call repeatedly.</summary>
        public void Kill(Process p)
        {
            try { if (!p.HasExited) p.Kill(); } catch { }
            CloseJob(); // KILL_ON_JOB_CLOSE terminates anything left in the job
        }

        public void Dispose() { CloseJob(); }

        private void CloseJob()
        {
            IntPtr j = _job;
            _job = IntPtr.Zero;
            if (j != IntPtr.Zero) CloseHandle(j);
        }

        // ---- P/Invoke ----
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int jobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
