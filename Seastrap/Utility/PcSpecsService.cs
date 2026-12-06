using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;

using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Seastrap.Utility
{
    // ------------------------------------------------------------------
    // Data model. Every field is nullable / zero-able: a missing value
    // means "could not be determined" and the UI shows an em dash.
    //
    // Privacy: this service deliberately never reads serial numbers,
    // UUIDs, asset tags, MAC addresses, IP addresses, the computer
    // name, or the registered owner. Those values are not merely
    // hidden by the UI; they are never collected in the first place,
    // so they cannot leak into the copy-to-clipboard summary either.
    // ------------------------------------------------------------------

    public sealed class PcSpecsSnapshot
    {
        public CpuSpecs Cpu { get; set; } = new();
        public List<GpuSpecs> Gpus { get; set; } = new();
        public MemorySpecs Memory { get; set; } = new();
        public StorageSpecs Storage { get; set; } = new();
        public List<DisplaySpecs> Displays { get; set; } = new();
        public BoardSpecs Board { get; set; } = new();
        public OsSpecs Os { get; set; } = new();
        public DirectXSpecs DirectX { get; set; } = new();
        public List<NetworkSpecs> Networks { get; set; } = new();
        public BatterySpecs Battery { get; set; } = new();
    }

    public sealed class CacheSpecs
    {
        public int Level { get; set; }
        public long TotalBytes { get; set; }
        public long PerInstanceBytes { get; set; }
        public int InstanceCount { get; set; }
    }

    public sealed class CpuSpecs
    {
        public string? Name { get; set; }
        public string? Vendor { get; set; }
        public string? Socket { get; set; }
        public string? Architecture { get; set; }
        public int? PhysicalCores { get; set; }
        public int? PerformanceCores { get; set; }
        public int? EfficiencyCores { get; set; }
        public int? LogicalProcessors { get; set; }
        public int? Sockets { get; set; }
        public int? NumaNodes { get; set; }
        public int? BaseClockMhz { get; set; }
        public int? MaxClockMhz { get; set; }
        public int? CurrentClockMhz { get; set; }
        public List<CacheSpecs> Caches { get; set; } = new();
    }

    public sealed class GpuSpecs
    {
        public string? Name { get; set; }
        public string? Provider { get; set; }
        public ulong? VramBytes { get; set; }
        public string? DriverVersion { get; set; }
        public DateTime? DriverDate { get; set; }
        public string? DriverDateRaw { get; set; }
        public bool IsActiveDisplayAdapter { get; set; }
    }

    public sealed class MemoryModuleSpecs
    {
        public string? Locator { get; set; }
        public ulong? SizeBytes { get; set; }
        public string? MemoryType { get; set; }
        public string? FormFactor { get; set; }
        public int? RatedSpeedMts { get; set; }
        public int? ConfiguredSpeedMts { get; set; }
        public int? ConfiguredVoltageMv { get; set; }
        public string? Manufacturer { get; set; }
        public string? PartNumber { get; set; }
    }

    public sealed class MemorySpecs
    {
        public ulong? TotalBytes { get; set; }
        public ulong? UsedBytes { get; set; }
        public ulong? AvailableBytes { get; set; }
        public int? LoadPercent { get; set; }
        public ulong? CommitLimitBytes { get; set; }
        public ulong? CommitAvailableBytes { get; set; }
        public int? SlotCount { get; set; }
        public ulong? MaxCapacityBytes { get; set; }
        public List<MemoryModuleSpecs> Modules { get; set; } = new();
    }

    public sealed class VolumeSpecs
    {
        public string Name { get; set; } = string.Empty; // e.g. "C:\"
        public string? Label { get; set; }
        public string? FileSystem { get; set; }
        public string DriveType { get; set; } = string.Empty;
        public long? TotalBytes { get; set; }
        public long? FreeBytes { get; set; }
        public int? PhysicalDiskNumber { get; set; }
    }

    public sealed class PhysicalDiskSpecs
    {
        public int? DiskNumber { get; set; }
        public string? Model { get; set; }
        public string? FirmwareRevision { get; set; }
        public string? BusType { get; set; }
        public bool? IncursSeekPenalty { get; set; }
        public bool? TrimEnabled { get; set; }
        public bool IsRemovable { get; set; }
        public long? SizeBytes { get; set; }
        public List<VolumeSpecs> Volumes { get; set; } = new();
    }

    public sealed class StorageSpecs
    {
        public List<PhysicalDiskSpecs> Disks { get; set; } = new();
        public List<VolumeSpecs> UnmappedVolumes { get; set; } = new();
    }

    public sealed class DisplaySpecs
    {
        public string? MonitorName { get; set; }
        public string? AdapterName { get; set; }
        public bool IsPrimary { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public int? RefreshRateHz { get; set; }
        public int? BitsPerPixel { get; set; }
        public int? PositionX { get; set; }
        public int? PositionY { get; set; }
        public int? ScalingPercent { get; set; }
    }

    public sealed class BoardSpecs
    {
        public string? SystemManufacturer { get; set; }
        public string? SystemProduct { get; set; }
        public string? SystemFamily { get; set; }
        public string? ChassisType { get; set; }
        public string? BoardManufacturer { get; set; }
        public string? BoardProduct { get; set; }
        public string? BoardVersion { get; set; }
        public string? BiosVendor { get; set; }
        public string? BiosVersion { get; set; }
        public string? BiosReleaseDate { get; set; }
    }

    public sealed class OsSpecs
    {
        public string? ProductName { get; set; }
        public string? EditionId { get; set; }
        public string? DisplayVersion { get; set; }
        public string? Build { get; set; }
        public DateTime? InstallDate { get; set; }
        public TimeSpan? Uptime { get; set; }
        public string? Architecture { get; set; }
        public string? UiLanguage { get; set; }
    }

    public sealed class DirectXSpecs
    {
        public string? RegistryVersion { get; set; }
        public int? D3D11FeatureLevel { get; set; }
        public int? D3D12FeatureLevel { get; set; }
        public bool UsedWarpFallback { get; set; }
    }

    public sealed class NetworkSpecs
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string InterfaceType { get; set; } = string.Empty;
        public bool IsUp { get; set; }
        public long? LinkSpeedBitsPerSecond { get; set; }
        public bool HasIpv4 { get; set; }
        public bool HasIpv6 { get; set; }
        public bool HasGateway { get; set; }
        public bool HasDns { get; set; }
    }

    public sealed class BatterySpecs
    {
        // null = unknown, false = no battery installed
        public bool? HasBattery { get; set; }
        public int? ChargePercent { get; set; }
        public bool? IsCharging { get; set; }
        public bool? IsAcConnected { get; set; }
        public TimeSpan? RemainingTime { get; set; }
        public TimeSpan? FullLifeTime { get; set; }
    }

    /// <summary>
    /// Collects detailed PC specifications without any extra dependency:
    /// System.Management (WMI) is not referenced by this project, so
    /// everything here comes from the registry, documented Win32 APIs
    /// (GlobalMemoryStatusEx, GetLogicalProcessorInformationEx,
    /// EnumDisplayDevices/Settings, GetSystemPowerStatus,
    /// IOCTL_STORAGE_QUERY_PROPERTY, D3D11/D3D12 device creation),
    /// the raw SMBIOS table (GetSystemFirmwareTable), DriveInfo, and
    /// NetworkInterface.
    ///
    /// Each section is collected on a background thread with its own
    /// timeout, so one slow source (a sleeping disk, a stale network
    /// drive) can never hang the settings page; that section simply
    /// comes back empty and is shown with em dashes.
    /// </summary>
    public static class PcSpecsService
    {
        private const string LogIdent = "PcSpecsService";
        private const int SectionTimeoutMs = 5000;
        private const int StorageTimeoutMs = 8000;

        public static async Task<PcSpecsSnapshot> CollectAsync()
        {
            var cpu = RunWithTimeout(CollectCpu, new CpuSpecs(), SectionTimeoutMs);
            var gpus = RunWithTimeout(CollectGpus, new List<GpuSpecs>(), SectionTimeoutMs);
            var memory = RunWithTimeout(CollectMemory, new MemorySpecs(), SectionTimeoutMs);
            var storage = RunWithTimeout(CollectStorage, new StorageSpecs(), StorageTimeoutMs);
            var displays = RunWithTimeout(CollectDisplays, new List<DisplaySpecs>(), SectionTimeoutMs);
            var board = RunWithTimeout(CollectBoard, new BoardSpecs(), SectionTimeoutMs);
            var os = RunWithTimeout(CollectOs, new OsSpecs(), SectionTimeoutMs);
            var directX = RunWithTimeout(CollectDirectX, new DirectXSpecs(), SectionTimeoutMs);
            var networks = RunWithTimeout(CollectNetworks, new List<NetworkSpecs>(), SectionTimeoutMs);
            var battery = RunWithTimeout(CollectBattery, new BatterySpecs(), SectionTimeoutMs);

            await Task.WhenAll(cpu, gpus, memory, storage, displays, board, os, directX, networks, battery);

            return new PcSpecsSnapshot
            {
                Cpu = cpu.Result,
                Gpus = gpus.Result,
                Memory = memory.Result,
                Storage = storage.Result,
                Displays = displays.Result,
                Board = board.Result,
                Os = os.Result,
                DirectX = directX.Result,
                Networks = networks.Result,
                Battery = battery.Result
            };
        }

        private static async Task<T> RunWithTimeout<T>(Func<T> collect, T fallback, int timeoutMs)
        {
            var task = Task.Run(() =>
            {
                try
                {
                    return collect();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LogIdent, "A PC specs section failed to collect");
                    App.Logger.WriteException(LogIdent, ex);
                    return fallback;
                }
            });

            var finished = await Task.WhenAny(task, Task.Delay(timeoutMs));

            if (finished == task)
                return task.Result;

            // The abandoned collector keeps running in the background
            // until its blocking call returns; observe its exception so
            // it cannot surface as an unobserved task exception, and
            // show the section as unknown instead of hanging the page.
            _ = task.ContinueWith(
                t => App.Logger.WriteException(LogIdent, t.Exception!),
                TaskContinuationOptions.OnlyOnFaulted);

            App.Logger.WriteLine(LogIdent, $"A PC specs section timed out after {timeoutMs} ms");
            return fallback;
        }

        private static T Safe<T>(Func<T> read, T fallback)
        {
            try
            {
                return read();
            }
            catch
            {
                return fallback;
            }
        }

        // --------------------------------------------------------------
        // Small shared helpers
        // --------------------------------------------------------------

        private static readonly string[] PlaceholderValues =
        {
            "unknown", "not specified", "not applicable", "n/a", "none",
            "to be filled by o.e.m.", "default string", "system product name",
            "system manufacturer", "system version", "0123456789"
        };

        /// <summary>
        /// Trims a firmware/registry string and rejects the placeholder
        /// values OEMs commonly leave in SMBIOS and the registry.
        /// </summary>
        private static string? Clean(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();

            if (cleaned.Length == 0 || cleaned.Length > 200)
                return null;

            if (PlaceholderValues.Contains(cleaned.ToLowerInvariant()))
                return null;

            return cleaned;
        }

        private static string? RegistryString(string keyPath, string valueName)
        {
            return Safe(() =>
            {
                using var key = Registry.LocalMachine.OpenSubKey(keyPath);
                return Clean(key?.GetValue(valueName) as string);
            }, null);
        }

        private static object? RegistryValue(string keyPath, string valueName)
        {
            return Safe(() =>
            {
                using var key = Registry.LocalMachine.OpenSubKey(keyPath);
                return key?.GetValue(valueName);
            }, null);
        }

        // --------------------------------------------------------------
        // CPU
        // --------------------------------------------------------------

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLogicalProcessorInformationEx(
            int relationshipType, byte[]? buffer, ref uint returnedLength);

        [DllImport("powrprof.dll")]
        private static extern uint CallNtPowerInformation(
            int informationLevel, IntPtr inputBuffer, uint inputBufferLength,
            byte[] outputBuffer, uint outputBufferLength);

        private static CpuSpecs CollectCpu()
        {
            var cpu = new CpuSpecs
            {
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                LogicalProcessors = Environment.ProcessorCount
            };

            const string cpuKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";
            cpu.Name = RegistryString(cpuKey, "ProcessorNameString");
            cpu.Vendor = RegistryString(cpuKey, "VendorIdentifier");

            if (RegistryValue(cpuKey, "~MHz") is int mhz && mhz > 0)
                cpu.BaseClockMhz = mhz;

            Safe(() => FillCpuTopology(cpu), false);
            Safe(() => FillCpuPowerInfo(cpu), false);

            // SMBIOS type 4 fills in the socket and acts as a fallback
            // for the clock figures (its "max speed" is the rated
            // maximum, its "current speed" is usually the base clock).
            var smbios = GetSmbiosStructures();
            var processor = smbios.FirstOrDefault(s => s.Type == 4);

            if (processor is not null)
            {
                cpu.Socket ??= Clean(processor.GetString(0x04));
                cpu.Name ??= Clean(processor.GetString(0x10));
                cpu.Vendor ??= Clean(processor.GetString(0x07));

                if (processor.GetWord(0x14) is int maxSpeed and > 0 and < 0xFFFF)
                    cpu.MaxClockMhz ??= maxSpeed;

                if (processor.GetWord(0x16) is int currentSpeed and > 0 and < 0xFFFF)
                    cpu.BaseClockMhz ??= currentSpeed;

                if (cpu.PhysicalCores is null && processor.GetByte(0x23) is int cores and > 0 and < 0xFF)
                    cpu.PhysicalCores = cores;

                if (processor.GetByte(0x25) is int threads and > 0 and < 0xFF)
                    cpu.LogicalProcessors ??= threads;
            }

            int socketCount = smbios.Count(s => s.Type == 4);
            if (cpu.Sockets is null && socketCount > 0)
                cpu.Sockets = socketCount;

            return cpu;
        }

        private static bool FillCpuTopology(CpuSpecs cpu)
        {
            // RelationAll = 0xFFFF returns every relationship type.
            uint length = 0;
            GetLogicalProcessorInformationEx(0xFFFF, null, ref length);

            if (length == 0)
                return false;

            var buffer = new byte[length];

            if (!GetLogicalProcessorInformationEx(0xFFFF, buffer, ref length))
                return false;

            int physicalCores = 0;
            int logical = 0;
            int sockets = 0;
            int numaNodes = 0;
            var efficiencyClasses = new List<int>();
            var caches = new Dictionary<int, CacheSpecs>();

            int offset = 0;

            while (offset + 8 <= length)
            {
                int relationship = BitConverter.ToInt32(buffer, offset);
                int size = BitConverter.ToInt32(buffer, offset + 4);

                if (size < 8 || offset + size > length)
                    break;

                switch (relationship)
                {
                    case 0: // RelationProcessorCore
                    {
                        physicalCores++;
                        efficiencyClasses.Add(buffer[offset + 9]);

                        int groupCount = BitConverter.ToUInt16(buffer, offset + 30);
                        int maskOffset = offset + 32;

                        for (int i = 0; i < groupCount && maskOffset + IntPtr.Size <= offset + size; i++)
                        {
                            ulong mask = IntPtr.Size == 8
                                ? BitConverter.ToUInt64(buffer, maskOffset)
                                : BitConverter.ToUInt32(buffer, maskOffset);
                            logical += BitOperations.PopCount(mask);
                            maskOffset += IntPtr.Size + 8; // GROUP_AFFINITY
                        }

                        break;
                    }
                    case 1: // RelationNumaNode
                        numaNodes++;
                        break;
                    case 2: // RelationCache
                    {
                        int level = buffer[offset + 8];
                        long cacheSize = BitConverter.ToUInt32(buffer, offset + 12);

                        if (level is >= 1 and <= 4 && cacheSize > 0)
                        {
                            if (!caches.TryGetValue(level, out var cache))
                            {
                                cache = new CacheSpecs { Level = level };
                                caches[level] = cache;
                            }

                            cache.TotalBytes += cacheSize;
                            cache.PerInstanceBytes = Math.Max(cache.PerInstanceBytes, cacheSize);
                            cache.InstanceCount++;
                        }

                        break;
                    }
                    case 3: // RelationProcessorPackage
                        sockets++;
                        break;
                }

                offset += size;
            }

            if (physicalCores > 0)
                cpu.PhysicalCores = physicalCores;

            if (logical > 0)
                cpu.LogicalProcessors = logical;

            if (sockets > 0)
                cpu.Sockets = sockets;

            if (numaNodes > 0)
                cpu.NumaNodes = numaNodes;

            // Hybrid CPUs report more than one efficiency class; the
            // highest class is the performance cores.
            var distinctClasses = efficiencyClasses.Distinct().ToList();

            if (distinctClasses.Count > 1)
            {
                int highest = distinctClasses.Max();
                cpu.PerformanceCores = efficiencyClasses.Count(c => c == highest);
                cpu.EfficiencyCores = efficiencyClasses.Count(c => c != highest);
            }

            cpu.Caches = caches.Values.OrderBy(c => c.Level).ToList();
            return true;
        }

        private static bool FillCpuPowerInfo(CpuSpecs cpu)
        {
            // ProcessorInformation (11): one 24-byte record per logical
            // processor: Number, MaxMhz, CurrentMhz, MhzLimit,
            // MaxIdleState, CurrentIdleState. MaxMhz is the maximum
            // P-state clock, which on modern CPUs is the boost clock.
            int count = Math.Max(1, Environment.ProcessorCount);
            var buffer = new byte[count * 24];

            uint status = CallNtPowerInformation(11, IntPtr.Zero, 0, buffer, (uint)buffer.Length);

            if (status != 0)
                return false;

            int maxMhz = 0;
            int currentMhz = 0;

            for (int i = 0; i < count; i++)
            {
                maxMhz = Math.Max(maxMhz, BitConverter.ToInt32(buffer, i * 24 + 4));
                currentMhz = Math.Max(currentMhz, BitConverter.ToInt32(buffer, i * 24 + 8));
            }

            if (maxMhz > 0)
                cpu.MaxClockMhz = maxMhz;

            if (currentMhz > 0)
                cpu.CurrentClockMhz = currentMhz;

            return true;
        }

        // --------------------------------------------------------------
        // SMBIOS (raw firmware table; no WMI needed)
        // --------------------------------------------------------------

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetSystemFirmwareTable(
            uint firmwareTableProviderSignature, uint firmwareTableId,
            byte[]? buffer, uint bufferSize);

        private sealed class SmbiosStructure
        {
            public int Type { get; set; }
            public byte[] Formatted { get; set; } = Array.Empty<byte>();
            public List<string> Strings { get; set; } = new();

            public int? GetByte(int offset) =>
                offset < Formatted.Length ? Formatted[offset] : null;

            public int? GetWord(int offset) =>
                offset + 1 < Formatted.Length ? BitConverter.ToUInt16(Formatted, offset) : null;

            public uint? GetDword(int offset) =>
                offset + 3 < Formatted.Length ? BitConverter.ToUInt32(Formatted, offset) : null;

            public ulong? GetQword(int offset) =>
                offset + 7 < Formatted.Length ? BitConverter.ToUInt64(Formatted, offset) : null;

            public string? GetString(int offset)
            {
                int? index = GetByte(offset);

                if (index is null or 0 || index > Strings.Count)
                    return null;

                return Strings[index.Value - 1];
            }
        }

        private static List<SmbiosStructure>? _smbiosCache;
        private static readonly object SmbiosLock = new();

        private static List<SmbiosStructure> GetSmbiosStructures()
        {
            lock (SmbiosLock)
            {
                if (_smbiosCache is not null)
                    return _smbiosCache;

                _smbiosCache = Safe(ParseSmbios, new List<SmbiosStructure>());
                return _smbiosCache;
            }
        }

        private static List<SmbiosStructure> ParseSmbios()
        {
            var structures = new List<SmbiosStructure>();

            // 'RSMB' raw SMBIOS provider.
            const uint provider = 0x52534D42;
            uint size = GetSystemFirmwareTable(provider, 0, null, 0);

            if (size < 8 || size > 4 * 1024 * 1024)
                return structures;

            var buffer = new byte[size];

            if (GetSystemFirmwareTable(provider, 0, buffer, size) != size)
                return structures;

            // RawSMBIOSData header: 4 version bytes + DWORD table length.
            uint tableLength = BitConverter.ToUInt32(buffer, 4);
            int offset = 8;
            int end = (int)Math.Min(size, 8 + tableLength);

            while (offset + 4 <= end)
            {
                int type = buffer[offset];
                int formattedLength = buffer[offset + 1];

                if (formattedLength < 4 || offset + formattedLength > end)
                    break;

                var structure = new SmbiosStructure
                {
                    Type = type,
                    Formatted = buffer.AsSpan(offset, formattedLength).ToArray()
                };

                // The string-set follows the formatted area: a run of
                // NUL-terminated strings closed by an extra NUL.
                int stringOffset = offset + formattedLength;

                while (stringOffset < end && buffer[stringOffset] != 0)
                {
                    int stringEnd = Array.IndexOf(buffer, (byte)0, stringOffset, end - stringOffset);

                    if (stringEnd < 0)
                    {
                        stringOffset = end;
                        break;
                    }

                    structure.Strings.Add(Encoding.ASCII.GetString(buffer, stringOffset, stringEnd - stringOffset));
                    stringOffset = stringEnd + 1;
                }

                structures.Add(structure);

                // Skip the terminating extra NUL.
                offset = stringOffset + 1;

                if (type == 127) // end-of-table
                    break;
            }

            return structures;
        }

        // --------------------------------------------------------------
        // GPU + DirectX
        // --------------------------------------------------------------

        private static List<GpuSpecs> CollectGpus()
        {
            var gpus = new List<GpuSpecs>();

            // Display adapter class key; one numbered subkey per adapter.
            const string classKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

            Safe(() =>
            {
                using var root = Registry.LocalMachine.OpenSubKey(classKey);

                if (root is null)
                    return false;

                foreach (string subKeyName in root.GetSubKeyNames().OrderBy(n => n))
                {
                    if (!int.TryParse(subKeyName, out _))
                        continue;

                    using var adapter = root.OpenSubKey(subKeyName);

                    if (adapter is null)
                        continue;

                    string? name = Clean(adapter.GetValue("DriverDesc") as string);

                    if (name is null)
                        continue;

                    var gpu = new GpuSpecs
                    {
                        Name = name,
                        Provider = Clean(adapter.GetValue("ProviderName") as string),
                        DriverVersion = Clean(adapter.GetValue("DriverVersion") as string),
                        DriverDateRaw = Clean(adapter.GetValue("DriverDate") as string)
                    };

                    // qwMemorySize is the 64-bit VRAM size; the older
                    // DWORD MemorySize wraps past 4 GB, so prefer qw.
                    if (adapter.GetValue("HardwareInformation.qwMemorySize") is long qw && qw > 0)
                        gpu.VramBytes = (ulong)qw;
                    else if (adapter.GetValue("HardwareInformation.MemorySize") is int mem && mem != 0)
                        gpu.VramBytes = (uint)mem;

                    if (gpu.DriverDateRaw is not null &&
                        DateTime.TryParse(gpu.DriverDateRaw, CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var parsed))
                    {
                        gpu.DriverDate = parsed;
                    }

                    // The same adapter can appear more than once after
                    // driver reinstalls; keep one entry per model +
                    // driver version.
                    if (!gpus.Any(g => g.Name == gpu.Name && g.DriverVersion == gpu.DriverVersion))
                        gpus.Add(gpu);
                }

                return true;
            }, false);

            // Mark which adapters are actually driving a display.
            var activeNames = Safe(GetActiveAdapterNames, new List<string>());

            foreach (var gpu in gpus)
            {
                // DriverDesc and the EnumDisplayDevices name usually
                // match exactly, but not always (suffixes differ), so
                // fall back to a containment check either way.
                if (gpu.Name is not null && activeNames.Any(active =>
                        string.Equals(active, gpu.Name, StringComparison.OrdinalIgnoreCase) ||
                        active.Contains(gpu.Name, StringComparison.OrdinalIgnoreCase) ||
                        gpu.Name.Contains(active, StringComparison.OrdinalIgnoreCase)))
                {
                    gpu.IsActiveDisplayAdapter = true;
                }
            }

            // Active adapters first, then by VRAM size.
            return gpus
                .OrderByDescending(g => g.IsActiveDisplayAdapter)
                .ThenByDescending(g => g.VramBytes ?? 0)
                .ToList();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAY_DEVICE
        {
            public uint cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceString;
            public uint StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceKey;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayDevices(
            string? deviceName, uint deviceIndex, ref DISPLAY_DEVICE displayDevice, uint flags);

        private static DISPLAY_DEVICE NewDisplayDevice() => new()
        {
            cb = (uint)Marshal.SizeOf<DISPLAY_DEVICE>(),
            DeviceName = string.Empty,
            DeviceString = string.Empty,
            DeviceID = string.Empty,
            DeviceKey = string.Empty
        };

        private static List<string> GetActiveAdapterNames()
        {
            var names = new List<string>();

            for (uint i = 0; ; i++)
            {
                var device = NewDisplayDevice();

                if (!EnumDisplayDevices(null, i, ref device, 0))
                    break;

                // DISPLAY_DEVICE_ATTACHED_TO_DESKTOP
                if ((device.StateFlags & 0x1) != 0 && Clean(device.DeviceString) is string name)
                    names.Add(name);
            }

            return names;
        }

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(
            IntPtr adapter, int driverType, IntPtr software, uint flags,
            int[]? featureLevels, uint featureLevelsCount, uint sdkVersion,
            out IntPtr device, out int featureLevel, out IntPtr immediateContext);

        [DllImport("d3d12.dll")]
        private static extern int D3D12CreateDevice(
            IntPtr adapter, int minimumFeatureLevel, ref Guid riid, out IntPtr device);

        private static DirectXSpecs CollectDirectX()
        {
            var directX = new DirectXSpecs
            {
                RegistryVersion = RegistryString(@"SOFTWARE\Microsoft\DirectX", "Version")
            };

            Safe(() =>
            {
                // D3D_DRIVER_TYPE_HARDWARE = 1, SDK version 7.
                int hr = D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0, null, 0, 7,
                    out IntPtr device, out int featureLevel, out IntPtr context);

                if (hr < 0)
                {
                    // D3D_DRIVER_TYPE_WARP = 5: software rasterizer, so
                    // the feature level says nothing about the GPU.
                    hr = D3D11CreateDevice(IntPtr.Zero, 5, IntPtr.Zero, 0, null, 0, 7,
                        out device, out featureLevel, out context);
                    directX.UsedWarpFallback = hr >= 0;
                }

                if (hr >= 0)
                {
                    directX.D3D11FeatureLevel = featureLevel;

                    if (context != IntPtr.Zero)
                        Marshal.Release(context);

                    if (device != IntPtr.Zero)
                        Marshal.Release(device);
                }

                return true;
            }, false);

            Safe(() =>
            {
                // Probe the highest D3D12 feature level the default
                // adapter accepts, newest first (12_2 down to 11_0).
                var iidD3D12Device = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");

                foreach (int level in new[] { 0xc200, 0xc100, 0xc000, 0xb100, 0xb000 })
                {
                    int hr = D3D12CreateDevice(IntPtr.Zero, level, ref iidD3D12Device, out IntPtr device);

                    if (hr < 0)
                        continue;

                    directX.D3D12FeatureLevel = level;

                    if (device != IntPtr.Zero)
                        Marshal.Release(device);

                    break;
                }

                return true;
            }, false);

            return directX;
        }

        // --------------------------------------------------------------
        // Memory
        // --------------------------------------------------------------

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

        private static MemorySpecs CollectMemory()
        {
            var memory = new MemorySpecs();

            // Reuse the existing probe for the total, and read the
            // rest (available / load / commit) from the same Win32
            // call MachineSpecs uses, without editing that file.
            ulong total = MachineSpecs.TotalPhysicalMemory;

            var status = new MEMORYSTATUSEX
            {
                dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
            };

            if (Safe(() => GlobalMemoryStatusEx(ref status), false))
            {
                if (total == 0)
                    total = status.ullTotalPhys;

                memory.AvailableBytes = status.ullAvailPhys;
                memory.LoadPercent = (int)status.dwMemoryLoad;
                memory.CommitLimitBytes = status.ullTotalPageFile;
                memory.CommitAvailableBytes = status.ullAvailPageFile;
            }

            if (total > 0)
            {
                memory.TotalBytes = total;

                if (memory.AvailableBytes is ulong available && available <= total)
                    memory.UsedBytes = total - available;
            }

            Safe(() => FillMemoryModules(memory), false);
            return memory;
        }

        private static bool FillMemoryModules(MemorySpecs memory)
        {
            var smbios = GetSmbiosStructures();

            // Type 16: physical memory array (slot count, max capacity).
            var array = smbios.FirstOrDefault(s => s.Type == 16);

            if (array is not null)
            {
                if (array.GetWord(0x0D) is int slots and > 0)
                    memory.SlotCount = slots;

                if (array.GetDword(0x07) is uint maxKb)
                {
                    if (maxKb == 0x80000000 && array.GetQword(0x0F) is ulong maxBytes and > 0)
                        memory.MaxCapacityBytes = maxBytes;
                    else if (maxKb > 0)
                        memory.MaxCapacityBytes = (ulong)maxKb * 1024;
                }
            }

            // Type 17: one structure per slot. The serial number
            // (0x18) and asset tag (0x19) are never read.
            foreach (var device in smbios.Where(s => s.Type == 17))
            {
                int? sizeWord = device.GetWord(0x0C);

                // 0 means the slot is empty; 0xFFFF means unknown.
                if (sizeWord is null or 0)
                    continue;

                var module = new MemoryModuleSpecs
                {
                    Locator = Clean(device.GetString(0x10)) ?? Clean(device.GetString(0x11)),
                    FormFactor = MemoryFormFactor(device.GetByte(0x0E)),
                    MemoryType = MemoryTypeName(device.GetByte(0x12)),
                    Manufacturer = Clean(device.GetString(0x17)),
                    PartNumber = Clean(device.GetString(0x1A))
                };

                if (sizeWord == 0x7FFF && device.GetDword(0x1C) is uint extendedMb and > 0)
                    module.SizeBytes = (ulong)extendedMb * 1024 * 1024;
                else if (sizeWord != 0xFFFF)
                {
                    // Bit 15 set: size is in KB, otherwise in MB.
                    module.SizeBytes = (sizeWord.Value & 0x8000) != 0
                        ? (ulong)(sizeWord.Value & 0x7FFF) * 1024
                        : (ulong)sizeWord.Value * 1024 * 1024;
                }

                module.RatedSpeedMts = MemorySpeed(device, 0x15, 0x54);
                module.ConfiguredSpeedMts = MemorySpeed(device, 0x20, 0x58);

                if (device.GetWord(0x26) is int voltageMv and > 0)
                    module.ConfiguredVoltageMv = voltageMv;

                memory.Modules.Add(module);
            }

            if (memory.SlotCount is null && memory.Modules.Count > 0)
                memory.SlotCount = smbios.Count(s => s.Type == 17);

            return true;
        }

        private static int? MemorySpeed(SmbiosStructure device, int wordOffset, int extendedOffset)
        {
            int? speed = device.GetWord(wordOffset);

            if (speed is null or 0)
                return null;

            if (speed == 0xFFFF)
            {
                // SMBIOS 3.3+ extended speed in MT/s.
                return device.GetDword(extendedOffset) is uint extended and > 0
                    ? (int)extended
                    : null;
            }

            return speed;
        }

        private static string? MemoryTypeName(int? type) => type switch
        {
            0x12 => "DDR",
            0x13 => "DDR2",
            0x18 => "DDR3",
            0x1A => "DDR4",
            0x1B => "LPDDR",
            0x1C => "LPDDR2",
            0x1D => "LPDDR3",
            0x1E => "LPDDR4",
            0x20 => "HBM",
            0x21 => "HBM2",
            0x22 => "DDR5",
            0x23 => "LPDDR5",
            0x24 => "LPDDR5X",
            _ => null
        };

        private static string? MemoryFormFactor(int? formFactor) => formFactor switch
        {
            0x09 => "DIMM",
            0x0C => "SO-DIMM",
            0x0D => "SRIMM",
            0x0E => "FB-DIMM",
            _ => null
        };

        // --------------------------------------------------------------
        // Storage
        //
        // Physical disks are probed with IOCTL_STORAGE_QUERY_PROPERTY
        // on \\.\PhysicalDriveN opened with no access rights, which
        // works without administrator rights for the descriptor, seek
        // penalty, and TRIM properties. SMART health data is
        // deliberately not attempted: it generally needs elevation
        // and vendor-specific attribute tables, so there is no safe,
        // dependency-free way to report a trustworthy health figure.
        // The serial-number offset in the device descriptor is never
        // followed.
        // --------------------------------------------------------------

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
            uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle device, uint ioControlCode,
            byte[]? inBuffer, uint inBufferSize,
            byte[]? outBuffer, uint outBufferSize,
            out uint bytesReturned, IntPtr overlapped);

        private const uint IoctlStorageQueryProperty = 0x002D1400;
        private const uint IoctlDiskGetLengthInfo = 0x0007405C;
        private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

        private static StorageSpecs CollectStorage()
        {
            var storage = new StorageSpecs();
            var volumes = CollectVolumes();

            for (int diskNumber = 0; diskNumber < 32; diskNumber++)
            {
                var disk = Safe(() => ProbePhysicalDisk(diskNumber), null);

                if (disk is not null)
                    storage.Disks.Add(disk);
            }

            if (storage.Disks.Count == 0)
                Safe(() => FillDisksFromRegistry(storage), false);

            foreach (var volume in volumes)
            {
                var disk = storage.Disks.FirstOrDefault(
                    d => d.DiskNumber is not null && d.DiskNumber == volume.PhysicalDiskNumber);

                if (disk is not null)
                    disk.Volumes.Add(volume);
                else
                    storage.UnmappedVolumes.Add(volume);
            }

            foreach (var disk in storage.Disks)
                disk.Volumes = disk.Volumes.OrderBy(v => v.Name).ToList();

            storage.UnmappedVolumes = storage.UnmappedVolumes.OrderBy(v => v.Name).ToList();
            return storage;
        }

        private static List<VolumeSpecs> CollectVolumes()
        {
            var volumes = new List<VolumeSpecs>();

            foreach (var drive in DriveInfo.GetDrives())
            {
                var volume = new VolumeSpecs
                {
                    Name = drive.Name,
                    DriveType = drive.DriveType.ToString()
                };

                // Never query the size of a network drive: a stale
                // mapping can block for a very long time. The section
                // timeout is the backstop for everything else.
                if (drive.DriveType != DriveType.Network)
                {
                    Safe(() =>
                    {
                        if (!drive.IsReady)
                            return false;

                        volume.Label = Clean(drive.VolumeLabel);
                        volume.FileSystem = Clean(drive.DriveFormat);
                        volume.TotalBytes = drive.TotalSize;
                        volume.FreeBytes = drive.AvailableFreeSpace;
                        return true;
                    }, false);

                    volume.PhysicalDiskNumber = Safe(
                        () => GetVolumeDiskNumber(drive.Name), null);
                }

                volumes.Add(volume);
            }

            return volumes;
        }

        private static int? GetVolumeDiskNumber(string driveName)
        {
            // "\\.\C:" (no trailing backslash) opens the volume.
            string path = @"\\.\" + driveName.TrimEnd('\\');

            using var handle = CreateFile(path, 0, 0x1 | 0x2, IntPtr.Zero, 3, 0, IntPtr.Zero);

            if (handle.IsInvalid)
                return null;

            // VOLUME_DISK_EXTENTS: DWORD count, then 24-byte extents.
            var buffer = new byte[8 + 16 * 24];

            if (!DeviceIoControl(handle, IoctlVolumeGetVolumeDiskExtents,
                    null, 0, buffer, (uint)buffer.Length, out uint returned, IntPtr.Zero))
            {
                return null;
            }

            if (returned < 8 + 24 || BitConverter.ToUInt32(buffer, 0) == 0)
                return null;

            // First extent's DiskNumber (a spanned volume reports
            // more; the first disk is where it is listed).
            return (int)BitConverter.ToUInt32(buffer, 8);
        }

        private static PhysicalDiskSpecs? ProbePhysicalDisk(int diskNumber)
        {
            using var handle = CreateFile($@"\\.\PhysicalDrive{diskNumber}",
                0, 0x1 | 0x2, IntPtr.Zero, 3, 0, IntPtr.Zero);

            if (handle.IsInvalid)
                return null;

            var descriptor = QueryStorageProperty(handle, 0, 1024); // StorageDeviceProperty

            if (descriptor is null || descriptor.Length < 36)
                return null;

            var disk = new PhysicalDiskSpecs
            {
                DiskNumber = diskNumber,
                IsRemovable = descriptor[10] != 0,
                BusType = BusTypeName(BitConverter.ToInt32(descriptor, 28))
            };

            string? vendor = DescriptorString(descriptor, 12);
            string? product = DescriptorString(descriptor, 16);
            disk.FirmwareRevision = DescriptorString(descriptor, 20);
            // Offset 24 is SerialNumberOffset: intentionally not read.

            disk.Model = (vendor, product) switch
            {
                (not null, not null) when !product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase)
                    => $"{vendor} {product}",
                (_, not null) => product,
                (not null, _) => vendor,
                _ => null
            };

            // StorageDeviceSeekPenaltyProperty (7) distinguishes SSDs
            // (no seek penalty) from HDDs; StorageDeviceTrimProperty
            // (8) reports whether TRIM is enabled.
            var seekPenalty = QueryStorageProperty(handle, 7, 64);
            if (seekPenalty is { Length: > 8 })
                disk.IncursSeekPenalty = seekPenalty[8] != 0;

            var trim = QueryStorageProperty(handle, 8, 64);
            if (trim is { Length: > 8 })
                disk.TrimEnabled = trim[8] != 0;

            var lengthBuffer = new byte[8];
            if (DeviceIoControl(handle, IoctlDiskGetLengthInfo,
                    null, 0, lengthBuffer, (uint)lengthBuffer.Length,
                    out uint returned, IntPtr.Zero) && returned >= 8)
            {
                long size = BitConverter.ToInt64(lengthBuffer, 0);

                if (size > 0)
                    disk.SizeBytes = size;
            }

            return disk;
        }

        private static byte[]? QueryStorageProperty(SafeFileHandle handle, int propertyId, int bufferSize)
        {
            // STORAGE_PROPERTY_QUERY: PropertyId, QueryType (0 =
            // standard), one additional-parameters byte.
            var query = new byte[12];
            BitConverter.GetBytes(propertyId).CopyTo(query, 0);

            var buffer = new byte[bufferSize];

            if (!DeviceIoControl(handle, IoctlStorageQueryProperty,
                    query, (uint)query.Length, buffer, (uint)buffer.Length,
                    out uint returned, IntPtr.Zero) || returned == 0)
            {
                return null;
            }

            return buffer.AsSpan(0, (int)Math.Min(returned, buffer.Length)).ToArray();
        }

        private static string? DescriptorString(byte[] descriptor, int offsetField)
        {
            int offset = BitConverter.ToInt32(descriptor, offsetField);

            if (offset <= 0 || offset >= descriptor.Length)
                return null;

            int end = Array.IndexOf(descriptor, (byte)0, offset);

            if (end < 0)
                end = descriptor.Length;

            return Clean(Encoding.ASCII.GetString(descriptor, offset, end - offset));
        }

        private static string? BusTypeName(int busType) => busType switch
        {
            1 => "SCSI",
            2 => "ATAPI",
            3 => "ATA",
            7 => "USB",
            8 => "RAID",
            9 => "iSCSI",
            10 => "SAS",
            11 => "SATA",
            12 => "SD",
            13 => "MMC",
            14 => "Virtual",
            16 => "Storage Spaces",
            17 => "NVMe",
            18 => "SCM",
            19 => "UFS",
            _ => null
        };

        private static bool FillDisksFromRegistry(StorageSpecs storage)
        {
            // Fallback if no physical drive could be opened: the disk
            // service's enumeration still names the installed drives.
            const string enumKey = @"SYSTEM\CurrentControlSet\Services\disk\Enum";
            int count = RegistryValue(enumKey, "Count") is int c ? c : 0;

            for (int i = 0; i < count && i < 32; i++)
            {
                string? instancePath = RegistryString(enumKey, i.ToString());

                if (instancePath is null)
                    continue;

                string? friendlyName = RegistryString(
                    $@"SYSTEM\CurrentControlSet\Enum\{instancePath}", "FriendlyName");

                if (friendlyName is not null)
                {
                    storage.Disks.Add(new PhysicalDiskSpecs
                    {
                        DiskNumber = i,
                        Model = friendlyName
                    });
                }
            }

            return storage.Disks.Count > 0;
        }

        // --------------------------------------------------------------
        // Displays
        // --------------------------------------------------------------

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplaySettingsEx(
            string deviceName, int modeNum, byte[] devMode, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(
            IntPtr hdc, IntPtr clipRect, MonitorEnumProc callback, IntPtr data);

        private delegate bool MonitorEnumProc(
            IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public uint cbSize;
            public int rcMonitorLeft;
            public int rcMonitorTop;
            public int rcMonitorRight;
            public int rcMonitorBottom;
            public int rcWorkLeft;
            public int rcWorkTop;
            public int rcWorkRight;
            public int rcWorkBottom;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX monitorInfo);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(
            IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

        private static List<DisplaySpecs> CollectDisplays()
        {
            var displays = new List<DisplaySpecs>();
            var scalingByDevice = Safe(GetScalingByDevice, new Dictionary<string, int>());

            for (uint i = 0; ; i++)
            {
                var adapter = NewDisplayDevice();

                if (!EnumDisplayDevices(null, i, ref adapter, 0))
                    break;

                // Only adapters attached to the desktop are real,
                // currently active displays.
                if ((adapter.StateFlags & 0x1) == 0)
                    continue;

                var display = new DisplaySpecs
                {
                    AdapterName = Clean(adapter.DeviceString),
                    IsPrimary = (adapter.StateFlags & 0x4) != 0
                };

                // The monitor hanging off this adapter. Its DeviceID
                // contains an instance identifier and is not read.
                var monitor = NewDisplayDevice();

                if (EnumDisplayDevices(adapter.DeviceName, 0, ref monitor, 0))
                    display.MonitorName = Clean(monitor.DeviceString);

                Safe(() => FillDisplayMode(adapter.DeviceName, display), false);

                if (scalingByDevice.TryGetValue(adapter.DeviceName, out int scaling))
                    display.ScalingPercent = scaling;

                displays.Add(display);
            }

            return displays
                .OrderByDescending(d => d.IsPrimary)
                .ToList();
        }

        private static bool FillDisplayMode(string deviceName, DisplaySpecs display)
        {
            // DEVMODEW is 220 bytes; the fields used here sit at fixed
            // offsets (dmPosition 76/80, dmBitsPerPel 172,
            // dmPelsWidth 176, dmPelsHeight 180,
            // dmDisplayFrequency 188), so a plain buffer avoids a
            // large, error-prone marshalled struct.
            var devMode = new byte[256];
            BitConverter.GetBytes((ushort)220).CopyTo(devMode, 68); // dmSize

            // ENUM_CURRENT_SETTINGS = -1
            if (!EnumDisplaySettingsEx(deviceName, -1, devMode, 0))
                return false;

            display.PositionX = BitConverter.ToInt32(devMode, 76);
            display.PositionY = BitConverter.ToInt32(devMode, 80);
            display.BitsPerPixel = BitConverter.ToInt32(devMode, 172);
            display.Width = BitConverter.ToInt32(devMode, 176);
            display.Height = BitConverter.ToInt32(devMode, 180);
            display.RefreshRateHz = BitConverter.ToInt32(devMode, 188);

            if (display.Width <= 0 || display.Height <= 0)
            {
                display.Width = null;
                display.Height = null;
            }

            // 0 and 1 both mean "hardware default" for the frequency.
            if (display.RefreshRateHz <= 1)
                display.RefreshRateHz = null;

            return true;
        }

        private static Dictionary<string, int> GetScalingByDevice()
        {
            var scaling = new Dictionary<string, int>();

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
            {
                var info = new MONITORINFOEX
                {
                    cbSize = (uint)Marshal.SizeOf<MONITORINFOEX>(),
                    szDevice = string.Empty
                };

                // MDT_EFFECTIVE_DPI = 0; 96 DPI is 100% scaling.
                if (GetMonitorInfo(monitor, ref info) &&
                    GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                {
                    scaling[info.szDevice] = (int)Math.Round(dpiX * 100.0 / 96.0);
                }

                return true;
            }, IntPtr.Zero);

            return scaling;
        }

        // --------------------------------------------------------------
        // Motherboard / system / BIOS
        // --------------------------------------------------------------

        private static BoardSpecs CollectBoard()
        {
            // The BIOS registry key mirrors the SMBIOS type 0/1/2
            // strings. The *SerialNumber values in the same key are
            // never read.
            const string biosKey = @"HARDWARE\DESCRIPTION\System\BIOS";

            var board = new BoardSpecs
            {
                SystemManufacturer = RegistryString(biosKey, "SystemManufacturer"),
                SystemProduct = RegistryString(biosKey, "SystemProductName"),
                SystemFamily = RegistryString(biosKey, "SystemFamily"),
                BoardManufacturer = RegistryString(biosKey, "BaseBoardManufacturer"),
                BoardProduct = RegistryString(biosKey, "BaseBoardProduct"),
                BoardVersion = RegistryString(biosKey, "BaseBoardVersion"),
                BiosVendor = RegistryString(biosKey, "BIOSVendor"),
                BiosVersion = RegistryString(biosKey, "BIOSVersion"),
                BiosReleaseDate = RegistryString(biosKey, "BIOSReleaseDate")
            };

            var smbios = GetSmbiosStructures();

            var bios = smbios.FirstOrDefault(s => s.Type == 0);
            if (bios is not null)
            {
                board.BiosVendor ??= Clean(bios.GetString(0x04));
                board.BiosVersion ??= Clean(bios.GetString(0x05));
                board.BiosReleaseDate ??= Clean(bios.GetString(0x08));
            }

            var system = smbios.FirstOrDefault(s => s.Type == 1);
            if (system is not null)
            {
                board.SystemManufacturer ??= Clean(system.GetString(0x04));
                board.SystemProduct ??= Clean(system.GetString(0x05));
                board.SystemFamily ??= Clean(system.GetString(0x1A));
            }

            var baseboard = smbios.FirstOrDefault(s => s.Type == 2);
            if (baseboard is not null)
            {
                board.BoardManufacturer ??= Clean(baseboard.GetString(0x04));
                board.BoardProduct ??= Clean(baseboard.GetString(0x05));
                board.BoardVersion ??= Clean(baseboard.GetString(0x06));
            }

            var chassis = smbios.FirstOrDefault(s => s.Type == 3);
            if (chassis?.GetByte(0x05) is int chassisType)
                board.ChassisType = ChassisTypeName(chassisType & 0x7F);

            return board;
        }

        private static string? ChassisTypeName(int type) => type switch
        {
            3 => "Desktop",
            4 => "Low Profile Desktop",
            6 => "Mini Tower",
            7 => "Tower",
            8 => "Portable",
            9 => "Laptop",
            10 => "Notebook",
            13 => "All in One",
            14 => "Sub Notebook",
            30 => "Tablet",
            31 => "Convertible",
            32 => "Detachable",
            35 => "Mini PC",
            36 => "Stick PC",
            _ => null
        };

        // --------------------------------------------------------------
        // OS
        // --------------------------------------------------------------

        private static OsSpecs CollectOs()
        {
            const string versionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

            var os = new OsSpecs
            {
                ProductName = RegistryString(versionKey, "ProductName"),
                EditionId = RegistryString(versionKey, "EditionID"),
                DisplayVersion = RegistryString(versionKey, "DisplayVersion")
                    ?? RegistryString(versionKey, "ReleaseId"),
                Architecture = RuntimeInformation.OSArchitecture.ToString(),
                UiLanguage = Safe(() => CultureInfo.InstalledUICulture.DisplayName, null),
                Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64)
            };

            string? build = RegistryString(versionKey, "CurrentBuildNumber");

            if (build is not null)
            {
                os.Build = RegistryValue(versionKey, "UBR") is int ubr
                    ? $"{build}.{ubr}"
                    : build;

                // Windows 11 still reports "Windows 10 ..." in
                // ProductName; build 22000+ is Windows 11.
                if (os.ProductName is not null &&
                    int.TryParse(build, out int buildNumber) && buildNumber >= 22000)
                {
                    os.ProductName = os.ProductName.Replace("Windows 10", "Windows 11");
                }
            }

            if (RegistryValue(versionKey, "InstallDate") is int installDate and > 0)
            {
                os.InstallDate = DateTimeOffset
                    .FromUnixTimeSeconds(installDate)
                    .LocalDateTime;
            }

            return os;
        }

        // --------------------------------------------------------------
        // Network
        //
        // Only the adapter identity and which address families are
        // present are reported. IP addresses and MAC addresses are
        // never read into the model.
        // --------------------------------------------------------------

        private static List<NetworkSpecs> CollectNetworks()
        {
            var networks = new List<NetworkSpecs>();

            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var network = new NetworkSpecs
                {
                    Name = Clean(adapter.Name),
                    Description = Clean(adapter.Description),
                    InterfaceType = adapter.NetworkInterfaceType.ToString(),
                    IsUp = adapter.OperationalStatus == OperationalStatus.Up,
                    LinkSpeedBitsPerSecond = Safe(
                        () => adapter.Speed > 0 ? adapter.Speed : (long?)null, null)
                };

                Safe(() =>
                {
                    var properties = adapter.GetIPProperties();

                    network.HasIpv4 = properties.UnicastAddresses
                        .Any(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                    network.HasIpv6 = properties.UnicastAddresses
                        .Any(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6);
                    network.HasGateway = properties.GatewayAddresses.Count > 0;
                    network.HasDns = properties.DnsAddresses.Count > 0;
                    return true;
                }, false);

                networks.Add(network);
            }

            // Connected adapters first; disconnected ones are kept so
            // the page can still name the installed hardware, but the
            // view model decides how many to show.
            return networks
                .OrderByDescending(n => n.IsUp)
                .ThenBy(n => n.Name)
                .ToList();
        }

        // --------------------------------------------------------------
        // Battery
        // --------------------------------------------------------------

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        private static BatterySpecs CollectBattery()
        {
            var battery = new BatterySpecs();

            if (Safe(() => GetSystemPowerStatus(out var s) ? s : (SYSTEM_POWER_STATUS?)null, null)
                    is not SYSTEM_POWER_STATUS status)
            {
                return battery;
            }

            // BatteryFlag 128 = no battery, 255 = unknown.
            if (status.BatteryFlag == 128)
            {
                battery.HasBattery = false;
                return battery;
            }

            if (status.BatteryFlag == 255)
                return battery;

            battery.HasBattery = true;
            battery.IsCharging = (status.BatteryFlag & 8) != 0;
            battery.IsAcConnected = status.ACLineStatus switch
            {
                0 => false,
                1 => true,
                _ => null
            };

            if (status.BatteryLifePercent <= 100)
                battery.ChargePercent = status.BatteryLifePercent;

            // 0xFFFFFFFF means "unknown" for both lifetimes.
            if (status.BatteryLifeTime != 0xFFFFFFFF)
                battery.RemainingTime = TimeSpan.FromSeconds(status.BatteryLifeTime);

            if (status.BatteryFullLifeTime != 0xFFFFFFFF)
                battery.FullLifeTime = TimeSpan.FromSeconds(status.BatteryFullLifeTime);

            return battery;
        }
    }
}
