using System.Runtime.InteropServices;

namespace Seastrap.Utility
{
    public enum PresetRecommendation
    {
        None,
        Performance,
        Quality
    }

    /// <summary>
    /// A very small machine-spec probe used to suggest a FastFlag preset.
    /// Deliberately avoids WMI (and the System.Management dependency): total
    /// RAM comes from the Win32 GlobalMemoryStatusEx call and the core count
    /// from Environment.ProcessorCount.
    /// </summary>
    public static class MachineSpecs
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        /// <summary>
        /// Total physical memory in bytes, or 0 if it could not be determined.
        /// </summary>
        public static ulong TotalPhysicalMemory
        {
            get
            {
                var status = new MEMORYSTATUSEX
                {
                    dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
                };

                if (GlobalMemoryStatusEx(ref status))
                    return status.ullTotalPhys;

                return 0;
            }
        }

        public static int ProcessorCount => Environment.ProcessorCount;

        /// <summary>
        /// Recommend a one-click FastFlag preset for this machine:
        /// - 8 GB of RAM or less, or 4 cores or fewer: the performance preset.
        /// - 16 GB of RAM or more, and 8 cores or more: the quality preset.
        /// - anything in between: no recommendation.
        ///
        /// The RAM cut-offs are slightly generous because the reported total
        /// is always a little below the marketed size (a "16 GB" machine
        /// reports roughly 15.9 GiB of usable total).
        /// </summary>
        public static PresetRecommendation GetFastFlagRecommendation()
        {
            double totalRamGiB = TotalPhysicalMemory / 1024.0 / 1024.0 / 1024.0;
            int cores = ProcessorCount;

            if ((totalRamGiB > 0 && totalRamGiB <= 9) || cores <= 4)
                return PresetRecommendation.Performance;

            if (totalRamGiB >= 15 && cores >= 8)
                return PresetRecommendation.Quality;

            return PresetRecommendation.None;
        }
    }
}
