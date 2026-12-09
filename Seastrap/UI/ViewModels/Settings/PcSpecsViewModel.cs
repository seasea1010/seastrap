using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    public class PcSpecsRowViewModel
    {
        public string Label { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public bool IsHeader { get; set; }

        public Visibility HeaderVisibility => IsHeader ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RowVisibility => IsHeader ? Visibility.Collapsed : Visibility.Visible;
    }

    public class PcSpecsSectionViewModel
    {
        public string Title { get; set; } = string.Empty;
        public ObservableCollection<PcSpecsRowViewModel> Rows { get; } = new();
    }

    public class PcSpecsViewModel : NotifyPropertyChangedViewModel
    {
        private const string Dash = "—";
        private const string LogIdent = "PcSpecsViewModel";

        private bool _isLoading;
        private bool _hasContent;
        private int _loadGeneration;

        public ObservableCollection<PcSpecsSectionViewModel> Sections { get; } = new();

        public bool IsLoading => _isLoading;

        public Visibility LoadingVisibility =>
            _isLoading && !_hasContent ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ContentVisibility =>
            _hasContent ? Visibility.Visible : Visibility.Collapsed;

        public bool RefreshEnabled => !_isLoading;
        public bool CopyEnabled => !_isLoading && _hasContent;

        public ICommand RefreshCommand { get; }
        public ICommand CopyCommand { get; }

        public PcSpecsViewModel()
        {
            RefreshCommand = new AsyncRelayCommand(LoadAsync);
            CopyCommand = new RelayCommand(CopySpecs);
            _ = LoadAsync();
        }

        private async Task LoadAsync()
        {
            int generation = ++_loadGeneration;
            SetLoading(true);

            try
            {
                var snapshot = await PcSpecsService.CollectAsync();

                // A refresh started while this load was in flight
                // supersedes it; never show the older result.
                if (generation != _loadGeneration)
                    return;

                Sections.Clear();

                foreach (var section in BuildSections(snapshot))
                    Sections.Add(section);

                _hasContent = true;
            }
            catch (Exception ex)
            {
                // CollectAsync already isolates per-section failures;
                // this guard only keeps the fire-and-forget initial
                // load from becoming an unobserved exception.
                App.Logger.WriteLine(LogIdent, "Failed to collect PC specifications");
                App.Logger.WriteException(LogIdent, ex);
            }
            finally
            {
                if (generation == _loadGeneration)
                    SetLoading(false);
            }
        }

        private void SetLoading(bool isLoading)
        {
            _isLoading = isLoading;
            OnPropertyChanged(nameof(IsLoading));
            OnPropertyChanged(nameof(LoadingVisibility));
            OnPropertyChanged(nameof(ContentVisibility));
            OnPropertyChanged(nameof(RefreshEnabled));
            OnPropertyChanged(nameof(CopyEnabled));
        }

        private void CopySpecs()
        {
            var builder = new StringBuilder();
            builder.AppendLine(Strings.Menu_PcSpecs_CopyTitle);

            foreach (var section in Sections)
            {
                builder.AppendLine();
                builder.AppendLine($"[{section.Title}]");

                foreach (var row in section.Rows)
                {
                    if (row.IsHeader)
                        builder.AppendLine(row.Label);
                    else
                        builder.AppendLine($"{row.Label}: {row.Value}");
                }
            }

            try
            {
                Clipboard.SetText(builder.ToString().TrimEnd());
            }
            catch (Exception ex)
            {
                // The clipboard is a shared resource; another app
                // holding it open must not crash the command handler.
                App.Logger.WriteLine(LogIdent, "Failed to copy PC specifications to the clipboard");
                App.Logger.WriteException(LogIdent, ex);
                Frontend.ShowMessageBox(Strings.Menu_PcSpecs_CopyFailed, MessageBoxImage.Error);
                return;
            }

            Frontend.ShowMessageBox(Strings.Menu_PcSpecs_Copied, MessageBoxImage.Information);
        }

        // --------------------------------------------------------------
        // Formatting helpers
        // --------------------------------------------------------------

        private static string OrDash(string? value) =>
            string.IsNullOrWhiteSpace(value) ? Dash : value;

        private static string FormatBytes(ulong? bytes)
        {
            if (bytes is null)
                return Dash;

            double value = bytes.Value;
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
            int unit = 0;

            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            string formatted = unit == 0
                ? $"{bytes.Value} B"
                : $"{value:0.0} {units[unit]}";

            // Storage is marketed in decimal units while Windows
            // reports binary ones; showing both avoids the usual
            // "my 1 TB drive is only 931 GB" confusion.
            if (bytes.Value >= 100UL * 1000 * 1000 * 1000)
            {
                double decimalTb = bytes.Value / 1_000_000_000_000.0;
                formatted += $" ({decimalTb:0.00} TB)";
            }

            return formatted;
        }

        private static string FormatBytes(long? bytes) =>
            bytes is null ? Dash : FormatBytes((ulong)bytes.Value);

        private static string FormatClock(int? mhz) =>
            mhz is null
                ? Dash
                : string.Format(Strings.Menu_PcSpecs_ClockValue, mhz.Value / 1000.0, mhz.Value);

        private static string FormatPercent(int? percent) =>
            percent is null
                ? Dash
                : string.Format(Strings.Menu_PcSpecs_PercentValue, percent.Value);

        private static string YesNo(bool? value) => value switch
        {
            true => Strings.Menu_PcSpecs_ValueYes,
            false => Strings.Menu_PcSpecs_ValueNo,
            null => Dash
        };

        private static string PresentAbsent(bool present) =>
            present ? Strings.Menu_PcSpecs_ValuePresent : Strings.Menu_PcSpecs_ValueAbsent;

        private static PcSpecsSectionViewModel Section(string title) =>
            new() { Title = title };

        private static void AddRow(PcSpecsSectionViewModel section, string label, string? value)
        {
            section.Rows.Add(new PcSpecsRowViewModel
            {
                Label = label,
                Value = OrDash(value)
            });
        }

        private static void AddHeader(PcSpecsSectionViewModel section, string label)
        {
            section.Rows.Add(new PcSpecsRowViewModel
            {
                Label = OrDash(label),
                IsHeader = true
            });
        }

        // --------------------------------------------------------------
        // Section building
        // --------------------------------------------------------------

        private static List<PcSpecsSectionViewModel> BuildSections(PcSpecsSnapshot snapshot)
        {
            return new List<PcSpecsSectionViewModel>
            {
                BuildCpuSection(snapshot.Cpu),
                BuildGpuSection(snapshot.Gpus),
                BuildMemorySection(snapshot.Memory),
                BuildStorageSection(snapshot.Storage),
                BuildDisplaySection(snapshot.Displays),
                BuildBoardSection(snapshot.Board),
                BuildOsSection(snapshot.Os),
                BuildDirectXSection(snapshot.DirectX),
                BuildNetworkSection(snapshot.Networks),
                BuildBatterySection(snapshot.Battery)
            };
        }

        private static PcSpecsSectionViewModel BuildCpuSection(CpuSpecs cpu)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionCpu);

            AddRow(section, Strings.Menu_PcSpecs_CpuModel, cpu.Name);
            AddRow(section, Strings.Menu_PcSpecs_CpuVendor, cpu.Vendor);
            AddRow(section, Strings.Menu_PcSpecs_CpuSocket, cpu.Socket);
            AddRow(section, Strings.Menu_PcSpecs_CpuArchitecture, cpu.Architecture);

            string cores = Dash;

            if (cpu.PhysicalCores is int physical && cpu.LogicalProcessors is int logical)
            {
                cores = cpu.PerformanceCores is int performance && cpu.EfficiencyCores is int efficiency
                    ? string.Format(Strings.Menu_PcSpecs_CpuHybridCoresValue,
                        physical, performance, efficiency, logical)
                    : string.Format(Strings.Menu_PcSpecs_CpuCoresValue, physical, logical);
            }
            else if (cpu.LogicalProcessors is int logicalOnly)
            {
                cores = string.Format(Strings.Menu_PcSpecs_CpuThreadsValue, logicalOnly);
            }

            AddRow(section, Strings.Menu_PcSpecs_CpuCores, cores);
            AddRow(section, Strings.Menu_PcSpecs_CpuSockets, cpu.Sockets?.ToString());
            AddRow(section, Strings.Menu_PcSpecs_CpuNumaNodes, cpu.NumaNodes?.ToString());
            AddRow(section, Strings.Menu_PcSpecs_CpuBaseClock, FormatClock(cpu.BaseClockMhz));
            AddRow(section, Strings.Menu_PcSpecs_CpuMaxClock, FormatClock(cpu.MaxClockMhz));
            AddRow(section, Strings.Menu_PcSpecs_CpuCurrentClock, FormatClock(cpu.CurrentClockMhz));

            foreach (int level in new[] { 1, 2, 3 })
            {
                var cache = cpu.Caches.FirstOrDefault(c => c.Level == level);
                string label = string.Format(Strings.Menu_PcSpecs_CpuCacheLabel, level);

                if (cache is null)
                {
                    AddRow(section, label, Dash);
                }
                else if (cache.InstanceCount > 1)
                {
                    AddRow(section, label, string.Format(
                        Strings.Menu_PcSpecs_CpuCacheValue,
                        FormatBytes((ulong)cache.TotalBytes),
                        cache.InstanceCount,
                        FormatBytes((ulong)cache.PerInstanceBytes)));
                }
                else
                {
                    AddRow(section, label, FormatBytes((ulong)cache.TotalBytes));
                }
            }

            return section;
        }

        private static PcSpecsSectionViewModel BuildGpuSection(List<GpuSpecs> gpus)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionGpu);

            if (gpus.Count == 0)
            {
                AddRow(section, Strings.Menu_PcSpecs_GpuModel, Dash);
                return section;
            }

            foreach (var gpu in gpus)
            {
                AddHeader(section, gpu.Name ?? Dash);
                AddRow(section, Strings.Menu_PcSpecs_GpuProvider, gpu.Provider);
                AddRow(section, Strings.Menu_PcSpecs_GpuVram, FormatBytes(gpu.VramBytes));
                AddRow(section, Strings.Menu_PcSpecs_GpuDriverVersion, gpu.DriverVersion);
                AddRow(section, Strings.Menu_PcSpecs_GpuDriverDate,
                    gpu.DriverDate?.ToShortDateString() ?? gpu.DriverDateRaw);
                AddRow(section, Strings.Menu_PcSpecs_GpuActive, YesNo(gpu.IsActiveDisplayAdapter));
            }

            return section;
        }

        private static PcSpecsSectionViewModel BuildMemorySection(MemorySpecs memory)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionMemory);

            AddRow(section, Strings.Menu_PcSpecs_MemoryTotal, FormatBytes(memory.TotalBytes));

            string used = memory.UsedBytes is null
                ? Dash
                : memory.LoadPercent is int load
                    ? string.Format(Strings.Menu_PcSpecs_BytesPercentValue,
                        FormatBytes(memory.UsedBytes), load)
                    : FormatBytes(memory.UsedBytes);

            AddRow(section, Strings.Menu_PcSpecs_MemoryUsed, used);
            AddRow(section, Strings.Menu_PcSpecs_MemoryAvailable, FormatBytes(memory.AvailableBytes));
            AddRow(section, Strings.Menu_PcSpecs_MemoryCommitLimit, FormatBytes(memory.CommitLimitBytes));
            AddRow(section, Strings.Menu_PcSpecs_MemoryCommitAvailable, FormatBytes(memory.CommitAvailableBytes));

            string slots = memory.SlotCount is int slotCount
                ? string.Format(Strings.Menu_PcSpecs_MemorySlotsValue,
                    memory.Modules.Count, slotCount)
                : Dash;

            AddRow(section, Strings.Menu_PcSpecs_MemorySlots, slots);
            AddRow(section, Strings.Menu_PcSpecs_MemoryMaxCapacity, FormatBytes(memory.MaxCapacityBytes));

            for (int i = 0; i < memory.Modules.Count; i++)
            {
                var module = memory.Modules[i];

                string header = module.Locator is not null
                    ? string.Format(Strings.Menu_PcSpecs_MemoryModuleHeader, module.Locator)
                    : string.Format(Strings.Menu_PcSpecs_MemoryModuleNumberHeader, i + 1);

                AddHeader(section, header);
                AddRow(section, Strings.Menu_PcSpecs_MemoryModuleSize, FormatBytes(module.SizeBytes));
                AddRow(section, Strings.Menu_PcSpecs_MemoryModuleType,
                    JoinNonEmpty(module.MemoryType, module.FormFactor));
                AddRow(section, Strings.Menu_PcSpecs_MemoryModuleRatedSpeed,
                    module.RatedSpeedMts is int rated
                        ? string.Format(Strings.Menu_PcSpecs_MemorySpeedValue, rated)
                        : Dash);
                AddRow(section, Strings.Menu_PcSpecs_MemoryModuleConfiguredSpeed,
                    module.ConfiguredSpeedMts is int configured
                        ? string.Format(Strings.Menu_PcSpecs_MemorySpeedValue, configured)
                        : Dash);
                AddRow(section, Strings.Menu_PcSpecs_MemoryModuleVoltage,
                    module.ConfiguredVoltageMv is int voltageMv
                        ? string.Format(Strings.Menu_PcSpecs_MemoryVoltageValue, voltageMv / 1000.0)
                        : Dash);
                AddRow(section, Strings.Menu_PcSpecs_MemoryModuleManufacturer, module.Manufacturer);
                AddRow(section, Strings.Menu_PcSpecs_MemoryModulePartNumber, module.PartNumber);
            }

            return section;
        }

        private static string? JoinNonEmpty(params string?[] parts)
        {
            var present = parts.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            return present.Count == 0 ? null : string.Join(" / ", present);
        }

        private static PcSpecsSectionViewModel BuildStorageSection(StorageSpecs storage)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionStorage);

            if (storage.Disks.Count == 0 && storage.UnmappedVolumes.Count == 0)
            {
                AddRow(section, Strings.Menu_PcSpecs_StorageDrive, Dash);
                return section;
            }

            foreach (var disk in storage.Disks)
            {
                AddHeader(section, disk.Model ?? Dash);
                AddRow(section, Strings.Menu_PcSpecs_StorageType, DiskTypeText(disk));
                AddRow(section, Strings.Menu_PcSpecs_StorageBus, disk.BusType);
                AddRow(section, Strings.Menu_PcSpecs_StorageCapacity, FormatBytes(disk.SizeBytes));
                AddRow(section, Strings.Menu_PcSpecs_StorageFirmware, disk.FirmwareRevision);
                AddRow(section, Strings.Menu_PcSpecs_StorageTrim, YesNo(disk.TrimEnabled));

                foreach (var volume in disk.Volumes)
                    AddVolumeRow(section, volume);
            }

            if (storage.UnmappedVolumes.Count > 0)
            {
                AddHeader(section, Strings.Menu_PcSpecs_StorageOtherVolumes);

                foreach (var volume in storage.UnmappedVolumes)
                    AddVolumeRow(section, volume);
            }

            return section;
        }

        private static string DiskTypeText(PhysicalDiskSpecs disk)
        {
            if (disk.BusType == "NVMe")
                return Strings.Menu_PcSpecs_StorageTypeNvme;

            return disk.IncursSeekPenalty switch
            {
                false => Strings.Menu_PcSpecs_StorageTypeSsd,
                true => Strings.Menu_PcSpecs_StorageTypeHdd,
                null => Dash
            };
        }

        private static void AddVolumeRow(PcSpecsSectionViewModel section, VolumeSpecs volume)
        {
            string label = volume.Label is not null
                ? $"{volume.Name.TrimEnd('\\')} ({volume.Label})"
                : volume.Name.TrimEnd('\\');

            string value;

            if (volume.TotalBytes is not null && volume.FreeBytes is not null)
            {
                value = string.Format(Strings.Menu_PcSpecs_StorageVolumeValue,
                    volume.FileSystem ?? Dash,
                    FormatBytes(volume.FreeBytes),
                    FormatBytes(volume.TotalBytes));
            }
            else
            {
                value = volume.FileSystem ?? Dash;
            }

            AddRow(section, label, value);
        }

        private static PcSpecsSectionViewModel BuildDisplaySection(List<DisplaySpecs> displays)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionDisplay);

            if (displays.Count == 0)
            {
                AddRow(section, Strings.Menu_PcSpecs_DisplayMonitor, Dash);
                return section;
            }

            for (int i = 0; i < displays.Count; i++)
            {
                var display = displays[i];

                string header = display.MonitorName
                    ?? string.Format(Strings.Menu_PcSpecs_DisplayHeader, i + 1);

                if (display.IsPrimary)
                    header = string.Format(Strings.Menu_PcSpecs_DisplayPrimaryHeader, header);

                AddHeader(section, header);
                AddRow(section, Strings.Menu_PcSpecs_DisplayAdapter, display.AdapterName);

                string resolution = display.Width is int width && display.Height is int height
                    ? string.Format(Strings.Menu_PcSpecs_DisplayResolutionValue, width, height)
                    : Dash;

                AddRow(section, Strings.Menu_PcSpecs_DisplayResolution, resolution);
                AddRow(section, Strings.Menu_PcSpecs_DisplayRefreshRate,
                    display.RefreshRateHz is int refresh
                        ? string.Format(Strings.Menu_PcSpecs_DisplayRefreshValue, refresh)
                        : Dash);
                AddRow(section, Strings.Menu_PcSpecs_DisplayScaling, FormatPercent(display.ScalingPercent));
                AddRow(section, Strings.Menu_PcSpecs_DisplayColorDepth,
                    display.BitsPerPixel is int bits
                        ? string.Format(Strings.Menu_PcSpecs_DisplayColorDepthValue, bits)
                        : Dash);
                AddRow(section, Strings.Menu_PcSpecs_DisplayPosition,
                    display.PositionX is int x && display.PositionY is int y
                        ? string.Format(Strings.Menu_PcSpecs_DisplayPositionValue, x, y)
                        : Dash);
            }

            return section;
        }

        private static PcSpecsSectionViewModel BuildBoardSection(BoardSpecs board)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionBoard);

            AddRow(section, Strings.Menu_PcSpecs_SystemManufacturer, board.SystemManufacturer);
            AddRow(section, Strings.Menu_PcSpecs_SystemProduct, board.SystemProduct);
            AddRow(section, Strings.Menu_PcSpecs_SystemFamily, board.SystemFamily);
            AddRow(section, Strings.Menu_PcSpecs_ChassisType, ChassisTypeText(board.ChassisType));
            AddRow(section, Strings.Menu_PcSpecs_BoardManufacturer, board.BoardManufacturer);
            AddRow(section, Strings.Menu_PcSpecs_BoardProduct, board.BoardProduct);
            AddRow(section, Strings.Menu_PcSpecs_BoardVersion, board.BoardVersion);
            AddRow(section, Strings.Menu_PcSpecs_BiosVendor, board.BiosVendor);
            AddRow(section, Strings.Menu_PcSpecs_BiosVersion, board.BiosVersion);
            AddRow(section, Strings.Menu_PcSpecs_BiosReleaseDate, board.BiosReleaseDate);

            return section;
        }

        private static string? ChassisTypeText(string? chassisType) => chassisType switch
        {
            "Desktop" => Strings.Menu_PcSpecs_ChassisDesktop,
            "Laptop" => Strings.Menu_PcSpecs_ChassisLaptop,
            "Notebook" => Strings.Menu_PcSpecs_ChassisNotebook,
            "Tablet" => Strings.Menu_PcSpecs_ChassisTablet,
            "All in One" => Strings.Menu_PcSpecs_ChassisAllInOne,
            "Tower" => Strings.Menu_PcSpecs_ChassisTower,
            "Mini Tower" => Strings.Menu_PcSpecs_ChassisMiniTower,
            "Mini PC" => Strings.Menu_PcSpecs_ChassisMiniPc,
            "Convertible" => Strings.Menu_PcSpecs_ChassisConvertible,
            "Detachable" => Strings.Menu_PcSpecs_ChassisDetachable,
            _ => chassisType
        };

        private static PcSpecsSectionViewModel BuildOsSection(OsSpecs os)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionOs);

            AddRow(section, Strings.Menu_PcSpecs_OsProduct, os.ProductName);
            AddRow(section, Strings.Menu_PcSpecs_OsEdition, os.EditionId);
            AddRow(section, Strings.Menu_PcSpecs_OsDisplayVersion, os.DisplayVersion);
            AddRow(section, Strings.Menu_PcSpecs_OsBuild, os.Build);
            AddRow(section, Strings.Menu_PcSpecs_OsInstallDate,
                os.InstallDate?.ToShortDateString());
            AddRow(section, Strings.Menu_PcSpecs_OsUptime,
                os.Uptime is TimeSpan uptime
                    ? string.Format(Strings.Menu_PcSpecs_OsUptimeValue,
                        (int)uptime.TotalDays, uptime.Hours, uptime.Minutes)
                    : Dash);
            AddRow(section, Strings.Menu_PcSpecs_OsArchitecture, os.Architecture);
            AddRow(section, Strings.Menu_PcSpecs_OsUiLanguage, os.UiLanguage);

            return section;
        }

        private static PcSpecsSectionViewModel BuildDirectXSection(DirectXSpecs directX)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionDirectX);

            string version = Dash;
            string featureLevel = Dash;

            if (directX.D3D12FeatureLevel is int d3d12)
            {
                version = "DirectX 12";
                featureLevel = FeatureLevelText(d3d12);
            }
            else if (directX.D3D11FeatureLevel is int d3d11)
            {
                version = d3d11 >= 0xb100 ? "DirectX 11.1" : "DirectX 11";
                featureLevel = FeatureLevelText(d3d11);
            }

            AddRow(section, Strings.Menu_PcSpecs_DirectXVersion, version);
            AddRow(section, Strings.Menu_PcSpecs_DirectXFeatureLevel, featureLevel);
            AddRow(section, Strings.Menu_PcSpecs_DirectXRegistryVersion, directX.RegistryVersion);

            if (directX.UsedWarpFallback)
                AddRow(section, Strings.Menu_PcSpecs_DirectXNote, Strings.Menu_PcSpecs_DirectXWarpNote);

            return section;
        }

        private static string FeatureLevelText(int featureLevel) => featureLevel switch
        {
            0xc200 => "12_2",
            0xc100 => "12_1",
            0xc000 => "12_0",
            0xb100 => "11_1",
            0xb000 => "11_0",
            0xa100 => "10_1",
            0xa000 => "10_0",
            0x9300 => "9_3",
            0x9200 => "9_2",
            0x9100 => "9_1",
            _ => $"0x{featureLevel:X}"
        };

        private static PcSpecsSectionViewModel BuildNetworkSection(List<NetworkSpecs> networks)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionNetwork);

            if (networks.Count == 0)
            {
                AddRow(section, Strings.Menu_PcSpecs_NetworkAdapter, Dash);
                return section;
            }

            foreach (var network in networks)
            {
                AddHeader(section, network.Name ?? network.Description ?? Dash);
                AddRow(section, Strings.Menu_PcSpecs_NetworkDescription, network.Description);
                AddRow(section, Strings.Menu_PcSpecs_NetworkType, NetworkTypeText(network.InterfaceType));
                AddRow(section, Strings.Menu_PcSpecs_NetworkStatus,
                    network.IsUp
                        ? Strings.Menu_PcSpecs_NetworkConnected
                        : Strings.Menu_PcSpecs_NetworkDisconnected);

                // Disconnected adapters get the compact treatment;
                // their address families are meaningless anyway.
                if (!network.IsUp)
                    continue;

                AddRow(section, Strings.Menu_PcSpecs_NetworkLinkSpeed,
                    FormatLinkSpeed(network.LinkSpeedBitsPerSecond));
                AddRow(section, Strings.Menu_PcSpecs_NetworkIpv4, PresentAbsent(network.HasIpv4));
                AddRow(section, Strings.Menu_PcSpecs_NetworkIpv6, PresentAbsent(network.HasIpv6));
                AddRow(section, Strings.Menu_PcSpecs_NetworkGateway, PresentAbsent(network.HasGateway));
                AddRow(section, Strings.Menu_PcSpecs_NetworkDns, PresentAbsent(network.HasDns));
            }

            return section;
        }

        private static string NetworkTypeText(string interfaceType) => interfaceType switch
        {
            "Ethernet" or "GigabitEthernet" or "FastEthernetT" or "FastEthernetFx"
                => Strings.Menu_PcSpecs_NetworkTypeEthernet,
            "Wireless80211" => Strings.Menu_PcSpecs_NetworkTypeWifi,
            _ => interfaceType
        };

        private static string FormatLinkSpeed(long? bitsPerSecond)
        {
            if (bitsPerSecond is null or <= 0)
                return Dash;

            double mbps = bitsPerSecond.Value / 1_000_000.0;

            return mbps >= 1000
                ? string.Format(Strings.Menu_PcSpecs_NetworkLinkSpeedGbpsValue, mbps / 1000.0)
                : string.Format(Strings.Menu_PcSpecs_NetworkLinkSpeedMbpsValue, mbps);
        }

        private static PcSpecsSectionViewModel BuildBatterySection(BatterySpecs battery)
        {
            var section = Section(Strings.Menu_PcSpecs_SectionBattery);

            if (battery.HasBattery == false)
            {
                AddRow(section, Strings.Menu_PcSpecs_BatteryStatus,
                    Strings.Menu_PcSpecs_BatteryNone);
                return section;
            }

            AddRow(section, Strings.Menu_PcSpecs_BatteryCharge, FormatPercent(battery.ChargePercent));

            // AC connected but not charging at a high charge level usually
            // means a firmware charge limit (e.g. Lenovo Vantage's 80% cap)
            // is holding it there, not a fault.
            string status = (battery.IsCharging, battery.IsAcConnected) switch
            {
                (true, _) => Strings.Menu_PcSpecs_BatteryCharging,
                (false, true) when battery.ChargePercent >= 70 =>
                    Strings.Menu_PcSpecs_BatteryAcChargeLimit,
                (false, true) => Strings.Menu_PcSpecs_BatteryAcNotCharging,
                (false, false) => Strings.Menu_PcSpecs_BatteryOnBattery,
                _ => Dash
            };

            AddRow(section, Strings.Menu_PcSpecs_BatteryStatus, status);
            AddRow(section, Strings.Menu_PcSpecs_BatteryAcPower, YesNo(battery.IsAcConnected));
            AddRow(section, Strings.Menu_PcSpecs_BatteryRemainingTime,
                FormatDuration(battery.RemainingTime));
            AddRow(section, Strings.Menu_PcSpecs_BatteryFullLifeTime,
                FormatDuration(battery.FullLifeTime));

            return section;
        }

        private static string FormatDuration(TimeSpan? duration) =>
            duration is TimeSpan value
                ? string.Format(Strings.Menu_PcSpecs_BatteryDurationValue,
                    (int)value.TotalHours, value.Minutes)
                : Dash;
    }
}
