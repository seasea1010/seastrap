using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    public class ChannelEntryViewModel : NotifyPropertyChangedViewModel
    {
        private string _detailText = String.Empty;
        private bool _isCurrent;

        public string Name { get; set; } = String.Empty;

        public string DetailText
        {
            get => _detailText;
            set
            {
                _detailText = value ?? String.Empty;
                OnPropertyChanged(nameof(DetailText));
            }
        }

        public bool IsCurrent
        {
            get => _isCurrent;
            set
            {
                _isCurrent = value;
                OnPropertyChanged(nameof(IsCurrent));
                OnPropertyChanged(nameof(CurrentVisibility));
                OnPropertyChanged(nameof(SwitchVisibility));
            }
        }

        public Visibility CurrentVisibility => IsCurrent ? Visibility.Visible : Visibility.Collapsed;

        public Visibility SwitchVisibility => IsCurrent ? Visibility.Collapsed : Visibility.Visible;
    }

    public class StudioTargetEntryViewModel
    {
        public string VersionGuid { get; set; } = String.Empty;
        public string DetailText { get; set; } = String.Empty;
    }

    /// <summary>
    /// Items 11-20 UI: version diff, release info, favorites/memos
    /// (row-level parts live on the downgrader rows), auto-archive,
    /// channel switching, the Studio downgrader, capacity cleanup
    /// rules, pin expiry and new-version change notification. Kept in
    /// its own view model under the downgrader section so the existing
    /// downgrader logic is untouched except for small hooks (favorite /
    /// memo badges, auto-archive before a switch, pin-expiry check).
    /// Deployments always run through a normal bootstrapper process, so
    /// the existing completeness/signature gates decide; nothing here
    /// downloads or switches a version by itself.
    /// </summary>
    public class ManagerVersionExtrasViewModel : NotifyPropertyChangedViewModel
    {
        private const string LOG_IDENT = "ManagerVersionExtrasViewModel";

        private readonly ManagerDowngraderViewModel _parent;
        private bool _isBusy;
        private string _statusText = String.Empty;
        private string _diffFromGuid = String.Empty;
        private string _diffToGuid = String.Empty;
        private string _diffResultText = String.Empty;
        private string _notesGuidText = String.Empty;
        private string _notesResultText = String.Empty;
        private string _memoGuidText = String.Empty;
        private string _memoText = String.Empty;
        private string _memoListText = String.Empty;
        private string _archivedListText = String.Empty;
        private string _unarchiveGuidText = String.Empty;
        private string _currentChannelText = String.Empty;
        private string _studioCurrentText = String.Empty;
        private string _studioManualGuidText = String.Empty;
        private string _keepCountText = String.Empty;
        private string _maxGigabytesText = String.Empty;
        private string _maxAgeDaysText = String.Empty;
        private string _cleanupResultText = String.Empty;
        private string _pinExpiryDaysText = "30";
        private string _pinExpiryText = String.Empty;
        private string _changeLogText = String.Empty;
        private bool _autoCleanupStarted;

        public ObservableCollection<string> InstalledGuids { get; } = new();
        public ObservableCollection<ChannelEntryViewModel> Channels { get; } = new();
        public ObservableCollection<StudioTargetEntryViewModel> StudioTargets { get; } = new();

        public ManagerVersionExtrasViewModel(ManagerDowngraderViewModel parent)
        {
            _gateChangedHandler = () =>
            {
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanAct));
            };
            ManagerOperationGate.Subscribe(_gateChangedHandler);
            _parent = parent;

            DiffCommand = new AsyncRelayCommand(DiffAsync);
            NotesCommand = new AsyncRelayCommand(NotesAsync);
            OpenDeployHistoryCommand = new RelayCommand(OpenDeployHistory);
            SaveMemoCommand = new RelayCommand(SaveMemo);
            ArchiveCurrentCommand = new RelayCommand(ArchiveCurrent);
            UnarchiveCommand = new RelayCommand(Unarchive);
            RefreshChannelsCommand = new AsyncRelayCommand(RefreshChannelsAsync);
            SwitchChannelCommand = new AsyncRelayCommand<ChannelEntryViewModel>(
                entry => entry is null ? Task.CompletedTask : SwitchChannelAsync(entry.Name));
            RefreshStudioCommand = new AsyncRelayCommand(RefreshStudioAsync);
            ApplyStudioTargetCommand = new AsyncRelayCommand<StudioTargetEntryViewModel>(
                entry => entry is null ? Task.CompletedTask : ApplyStudioAsync(entry.VersionGuid));
            ApplyStudioManualCommand = new AsyncRelayCommand(
                () => ApplyStudioAsync((_studioManualGuidText ?? String.Empty).Trim().ToLowerInvariant()));
            BackToLatestStudioCommand = new AsyncRelayCommand(BackToLatestStudioAsync);
            SaveCleanupRulesCommand = new RelayCommand(SaveCleanupRules);
            RunCleanupRulesCommand = new AsyncRelayCommand(async () => await RunCleanupRulesAsync(manual: true));
            SetPinExpiryCommand = new RelayCommand(SetPinExpiry);
            ClearPinExpiryCommand = new RelayCommand(ClearPinExpiry);
            CheckNewVersionsCommand = new AsyncRelayCommand(CheckNewVersionsAsync);

            foreach (string channel in VersionChannelService.KnownChannels)
                Channels.Add(new ChannelEntryViewModel { Name = channel });

            _keepCountText = App.Settings.Prop.VersionCleanupKeepCount.ToString(CultureInfo.InvariantCulture);
            _maxGigabytesText = App.Settings.Prop.VersionCleanupMaxGigabytes.ToString(CultureInfo.InvariantCulture);
            _maxAgeDaysText = App.Settings.Prop.VersionCleanupMaxAgeDays.ToString(CultureInfo.InvariantCulture);

            RefreshLocal();
        }

        private readonly Action _gateChangedHandler;

        // busy also while another Manager section holds the shared
        // operation gate, so deploys/cleanups cannot overlap
        public bool IsBusy
        {
            get => _isBusy || ManagerOperationGate.IsHeldByOther(this);
            private set
            {
                if (value)
                {
                    if (!ManagerOperationGate.TryEnter(this))
                    {
                        OnPropertyChanged(nameof(IsBusy));
                        OnPropertyChanged(nameof(CanAct));
                        return;
                    }

                    _isBusy = true;
                }
                else
                {
                    _isBusy = false;
                    ManagerOperationGate.Exit(this);
                }

                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanAct));
            }
        }

        public bool CanAct => !IsBusy;

        /// <summary>Claim busy + the shared Manager gate; false
        /// when another section is already operating (checked
        /// again here because confirmation dialogs pump messages
        /// and another operation can start behind them).</summary>
        private bool TryAcquireBusy()
        {
            if (IsBusy)
                return false;

            IsBusy = true;
            return _isBusy;
        }

        public string StatusText
        {
            get => _statusText;
            private set
            {
                _statusText = value ?? String.Empty;
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusVisibility));
            }
        }

        public Visibility StatusVisibility =>
            String.IsNullOrEmpty(StatusText) ? Visibility.Collapsed : Visibility.Visible;

        public ICommand DiffCommand { get; }
        public ICommand NotesCommand { get; }
        public ICommand OpenDeployHistoryCommand { get; }
        public ICommand SaveMemoCommand { get; }
        public ICommand ArchiveCurrentCommand { get; }
        public ICommand UnarchiveCommand { get; }
        public ICommand RefreshChannelsCommand { get; }
        public ICommand SwitchChannelCommand { get; }
        public ICommand RefreshStudioCommand { get; }
        public ICommand ApplyStudioTargetCommand { get; }
        public ICommand ApplyStudioManualCommand { get; }
        public ICommand BackToLatestStudioCommand { get; }
        public ICommand SaveCleanupRulesCommand { get; }
        public ICommand RunCleanupRulesCommand { get; }
        public ICommand SetPinExpiryCommand { get; }
        public ICommand ClearPinExpiryCommand { get; }
        public ICommand CheckNewVersionsCommand { get; }

        public string DiffFromGuid
        {
            get => _diffFromGuid;
            set { _diffFromGuid = value ?? String.Empty; OnPropertyChanged(nameof(DiffFromGuid)); }
        }

        public string DiffToGuid
        {
            get => _diffToGuid;
            set { _diffToGuid = value ?? String.Empty; OnPropertyChanged(nameof(DiffToGuid)); }
        }

        public string DiffResultText
        {
            get => _diffResultText;
            private set { _diffResultText = value ?? String.Empty; OnPropertyChanged(nameof(DiffResultText)); }
        }

        public Visibility DiffResultVisibility =>
            String.IsNullOrEmpty(_diffResultText) ? Visibility.Collapsed : Visibility.Visible;

        public string NotesGuidText
        {
            get => _notesGuidText;
            set { _notesGuidText = value ?? String.Empty; OnPropertyChanged(nameof(NotesGuidText)); }
        }

        public string NotesResultText
        {
            get => _notesResultText;
            private set { _notesResultText = value ?? String.Empty; OnPropertyChanged(nameof(NotesResultText)); }
        }

        public Visibility NotesResultVisibility =>
            String.IsNullOrEmpty(_notesResultText) ? Visibility.Collapsed : Visibility.Visible;

        public string MemoGuidText
        {
            get => _memoGuidText;
            set
            {
                _memoGuidText = value ?? String.Empty;
                OnPropertyChanged(nameof(MemoGuidText));

                // picking a GUID loads its existing memo for editing
                string guid = (_memoGuidText ?? String.Empty).Trim().ToLowerInvariant();

                if (InstanceManager.IsUsableVersionGuid(guid))
                    MemoText = VersionExtrasService.GetMemo(guid);
            }
        }

        public string MemoText
        {
            get => _memoText;
            set { _memoText = value ?? String.Empty; OnPropertyChanged(nameof(MemoText)); }
        }

        public string MemoListText
        {
            get => _memoListText;
            private set { _memoListText = value ?? String.Empty; OnPropertyChanged(nameof(MemoListText)); }
        }

        public bool AutoArchiveEnabled
        {
            get => App.Settings.Prop.VersionAutoArchiveBeforeSwitch;
            set
            {
                App.Settings.Prop.VersionAutoArchiveBeforeSwitch = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(AutoArchiveEnabled));
            }
        }

        public string ArchivedListText
        {
            get => _archivedListText;
            private set { _archivedListText = value ?? String.Empty; OnPropertyChanged(nameof(ArchivedListText)); }
        }

        public string UnarchiveGuidText
        {
            get => _unarchiveGuidText;
            set { _unarchiveGuidText = value ?? String.Empty; OnPropertyChanged(nameof(UnarchiveGuidText)); }
        }

        public string CurrentChannelText
        {
            get => _currentChannelText;
            private set { _currentChannelText = value ?? String.Empty; OnPropertyChanged(nameof(CurrentChannelText)); }
        }

        public string StudioCurrentText
        {
            get => _studioCurrentText;
            private set { _studioCurrentText = value ?? String.Empty; OnPropertyChanged(nameof(StudioCurrentText)); }
        }

        public string StudioManualGuidText
        {
            get => _studioManualGuidText;
            set { _studioManualGuidText = value ?? String.Empty; OnPropertyChanged(nameof(StudioManualGuidText)); }
        }

        public bool CleanupEnabled
        {
            get => App.Settings.Prop.VersionCleanupEnabled;
            set
            {
                App.Settings.Prop.VersionCleanupEnabled = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(CleanupEnabled));
            }
        }

        public string KeepCountText
        {
            get => _keepCountText;
            set { _keepCountText = value ?? String.Empty; OnPropertyChanged(nameof(KeepCountText)); }
        }

        public string MaxGigabytesText
        {
            get => _maxGigabytesText;
            set { _maxGigabytesText = value ?? String.Empty; OnPropertyChanged(nameof(MaxGigabytesText)); }
        }

        public string MaxAgeDaysText
        {
            get => _maxAgeDaysText;
            set { _maxAgeDaysText = value ?? String.Empty; OnPropertyChanged(nameof(MaxAgeDaysText)); }
        }

        public string CleanupResultText
        {
            get => _cleanupResultText;
            private set { _cleanupResultText = value ?? String.Empty; OnPropertyChanged(nameof(CleanupResultText)); }
        }

        public string PinExpiryDaysText
        {
            get => _pinExpiryDaysText;
            set { _pinExpiryDaysText = value ?? String.Empty; OnPropertyChanged(nameof(PinExpiryDaysText)); }
        }

        public string PinExpiryText
        {
            get => _pinExpiryText;
            private set { _pinExpiryText = value ?? String.Empty; OnPropertyChanged(nameof(PinExpiryText)); }
        }

        public bool NewVersionNotificationsEnabled
        {
            get => App.Settings.Prop.NewVersionNotificationsEnabled;
            set
            {
                App.Settings.Prop.NewVersionNotificationsEnabled = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(NewVersionNotificationsEnabled));
            }
        }

        public string ChangeLogText
        {
            get => _changeLogText;
            private set { _changeLogText = value ?? String.Empty; OnPropertyChanged(nameof(ChangeLogText)); }
        }

        /// <summary>Reloads the local lists. Called on construction and
        /// whenever the parent refreshes (page reload, pin change).</summary>
        public void RefreshLocal()
        {
            try
            {
                var installed = VersionDiffService.ListInstalledGuids();
                InstalledGuids.Clear();

                foreach (string guid in installed)
                    InstalledGuids.Add(guid);

                if (String.IsNullOrEmpty(_diffToGuid) && installed.Count > 0)
                    DiffToGuid = installed[0];

                if (String.IsNullOrEmpty(_diffFromGuid) && installed.Count > 1)
                    DiffFromGuid = installed[1];

                if (String.IsNullOrEmpty(_notesGuidText))
                    NotesGuidText = _parent.CurrentVersionGuidInternal;

                var memos = VersionExtrasService.GetMemos();
                MemoListText = memos.Count == 0
                    ? Strings.Menu_Manager_VersionExtras_MemoNone
                    : String.Join("\n", memos
                        .OrderBy(x => x.Key, StringComparer.Ordinal)
                        .Select(x => $"{x.Key}: {x.Value}"));

                var archived = VersionExtrasService.GetArchived();
                ArchivedListText = archived.Count == 0
                    ? Strings.Menu_Manager_VersionExtras_ArchiveNone
                    : String.Join("\n", archived.OrderBy(x => x, StringComparer.Ordinal));

                RefreshChannelLabels();
                RefreshStudioCurrentText();
                RefreshPinExpiryText();
                RefreshChangeLogText();

                OnPropertyChanged(nameof(AutoArchiveEnabled));
                OnPropertyChanged(nameof(CleanupEnabled));
                OnPropertyChanged(nameof(NewVersionNotificationsEnabled));

                // item 17: rules run once when the Manager opens, in
                // the background, only when the owner turned them on
                if (!_autoCleanupStarted && App.Settings.Prop.VersionCleanupEnabled)
                {
                    // only mark as started when it actually starts:
                    // if another Manager operation holds the gate,
                    // a later refresh must retry the auto cleanup
                    _ = StartAutoCleanupAsync();
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to refresh version extras");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private void RefreshChangeLogText()
        {
            var log = VersionExtrasService.GetChangeLog();

            ChangeLogText = log.Count == 0
                ? Strings.Menu_Manager_VersionExtras_ChangeLogNone
                : String.Join("\n", log.Take(10).Select(x =>
                    String.Format(
                        Strings.Menu_Manager_VersionExtras_ChangeLogLine,
                        x.SeenUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm"),
                        x.Product,
                        String.IsNullOrEmpty(x.FromGuid) ? "-" : x.FromGuid,
                        x.ToGuid)));
        }

        // ---- 11: diff ----

        private async Task DiffAsync()
        {
            if (IsBusy)
                return;

            string from = (_diffFromGuid ?? String.Empty).Trim().ToLowerInvariant();
            string to = (_diffToGuid ?? String.Empty).Trim().ToLowerInvariant();

            if (!InstanceManager.IsUsableVersionGuid(from)
                || !InstanceManager.IsUsableVersionGuid(to)
                || from == to)
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_DiffPickTwo, MessageBoxImage.Warning);
                return;
            }

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_VersionExtras_DiffWorking;

            try
            {
                var result = await Task.Run(() => VersionDiffService.Diff(from, to));

                var lines = new List<string>
                {
                    String.Format(
                        Strings.Menu_Manager_VersionExtras_DiffSummary,
                        result.FromGuid, result.ToGuid,
                        result.AddedCount, result.RemovedCount,
                        result.ChangedCount, result.UnchangedCount,
                        VersionDiffService.FormatBytes(result.FromBytes),
                        VersionDiffService.FormatBytes(result.ToBytes),
                        VersionDiffService.FormatBytes(result.ToBytes - result.FromBytes))
                };

                lines.AddRange(result.Lines);

                if (result.Truncated)
                    lines.Add(Strings.Menu_Manager_VersionExtras_DiffTruncated);

                DiffResultText = String.Join("\n", lines);
                OnPropertyChanged(nameof(DiffResultVisibility));
                StatusText = String.Empty;
            }
            catch (DirectoryNotFoundException)
            {
                StatusText = String.Empty;
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_DiffNotInstalled, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Version diff failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_VersionExtras_Failed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        // ---- 12: release info ----

        private async Task NotesAsync()
        {
            if (IsBusy)
                return;

            string guid = (_notesGuidText ?? String.Empty).Trim().ToLowerInvariant();

            if (!InstanceManager.IsUsableVersionGuid(guid))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_Downgrader_InvalidGuid, MessageBoxImage.Warning);
                return;
            }

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_VersionExtras_NotesWorking;

            try
            {
                var result = await VersionReleaseNotesService.GetAsync(guid);
                var lines = new List<string>
                {
                    String.Format(Strings.Menu_Manager_VersionExtras_NotesGuid, result.VersionGuid)
                };

                if (!String.IsNullOrEmpty(result.Version))
                {
                    lines.Add(String.Format(
                        Strings.Menu_Manager_VersionExtras_NotesVersion, result.Version));
                }

                if (result.DateUtc is not null)
                {
                    lines.Add(String.Format(
                        Strings.Menu_Manager_VersionExtras_NotesDate,
                        result.DateUtc.Value.ToLocalTime().ToString("yyyy/MM/dd HH:mm")));
                }

                bool installed = ArchiveVersionService.IsCompletePlayerFolder(
                    Path.Combine(Paths.Versions, guid));

                lines.Add(installed
                    ? Strings.Menu_Manager_VersionExtras_NotesInstalled
                    : Strings.Menu_Manager_VersionExtras_NotesNotInstalled);

                // honest core of item 12: no official notes exist
                lines.Add(result.HasOfficialNotes
                    ? String.Empty
                    : Strings.Menu_Manager_VersionExtras_NotesUnavailable);

                NotesResultText = String.Join("\n", lines.Where(x => x.Length > 0));
                OnPropertyChanged(nameof(NotesResultVisibility));
                StatusText = String.Empty;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Release info lookup failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_VersionExtras_Failed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private static void OpenDeployHistory()
        {
            try
            {
                Utilities.ShellExecute("https://setup.rbxcdn.com/DeployHistory.txt");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to open DeployHistory");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // ---- 19: memo ----

        private void SaveMemo()
        {
            string guid = (_memoGuidText ?? String.Empty).Trim().ToLowerInvariant();

            if (!InstanceManager.IsUsableVersionGuid(guid))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_Downgrader_InvalidGuid, MessageBoxImage.Warning);
                return;
            }

            if (!VersionExtrasService.SetMemo(guid, _memoText))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_Failed, MessageBoxImage.Error);
                return;
            }

            StatusText = String.IsNullOrWhiteSpace(_memoText)
                ? Strings.Menu_Manager_VersionExtras_MemoCleared
                : String.Format(Strings.Menu_Manager_VersionExtras_MemoSaved, guid);
            RefreshLocal();
            _parent.RefreshExtrasBadges();
        }

        // ---- 14: auto-archive ----

        private void ArchiveCurrent()
        {
            string current = _parent.CurrentVersionGuidInternal;

            if (!InstanceManager.IsUsableVersionGuid(current))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_ArchiveNoCurrent, MessageBoxImage.Warning);
                return;
            }

            StatusText = VersionExtrasService.ArchiveVersion(current)
                ? String.Format(Strings.Menu_Manager_VersionExtras_Archived, current)
                : Strings.Menu_Manager_VersionExtras_Failed;
            RefreshLocal();
        }

        private void Unarchive()
        {
            string guid = (_unarchiveGuidText ?? String.Empty).Trim().ToLowerInvariant();

            if (!InstanceManager.IsUsableVersionGuid(guid))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_Downgrader_InvalidGuid, MessageBoxImage.Warning);
                return;
            }

            StatusText = VersionExtrasService.UnarchiveVersion(guid)
                ? String.Format(Strings.Menu_Manager_VersionExtras_Unarchived, guid)
                : Strings.Menu_Manager_VersionExtras_Failed;
            UnarchiveGuidText = String.Empty;
            RefreshLocal();
        }

        // ---- 15: channels ----

        private void RefreshChannelLabels()
        {
            string recorded = VersionChannelService.GetRecordedChannel();

            CurrentChannelText = String.Format(
                Strings.Menu_Manager_VersionExtras_ChannelCurrent, recorded);

            foreach (var channel in Channels)
                channel.IsCurrent = String.Equals(channel.Name, recorded, StringComparison.OrdinalIgnoreCase);
        }

        private async Task RefreshChannelsAsync()
        {
            if (IsBusy)
                return;

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_VersionExtras_ChannelChecking;

            try
            {
                foreach (var channel in Channels)
                {
                    var probe = await VersionChannelService.ProbeAsync(channel.Name);

                    channel.DetailText = probe.Accessible
                        ? String.Format(
                            Strings.Menu_Manager_VersionExtras_ChannelAvailable,
                            probe.Version, probe.VersionGuid)
                        : probe.StatusCode > 0
                            ? String.Format(
                                Strings.Menu_Manager_VersionExtras_ChannelRefused,
                                probe.StatusCode)
                            : Strings.Menu_Manager_VersionExtras_ChannelUnknown;
                }

                RefreshChannelLabels();
                StatusText = String.Empty;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Channel check failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_VersionExtras_Failed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task SwitchChannelAsync(string channel)
        {
            if (IsBusy || !VersionChannelService.IsKnownChannel(channel))
                return;

            channel = channel.ToLowerInvariant();

            // a pin outranks the channel in the bootstrapper: switching
            // would record a channel that never takes effect
            if (!String.IsNullOrEmpty(_parent.ActivePinGuidInternal))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_ChannelPinned, MessageBoxImage.Warning);
                return;
            }

            if (IsProcessRunning("RobloxPlayerBeta"))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_Downgrader_RunningWarning, MessageBoxImage.Warning);
                return;
            }

            string confirm = String.Format(
                Strings.Menu_Manager_VersionExtras_ChannelConfirm, channel);

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo)
                != MessageBoxResult.Yes)
                return;

            if (!TryAcquireBusy())
                return;

            try
            {
                StatusText = Strings.Menu_Manager_VersionExtras_ChannelChecking;
                var probe = await VersionChannelService.ProbeAsync(channel);

                if (!probe.Accessible)
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(
                        probe.StatusCode > 0
                            ? String.Format(
                                Strings.Menu_Manager_VersionExtras_ChannelRefused, probe.StatusCode)
                            : Strings.Menu_Manager_VersionExtras_ChannelUnknown,
                        MessageBoxImage.Error);
                    return;
                }

                string previousChannel = VersionChannelService.GetRecordedChannel();

                VersionExtrasService.AutoArchiveBeforeSwitch(_parent.CurrentVersionGuidInternal);
                StatusText = String.Format(
                    Strings.Menu_Manager_VersionExtras_ChannelSwitching, channel);

                int exitCode = await RunDeploymentAsync(
                    $"-player -channel {channel} -force -nolaunch -novng -instance default");

                if (exitCode != 0)
                {
                    // the bootstrapper may already have recorded the
                    // new channel; a channel that never deployed must
                    // not be left for the next launch
                    VersionChannelService.RestoreRecordedChannel(previousChannel);
                    StatusText = Strings.Menu_Manager_VersionExtras_ChannelFailed;
                }
                else
                {
                    VersionHistoryService.Record(probe.VersionGuid, probe.Version);
                    StatusText = String.Format(
                        Strings.Menu_Manager_VersionExtras_ChannelSwitched,
                        channel, probe.VersionGuid);
                }

                RefreshChannelLabels();
                _parent.RefreshLocal();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Channel switch failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_VersionExtras_ChannelFailed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        // ---- 16: Studio downgrader ----

        private void RefreshStudioCurrentText()
        {
            VersionDiskManager.ReloadDistributionStates();
            string current = App.StudioState.Prop.VersionGuid ?? String.Empty;

            StudioCurrentText = String.IsNullOrEmpty(current)
                ? Strings.Menu_Manager_VersionExtras_StudioCurrentUnknown
                : String.Format(Strings.Menu_Manager_VersionExtras_StudioCurrent, current);
        }

        private async Task RefreshStudioAsync()
        {
            if (IsBusy)
                return;

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_VersionExtras_StudioLoading;

            try
            {
                VersionDiskManager.ReloadDistributionStates();
                string current = (App.StudioState.Prop.VersionGuid ?? String.Empty).ToLowerInvariant();
                VersionExtrasService.RecordStudioSeen(current);

                string latest = String.Empty;

                try
                {
                    latest = (await VersionDiskManager.FetchLatestGuidAsync(VersionProduct.Studio))
                        .ToLowerInvariant();
                    VersionExtrasService.RecordStudioSeen(latest);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to fetch the latest Studio version");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                var details = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                void Add(string guid, string detail)
                {
                    if (!InstanceManager.IsUsableVersionGuid(guid))
                        return;

                    guid = guid.ToLowerInvariant();

                    if (!details.TryGetValue(guid, out var list))
                        details[guid] = list = new List<string>();

                    if (!list.Contains(detail))
                        list.Add(detail);
                }

                Add(current, Strings.Menu_Manager_Downgrader_BadgeCurrent);
                Add(latest, Strings.Menu_Manager_VersionExtras_StudioLatest);

                foreach (string guid in VersionDiffService.ListInstalledGuids())
                {
                    if (ArchiveVersionService.IsCompleteStudioFolder(Path.Combine(Paths.Versions, guid)))
                        Add(guid, Strings.Menu_Manager_Downgrader_BadgeInstalled);
                }

                foreach (string guid in VersionExtrasService.GetStudioSeen())
                    Add(guid, Strings.Menu_Manager_VersionExtras_StudioSeen);

                StudioTargets.Clear();

                foreach (var pair in details)
                {
                    StudioTargets.Add(new StudioTargetEntryViewModel
                    {
                        VersionGuid = pair.Key,
                        DetailText = String.Join(" · ", pair.Value)
                    });
                }

                RefreshStudioCurrentText();
                StatusText = StudioTargets.Count == 0
                    ? Strings.Menu_Manager_VersionExtras_StudioNone
                    : String.Empty;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Studio target load failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_VersionExtras_Failed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task ApplyStudioAsync(string versionGuid)
        {
            if (IsBusy)
                return;

            versionGuid = (versionGuid ?? String.Empty).Trim().ToLowerInvariant();

            if (!InstanceManager.IsUsableVersionGuid(versionGuid))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_Downgrader_InvalidGuid, MessageBoxImage.Warning);
                return;
            }

            if (IsProcessRunning("RobloxStudioBeta"))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_StudioRunning, MessageBoxImage.Warning);
                return;
            }

            string confirm = String.Format(
                Strings.Menu_Manager_VersionExtras_StudioConfirm, versionGuid);

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo)
                != MessageBoxResult.Yes)
                return;

            if (!TryAcquireBusy())
                return;

            try
            {
                StatusText = Strings.Menu_Manager_Downgrader_CheckingManifest;

                // same tri-state CDN probe as the Player, with Studio
                // completeness; only a definitive Gone ends here, and
                // for Studio there is no archive fallback (the archive
                // chain holds Player builds) - that is said, not faked
                var probe = await VersionHistoryService.ProbeCdnAsync(
                    versionGuid, ArchiveVersionService.IsCompleteStudioFolder);

                if (probe.Outcome == VersionHistoryService.CdnProbeOutcome.Unknown)
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(
                        String.Format(
                            Strings.Menu_Manager_Downgrader_ManifestCheckFailed, versionGuid),
                        MessageBoxImage.Error);
                    return;
                }

                if (probe.Outcome == VersionHistoryService.CdnProbeOutcome.Gone)
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(
                        String.Format(
                            Strings.Menu_Manager_VersionExtras_StudioGone, versionGuid),
                        MessageBoxImage.Error);
                    return;
                }

                // the bootstrapper only probes era prefixes for the
                // Player; a Studio build served only under another
                // prefix would fail its manifest fetch, so say that
                // up front instead of deploying into a known failure
                if (probe.Outcome == VersionHistoryService.CdnProbeOutcome.Available
                    && probe.Prefix != "/channel/common")
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(
                        String.Format(
                            Strings.Menu_Manager_VersionExtras_StudioPrefixUnsupported,
                            versionGuid,
                            String.IsNullOrEmpty(probe.Prefix) ? "/" : probe.Prefix),
                        MessageBoxImage.Error);
                    return;
                }

                StatusText = String.Format(
                    Strings.Menu_Manager_VersionExtras_StudioDeploying, versionGuid);

                int exitCode = await RunDeploymentAsync(
                    $"-studio -version {versionGuid} -force -nolaunch");

                VersionDiskManager.ReloadDistributionStates();
                string current = App.StudioState.Prop.VersionGuid ?? String.Empty;

                if (exitCode == 0
                    || String.Equals(current, versionGuid, StringComparison.OrdinalIgnoreCase))
                {
                    VersionExtrasService.RecordStudioSeen(versionGuid);
                    StudioManualGuidText = String.Empty;
                    StatusText = String.Format(
                        Strings.Menu_Manager_VersionExtras_StudioApplied, versionGuid);
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Studio deployment of {versionGuid} ended with exit code {exitCode}; current Studio is {current}");
                    StatusText = Strings.Menu_Manager_VersionExtras_StudioFailed;
                }

                RefreshStudioCurrentText();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Studio downgrade failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_VersionExtras_StudioFailed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task BackToLatestStudioAsync()
        {
            if (IsBusy)
                return;

            if (IsProcessRunning("RobloxStudioBeta"))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_StudioRunning, MessageBoxImage.Warning);
                return;
            }

            if (!TryAcquireBusy())
                return;

            try
            {
                StatusText = Strings.Menu_Manager_VersionExtras_StudioDeployingLatest;
                int exitCode = await RunDeploymentAsync("-studio -force -nolaunch");
                RefreshStudioCurrentText();
                StatusText = exitCode == 0
                    ? Strings.Menu_Manager_VersionExtras_StudioBackToLatestDone
                    : Strings.Menu_Manager_VersionExtras_StudioFailed;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Studio return to latest failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_VersionExtras_StudioFailed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        // ---- 17: capacity cleanup rules ----

        private void SaveCleanupRules()
        {
            if (!Int32.TryParse(_keepCountText, out int keep)
                || !Int32.TryParse(_maxGigabytesText, out int maxGb)
                || !Int32.TryParse(_maxAgeDaysText, out int maxAge))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_CleanupBadNumber, MessageBoxImage.Warning);
                return;
            }

            App.Settings.Prop.VersionCleanupKeepCount = Math.Clamp(keep, 0, 100);
            App.Settings.Prop.VersionCleanupMaxGigabytes = Math.Clamp(maxGb, 0, 10000);
            App.Settings.Prop.VersionCleanupMaxAgeDays = Math.Clamp(maxAge, 0, 3650);
            App.Settings.Save();

            KeepCountText = App.Settings.Prop.VersionCleanupKeepCount.ToString(CultureInfo.InvariantCulture);
            MaxGigabytesText = App.Settings.Prop.VersionCleanupMaxGigabytes.ToString(CultureInfo.InvariantCulture);
            MaxAgeDaysText = App.Settings.Prop.VersionCleanupMaxAgeDays.ToString(CultureInfo.InvariantCulture);
            StatusText = Strings.Menu_Manager_VersionExtras_CleanupRulesSaved;
        }

        /// <summary>
        /// Applies the capacity rules to folders VersionDiskManager
        /// already classified as safe (current/latest/pinned/favorite/
        /// archived/running/linked folders are never candidates, and
        /// Cleanup re-validates each folder before deleting). When the
        /// latest versions cannot be fetched, nothing is deleted: the
        /// newest published build must stay protected.
        /// </summary>
        private async Task StartAutoCleanupAsync()
        {
            if (await RunCleanupRulesAsync(manual: false))
                _autoCleanupStarted = true;
        }

        /// <returns>True when the cleanup actually started.</returns>
        private async Task<bool> RunCleanupRulesAsync(bool manual)
        {
            if (!TryAcquireBusy())
                return false;

            try
            {
                var latestGuids = new Dictionary<VersionProduct, string?>();

                foreach (var product in new[]
                {
                    VersionProduct.Player, VersionProduct.Studio, VersionProduct.Vng
                })
                {
                    try
                    {
                        latestGuids[product] =
                            await VersionDiskManager.FetchLatestGuidAsync(product);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Cleanup rules: latest {product} version unknown; deleting nothing");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        CleanupResultText = Strings.Menu_Manager_VersionExtras_CleanupLatestUnknown;
                        return true;
                    }
                }

                var scan = await Task.Run(() => VersionDiskManager.Scan(latestGuids));

                var safe = scan.SafeFolders
                    .OrderBy(x => FolderTimeUtc(x.FullPath))
                    .ToList();

                var doomed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int keep = App.Settings.Prop.VersionCleanupKeepCount;
                int maxAgeDays = App.Settings.Prop.VersionCleanupMaxAgeDays;
                long maxBytes = (long)App.Settings.Prop.VersionCleanupMaxGigabytes * 1024 * 1024 * 1024;

                // keep the newest N safe (old) versions
                for (int i = 0; i < safe.Count - keep; i++)
                    doomed.Add(safe[i].FullPath);

                // age rule
                if (maxAgeDays > 0)
                {
                    DateTime cutoff = DateTime.UtcNow.AddDays(-maxAgeDays);

                    foreach (var folder in safe)
                    {
                        if (FolderTimeUtc(folder.FullPath) < cutoff)
                            doomed.Add(folder.FullPath);
                    }
                }

                // capacity rule: delete oldest safe folders until the
                // versions roots fit, or only protected folders remain
                if (maxBytes > 0)
                {
                    long total = scan.TotalBytes;

                    foreach (var folder in safe)
                    {
                        if (total <= maxBytes)
                            break;

                        if (doomed.Add(folder.FullPath))
                            total -= folder.SizeBytes;
                    }
                }

                if (doomed.Count == 0)
                {
                    CleanupResultText = Strings.Menu_Manager_VersionExtras_CleanupNone;
                    return true;
                }

                long doomedBytes = safe
                    .Where(x => doomed.Contains(x.FullPath))
                    .Sum(x => x.SizeBytes);

                if (manual)
                {
                    string confirm = String.Format(
                        Strings.Menu_Manager_VersionExtras_CleanupConfirm,
                        doomed.Count, VersionDiffService.FormatBytes(doomedBytes));

                    if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Warning, MessageBoxButton.YesNo)
                        != MessageBoxResult.Yes)
                        return true;
                }

                var paths = doomed.ToList();
                var result = await Task.Run(() => VersionDiskManager.Cleanup(paths, latestGuids));

                CleanupResultText = String.Format(
                    Strings.Menu_Manager_VersionExtras_CleanupDone,
                    result.DeletedCount,
                    VersionDiffService.FormatBytes(result.FreedBytes),
                    result.SkippedCount,
                    result.FailedCount);

                RefreshLocal();
                _parent.RefreshLocal();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Cleanup rules failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                CleanupResultText = Strings.Menu_Manager_VersionExtras_Failed;
            }
            finally
            {
                IsBusy = false;
            }

            return true;
        }

        private static DateTime FolderTimeUtc(string directory)
        {
            try
            {
                foreach (string exeName in new[] { "RobloxPlayerBeta.exe", "RobloxStudioBeta.exe" })
                {
                    string exe = Path.Combine(directory, exeName);

                    if (File.Exists(exe))
                        return File.GetLastWriteTimeUtc(exe);
                }

                return Directory.GetLastWriteTimeUtc(directory);
            }
            catch
            {
                // unknown age counts as new: never deleted by the age rule
                return DateTime.UtcNow;
            }
        }

        // ---- 18: pin expiry ----

        private void RefreshPinExpiryText()
        {
            string scope = _parent.PinScopeInternal;
            var expiry = VersionExtrasService.GetPinExpiry(scope);

            PinExpiryText = expiry is null
                ? Strings.Menu_Manager_VersionExtras_PinExpiryNone
                : String.Format(
                    Strings.Menu_Manager_VersionExtras_PinExpiryCurrent,
                    expiry.VersionGuid,
                    expiry.ExpiresUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm"));
        }

        private void SetPinExpiry()
        {
            string pin = _parent.ActivePinGuidInternal;

            if (String.IsNullOrEmpty(pin))
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_PinExpiryNoPin, MessageBoxImage.Warning);
                return;
            }

            if (!Int32.TryParse(_pinExpiryDaysText, out int days) || days is < 1 or > 3650)
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_CleanupBadNumber, MessageBoxImage.Warning);
                return;
            }

            bool ok = VersionExtrasService.SetPinExpiry(
                _parent.PinScopeInternal, pin, DateTime.UtcNow.AddDays(days));

            StatusText = ok
                ? String.Format(
                    Strings.Menu_Manager_VersionExtras_PinExpirySet,
                    pin, DateTime.Now.AddDays(days).ToString("yyyy/MM/dd"))
                : Strings.Menu_Manager_VersionExtras_Failed;
            RefreshPinExpiryText();
        }

        private void ClearPinExpiry()
        {
            VersionExtrasService.SetPinExpiry(_parent.PinScopeInternal, null, null);
            StatusText = Strings.Menu_Manager_VersionExtras_PinExpiryCleared;
            RefreshPinExpiryText();
        }

        // ---- 20: new-version check ----

        private async Task CheckNewVersionsAsync()
        {
            if (IsBusy)
                return;

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_VersionExtras_CheckWorking;

            try
            {
                var updates = await VersionDiskManager.CheckForUpdatesAsync();
                var lines = new List<string>();

                foreach (var update in updates)
                {
                    string product = VersionDiskManager.ProductDisplayName(update.Product);

                    if (update.UpdateAvailable)
                    {
                        VersionExtrasService.RecordVersionChange(
                            update.Product.ToString(), update.CurrentGuid, update.LatestGuid);
                        lines.Add(String.Format(
                            Strings.Menu_Manager_VersionExtras_CheckUpdate,
                            product, update.CurrentGuid, update.LatestGuid));
                    }
                    else if (!String.Equals(
                                 update.CurrentGuid, update.LatestGuid,
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        // only the pinned Player is suppressed this way
                        lines.Add(String.Format(
                            Strings.Menu_Manager_VersionExtras_CheckPinned,
                            product, update.CurrentGuid, update.LatestGuid));
                    }
                    else
                    {
                        lines.Add(String.Format(
                            Strings.Menu_Manager_VersionExtras_CheckCurrent,
                            product, update.CurrentGuid));
                    }
                }

                StatusText = lines.Count == 0
                    ? Strings.Menu_Manager_VersionExtras_CheckNone
                    : String.Join("\n", lines);
                RefreshChangeLogText();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "New-version check failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_VersionExtras_Failed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private static bool IsProcessRunning(string processName)
        {
            try
            {
                var processes = Process.GetProcessesByName(processName);

                try
                {
                    return processes.Length > 0;
                }
                finally
                {
                    foreach (var process in processes)
                        process.Dispose();
                }
            }
            catch
            {
                return false;
            }
        }

        private static async Task<int> RunDeploymentAsync(string args)
        {
            var deployment = Process.Start(Paths.Process, args);

            if (deployment is null)
                return -1;

            using (deployment)
            {
                await deployment.WaitForExitAsync();
                return deployment.ExitCode;
            }
        }
    }
}
