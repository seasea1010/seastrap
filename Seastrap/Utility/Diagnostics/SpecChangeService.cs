namespace Seastrap.Utility.Diagnostics
{
    public sealed class SpecChange
    {
        public string Label { get; init; } = String.Empty;
        public string Before { get; init; } = String.Empty;
        public string After { get; init; } = String.Empty;
    }

    public sealed class DriverNotice
    {
        public string GpuName { get; init; } = String.Empty;
        public string DriverVersion { get; init; } = String.Empty;
        public DateTime? DriverDate { get; init; }
        public int AgeDays { get; init; }
        /// <summary>Official vendor driver page, or null when the vendor is unknown.</summary>
        public string? VendorUrl { get; init; }
        /// <summary>Identity used to notify only once per installed driver.</summary>
        public string Key => $"{GpuName}|{DriverVersion}";
    }

    /// <summary>
    /// Items 89/90, built on PcSpecsService (which already avoids
    /// serial numbers and other identifying values).
    ///
    /// 89: a stable subset of the snapshot (CPU, GPUs, RAM total
    /// and modules, disks, board/BIOS, OS build, displays) is
    /// stored in DiagnosticsState and diffed on the next check.
    /// Volatile values (free space, memory in use, current clock,
    /// battery, uptime) are deliberately excluded so the diff
    /// means "hardware/OS changed", not "time passed".
    ///
    /// 90 honest scope: there is no vendor API Tide can query for
    /// "latest driver for this GPU" without scraping vendor sites,
    /// so this does not claim an update exists. It notifies when
    /// the installed GPU driver is older than
    /// <see cref="DriverAgeNoticeDays"/> days (once per driver
    /// version) and links to the vendor's official driver page.
    /// </summary>
    public static class SpecChangeService
    {
        public const int DriverAgeNoticeDays = 180;

        public static Dictionary<string, string> BuildStableSnapshot(PcSpecsSnapshot snapshot)
        {
            var map = new Dictionary<string, string>();

            void Add(string label, string? value)
            {
                if (!String.IsNullOrWhiteSpace(value))
                    map[label] = value.Trim();
            }

            Add("CPU", snapshot.Cpu.Name);
            Add("CPU cores", snapshot.Cpu.PhysicalCores?.ToString(CultureInfo.InvariantCulture));
            Add("CPU threads", snapshot.Cpu.LogicalProcessors?.ToString(CultureInfo.InvariantCulture));

            for (int i = 0; i < snapshot.Gpus.Count; i++)
            {
                GpuSpecs gpu = snapshot.Gpus[i];
                Add($"GPU {i + 1}", gpu.Name);
                Add($"GPU {i + 1} driver", gpu.DriverVersion);
                Add($"GPU {i + 1} VRAM",
                    gpu.VramBytes is null ? null : FormatBytes(gpu.VramBytes.Value));
            }

            Add("RAM total",
                snapshot.Memory.TotalBytes is null ? null : FormatBytes(snapshot.Memory.TotalBytes.Value));
            Add("RAM modules", snapshot.Memory.Modules.Count > 0
                ? String.Join("; ", snapshot.Memory.Modules.Select(m =>
                    $"{m.Locator ?? "?"} {(m.SizeBytes is null ? "?" : FormatBytes(m.SizeBytes.Value))} {m.PartNumber ?? ""}".Trim()))
                : null);

            for (int i = 0; i < snapshot.Storage.Disks.Count; i++)
            {
                PhysicalDiskSpecs disk = snapshot.Storage.Disks[i];
                Add($"Disk {i + 1}",
                    $"{disk.Model ?? "?"} {(disk.SizeBytes is null ? "" : FormatBytes((ulong)disk.SizeBytes.Value))}".Trim());
            }

            Add("Board", $"{snapshot.Board.BoardManufacturer} {snapshot.Board.BoardProduct}".Trim());
            Add("BIOS", $"{snapshot.Board.BiosVendor} {snapshot.Board.BiosVersion}".Trim());
            Add("OS", $"{snapshot.Os.ProductName} {snapshot.Os.DisplayVersion} build {snapshot.Os.Build}".Trim());
            Add("Displays", snapshot.Displays.Count > 0
                ? String.Join("; ", snapshot.Displays.Select(d =>
                    $"{d.MonitorName ?? d.AdapterName ?? "?"} {d.Width}x{d.Height}@{d.RefreshRateHz}Hz"))
                : null);

            return map;
        }

        public static IReadOnlyList<SpecChange> Diff(
            IReadOnlyDictionary<string, string> before,
            IReadOnlyDictionary<string, string> after)
        {
            var changes = new List<SpecChange>();
            var labels = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string label in before.Keys) labels.Add(label);
            foreach (string label in after.Keys) labels.Add(label);

            foreach (string label in labels)
            {
                before.TryGetValue(label, out string? oldValue);
                after.TryGetValue(label, out string? newValue);

                if (!String.Equals(oldValue ?? "", newValue ?? "", StringComparison.Ordinal))
                {
                    changes.Add(new SpecChange
                    {
                        Label = label,
                        Before = oldValue ?? "—",
                        After = newValue ?? "—"
                    });
                }
            }

            return changes;
        }

        public static IReadOnlyList<DriverNotice> FindOldDrivers(
            PcSpecsSnapshot snapshot, DateTime today)
        {
            var notices = new List<DriverNotice>();

            foreach (GpuSpecs gpu in snapshot.Gpus)
            {
                if (gpu.DriverDate is null || String.IsNullOrWhiteSpace(gpu.Name))
                    continue;

                // Microsoft inbox and virtual/remote display adapters
                // (Remote Display Adapter, Basic Display Adapter,
                // Hyper-V, indirect display drivers...) ship with a
                // fixed 2006-06-21 driver date by design and have no
                // vendor update to fetch, so they must never trigger
                // an "old driver" notice. Only real GPUs from a known
                // vendor (NVIDIA / AMD / Intel) are checked.
                string? vendorUrl = VendorDriverUrl(gpu.Provider, gpu.Name);
                if (vendorUrl is null)
                    continue;

                int ageDays = (today.Date - gpu.DriverDate.Value.Date).Days;
                if (ageDays < DriverAgeNoticeDays)
                    continue;

                notices.Add(new DriverNotice
                {
                    GpuName = gpu.Name,
                    DriverVersion = gpu.DriverVersion ?? String.Empty,
                    DriverDate = gpu.DriverDate,
                    AgeDays = ageDays,
                    VendorUrl = vendorUrl
                });
            }

            return notices;
        }

        private static string? VendorDriverUrl(string? provider, string? gpuName)
        {
            string text = $"{provider} {gpuName}";

            if (text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                || text.Contains("GeForce", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Quadro", StringComparison.OrdinalIgnoreCase))
                return "https://www.nvidia.com/en-us/geforce/drivers/";

            if (text.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase))
                return "https://www.amd.com/en/support/download/drivers.html";

            if (text.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                return "https://www.intel.com/content/www/us/en/download-center/home.html";

            return null;
        }

        private static string FormatBytes(ulong bytes)
        {
            double value = bytes;
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return $"{value:0.##} {units[unit]}";
        }
    }
}
