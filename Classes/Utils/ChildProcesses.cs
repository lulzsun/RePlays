using System;
using System.Diagnostics;
#if WINDOWS
using System.Runtime.InteropServices;
#else
using System.Collections.Generic;
#endif

namespace RePlays.Utils {
    /// <summary>
    ///  The helper programs (ffmpeg, ffprobe) that must not outlive RePlays: a long one would
    ///  otherwise keep running, and writing its file, after an exit from the tray.
    /// </summary>
    public static class ChildProcesses {
        /// <summary> Starts a program that ends with RePlays, however RePlays ends. </summary>
        public static Process Start(ProcessStartInfo startInfo) {
            var process = Process.Start(startInfo);
            Add(process);
            return process;
        }

#if WINDOWS
        // Windows ends the processes of this job when its last handle closes, which is when
        // RePlays is gone: a crash and the kill that ends Program.Main included
        static readonly IntPtr job = CreateJob();

        /// <summary> Makes a started program end with RePlays. </summary>
        public static void Add(Process process) {
            try {
                if (job == IntPtr.Zero || !AssignProcessToJobObject(job, process.Handle)) {
                    Logger.WriteLine($"Could not tie process {process.Id} to RePlays, error {Marshal.GetLastWin32Error()}");
                }
            }
            catch (Exception ex) {
                // one that is over already has nothing left to end
                Logger.WriteLine($"Could not tie a process to RePlays: {ex.Message}");
            }
        }

        static IntPtr CreateJob() {
            var handle = CreateJobObject(IntPtr.Zero, null);
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (handle == IntPtr.Zero || !SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>())) {
                Logger.WriteLine($"Could not create the job for child processes, error {Marshal.GetLastWin32Error()}");
                return IntPtr.Zero;
            }
            return handle;
        }

        const int JobObjectExtendedLimitInformation = 9;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION {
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
        struct IO_COUNTERS {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
#else
        static readonly List<Process> running = [];

        static ChildProcesses() {
            // Quit ends RePlays with Environment.Exit, which comes through here, as does a SIGTERM
            AppDomain.CurrentDomain.ProcessExit += (_, _) => {
                lock (running) {
                    foreach (var process in running) {
                        try {
                            process.Kill(true);
                        }
                        catch (Exception) {
                            // over already
                        }
                    }
                }
            };
        }

        /// <summary> Makes a started program end with RePlays. </summary>
        public static void Add(Process process) {
            lock (running) {
                running.RemoveAll(IsOver);
                running.Add(process);
            }
        }

        static bool IsOver(Process process) {
            try {
                return process.HasExited;
            }
            catch (InvalidOperationException) {
                // disposed by the one that started it, after it was over
                return true;
            }
        }
#endif
    }
}
