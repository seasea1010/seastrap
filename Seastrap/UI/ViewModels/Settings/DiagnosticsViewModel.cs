using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

using CommunityToolkit.Mvvm.Input;

using Seastrap.Utility.Diagnostics;

namespace Seastrap.UI.ViewModels.Settings
{
    public sealed class DiagnosticsDiskRow
    {
        public string Label { get; init; } = String.Empty;
        public string Value { get; init; } = String.Empty;
    }

    public sealed class DiagnosticsCacheRow : NotifyPropertyChangedViewModel
    {
        private bool _isChecked;

        public CacheCleanKind Kind { get; init; }
        public string Label { get; init; } = String.Empty;
        public string Detail { get; init; } = String.Empty;
        public bool IsAvailable { get; init; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                _isChecked = value && IsAvailable;
                OnPropertyChanged(nameof(IsChecked));
            }
        }
    }

    public sealed class DiagnosticsQuarantineRow
    {
        public QuarantineEntry Entry { get; init; } = new();
        public string Label { get; init; } = String.Empty;
        public string Detail { get; init; } = String.Empty;
    }

    /// <summary>
    /// Diagnostics page (items 81-90). All heavy work runs off the
    /// UI thread; every destructive action confirms first and goes
    /// through the guarded services in Utility/Diagnostics.
    /// </summary>
    public sealed class DiagnosticsViewModel : NotifyPropertyChangedViewModel, IDisposable
    {
        private const string LOG_IDENT = "DiagnosticsViewModel";

        private readonly DiagnosticsState _state;
        private readonly DispatcherTimer _timer;
        private bool _disposed;

        // 81/82 log viewer
        private LogFileInfo? _selectedLogFile;
        private string _logSearchText = String.Empty;
        private string _logText = String.Empty;
        private string _logStatusText = String.Empty;
        private string _logSummaryText = String.Empty;
        private bool _followTail;
        private IReadOnlyList<string> _logLines = Array.Empty<string>();
        private int _logLoadGeneration;
        private int _logListGeneration;

        // 83 network
        private string _networkText = String.Empty;
        private bool _isNetworkRunning;

        // 84/85 disk + cache
        private string _diskStatusText = String.Empty;
        private string _cacheStatusText = String.Empty;
        private bool _isDiskRunning;
        private bool _isCacheCleaning;

        // 86 schedule
        private string _scheduleStatusText = String.Empty;
        private bool _isIntegrityRunning;

        // 87 quarantine
        private DiagnosticsQuarantineRow? _selectedQuarantine;
        private bool _isDeletingQuarantine;
        private int _quarantineLoadGeneration;
        private string _quarantineStatusText = String.Empty;
        private string _quarantinePreviewText = String.Empty;

        // 88 audit
        private AuditLogEntry? _selectedAuditEntry;
        private string _auditStatusText = String.Empty;
        private string _auditDetailText = String.Empty;
        private bool _auditFailuresOnly;
        private IReadOnlyList<AuditLogEntry> _allAuditEntries = Array.Empty<AuditLogEntry>();

        // 89/90 spec + driver
        private string _specStatusText = String.Empty;
        private string _driverStatusText = String.Empty;
        private string? _driverVendorUrl;

        public ObservableCollection<LogFileInfo> LogFiles { get; } = new();
        public ObservableCollection<DiagnosticsDiskRow> DiskRows { get; } = new();
        public ObservableCollection<DiagnosticsCacheRow> CacheRows { get; } = new();
        public ObservableCollection<DiagnosticsQuarantineRow> QuarantineRows { get; } = new();
        public ObservableCollection<AuditLogEntry> AuditEntries { get; } = new();

        public ICommand RefreshLogsCommand { get; }
        public ICommand CopyLogCommand { get; }
        public ICommand OpenLogFolderCommand { get; }
        public ICommand RunNetworkCommand { get; }
        public ICommand RefreshDiskCommand { get; }
        public ICommand CleanCacheCommand { get; }
        public ICommand RunIntegrityNowCommand { get; }
        public ICommand RefreshQuarantineCommand { get; }
        public ICommand DeleteQuarantineCommand { get; }
        public ICommand OpenQuarantineFolderCommand { get; }
        public ICommand RefreshAuditCommand { get; }
        public ICommand RefreshSpecCommand { get; }
        public ICommand OpenDriverPageCommand { get; }

        public DiagnosticsViewModel()
        {
            _state = DiagnosticsState.Load();

            RefreshLogsCommand = new RelayCommand(() => _ = LoadLogsAsync(selectNewest: true));
            CopyLogCommand = new RelayCommand(CopyLog);
            OpenLogFolderCommand = new RelayCommand(OpenLogFolder);
            RunNetworkCommand = new AsyncRelayCommand(RunNetworkAsync);
            RefreshDiskCommand = new AsyncRelayCommand(LoadDiskAsync);
            CleanCacheCommand = new AsyncRelayCommand(CleanCacheAsync);
            RunIntegrityNowCommand = new AsyncRelayCommand(RunIntegrityNowAsync);
            RefreshQuarantineCommand = new RelayCommand(() => _ = LoadQuarantineAsync());
            DeleteQuarantineCommand = new AsyncRelayCommand(DeleteQuarantineAsync);
            OpenQuarantineFolderCommand = new RelayCommand(() => OpenFolder(Paths.Quarantine));
            RefreshAuditCommand = new RelayCommand(() => _ = LoadAuditAsync());
            RefreshSpecCommand = new AsyncRelayCommand(() => CheckSpecAsync(updateSnapshot: true));
            OpenDriverPageCommand = new RelayCommand(OpenDriverPage);

            // Follow-tail (2s) and the hourly due-check for item 86
            // share one timer; both no-op unless enabled/due.
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _timer.Tick += OnTimerTick;
            _timer.Start();

            UpdateScheduleStatus();
            _ = InitializeAsync();
        }

        private int _tickCount;

        private void OnTimerTick(object? sender, EventArgs e)
        {
            if (_disposed)
                return;

            if (_followTail && _selectedLogFile is not null)
                _ = LoadLogTailAsync(_selectedLogFile);

            // hourly: 1800 ticks of 2s
            if (++_tickCount % 1800 == 0
                && IntegrityScheduleService.IsDue(_state, DateTimeOffset.UtcNow))
                _ = RunIntegrityNowAsync();
        }

        private async Task InitializeAsync()
        {
            try
            {
                await LoadLogsAsync(selectNewest: true);
                _ = LoadDiskAsync();
                _ = LoadQuarantineAsync();
                _ = LoadAuditAsync();
                _ = CheckSpecAsync(updateSnapshot: false);

                if (IntegrityScheduleService.IsDue(_state, DateTimeOffset.UtcNow))
                    await RunIntegrityNowAsync();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Diagnostics page initialization failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _logLoadGeneration++;
            _timer.Stop();
            _timer.Tick -= OnTimerTick;
        }

        /// <summary>
        /// The page was shown again after <see cref="Dispose"/>
        /// (navigation reuses the page instance): revive the
        /// follow-tail / due-check timer instead of leaving the
        /// page permanently frozen.
        /// </summary>
        public void Resume()
        {
            if (!_disposed)
                return;

            _disposed = false;
            _timer.Tick -= OnTimerTick;
            _timer.Tick += OnTimerTick;
            _timer.Start();

            if (_followTail && _selectedLogFile is not null)
                _ = LoadLogTailAsync(_selectedLogFile);
        }

        // ----------------------------------------------------------
        // 81/82: log viewer + summary
        // ----------------------------------------------------------

        public LogFileInfo? SelectedLogFile
        {
            get => _selectedLogFile;
            set
            {
                _selectedLogFile = value;
                OnPropertyChanged(nameof(SelectedLogFile));
                if (value is not null)
                    _ = LoadLogTailAsync(value);
            }
        }

        public string LogSearchText
        {
            get => _logSearchText;
            set
            {
                _logSearchText = value ?? String.Empty;
                OnPropertyChanged(nameof(LogSearchText));
                ApplyLogFilter();
            }
        }

        public bool FollowTail
        {
            get => _followTail;
            set
            {
                _followTail = value;
                OnPropertyChanged(nameof(FollowTail));

                // invalidate any tail load already in flight so a
                // stale read cannot land after toggling
                _logLoadGeneration++;

                if (value && _selectedLogFile is not null)
                    _ = LoadLogTailAsync(_selectedLogFile);
            }
        }

        public string LogText
        {
            get => _logText;
            private set { _logText = value ?? String.Empty; OnPropertyChanged(nameof(LogText)); }
        }

        public string LogStatusText
        {
            get => _logStatusText;
            private set { _logStatusText = value ?? String.Empty; OnPropertyChanged(nameof(LogStatusText)); }
        }

        public string LogSummaryText
        {
            get => _logSummaryText;
            private set { _logSummaryText = value ?? String.Empty; OnPropertyChanged(nameof(LogSummaryText)); }
        }

        private async Task LoadLogsAsync(bool selectNewest)
        {
            int generation = ++_logListGeneration;

            try
            {
                IReadOnlyList<LogFileInfo> files =
                    await Task.Run(() => ClientLogService.ListLogFiles());

                if (_disposed || generation != _logListGeneration)
                    return;

                string? previousPath = _selectedLogFile?.FullPath;
                LogFiles.Clear();
                foreach (LogFileInfo file in files)
                    LogFiles.Add(file);

                LogFileInfo? next = files.FirstOrDefault(f =>
                        String.Equals(f.FullPath, previousPath, StringComparison.OrdinalIgnoreCase))
                    ?? (selectNewest ? files.FirstOrDefault() : null);

                if (next is null)
                {
                    _selectedLogFile = null;
                    OnPropertyChanged(nameof(SelectedLogFile));
                    LogText = String.Empty;
                    LogSummaryText = String.Empty;
                    LogStatusText = Strings.Menu_Diagnostics_Log_None;
                }
                else if (!String.Equals(next.FullPath, previousPath, StringComparison.OrdinalIgnoreCase)
                         || _logLines.Count == 0)
                {
                    SelectedLogFile = next;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not list log files");
                App.Logger.WriteException(LOG_IDENT, ex);
                LogStatusText = String.Format(Strings.Menu_Diagnostics_Failed, ex.Message);
            }
        }

        private async Task LoadLogTailAsync(LogFileInfo file)
        {
            int generation = ++_logLoadGeneration;

            try
            {
                LogTailResult result = await Task.Run(() => ClientLogService.ReadTail(file.FullPath));

                // a newer load (selection change, follow-tail toggle,
                // next timer tick) supersedes this result
                if (_disposed
                    || generation != _logLoadGeneration
                    || !String.Equals(_selectedLogFile?.FullPath, file.FullPath,
                        StringComparison.OrdinalIgnoreCase))
                    return;

                if (result.Error is not null)
                {
                    LogStatusText = String.Format(Strings.Menu_Diagnostics_Failed, result.Error);
                    return;
                }

                _logLines = result.Lines;
                ApplyLogFilter();

                LogStatusText = String.Format(
                    result.Truncated
                        ? Strings.Menu_Diagnostics_Log_StatusTruncated
                        : Strings.Menu_Diagnostics_Log_Status,
                    file.Name, result.Lines.Count, FormatBytes(file.SizeBytes));

                LogSummary summary = ClientLogService.Summarize(result.Lines);
                var builder = new StringBuilder();
                builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Log_SummaryCounts,
                    summary.TotalLines, summary.ErrorLines, summary.WarningLines));
                foreach (LogSummaryEntry entry in summary.TopErrors)
                    builder.AppendLine($"×{entry.Count}  {entry.Example}");
                LogSummaryText = builder.ToString().TrimEnd();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read log tail");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private void ApplyLogFilter()
        {
            IEnumerable<string> lines = _logLines;
            if (!String.IsNullOrWhiteSpace(_logSearchText))
            {
                lines = lines.Where(line =>
                    line.Contains(_logSearchText, StringComparison.OrdinalIgnoreCase));
            }
            LogText = String.Join("\n", lines);
        }

        private void CopyLog()
        {
            // LogText is already redacted (redaction happens in
            // ClientLogService before lines reach this view model).
            try
            {
                Clipboard.SetText(LogText);
                Frontend.ShowMessageBox(Strings.Menu_Diagnostics_Copied, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not copy log text");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Diagnostics_Failed, ex.Message), MessageBoxImage.Error);
            }
        }

        private void OpenLogFolder()
        {
            string? folder = _selectedLogFile is null
                ? Paths.Logs
                : Path.GetDirectoryName(_selectedLogFile.FullPath);
            if (!String.IsNullOrEmpty(folder))
                OpenFolder(folder);
        }

        // ----------------------------------------------------------
        // 83: network diagnostics
        // ----------------------------------------------------------

        public string NetworkText
        {
            get => _networkText;
            private set { _networkText = value ?? String.Empty; OnPropertyChanged(nameof(NetworkText)); }
        }

        public bool IsNetworkRunning
        {
            get => _isNetworkRunning;
            private set
            {
                _isNetworkRunning = value;
                OnPropertyChanged(nameof(IsNetworkRunning));
                OnPropertyChanged(nameof(NetworkButtonEnabled));
            }
        }

        public bool NetworkButtonEnabled => !_isNetworkRunning;

        private async Task RunNetworkAsync()
        {
            if (_isNetworkRunning)
                return;

            IsNetworkRunning = true;
            NetworkText = Strings.Common_Loading;
            try
            {
                NetworkDiagnosticsResult result = await NetworkDiagnosticsService.RunAsync();
                var builder = new StringBuilder();

                foreach (NetworkProbeResult probe in result.Probes)
                {
                    if (probe.Reachable)
                    {
                        builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Network_Ok,
                            probe.Name,
                            probe.LatencyMs?.ToString("0", CultureInfo.InvariantCulture) ?? "—",
                            probe.DnsMs?.ToString("0", CultureInfo.InvariantCulture) ?? "—"));
                    }
                    else
                    {
                        builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Network_Failed,
                            probe.Name, probe.Error ?? "—"));
                    }
                }

                builder.AppendLine();
                if (result.DownloadMegabytesPerSecond is not null)
                {
                    builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Network_Speed,
                        result.DownloadMegabytesPerSecond.Value.ToString("0.0", CultureInfo.InvariantCulture),
                        FormatBytes(result.DownloadBytesMeasured)));
                }
                else
                {
                    builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Network_SpeedUnavailable,
                        result.SpeedNote ?? "—"));
                }

                NetworkText = builder.ToString().TrimEnd();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Network diagnostics failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                NetworkText = String.Format(Strings.Menu_Diagnostics_Failed, ex.Message);
            }
            finally
            {
                IsNetworkRunning = false;
            }
        }

        // ----------------------------------------------------------
        // 84/85: disk usage + cache clean
        // ----------------------------------------------------------

        public string DiskStatusText
        {
            get => _diskStatusText;
            private set { _diskStatusText = value ?? String.Empty; OnPropertyChanged(nameof(DiskStatusText)); }
        }

        public string CacheStatusText
        {
            get => _cacheStatusText;
            private set { _cacheStatusText = value ?? String.Empty; OnPropertyChanged(nameof(CacheStatusText)); }
        }

        public bool DiskButtonEnabled => !_isDiskRunning && !_isCacheCleaning;

        private async Task LoadDiskAsync()
        {
            if (_isDiskRunning)
                return;

            _isDiskRunning = true;
            OnPropertyChanged(nameof(DiskButtonEnabled));
            DiskStatusText = Strings.Common_Loading;
            try
            {
                IReadOnlyList<DiskCategoryUsage> usage =
                    await Task.Run(() => DiskUsageService.ScanUsage());

                DiskRows.Clear();
                long total = 0;
                foreach (DiskCategoryUsage category in usage.Where(u => u.Exists))
                {
                    total += category.Bytes;
                    DiskRows.Add(new DiagnosticsDiskRow
                    {
                        Label = DiskCategoryLabel(category.Kind),
                        Value = String.Format(Strings.Menu_Diagnostics_Disk_Row,
                            FormatBytes(category.Bytes), category.FileCount)
                            + (category.IsPartial ? " +" : "")
                    });
                }
                DiskStatusText = String.Format(Strings.Menu_Diagnostics_Disk_Total, FormatBytes(total));

                IReadOnlyList<CacheCleanCandidate> candidates =
                    await DiskUsageService.ScanCleanCandidatesAsync();

                CacheRows.Clear();
                foreach (CacheCleanCandidate candidate in candidates)
                {
                    string detail = candidate.UnavailableReason is not null
                        ? candidate.UnavailableReason
                        : String.Format(Strings.Menu_Diagnostics_Disk_Row,
                            FormatBytes(candidate.Bytes), candidate.ItemCount);

                    CacheRows.Add(new DiagnosticsCacheRow
                    {
                        Kind = candidate.Kind,
                        Label = CacheKindLabel(candidate.Kind),
                        Detail = detail,
                        IsAvailable = candidate.IsAvailable,
                        // Old Roblox logs live outside Tide's folder;
                        // leave them opt-in rather than pre-checked.
                        IsChecked = candidate.IsAvailable
                                    && candidate.Kind != CacheCleanKind.OldRobloxLogs
                    });
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Disk scan failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                DiskStatusText = String.Format(Strings.Menu_Diagnostics_Failed, ex.Message);
            }
            finally
            {
                _isDiskRunning = false;
                OnPropertyChanged(nameof(DiskButtonEnabled));
            }
        }

        private async Task CleanCacheAsync()
        {
            if (_isCacheCleaning || _isDiskRunning)
                return;

            List<CacheCleanKind> selected = CacheRows
                .Where(row => row.IsChecked && row.IsAvailable)
                .Select(row => row.Kind)
                .ToList();

            if (selected.Count == 0)
            {
                CacheStatusText = Strings.Menu_Diagnostics_Cache_NoneSelected;
                return;
            }

            string names = String.Join("\n", CacheRows
                .Where(row => row.IsChecked && row.IsAvailable)
                .Select(row => $"- {row.Label} ({row.Detail})"));

            MessageBoxResult answer = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Diagnostics_Cache_Confirm, names),
                MessageBoxImage.Warning, MessageBoxButton.YesNo, MessageBoxResult.No);

            if (answer != MessageBoxResult.Yes)
                return;

            _isCacheCleaning = true;
            OnPropertyChanged(nameof(DiskButtonEnabled));
            CacheStatusText = Strings.Common_Loading;
            try
            {
                CacheCleanResult result = await DiskUsageService.CleanAsync(selected);
                var builder = new StringBuilder();
                builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Cache_Done,
                    FormatBytes(result.FreedBytes), result.DeletedItems, result.FailedItems));
                foreach (string note in result.Notes)
                    builder.AppendLine(note);
                CacheStatusText = builder.ToString().TrimEnd();

                await LoadDiskAsync();
                await LoadQuarantineAsync();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Cache clean failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                CacheStatusText = String.Format(Strings.Menu_Diagnostics_Failed, ex.Message);
            }
            finally
            {
                _isCacheCleaning = false;
                OnPropertyChanged(nameof(DiskButtonEnabled));
            }
        }

        private static string DiskCategoryLabel(DiskCategoryKind kind) => kind switch
        {
            DiskCategoryKind.Versions => Strings.Menu_Diagnostics_Disk_Versions,
            DiskCategoryKind.VersionsVng => Strings.Menu_Diagnostics_Disk_VersionsVng,
            DiskCategoryKind.Classic => Strings.Menu_Diagnostics_Disk_Classic,
            DiskCategoryKind.Downloads => Strings.Menu_Diagnostics_Disk_Downloads,
            DiskCategoryKind.ImageCache => Strings.Menu_Diagnostics_Disk_ImageCache,
            DiskCategoryKind.Logs => Strings.Menu_Diagnostics_Disk_Logs,
            DiskCategoryKind.Quarantine => Strings.Menu_Diagnostics_Disk_Quarantine,
            DiskCategoryKind.Modifications => Strings.Menu_Diagnostics_Disk_Modifications,
            DiskCategoryKind.Instances => Strings.Menu_Diagnostics_Disk_Instances,
            DiskCategoryKind.CustomThemes => Strings.Menu_Diagnostics_Disk_CustomThemes,
            DiskCategoryKind.Fonts => Strings.Menu_Diagnostics_Disk_Fonts,
            DiskCategoryKind.Integrations => Strings.Menu_Diagnostics_Disk_Integrations,
            DiskCategoryKind.Temp => Strings.Menu_Diagnostics_Disk_Temp,
            DiskCategoryKind.RobloxLogs => Strings.Menu_Diagnostics_Disk_RobloxLogs,
            _ => Strings.Menu_Diagnostics_Disk_Other
        };

        private static string CacheKindLabel(CacheCleanKind kind) => kind switch
        {
            CacheCleanKind.OldVersionFolders => Strings.Menu_Diagnostics_Cache_OldVersions,
            CacheCleanKind.PackageDownloads => Strings.Menu_Diagnostics_Cache_Downloads,
            CacheCleanKind.ImageCache => Strings.Menu_Diagnostics_Cache_ImageCache,
            CacheCleanKind.OldTideLogs => Strings.Menu_Diagnostics_Cache_OldLogs,
            CacheCleanKind.TempFiles => Strings.Menu_Diagnostics_Cache_Temp,
            _ => Strings.Menu_Diagnostics_Cache_RobloxLogs
        };

        // ----------------------------------------------------------
        // 86: periodic integrity recheck
        // ----------------------------------------------------------

        public bool ScheduleEnabled
        {
            get => _state.IntegrityScheduleEnabled;
            set
            {
                _state.IntegrityScheduleEnabled = value;
                _state.Save();
                OnPropertyChanged(nameof(ScheduleEnabled));
                UpdateScheduleStatus();
            }
        }

        /// <summary>0 = daily, 1 = weekly, 2 = monthly.</summary>
        public int ScheduleIntervalIndex
        {
            get => _state.IntegrityIntervalDays switch { 1 => 0, 30 => 2, _ => 1 };
            set
            {
                _state.IntegrityIntervalDays = value switch { 0 => 1, 2 => 30, _ => 7 };
                _state.Save();
                OnPropertyChanged(nameof(ScheduleIntervalIndex));
                UpdateScheduleStatus();
            }
        }

        public string ScheduleStatusText
        {
            get => _scheduleStatusText;
            private set { _scheduleStatusText = value ?? String.Empty; OnPropertyChanged(nameof(ScheduleStatusText)); }
        }

        public bool IntegrityButtonEnabled => !_isIntegrityRunning;

        private void UpdateScheduleStatus()
        {
            var builder = new StringBuilder();

            if (_state.LastIntegrityCheckUtc is null)
            {
                builder.AppendLine(Strings.Menu_Diagnostics_Schedule_NeverRun);
            }
            else
            {
                builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Schedule_LastRun,
                    _state.LastIntegrityCheckUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                    _state.LastIntegrityPassed == true
                        ? Strings.Menu_Diagnostics_Passed
                        : Strings.Menu_Diagnostics_FailedVerdict,
                    _state.LastIntegrityGuid,
                    _state.LastIntegrityFindings));
            }

            DateTimeOffset? next = IntegrityScheduleService.NextDueUtc(_state);
            if (next is not null)
            {
                builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Schedule_NextDue,
                    next.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
            }

            ScheduleStatusText = builder.ToString().TrimEnd();
        }

        private async Task RunIntegrityNowAsync()
        {
            if (_isIntegrityRunning)
                return;

            _isIntegrityRunning = true;
            OnPropertyChanged(nameof(IntegrityButtonEnabled));
            ScheduleStatusText = Strings.Menu_Diagnostics_Schedule_Running;
            try
            {
                IntegrityReport? report = await IntegrityScheduleService.RunNowAsync(_state);

                if (report is null)
                {
                    ScheduleStatusText = Strings.Menu_Diagnostics_Schedule_NoBuild;
                    return;
                }

                UpdateScheduleStatus();
                await LoadAuditAsync();

                if (!report.Passed)
                {
                    Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_Diagnostics_Schedule_FailedWarning,
                            report.VersionGuid, report.Findings.Count),
                        MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Integrity recheck failed to run");
                App.Logger.WriteException(LOG_IDENT, ex);
                ScheduleStatusText = String.Format(Strings.Menu_Diagnostics_Failed, ex.Message);
            }
            finally
            {
                _isIntegrityRunning = false;
                OnPropertyChanged(nameof(IntegrityButtonEnabled));
            }
        }

        // ----------------------------------------------------------
        // 87: quarantine management
        // ----------------------------------------------------------

        public DiagnosticsQuarantineRow? SelectedQuarantine
        {
            get => _selectedQuarantine;
            set
            {
                _selectedQuarantine = value;
                OnPropertyChanged(nameof(SelectedQuarantine));
                QuarantinePreviewText = value?.Entry.ReportPreview ?? String.Empty;
            }
        }

        public string QuarantineStatusText
        {
            get => _quarantineStatusText;
            private set { _quarantineStatusText = value ?? String.Empty; OnPropertyChanged(nameof(QuarantineStatusText)); }
        }

        public string QuarantinePreviewText
        {
            get => _quarantinePreviewText;
            private set { _quarantinePreviewText = value ?? String.Empty; OnPropertyChanged(nameof(QuarantinePreviewText)); }
        }

        private async Task LoadQuarantineAsync()
        {
            int generation = ++_quarantineLoadGeneration;

            try
            {
                IReadOnlyList<QuarantineEntry> entries =
                    await Task.Run(() => QuarantineManagerService.ListEntries());

                if (_disposed || generation != _quarantineLoadGeneration)
                    return;

                QuarantineRows.Clear();
                foreach (QuarantineEntry entry in entries)
                {
                    QuarantineRows.Add(new DiagnosticsQuarantineRow
                    {
                        Entry = entry,
                        Label = entry.FolderName,
                        Detail = String.Format(Strings.Menu_Diagnostics_Quarantine_Row,
                            entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                            FormatBytes(entry.Bytes),
                            entry.HasBuild
                                ? Strings.Menu_Diagnostics_Quarantine_HasBuild
                                : Strings.Menu_Diagnostics_Quarantine_ReportOnly)
                    });
                }

                QuarantineStatusText = entries.Count == 0
                    ? Strings.Menu_Diagnostics_Quarantine_None
                    : String.Format(Strings.Menu_Diagnostics_Quarantine_Count,
                        entries.Count, FormatBytes(entries.Sum(e => e.Bytes)));

                if (_selectedQuarantine is not null
                    && QuarantineRows.All(r => r.Entry.FullPath != _selectedQuarantine.Entry.FullPath))
                    SelectedQuarantine = null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not list quarantine");
                App.Logger.WriteException(LOG_IDENT, ex);
                QuarantineStatusText = String.Format(Strings.Menu_Diagnostics_Failed, ex.Message);
            }
        }

        public bool QuarantineDeleteEnabled => !_isDeletingQuarantine;

        private async Task DeleteQuarantineAsync()
        {
            DiagnosticsQuarantineRow? row = _selectedQuarantine;
            if (row is null || _isDeletingQuarantine)
                return;

            MessageBoxResult answer = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Diagnostics_Quarantine_DeleteConfirm,
                    row.Entry.FolderName, FormatBytes(row.Entry.Bytes)),
                MessageBoxImage.Warning, MessageBoxButton.YesNo, MessageBoxResult.No);

            if (answer != MessageBoxResult.Yes)
                return;

            _isDeletingQuarantine = true;
            OnPropertyChanged(nameof(QuarantineDeleteEnabled));

            bool deleted;

            try
            {
                deleted = await Task.Run(
                    () => QuarantineManagerService.DeleteEntry(row.Entry.FullPath));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Quarantine delete failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                deleted = false;
            }
            finally
            {
                _isDeletingQuarantine = false;
                OnPropertyChanged(nameof(QuarantineDeleteEnabled));
            }

            if (deleted)
            {
                // only clear the selection when the entry is
                // actually gone; a failed delete keeps it selected
                if (_selectedQuarantine?.Entry.FullPath == row.Entry.FullPath)
                    SelectedQuarantine = null;

                _ = LoadQuarantineAsync();
                _ = LoadDiskAsync();
            }
            else
            {
                Frontend.ShowMessageBox(Strings.Menu_Diagnostics_Quarantine_DeleteFailed,
                    MessageBoxImage.Error);
            }
        }

        // ----------------------------------------------------------
        // 88: audit log viewer
        // ----------------------------------------------------------

        public AuditLogEntry? SelectedAuditEntry
        {
            get => _selectedAuditEntry;
            set
            {
                _selectedAuditEntry = value;
                OnPropertyChanged(nameof(SelectedAuditEntry));
                AuditDetailText = value is null
                    ? String.Empty
                    : String.Join("\n", new[]
                    {
                        value.DisplayLine,
                        value.LayersSummary,
                        value.ReasonCodesSummary
                    }.Where(s => !String.IsNullOrEmpty(s)));
            }
        }

        public bool AuditFailuresOnly
        {
            get => _auditFailuresOnly;
            set
            {
                _auditFailuresOnly = value;
                OnPropertyChanged(nameof(AuditFailuresOnly));
                ApplyAuditFilter();
            }
        }

        public string AuditStatusText
        {
            get => _auditStatusText;
            private set { _auditStatusText = value ?? String.Empty; OnPropertyChanged(nameof(AuditStatusText)); }
        }

        public string AuditDetailText
        {
            get => _auditDetailText;
            private set { _auditDetailText = value ?? String.Empty; OnPropertyChanged(nameof(AuditDetailText)); }
        }

        private async Task LoadAuditAsync()
        {
            try
            {
                AuditLogService.AuditLogReadResult result =
                    await Task.Run(() => AuditLogService.Read());

                _allAuditEntries = result.Entries;
                ApplyAuditFilter();

                AuditStatusText = !result.FileExists
                    ? Strings.Menu_Diagnostics_Audit_None
                    : String.Format(Strings.Menu_Diagnostics_Audit_Count,
                        result.Entries.Count, result.MalformedLines);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read audit log");
                App.Logger.WriteException(LOG_IDENT, ex);
                AuditStatusText = String.Format(Strings.Menu_Diagnostics_Failed, ex.Message);
            }
        }

        private void ApplyAuditFilter()
        {
            AuditEntries.Clear();
            foreach (AuditLogEntry entry in _allAuditEntries
                         .Where(e => !_auditFailuresOnly || !e.Passed))
                AuditEntries.Add(entry);
        }

        // ----------------------------------------------------------
        // 89/90: spec change + driver notice
        // ----------------------------------------------------------

        public string SpecStatusText
        {
            get => _specStatusText;
            private set { _specStatusText = value ?? String.Empty; OnPropertyChanged(nameof(SpecStatusText)); }
        }

        public string DriverStatusText
        {
            get => _driverStatusText;
            private set { _driverStatusText = value ?? String.Empty; OnPropertyChanged(nameof(DriverStatusText)); }
        }

        public Visibility DriverPageVisibility =>
            _driverVendorUrl is null ? Visibility.Collapsed : Visibility.Visible;

        private async Task CheckSpecAsync(bool updateSnapshot)
        {
            SpecStatusText = Strings.Common_Loading;
            try
            {
                PcSpecsSnapshot snapshot = await PcSpecsService.CollectAsync();
                Dictionary<string, string> current =
                    SpecChangeService.BuildStableSnapshot(snapshot);

                var builder = new StringBuilder();
                if (_state.SpecSnapshot.Count == 0 || _state.SpecSnapshotUtc is null)
                {
                    builder.AppendLine(Strings.Menu_Diagnostics_Spec_FirstSnapshot);
                }
                else
                {
                    IReadOnlyList<SpecChange> changes =
                        SpecChangeService.Diff(_state.SpecSnapshot, current);

                    if (changes.Count == 0)
                    {
                        builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Spec_NoChange,
                            _state.SpecSnapshotUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
                    }
                    else
                    {
                        builder.AppendLine(String.Format(Strings.Menu_Diagnostics_Spec_Changed,
                            _state.SpecSnapshotUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                            changes.Count));
                        foreach (SpecChange change in changes)
                            builder.AppendLine($"{change.Label}: {change.Before} → {change.After}");
                    }
                }

                SpecStatusText = builder.ToString().TrimEnd();

                // The snapshot advances on an explicit refresh, and
                // on first sight; a plain page open keeps the old
                // baseline so changes stay visible until acknowledged
                // by refreshing.
                if (updateSnapshot || _state.SpecSnapshot.Count == 0)
                {
                    _state.SpecSnapshot = current;
                    _state.SpecSnapshotUtc = DateTimeOffset.UtcNow;
                    _state.Save();
                }

                UpdateDriverNotice(snapshot);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Spec check failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                SpecStatusText = String.Format(Strings.Menu_Diagnostics_Failed, ex.Message);
            }
        }

        private void UpdateDriverNotice(PcSpecsSnapshot snapshot)
        {
            IReadOnlyList<DriverNotice> notices =
                SpecChangeService.FindOldDrivers(snapshot, DateTime.Today);

            if (notices.Count == 0)
            {
                DriverStatusText = String.Format(Strings.Menu_Diagnostics_Driver_Ok,
                    SpecChangeService.DriverAgeNoticeDays);
                _driverVendorUrl = null;
                OnPropertyChanged(nameof(DriverPageVisibility));
                return;
            }

            DriverNotice notice = notices[0];
            DriverStatusText = String.Format(Strings.Menu_Diagnostics_Driver_Old,
                notice.GpuName, notice.DriverVersion,
                notice.DriverDate?.ToString("yyyy-MM-dd") ?? "—",
                notice.AgeDays);
            _driverVendorUrl = notice.VendorUrl;
            OnPropertyChanged(nameof(DriverPageVisibility));

            // Notify once per installed driver version; the text
            // above stays visible on the page regardless.
            if (!String.Equals(_state.DriverNotifiedKey, notice.Key, StringComparison.Ordinal))
            {
                _state.DriverNotifiedKey = notice.Key;
                _state.Save();
                Frontend.ShowMessageBox(DriverStatusText, MessageBoxImage.Information);
            }
        }

        private void OpenDriverPage()
        {
            if (_driverVendorUrl is null)
                return;

            try
            {
                Utilities.ShellExecute(_driverVendorUrl);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not open vendor driver page");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // ----------------------------------------------------------
        // helpers
        // ----------------------------------------------------------

        private static void OpenFolder(string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                Utilities.OpenInExplorer(folder);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not open folder {folder}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        internal static string FormatBytes(long bytes)
        {
            double value = bytes;
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return unit == 0
                ? $"{bytes} B"
                : $"{value.ToString("0.##", CultureInfo.InvariantCulture)} {units[unit]}";
        }
    }
}
