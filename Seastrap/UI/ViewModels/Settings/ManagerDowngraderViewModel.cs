using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using Microsoft.Win32;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    public class InstanceEntryViewModel : NotifyPropertyChangedViewModel
    {
        private bool _isSelected;
        private bool _isBulkChecked;

        /// <summary>Checked rows are what the bulk-launch button starts.</summary>
        public bool IsBulkChecked
        {
            get => _isBulkChecked;
            set
            {
                _isBulkChecked = value;
                OnPropertyChanged(nameof(IsBulkChecked));
            }
        }

        public string Id { get; set; } = String.Empty;

        public string Name { get; set; } = String.Empty;

        public string PinnedVersionGuid { get; set; } = String.Empty;

        public string DetailText { get; set; } = String.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                _isSelected = value;
                OnPropertyChanged(nameof(IsSelected));
                OnPropertyChanged(nameof(SelectedVisibility));
                OnPropertyChanged(nameof(SelectButtonVisibility));
            }
        }

        public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

        public Visibility SelectButtonVisibility => IsSelected ? Visibility.Collapsed : Visibility.Visible;
    }

    public class DowngradeTargetEntryViewModel : NotifyPropertyChangedViewModel
    {
        private ImageSource? _icon;
        private string _badgeText = String.Empty;

        public string VersionGuid { get; set; } = String.Empty;

        /// <summary>
        /// This version's own Roblox icon, shown at the far left of
        /// the row: extracted from the installed version folder's
        /// exe when present, otherwise the bundled official Player
        /// icon as a placeholder. Loaded asynchronously after the
        /// list appears, so it starts as the placeholder and is
        /// swapped in place without the row changing size.
        /// </summary>
        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                _icon = value;
                OnPropertyChanged(nameof(Icon));
            }
        }

        public string TitleText { get; set; } = String.Empty;

        public string DetailText { get; set; } = String.Empty;

        // notified: badges move when the selection (pin scope),
        // the pin or the current version changes after the row is
        // already on screen, e.g. selecting another instance
        public string BadgeText
        {
            get => _badgeText;
            set
            {
                _badgeText = value ?? String.Empty;
                OnPropertyChanged(nameof(BadgeText));
                OnPropertyChanged(nameof(BadgeVisibility));
            }
        }

        public Visibility BadgeVisibility => String.IsNullOrEmpty(BadgeText) ? Visibility.Collapsed : Visibility.Visible;

        private bool _isFavorite;
        private string _memoText = String.Empty;

        /// <summary>Favorite bookmark (item 13); notified so the row
        /// button and badge update in place.</summary>
        public bool IsFavorite
        {
            get => _isFavorite;
            set
            {
                _isFavorite = value;
                OnPropertyChanged(nameof(IsFavorite));
                OnPropertyChanged(nameof(FavoriteButtonText));
            }
        }

        public string FavoriteButtonText => IsFavorite
            ? Strings.Menu_Manager_VersionExtras_Unfavorite
            : Strings.Menu_Manager_VersionExtras_Favorite;

        /// <summary>Per-version memo (item 19), shown under the row.</summary>
        public string MemoText
        {
            get => _memoText;
            set
            {
                _memoText = value ?? String.Empty;
                OnPropertyChanged(nameof(MemoText));
                OnPropertyChanged(nameof(MemoVisibility));
            }
        }

        public Visibility MemoVisibility =>
            String.IsNullOrEmpty(MemoText) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Manager sections for instances and the version downgrader.
    /// The pin being edited follows the selection: with an instance
    /// selected, applying a version pins that instance; otherwise it
    /// pins the default install. Applying also deploys the version
    /// through a normal bootstrapper process (-version), so the
    /// existing completeness checks decide whether the switch
    /// happens; a failed deployment leaves the current install and
    /// the previous pin untouched.
    /// </summary>
    public class ManagerDowngraderViewModel : NotifyPropertyChangedViewModel
    {
        private const string LOG_IDENT = "ManagerDowngraderViewModel";

        private readonly Action _onStateChanged;

        private bool _isBusy;

        // loading the candidate list is network work that can take
        // tens of seconds; it must not lock the instance section
        // (or the whole section on page open) behind IsBusy
        private bool _isRefreshingTargets;
        private bool _targetsLoaded;
        private string _statusText = String.Empty;
        private string _newInstanceName = String.Empty;
        private string _renameText = String.Empty;
        private string _manualGuidText = String.Empty;
        private string _targetSearchText = String.Empty;
        private string _integritySummaryText = String.Empty;
        private string _reverificationWarningText = String.Empty;
        private string _virusTotalKeyStateText = String.Empty;
        private string _selfIntegrityWarningText = String.Empty;
        private IntegrityReport? _lastIntegrityReport;
        private string? _lastQuarantinePath;

        // the full candidate list runs to about a thousand rows
        // and would push the classic clients far down the page,
        // so it starts folded away behind its header (Wintoys
        // style); typing in the search box opens it
        private bool _isVersionListExpanded;

        // bulk rebuilds of Targets would otherwise refilter on
        // every single Add (quadratic over ~1000 rows)
        private bool _suppressTargetFilter;
        private bool _copyModsOnCreate = true;
        private bool _pinCurrentOnCreate = true;
        private InstanceEntryViewModel? _selectedInstance;
        private string _currentVersionGuid = String.Empty;
        private string _defaultPinGuid = String.Empty;
        private bool _favoritesOnly;

        public ObservableCollection<InstanceEntryViewModel> Instances { get; } = new();

        /// <summary>
        /// Instance launch extras section (account pinning,
        /// export/import, diff, checklist, per-game auto-select,
        /// history, presets, bulk launch, shortcuts), acting on
        /// the selected instance.
        /// </summary>
        public ManagerInstanceLaunchViewModel LaunchExtras { get; }

        public ObservableCollection<DowngradeTargetEntryViewModel> Targets { get; } = new();

        /// <summary>
        /// The rows actually shown: Targets filtered by
        /// TargetSearchText. Same entry objects, so badges and
        /// icons update in place.
        /// </summary>
        public ObservableCollection<DowngradeTargetEntryViewModel> FilteredTargets { get; } = new();

        public ManagerDowngraderViewModel(Action onStateChanged)
        {
            _gateChangedHandler = () =>
            {
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanAct));
            };
            ManagerOperationGate.Subscribe(_gateChangedHandler);
            _onStateChanged = onStateChanged;
            LaunchExtras = new ManagerInstanceLaunchViewModel(
                status => StatusText = status,
                RefreshLocal);

            // cached, not recreated per binding read: a fresh
            // AsyncRelayCommand each time loses its running state,
            // so its own re-entry guard could never engage
            RefreshTargetsCommand = new AsyncRelayCommand(RefreshTargetsAsync);
            CreateInstanceCommand = new AsyncRelayCommand(CreateInstanceAsync);
            SelectDefaultCommand = new RelayCommand(() => SelectInstance(null));
            SelectInstanceCommand = new RelayCommand<InstanceEntryViewModel>(entry => SelectInstance(entry));
            RenameInstanceCommand = new AsyncRelayCommand(RenameInstanceAsync);
            DuplicateInstanceCommand = new AsyncRelayCommand(DuplicateInstanceAsync);
            DeleteInstanceCommand = new AsyncRelayCommand(DeleteInstanceAsync);
            OpenInstanceFolderCommand = new RelayCommand(OpenInstanceFolder);
            ApplyTargetCommand = new AsyncRelayCommand<DowngradeTargetEntryViewModel>(
                entry => entry is null ? Task.CompletedTask : ApplyVersionAsync(entry.VersionGuid));
            ApplyManualGuidCommand = new AsyncRelayCommand(ApplyManualGuidAsync);
            BackToLatestCommand = new AsyncRelayCommand(BackToLatestAsync);
            // the PasswordBox itself is the command parameter:
            // PasswordBox.Password cannot be bound, and this page's
            // code-behind is not where downgrader logic lives
            SaveVirusTotalKeyCommand = new RelayCommand<PasswordBox>(SaveVirusTotalKey);
            ClearVirusTotalKeyCommand = new RelayCommand(ClearVirusTotalKey);
            CopyIntegrityReportCommand = new RelayCommand(CopyIntegrityReport);
            SaveIntegrityReportCommand = new RelayCommand(SaveIntegrityReport);
            RecheckInstalledCommand = new AsyncRelayCommand(RecheckInstalledAsync);
            ToggleFavoriteCommand = new RelayCommand<DowngradeTargetEntryViewModel>(ToggleFavorite);

            // keep the filtered view in step however Targets is
            // rebuilt (reload, current/pin rows inserted, ...)
            Targets.CollectionChanged += (_, _) => ApplyTargetFilter();

            RefreshLocal();

            // items 11-20 section; created after the first RefreshLocal
            // so its lists start from the real current version/pin
            Extras = new ManagerVersionExtrasViewModel(this);
            RefreshExtrasBadges();

            RefreshVirusTotalKeyState();
            _ = RefreshTargetsAsync();

            // background re-check of the installed/pinned build;
            // never blocks opening the page
            _ = ReverifyInstalledAsync();
            _ = CheckSelfIntegrityAsync();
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

        public Visibility StatusVisibility => String.IsNullOrEmpty(StatusText) ? Visibility.Collapsed : Visibility.Visible;

        public ICommand SaveVirusTotalKeyCommand { get; }

        public ICommand ClearVirusTotalKeyCommand { get; }

        public ICommand CopyIntegrityReportCommand { get; }

        public ICommand SaveIntegrityReportCommand { get; }

        public ICommand RecheckInstalledCommand { get; }

        /// <summary>Per-layer verdict summary of the last integrity check, shown under the status line.</summary>
        public string IntegritySummaryText
        {
            get => _integritySummaryText;
            private set
            {
                _integritySummaryText = value ?? String.Empty;
                OnPropertyChanged(nameof(IntegritySummaryText));
                OnPropertyChanged(nameof(IntegritySummaryVisibility));
            }
        }

        public Visibility IntegritySummaryVisibility =>
            String.IsNullOrEmpty(IntegritySummaryText) ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>Enables the report export buttons once a check has produced a report.</summary>
        public bool HasIntegrityReport => _lastIntegrityReport is not null;

        /// <summary>Tamper warning from the page-open re-verification, when it found something.</summary>
        public string ReverificationWarningText
        {
            get => _reverificationWarningText;
            private set
            {
                _reverificationWarningText = value ?? String.Empty;
                OnPropertyChanged(nameof(ReverificationWarningText));
                OnPropertyChanged(nameof(ReverificationWarningVisibility));
            }
        }

        public Visibility ReverificationWarningVisibility =>
            String.IsNullOrEmpty(ReverificationWarningText) ? Visibility.Collapsed : Visibility.Visible;

        public string VirusTotalKeyStateText
        {
            get => _virusTotalKeyStateText;
            private set
            {
                _virusTotalKeyStateText = value ?? String.Empty;
                OnPropertyChanged(nameof(VirusTotalKeyStateText));
                OnPropertyChanged(nameof(VirusTotalClearVisibility));
            }
        }

        public Visibility VirusTotalClearVisibility =>
            VirusTotalKeyStateText == Strings.Menu_Manager_Downgrader_VirusTotal_StateSet
                ? Visibility.Visible
                : Visibility.Collapsed;

        /// <summary>Tide's own files failed self-integrity verification on page open.</summary>
        public string SelfIntegrityWarningText
        {
            get => _selfIntegrityWarningText;
            private set
            {
                _selfIntegrityWarningText = value ?? String.Empty;
                OnPropertyChanged(nameof(SelfIntegrityWarningText));
                OnPropertyChanged(nameof(SelfIntegrityWarningVisibility));
            }
        }

        public Visibility SelfIntegrityWarningVisibility =>
            String.IsNullOrEmpty(SelfIntegrityWarningText) ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>Experimental restricted (job object) launch.</summary>
        public bool RestrictedLaunchEnabled
        {
            get => App.Settings.Prop.RestrictedLaunchEnabled;
            set
            {
                App.Settings.Prop.RestrictedLaunchEnabled = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(RestrictedLaunchEnabled));
            }
        }

        /// <summary>Opt-in post-launch watch over the Player process.</summary>
        public bool PostLaunchWatchEnabled
        {
            get => App.Settings.Prop.PostLaunchWatchEnabled;
            set
            {
                App.Settings.Prop.PostLaunchWatchEnabled = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(PostLaunchWatchEnabled));
            }
        }

        public string NewInstanceName
        {
            get => _newInstanceName;
            set
            {
                _newInstanceName = value ?? String.Empty;
                OnPropertyChanged(nameof(NewInstanceName));
            }
        }

        public string RenameText
        {
            get => _renameText;
            set
            {
                _renameText = value ?? String.Empty;
                OnPropertyChanged(nameof(RenameText));
            }
        }

        public string ManualGuidText
        {
            get => _manualGuidText;
            set
            {
                _manualGuidText = value ?? String.Empty;
                OnPropertyChanged(nameof(ManualGuidText));
            }
        }

        /// <summary>
        /// Live filter over the version list: partial,
        /// case-insensitive match on the GUID (with or without
        /// the "version-" prefix) and on the version number.
        /// Typing opens the folded list so matches are visible.
        /// </summary>
        public string TargetSearchText
        {
            get => _targetSearchText;
            set
            {
                _targetSearchText = value ?? String.Empty;
                OnPropertyChanged(nameof(TargetSearchText));

                if (!String.IsNullOrWhiteSpace(_targetSearchText))
                    IsVersionListExpanded = true;

                ApplyTargetFilter();
            }
        }

        /// <summary>Show only favorite-bookmarked versions (item 13).</summary>
        public bool FavoritesOnly
        {
            get => _favoritesOnly;
            set
            {
                _favoritesOnly = value;
                OnPropertyChanged(nameof(FavoritesOnly));

                if (value)
                    IsVersionListExpanded = true;

                ApplyTargetFilter();
            }
        }

        public bool IsVersionListExpanded
        {
            get => _isVersionListExpanded;
            set
            {
                _isVersionListExpanded = value;
                OnPropertyChanged(nameof(IsVersionListExpanded));
            }
        }

        public string VersionListCountText => String.Format(
            Strings.Menu_Manager_Downgrader_VersionCount,
            FilteredTargets.Count,
            Targets.Count);

        public Visibility NoSearchResultsVisibility =>
            _targetsLoaded && Targets.Count > 0 && FilteredTargets.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

        private void ApplyTargetFilter()
        {
            if (_suppressTargetFilter)
                return;

            string query = (_targetSearchText ?? String.Empty).Trim();

            if (query.StartsWith("version-", StringComparison.OrdinalIgnoreCase))
                query = query["version-".Length..].Trim();

            FilteredTargets.Clear();

            foreach (var target in Targets)
            {
                if (_favoritesOnly && !target.IsFavorite)
                    continue;

                if (query.Length == 0
                    || target.VersionGuid.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || target.TitleText.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || target.DetailText.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || target.MemoText.Contains(query, StringComparison.OrdinalIgnoreCase))
                    FilteredTargets.Add(target);
            }

            OnPropertyChanged(nameof(VersionListCountText));
            OnPropertyChanged(nameof(NoSearchResultsVisibility));
        }

        public bool CopyModsOnCreate
        {
            get => _copyModsOnCreate;
            set
            {
                _copyModsOnCreate = value;
                OnPropertyChanged(nameof(CopyModsOnCreate));
            }
        }

        public bool PinCurrentOnCreate
        {
            get => _pinCurrentOnCreate;
            set
            {
                _pinCurrentOnCreate = value;
                OnPropertyChanged(nameof(PinCurrentOnCreate));
            }
        }

        /// <summary>
        /// Instance whose pin the downgrader edits and whose folder
        /// launches use; null is the default install. Mirrors the
        /// persisted selection.
        /// </summary>
        public InstanceEntryViewModel? SelectedInstance
        {
            get => _selectedInstance;
            private set
            {
                _selectedInstance = value;
                RenameText = value?.Name ?? String.Empty;
                OnPropertyChanged(nameof(SelectedInstance));
                OnPropertyChanged(nameof(IsDefaultSelected));
                OnPropertyChanged(nameof(DefaultSelectedVisibility));
                OnPropertyChanged(nameof(DefaultSelectButtonVisibility));
                OnPropertyChanged(nameof(InstanceActionsVisibility));
                OnPropertyChanged(nameof(PinScopeText));
                OnPropertyChanged(nameof(CurrentPinText));
                OnPropertyChanged(nameof(HasPin));
                OnPropertyChanged(nameof(BackToLatestVisibility));
            }
        }

        public bool IsDefaultSelected => SelectedInstance is null;

        public Visibility DefaultSelectedVisibility => IsDefaultSelected ? Visibility.Visible : Visibility.Collapsed;

        public Visibility DefaultSelectButtonVisibility => IsDefaultSelected ? Visibility.Collapsed : Visibility.Visible;

        public Visibility InstanceActionsVisibility => SelectedInstance is null ? Visibility.Collapsed : Visibility.Visible;

        public Visibility NoInstancesVisibility => Instances.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility NoTargetsVisibility => _targetsLoaded && Targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public string CurrentVersionText => String.IsNullOrEmpty(_currentVersionGuid)
            ? Strings.Menu_Manager_Downgrader_CurrentUnknown
            : String.Format(Strings.Menu_Manager_Downgrader_Current, _currentVersionGuid);

        public string PinScopeText => SelectedInstance is null
            ? Strings.Menu_Manager_Downgrader_ScopeDefault
            : String.Format(Strings.Menu_Manager_Downgrader_ScopeInstance, SelectedInstance.Name);

        private string ActivePinGuid => SelectedInstance?.PinnedVersionGuid ?? _defaultPinGuid;

        public bool HasPin => !String.IsNullOrEmpty(ActivePinGuid);

        public string CurrentPinText => HasPin
            ? String.Format(Strings.Menu_Manager_Downgrader_PinnedTo, ActivePinGuid)
            : Strings.Menu_Manager_Downgrader_FollowingLatest;

        public Visibility BackToLatestVisibility => HasPin ? Visibility.Visible : Visibility.Collapsed;

        public ICommand RefreshTargetsCommand { get; }

        public ICommand CreateInstanceCommand { get; }

        public ICommand SelectDefaultCommand { get; }

        public ICommand SelectInstanceCommand { get; }

        public ICommand RenameInstanceCommand { get; }

        public ICommand DuplicateInstanceCommand { get; }

        public ICommand DeleteInstanceCommand { get; }

        public ICommand OpenInstanceFolderCommand { get; }

        public ICommand ApplyTargetCommand { get; }

        public ICommand ApplyManualGuidCommand { get; }

        public ICommand BackToLatestCommand { get; }

        public ICommand ToggleFavoriteCommand { get; }

        /// <summary>Items 11-20 section view model.</summary>
        public ManagerVersionExtrasViewModel Extras { get; private set; } = null!;

        internal string CurrentVersionGuidInternal => _currentVersionGuid;

        internal string ActivePinGuidInternal => ActivePinGuid;

        /// <summary>Pin-expiry scope key: "default" or the instance id.</summary>
        internal string PinScopeInternal => SelectedInstance?.Id ?? "default";

        /// <summary>
        /// Reloads instances, the current version and the default pin
        /// from disk. Called when the Manager page (re)loads; network
        /// targets refresh separately.
        /// </summary>
        public void RefreshLocal()
        {
            try
            {
                // item 18: an expired pin is cleared before anything
                // reads it, so the page never shows a pin that should
                // already be gone. Checked when the Manager opens /
                // refreshes; there is no background daemon for this.
                ApplyExpiredPinExpiries();

                VersionDiskManager.ReloadDistributionStates();
                _currentVersionGuid = App.PlayerState.Prop.VersionGuid ?? String.Empty;

                // an unusable pin in the state file is ignored by
                // launches, so showing it as an active pin here
                // would promise a hold that does not exist
                string defaultPin = App.PlayerState.Prop.PinnedVersionGuid ?? String.Empty;
                _defaultPinGuid = InstanceManager.IsUsableVersionGuid(defaultPin)
                    ? defaultPin.ToLowerInvariant()
                    : String.Empty;

                string selectedId = App.Settings.Prop.SelectedInstanceId ?? String.Empty;
                var instances = InstanceManager.LoadAll();

                Instances.Clear();

                foreach (var instance in instances)
                {
                    Instances.Add(new InstanceEntryViewModel
                    {
                        Id = instance.Id,
                        Name = instance.Name,
                        PinnedVersionGuid = instance.PinnedVersionGuid,
                        DetailText = String.IsNullOrEmpty(instance.PinnedVersionGuid)
                            ? Strings.Menu_Manager_Instance_FollowsLatest
                            : String.Format(Strings.Menu_Manager_Instance_PinnedTo, instance.PinnedVersionGuid),
                        IsSelected = String.Equals(instance.Id, selectedId, StringComparison.OrdinalIgnoreCase)
                    });
                }

                SelectedInstance = Instances.FirstOrDefault(x => x.IsSelected);

                OnPropertyChanged(nameof(NoInstancesVisibility));
                OnPropertyChanged(nameof(CurrentVersionText));
                OnPropertyChanged(nameof(PinScopeText));
                OnPropertyChanged(nameof(CurrentPinText));
                OnPropertyChanged(nameof(HasPin));
                OnPropertyChanged(nameof(BackToLatestVisibility));

                LaunchExtras.Refresh(Instances, SelectedInstance);

                if (_targetsLoaded)
                    EnsureCurrentAndPinListed();

                RefreshTargetBadges();

                // a version installed since the list was built gets
                // its real icon now; extraction is cached, so this
                // stays cheap on repeated page loads
                LoadTargetIcons(Targets.ToList(), setPlaceholder: false);
                RefreshExtrasBadges();
                Extras?.RefreshLocal();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to refresh instances");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_Downgrader_LoadFailed;
            }
        }

        private async Task RefreshTargetsAsync()
        {
            if (_isRefreshingTargets || IsBusy)
                return;

            _isRefreshingTargets = true;
            StatusText = Strings.Menu_Manager_Downgrader_LoadingTargets;

            try
            {
                var candidates = await VersionHistoryService.GetCandidatesAsync();

                _suppressTargetFilter = true;

                try
                {
                    Targets.Clear();

                    foreach (var candidate in candidates)
                    {
                        string title = String.IsNullOrEmpty(candidate.Version)
                            ? candidate.VersionGuid
                            : candidate.Version;

                        var details = new List<string> { candidate.VersionGuid };

                        if (candidate.DateUtc is not null)
                            details.Add(candidate.DateUtc.Value.ToLocalTime().ToString("yyyy/MM/dd"));

                        details.Add(SourceText(candidate.Source));

                        Targets.Add(new DowngradeTargetEntryViewModel
                        {
                            VersionGuid = candidate.VersionGuid,
                            TitleText = title,
                            DetailText = String.Join(" · ", details)
                        });
                    }
                }
                finally
                {
                    _suppressTargetFilter = false;
                }

                _targetsLoaded = true;
                EnsureCurrentAndPinListed();
                RefreshExtrasBadges();
                ApplyTargetFilter();
                LoadTargetIcons(Targets.ToList(), setPlaceholder: true);
                OnPropertyChanged(nameof(NoTargetsVisibility));

                // an instance action taken while the list loaded
                // put its result here; only clear our own message
                if (StatusText == Strings.Menu_Manager_Downgrader_LoadingTargets)
                    StatusText = String.Empty;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load downgrade targets");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_Downgrader_LoadFailed;
            }
            finally
            {
                _isRefreshingTargets = false;
            }
        }

        private static string SourceText(VersionHistorySource source) => source switch
        {
            VersionHistorySource.Installed => Strings.Menu_Manager_Downgrader_SourceInstalled,
            VersionHistorySource.Previous => Strings.Menu_Manager_Downgrader_SourcePrevious,
            VersionHistorySource.DeployHistory => Strings.Menu_Manager_Downgrader_SourceDeployHistory,
            VersionHistorySource.SetupRbxcdn => Strings.Menu_Manager_Downgrader_SourceSetupRbxcdn,
            VersionHistorySource.Manual => Strings.Menu_Manager_Downgrader_SourceManual,
            _ => Strings.Menu_Manager_Downgrader_SourceLocal
        };

        /// <summary>
        /// A version applied from a manual GUID or the archive, or
        /// the latest build a BackToLatest just deployed, is not in
        /// the already-loaded candidate list: without a row its
        /// current/pinned/installed badges have nowhere to show and
        /// it looks as if nothing was installed. Add the missing
        /// current/pin rows at the top until the next list reload
        /// sorts them properly.
        /// </summary>
        private void EnsureCurrentAndPinListed()
        {
            foreach (string guid in new[] { ActivePinGuid, _currentVersionGuid })
            {
                if (!InstanceManager.IsUsableVersionGuid(guid)
                    || Targets.Any(x => String.Equals(x.VersionGuid, guid, StringComparison.OrdinalIgnoreCase)))
                    continue;

                string normalized = guid.ToLowerInvariant();

                Targets.Insert(0, new DowngradeTargetEntryViewModel
                {
                    VersionGuid = normalized,
                    TitleText = normalized,
                    DetailText = $"{normalized} · {Strings.Menu_Manager_Downgrader_SourceLocal}",
                    Icon = ManagerViewModel.GetFallbackIcon(ManagerProduct.Player)
                });

                OnPropertyChanged(nameof(NoTargetsVisibility));
            }
        }

        private void RefreshTargetBadges()
        {
            foreach (var target in Targets)
            {
                var badges = new List<string>();

                if (String.Equals(target.VersionGuid, _currentVersionGuid, StringComparison.OrdinalIgnoreCase))
                    badges.Add(Strings.Menu_Manager_Downgrader_BadgeCurrent);

                if (String.Equals(target.VersionGuid, ActivePinGuid, StringComparison.OrdinalIgnoreCase)
                    && !String.IsNullOrEmpty(ActivePinGuid))
                    badges.Add(Strings.Menu_Manager_Downgrader_BadgePinned);

                string dir = Path.Combine(Paths.Versions, target.VersionGuid);

                if (ArchiveVersionService.IsCompletePlayerFolder(dir))
                    badges.Add(Strings.Menu_Manager_Downgrader_BadgeInstalled);

                if (target.IsFavorite)
                    badges.Add(Strings.Menu_Manager_VersionExtras_BadgeFavorite);

                target.BadgeText = String.Join(" · ", badges);
            }
        }

        // the row icon slot is 36px; a genuinely stored icon at
        // least this large stays sharp there, anything smaller is
        // not worth showing over the bundled official art
        private const int MinimumRowIconResolution = 32;

        /// <summary>
        /// Fills each row's icon slot: the bundled official Player
        /// icon immediately as a placeholder (so rows never jump),
        /// then, off the UI thread, the genuine icon extracted from
        /// that version's own installed exe when the version is on
        /// disk. Versions that are not installed keep the
        /// placeholder; nothing is fetched over the network.
        /// Extraction results are cached inside IconExtractor.
        /// </summary>
        private void LoadTargetIcons(List<DowngradeTargetEntryViewModel> entries, bool setPlaceholder)
        {
            if (entries.Count == 0)
                return;

            if (setPlaceholder)
            {
                var placeholder = ManagerViewModel.GetFallbackIcon(ManagerProduct.Player);

                foreach (var entry in entries)
                    entry.Icon ??= placeholder;
            }

            _ = Task.Run(() =>
            {
                foreach (var entry in entries)
                {
                    try
                    {
                        string exePath = Path.Combine(Paths.Versions, entry.VersionGuid, "RobloxPlayerBeta.exe");

                        if (!File.Exists(exePath))
                            continue;

                        var extracted = IconExtractor.GetLargestStoredIcon(exePath)
                            ?? IconExtractor.GetJumboIcon(exePath);

                        if (extracted is null || extracted.PixelWidth < MinimumRowIconResolution)
                            continue;

                        if (ReferenceEquals(entry.Icon, extracted))
                            continue;

                        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() => entry.Icon = extracted);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to load the row icon for {entry.VersionGuid}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }
            });
        }

        private void SelectInstance(InstanceEntryViewModel? entry)
        {
            if (IsBusy)
                return;

            App.Settings.Prop.SelectedInstanceId = entry?.Id ?? String.Empty;
            App.Settings.Save();

            if (!App.Settings.LastSaveSucceeded)
            {
                // the selection would revert on the next launch;
                // say so instead of showing it as selected
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Manager_ActionFailed, String.Empty),
                    MessageBoxImage.Error);
                RefreshLocal();
                return;
            }

            foreach (var instance in Instances)
                instance.IsSelected = entry is not null && instance.Id == entry.Id;

            SelectedInstance = entry;
            RefreshTargetBadges();
            Extras?.RefreshLocal();
            LaunchExtras.Refresh(Instances, SelectedInstance);

            // selecting an instance with a pinned account switches
            // the active account to it right away
            if (entry is not null)
                InstanceLaunchService.ApplyPinnedAccount(entry.Id);

            StatusText = entry is null
                ? Strings.Menu_Manager_Instance_SelectedDefault
                : String.Format(Strings.Menu_Manager_Instance_Selected, entry.Name);
        }

        private async Task CreateInstanceAsync()
        {
            if (IsBusy)
                return;

            string name = InstanceManager.SanitizeName(NewInstanceName);

            if (String.IsNullOrEmpty(name))
            {
                // first unused default name: Count + 1 collides
                // after a deletion (1, 3 -> "instance 3" again)
                int number = 1;

                do
                {
                    name = String.Format(Strings.Menu_Manager_Instance_DefaultName, number++);
                }
                while (Instances.Any(x => String.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)));
            }
            else if (Instances.Any(x => String.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_NameDuplicate, MessageBoxImage.Warning);
                return;
            }

            // pin the version that is current now, not when the
            // page was opened
            VersionDiskManager.ReloadDistributionStates();
            _currentVersionGuid = App.PlayerState.Prop.VersionGuid ?? String.Empty;

            string pin = PinCurrentOnCreate && InstanceManager.IsUsableVersionGuid(_currentVersionGuid)
                ? _currentVersionGuid
                : String.Empty;

            // copying Mods can take a while and the store lock can
            // wait on another process: neither may freeze the page
            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_Instance_Working;

            try
            {
                bool copyMods = CopyModsOnCreate;
                var created = await Task.Run(() => InstanceManager.Create(name, pin, copyMods));

                if (created is null)
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_CreateFailed, MessageBoxImage.Error);
                    return;
                }

                NewInstanceName = String.Empty;
                RefreshLocal();

                // SelectInstance refuses while busy
                IsBusy = false;
                SelectInstance(Instances.FirstOrDefault(x => x.Id == created.Id));
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task RenameInstanceAsync()
        {
            var entry = SelectedInstance;

            if (entry is null || IsBusy)
                return;

            string name = InstanceManager.SanitizeName(RenameText);

            if (String.IsNullOrEmpty(name))
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_NameRequired, MessageBoxImage.Warning);
                return;
            }

            if (Instances.Any(x => x.Id != entry.Id
                    && String.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_NameDuplicate, MessageBoxImage.Warning);
                return;
            }

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_Instance_Working;

            try
            {
                if (!await Task.Run(() => InstanceManager.Rename(entry.Id, name)))
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_RenameFailed, MessageBoxImage.Error);
                    return;
                }

                RefreshLocal();
                StatusText = String.Format(Strings.Menu_Manager_Instance_Renamed, name);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task DuplicateInstanceAsync()
        {
            var entry = SelectedInstance;

            if (entry is null || IsBusy)
                return;

            string name = InstanceManager.SanitizeName(
                String.Format(Strings.Menu_Manager_Instance_CopyName, entry.Name));

            // duplicating twice (or a name at the length limit,
            // whose copy suffix truncates away) must not collide
            // with the existing copy/original
            if (Instances.Any(x => String.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                int number = 2;
                string candidate;

                do
                {
                    candidate = InstanceManager.SanitizeName($"{name} ({number++})");
                }
                while (Instances.Any(x => String.Equals(x.Name, candidate, StringComparison.OrdinalIgnoreCase)));

                name = candidate;
            }

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_Instance_Working;

            try
            {
                var copy = await Task.Run(() => InstanceManager.Duplicate(entry.Id, name));

                if (copy is null)
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_DuplicateFailed, MessageBoxImage.Error);
                    return;
                }

                InstanceLaunchService.CopyExtras(entry.Id, copy.Id);
                RefreshLocal();

                // SelectInstance refuses while busy
                IsBusy = false;
                SelectInstance(Instances.FirstOrDefault(x => x.Id == copy.Id));
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task DeleteInstanceAsync()
        {
            var entry = SelectedInstance;

            if (entry is null || IsBusy)
                return;

            // deleting an instance whose client is running would
            // pull its Mod/FastFlags folder (and any per-game
            // FastFlag session's restore target) out from under it;
            // same guard the downgrader apply path uses
            if (IsPlayerRunning())
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_RunningWarning, MessageBoxImage.Warning);
                return;
            }

            string message = String.Format(Strings.Menu_Manager_Instance_DeleteConfirm, entry.Name);

            if (Frontend.ShowMessageBox(message, MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_Instance_Working;

            try
            {
                if (!await Task.Run(() => InstanceManager.Delete(entry.Id)))
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_DeleteFailed, MessageBoxImage.Error);
                    return;
                }

                InstanceLaunchService.RemoveInstanceData(entry.Id);
                RefreshLocal();
                StatusText = String.Format(Strings.Menu_Manager_Instance_Deleted, entry.Name);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void OpenInstanceFolder()
        {
            var entry = SelectedInstance;

            // this button has no IsEnabled binding in the page, so
            // guard here: recreating the Mods folder mid-delete
            // would resurrect an orphan folder for a gone instance
            if (entry is null || IsBusy)
                return;

            try
            {
                var instance = InstanceManager.LoadAll()
                    .FirstOrDefault(x => String.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase));

                if (instance is null)
                {
                    Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_Manager_ActionFailed, String.Empty),
                        MessageBoxImage.Error);
                    RefreshLocal();
                    return;
                }

                string mods = InstanceManager.ModificationsDirectory(instance);
                Directory.CreateDirectory(mods);
                Utilities.OpenInExplorer(mods);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to open the instance folder");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Manager_ActionFailed, ex.Message),
                    MessageBoxImage.Error);
            }
        }

        private static bool IsPlayerRunning()
        {
            try
            {
                var processes = Process.GetProcessesByName("RobloxPlayerBeta");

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

        private async Task ApplyManualGuidAsync()
        {
            string guid = (ManualGuidText ?? String.Empty).Trim().ToLowerInvariant();

            await ApplyVersionAsync(guid);

            // clear the box once the pin actually took, so the
            // same GUID is not re-applied by a stray second click;
            // keep it when nothing was pinned, for a retry
            if (String.Equals(ActivePinGuid, guid, StringComparison.OrdinalIgnoreCase))
                ManualGuidText = String.Empty;
        }

        private async Task ApplyVersionAsync(string versionGuid)
        {
            if (IsBusy)
                return;

            if (_isRefreshingTargets)
            {
                // the rows are about to be replaced; say why the
                // click did nothing instead of failing silently
                StatusText = Strings.Menu_Manager_Downgrader_LoadingTargets;
                return;
            }

            versionGuid = (versionGuid ?? String.Empty).Trim().ToLowerInvariant();

            if (!InstanceManager.IsUsableVersionGuid(versionGuid))
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_InvalidGuid, MessageBoxImage.Warning);
                return;
            }

            // before the confirmation, not after it: confirming
            // and only then being told to close Roblox first
            // wastes the confirmation
            if (IsPlayerRunning())
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_RunningWarning, MessageBoxImage.Warning);
                return;
            }

            string scope = SelectedInstance?.Name ?? Strings.Menu_Manager_Instance_DefaultName_Entry;
            string confirm = String.Format(Strings.Menu_Manager_Downgrader_ApplyConfirm, scope, versionGuid);

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            // item 14: keep the version being switched away from
            // recoverable (recorded + cleanup-protected) when enabled
            VersionDiskManager.ReloadDistributionStates();
            _currentVersionGuid = App.PlayerState.Prop.VersionGuid ?? String.Empty;
            VersionExtrasService.AutoArchiveBeforeSwitch(_currentVersionGuid);

            if (!TryAcquireBusy())
                return;
            SetLastIntegrityReport(null, null);

            try
            {
                StatusText = Strings.Menu_Manager_Downgrader_CheckingManifest;

                // official CDN first, under every era prefix; only
                // "all prefixes 404/410" unlocks the archive chain,
                // and a network failure aborts instead of guessing
                var cdnProbe = await VersionHistoryService.ProbeCdnAsync(versionGuid);

                if (cdnProbe.Outcome == VersionHistoryService.CdnProbeOutcome.Unknown)
                {
                    // could not tell whether the CDN still serves it:
                    // never fall back to the archive on a guess
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_Manager_Downgrader_ManifestCheckFailed, versionGuid),
                        MessageBoxImage.Error);
                    return;
                }

                if (cdnProbe.Outcome == VersionHistoryService.CdnProbeOutcome.Gone)
                {
                    // the CDN no longer serves this version: only now
                    // may the community archive be used, and only with
                    // the source shown and confirmed first
                    await ApplyFromArchiveAsync(versionGuid, scope);
                    return;
                }

                // pin first: even if the deployment below is
                // interrupted, the next launch keeps trying to deploy
                // the pinned version instead of upgrading past it
                if (!SetActivePin(versionGuid))
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_PinFailed, MessageBoxImage.Error);
                    return;
                }

                VersionDiskManager.ReloadDistributionStates();
                _currentVersionGuid = App.PlayerState.Prop.VersionGuid ?? String.Empty;

                // only a complete folder may skip deployment: an
                // exe alone can be a half-finished deploy that the
                // pin would then hold the launch on
                bool alreadyCurrent = String.Equals(versionGuid, _currentVersionGuid, StringComparison.OrdinalIgnoreCase)
                    && ArchiveVersionService.IsCompletePlayerFolder(Path.Combine(Paths.Versions, versionGuid));

                if (alreadyCurrent)
                {
                    StatusText = String.Format(Strings.Menu_Manager_Downgrader_PinnedOnly, versionGuid);
                    RefreshLocal();
                    return;
                }

                StatusText = String.Format(Strings.Menu_Manager_Downgrader_Deploying, versionGuid);

                // -novng: the downgrader pins the regular player;
                // the UseVng setting must not redirect this deploy
                // into the VNG root where the pin is ignored
                string args = $"-player -version {versionGuid} -force -nolaunch -novng";

                args += SelectedInstance is not null
                    ? $" -instance {SelectedInstance.Id}"
                    : " -instance default";

                int exitCode = await RunDeploymentAsync(args);

                RefreshLocal();
                _onStateChanged();

                if (exitCode == 0
                    || String.Equals(_currentVersionGuid, versionGuid, StringComparison.OrdinalIgnoreCase))
                {
                    string cdnSource = cdnProbe.Outcome == VersionHistoryService.CdnProbeOutcome.AlreadyInstalled
                        ? Strings.Menu_Manager_Downgrader_SourceInstalled
                        : String.Format(Strings.Menu_Manager_Downgrader_SourceCdn,
                            String.IsNullOrEmpty(cdnProbe.Prefix) ? "/" : cdnProbe.Prefix);
                    StatusText = String.Format(Strings.Menu_Manager_Downgrader_AppliedFrom, versionGuid, cdnSource);
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Deployment of {versionGuid} ended with exit code {exitCode}; current version is {_currentVersionGuid}");
                    StatusText = Strings.Menu_Manager_Downgrader_DeployFailed;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply a downgrade");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_Downgrader_DeployFailed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// Fallback for a version the Roblox CDN no longer serves:
        /// probe the community-archive chain, name every source
        /// holding the version in the confirmation, then attempt
        /// them in order until one fully verifies and deploys.
        /// Declining, or every source failing, changes nothing.
        /// </summary>
        private async Task ApplyFromArchiveAsync(string versionGuid, string scope)
        {
            StatusText = Strings.Menu_Manager_Downgrader_CheckingArchive;

            var candidates = await ArchiveVersionService.ProbeChainAsync(versionGuid);

            if (candidates.Count == 0)
            {
                StatusText = String.Empty;
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Manager_Downgrader_ArchiveNotFound, versionGuid),
                    MessageBoxImage.Error);
                return;
            }

            string sourceList = String.Join("\n", candidates.Select((candidate, index) =>
                candidate.Size > 0
                    ? $"{index + 1}. {candidate.SourceName} ({candidate.Size / (1024.0 * 1024.0):0} MB)"
                    : $"{index + 1}. {candidate.SourceName}"));
            string confirm = String.Format(
                Strings.Menu_Manager_Downgrader_ArchiveConfirm, scope, versionGuid, sourceList)
                + "\n\n" + Strings.Menu_Manager_Downgrader_StealerWarning;

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            {
                StatusText = String.Empty;
                return;
            }

            // per-layer verification progress and the lowest-trust
            // (CedarCoder Google Drive) extra confirmation, both
            // fed back from inside the chain
            ArchiveVersionService.IntegrityProgressSink = new Progress<IntegrityLayer>(layer =>
            {
                System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    StatusText = ArchiveVersionService.IntegrityProgressText(layer));
            });
            ArchiveVersionService.LowestTrustConfirmationSink = guid =>
            {
                bool confirmed = false;
                System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    confirmed = Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_Manager_Downgrader_LowestTrustConfirm, guid),
                        MessageBoxImage.Warning,
                        MessageBoxButton.YesNo) == MessageBoxResult.Yes);
                return confirmed;
            };

            ArchiveVersionService.ArchiveResult result;

            try
            {
                result = await ArchiveVersionService.DeployChainAsync(
                    versionGuid,
                    candidates,
                    (sourceName, downloaded, total) =>
                    {
                        // progress arrives on a background thread
                        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                        {
                            // downloaded < 0 is the verify/install
                            // phase; the per-layer progress sink
                            // owns the status line then, so only
                            // download progress is shown here
                            if (downloaded >= 0)
                            {
                                StatusText = String.Format(
                                    Strings.Menu_Manager_Downgrader_ArchiveDownloading,
                                    versionGuid,
                                    sourceName,
                                    total > 0 ? downloaded * 100 / total : 0);
                            }
                        });
                    });
            }
            finally
            {
                ArchiveVersionService.IntegrityProgressSink = null;
                ArchiveVersionService.LowestTrustConfirmationSink = null;
            }

            SetLastIntegrityReport(
                result.IntegrityReport ?? ArchiveVersionService.LastIntegrityReport,
                result.QuarantinePath ?? ArchiveVersionService.LastQuarantinePath);

            if (!result.Success)
            {
                string failure = result.InsufficientSpace
                    ? Strings.Bootstrapper_NotEnoughSpace
                    : String.Format(
                        result.SignatureRejected
                            ? Strings.Menu_Manager_Downgrader_ArchiveSignatureRejected
                            : Strings.Menu_Manager_Downgrader_ArchiveFailed,
                        versionGuid);
                StatusText = failure;
                Frontend.ShowMessageBox(failure, MessageBoxImage.Error);
                return;
            }

            if (!SetActivePin(versionGuid))
            {
                StatusText = String.Empty;
                Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_PinFailed, MessageBoxImage.Error);
                return;
            }

            // default scope: the folder is complete and verified, so
            // it becomes current directly (the bootstrapper's CDN
            // deployment cannot run for an expired version). An
            // instance pin switches on its next launch instead.
            if (SelectedInstance is null)
            {
                // reload first: saving this process's stale copy
                // whole would resurrect old package hashes/mod
                // manifest over a deployment that ran meanwhile
                VersionDiskManager.ReloadDistributionStates();
                App.PlayerState.Prop.VersionGuid = versionGuid;
                App.PlayerState.Save();

                if (!App.PlayerState.LastSaveSucceeded)
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(
                        String.Format(Strings.Menu_Manager_ActionFailed, String.Empty),
                        MessageBoxImage.Error);
                    RefreshLocal();
                    return;
                }
            }

            RefreshLocal();
            _onStateChanged();
            StatusText = String.Format(
                Strings.Menu_Manager_Downgrader_ArchiveApplied, versionGuid, result.SourceName);
        }

        // ---- integrity check UI ----

        private void SetLastIntegrityReport(IntegrityReport? report, string? quarantinePath)
        {
            _lastIntegrityReport = report;
            _lastQuarantinePath = quarantinePath;
            IntegritySummaryText = report is null
                ? String.Empty
                : FormatIntegrityReport(report, quarantinePath);
            OnPropertyChanged(nameof(HasIntegrityReport));
        }

        private static string LayerName(IntegrityLayer layer) => layer switch
        {
            IntegrityLayer.Authenticode => Strings.Integrity_Layer_Authenticode,
            IntegrityLayer.PeAnomaly => Strings.Integrity_Layer_PeAnomaly,
            IntegrityLayer.HashPin => Strings.Integrity_Layer_HashPin,
            IntegrityLayer.Defender => Strings.Integrity_Layer_Defender,
            IntegrityLayer.VirusTotal => Strings.Integrity_Layer_VirusTotal,
            _ => layer.ToString()
        };

        private static string VerdictText(IntegrityVerdict verdict) => verdict switch
        {
            IntegrityVerdict.Passed => Strings.Integrity_Verdict_Passed,
            IntegrityVerdict.Failed => Strings.Integrity_Verdict_Failed,
            IntegrityVerdict.Skipped => Strings.Integrity_Verdict_Skipped,
            _ => verdict.ToString()
        };

        /// <summary>
        /// Localized text for a finding reason code. Unknown codes
        /// (a newer verifier than this UI) fall back to the raw
        /// code instead of disappearing.
        /// </summary>
        private static string ReasonText(string reasonCode) => reasonCode switch
        {
            "UnsignedBinary" => Strings.Integrity_Reason_UnsignedBinary,
            "WrongPublisher" => Strings.Integrity_Reason_WrongPublisher,
            "SelfSignedPublisher" => Strings.Integrity_Reason_SelfSignedPublisher,
            "UntrustedChain" => Strings.Integrity_Reason_UntrustedChain,
            "RevokedCertificate" => Strings.Integrity_Reason_RevokedCertificate,
            "ExpiredCertificate" => Strings.Integrity_Reason_ExpiredCertificate,
            "SignatureHashMismatch" => Strings.Integrity_Reason_SignatureHashMismatch,
            "UnknownPublisher" => Strings.Integrity_Reason_UnknownPublisher,
            "ScriptFilePresent" => Strings.Integrity_Reason_ScriptFilePresent,
            "DoubleExtension" => Strings.Integrity_Reason_DoubleExtension,
            "DisguisedExecutable" => Strings.Integrity_Reason_DisguisedExecutable,
            "ExecutableInContentFolder" => Strings.Integrity_Reason_ExecutableInContentFolder,
            "SuspiciousImports" => Strings.Integrity_Reason_SuspiciousImports,
            "HashPinMismatch" => Strings.Integrity_Reason_HashPinMismatch,
            "DefenderInfected" => Strings.Integrity_Reason_DefenderInfected,
            "VirusTotalMalicious" => Strings.Integrity_Reason_VirusTotalMalicious,
            "PeOverlayData" => Strings.Integrity_Reason_PeOverlayData,
            "EntryPointAnomaly" => Strings.Integrity_Reason_EntryPointAnomaly,
            "WritableExecutableSection" => Strings.Integrity_Reason_WritableExecutableSection,
            "AbnormalSections" => Strings.Integrity_Reason_AbnormalSections,
            "PeTimestampAnomaly" => Strings.Integrity_Reason_PeTimestampAnomaly,
            "ChecksumMismatch" => Strings.Integrity_Reason_ChecksumMismatch,
            "TlsCallbacksPresent" => Strings.Integrity_Reason_TlsCallbacksPresent,
            "PackedLookingCode" => Strings.Integrity_Reason_PackedLookingCode,
            "CredentialAccessImports" => Strings.Integrity_Reason_CredentialAccessImports,
            "KeyloggingImports" => Strings.Integrity_Reason_KeyloggingImports,
            "ExfiltrationEndpoint" => Strings.Integrity_Reason_ExfiltrationEndpoint,
            "StealerIndicator" => Strings.Integrity_Reason_StealerIndicator,
            "DllSideloadingRisk" => Strings.Integrity_Reason_DllSideloadingRisk,
            "AlternateDataStream" => Strings.Integrity_Reason_AlternateDataStream,
            "HiddenExecutable" => Strings.Integrity_Reason_HiddenExecutable,
            "FilenameTrick" => Strings.Integrity_Reason_FilenameTrick,
            "SizeAnomaly" => Strings.Integrity_Reason_SizeAnomaly,
            "CertThumbprintChanged" => Strings.Integrity_Reason_CertThumbprintChanged,
            "KnownBadHash" => Strings.Integrity_Reason_KnownBadHash,
            "MalformedPe" => Strings.Integrity_Reason_MalformedPe,
            "ReputationMalicious" => Strings.Integrity_Reason_ReputationMalicious,
            "LocalRuleMatch" => Strings.Integrity_Reason_LocalRuleMatch,
            "EmbeddedPeResource" => Strings.Integrity_Reason_EmbeddedPeResource,
            "VersionInfoSpoofing" => Strings.Integrity_Reason_VersionInfoSpoofing,
            "ManagedAssemblyPresent" => Strings.Integrity_Reason_ManagedAssemblyPresent,
            "ClamAvInfected" => Strings.Integrity_Reason_ClamAvInfected,
            "ExtraReputationMalicious" => Strings.Integrity_Reason_ExtraReputationMalicious,
            "SelfIntegrityMismatch" => Strings.Integrity_Reason_SelfIntegrityMismatch,
            "ResourceAnomaly" => Strings.Integrity_Reason_ResourceAnomaly,
            "FuzzyHashNearMatch" => Strings.Integrity_Reason_FuzzyHashNearMatch,
            "ImphashChanged" => Strings.Integrity_Reason_ImphashChanged,
            "MitigationFlagsMissing" => Strings.Integrity_Reason_MitigationFlagsMissing,
            "CompileTimestampAnomaly" => Strings.Integrity_Reason_CompileTimestampAnomaly,
            "DebugInfoAnomaly" => Strings.Integrity_Reason_DebugInfoAnomaly,
            "DelayLoadAnomaly" => Strings.Integrity_Reason_DelayLoadAnomaly,
            "RevocationUnknown" => Strings.Integrity_Reason_RevocationUnknown,
            "CountersignatureAnomaly" => Strings.Integrity_Reason_CountersignatureAnomaly,
            "MarkOfTheWeb" => Strings.Integrity_Reason_MarkOfTheWeb,
            "UnexpectedFile" => Strings.Integrity_Reason_UnexpectedFile,
            "MissingExpectedFile" => Strings.Integrity_Reason_MissingExpectedFile,
            "StealerDomainEmbedded" => Strings.Integrity_Reason_StealerDomainEmbedded,
            "LayerCheckFailed" => Strings.Integrity_Reason_LayerCheckFailed,
            "HeuristicCheckFailed" => Strings.Integrity_Reason_HeuristicCheckFailed,
            "PublisherCheckFailed" => Strings.Integrity_Reason_PublisherCheckFailed,
            _ => reasonCode
        };

        /// <summary>
        /// Plain-text per-layer summary of a report, used both in
        /// the page and for the clipboard/.txt export. Layer
        /// Detail is shown verbatim: the skipped reason, and for
        /// VirusTotal the detection count and permalink, live
        /// there.
        /// </summary>
        private static string FormatIntegrityReport(IntegrityReport report, string? quarantinePath)
        {
            var lines = new List<string>
            {
                String.Format(
                    report.Passed
                        ? Strings.Integrity_Summary_PassedHeader
                        : Strings.Integrity_Summary_FailedHeader,
                    report.VersionGuid,
                    report.CheckedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))
            };

            foreach (var layer in report.Layers)
            {
                lines.Add(String.IsNullOrWhiteSpace(layer.Detail)
                    ? String.Format(Strings.Integrity_Summary_LayerLine,
                        LayerName(layer.Layer), VerdictText(layer.Verdict))
                    : String.Format(Strings.Integrity_Summary_LayerLineDetail,
                        LayerName(layer.Layer), VerdictText(layer.Verdict), layer.Detail));
            }

            const int maxFindingsShown = 20;

            foreach (var finding in report.Findings.Take(maxFindingsShown))
            {
                lines.Add(String.IsNullOrWhiteSpace(finding.Detail)
                    ? String.Format(Strings.Integrity_Summary_FindingLine,
                        finding.RelativePath, ReasonText(finding.ReasonCode))
                    : String.Format(Strings.Integrity_Summary_FindingLineDetail,
                        finding.RelativePath, ReasonText(finding.ReasonCode), finding.Detail));
            }

            if (report.Findings.Count > maxFindingsShown)
            {
                lines.Add(String.Format(Strings.Integrity_Summary_MoreFindings,
                    report.Findings.Count - maxFindingsShown));
            }

            if (!String.IsNullOrEmpty(quarantinePath))
                lines.Add(String.Format(Strings.Integrity_Summary_QuarantinePath, quarantinePath));

            return String.Join("\n", lines);
        }

        private void CopyIntegrityReport()
        {
            if (_lastIntegrityReport is null)
                return;

            try
            {
                Clipboard.SetText(FormatIntegrityReport(_lastIntegrityReport, _lastQuarantinePath));
                StatusText = Strings.Menu_Manager_Downgrader_IntegrityReport_Copied;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to copy the integrity report");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_Downgrader_IntegrityReport_SaveFailed;
            }
        }

        private void SaveIntegrityReport()
        {
            if (_lastIntegrityReport is null)
                return;

            var dialog = new SaveFileDialog
            {
                Filter = Strings.Menu_Manager_Downgrader_IntegrityReport_DialogFilter,
                FileName = $"integrity-report-{_lastIntegrityReport.VersionGuid}.txt"
            };

            if (dialog.ShowDialog() != true)
                return;

            try
            {
                File.WriteAllText(dialog.FileName,
                    FormatIntegrityReport(_lastIntegrityReport, _lastQuarantinePath));
                StatusText = String.Format(
                    Strings.Menu_Manager_Downgrader_IntegrityReport_Saved, dialog.FileName);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save the integrity report");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_Downgrader_IntegrityReport_SaveFailed;
            }
        }

        /// <summary>
        /// Page-open background re-check of the pinned/installed
        /// build. Findings mean the folder on disk no longer
        /// matches what was verified (tampering, a dropped file,
        /// a swapped binary), so they get a standing warning
        /// banner instead of a transient status line.
        /// </summary>
        /// <summary>
        /// Forced re-check: drops any cached verdict for the
        /// pinned/current build and verifies the installed folder
        /// again from scratch, showing the fresh summary.
        /// </summary>
        private async Task RecheckInstalledAsync()
        {
            if (IsBusy)
                return;

            string guid = !String.IsNullOrEmpty(ActivePinGuid) ? ActivePinGuid : _currentVersionGuid;

            if (String.IsNullOrEmpty(guid))
            {
                StatusText = Strings.Menu_Manager_Downgrader_IntegrityReport_RecheckNoBuild;
                return;
            }

            if (!TryAcquireBusy())
                return;
            StatusText = Strings.Menu_Manager_Downgrader_IntegrityReport_Rechecking;

            try
            {
                IntegrityCheckCache.Invalidate(guid);

                var report = await ReverificationService.CheckInstalledAsync();

                if (report is null)
                {
                    StatusText = Strings.Menu_Manager_Downgrader_IntegrityReport_RecheckNoBuild;
                    return;
                }

                SetLastIntegrityReport(report, null);
                StatusText = String.Empty;

                if (!report.Passed || report.Findings.Count > 0)
                {
                    ReverificationWarningText = String.Format(
                        Strings.Menu_Manager_Downgrader_ReverificationWarning,
                        report.VersionGuid,
                        FormatIntegrityReport(report, null));
                }
                else
                {
                    ReverificationWarningText = String.Empty;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Forced re-check failed to run");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_Downgrader_IntegrityReport_RecheckFailed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// Page-open check that Tide's own files are as expected;
        /// a mismatch means the checker itself may be tampered
        /// with, so it gets a standing banner.
        /// </summary>
        private async Task CheckSelfIntegrityAsync()
        {
            try
            {
                var result = await Task.Run(() => SelfIntegrity.VerifySelf());

                // only a real mismatch banners; an unsigned
                // development build or a failed check does not
                if (result.Verdict == SelfIntegrityVerdict.Mismatch)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Self-integrity verification reported a mismatch");
                    SelfIntegrityWarningText = Strings.Menu_Manager_Downgrader_SelfIntegrityWarning;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Self-integrity verification failed to run");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private async Task ReverifyInstalledAsync()
        {
            try
            {
                var report = await ReverificationService.CheckInstalledAsync();

                if (report is null || (report.Passed && report.Findings.Count == 0))
                    return;

                App.Logger.WriteLine(LOG_IDENT,
                    $"Re-verification of {report.VersionGuid} found {report.Findings.Count} problem(s)");

                // keep it exportable like an install-time report,
                // unless an install already produced a newer one
                if (_lastIntegrityReport is null)
                    SetLastIntegrityReport(report, null);

                ReverificationWarningText = String.Format(
                    Strings.Menu_Manager_Downgrader_ReverificationWarning,
                    report.VersionGuid,
                    FormatIntegrityReport(report, null));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Installed-build re-verification failed to run");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private void RefreshVirusTotalKeyState()
        {
            try
            {
                VirusTotalKeyStateText = VirusTotalService.HasKey
                    ? Strings.Menu_Manager_Downgrader_VirusTotal_StateSet
                    : Strings.Menu_Manager_Downgrader_VirusTotal_StateNotSet;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the VirusTotal key state");
                App.Logger.WriteException(LOG_IDENT, ex);
                VirusTotalKeyStateText = Strings.Menu_Manager_Downgrader_VirusTotal_StateNotSet;
            }
        }

        private void SaveVirusTotalKey(PasswordBox? passwordBox)
        {
            string key = passwordBox?.Password.Trim() ?? String.Empty;

            if (String.IsNullOrEmpty(key))
                return;

            try
            {
                VirusTotalService.SetKey(key);
                passwordBox?.Clear();
                RefreshVirusTotalKeyState();
                StatusText = Strings.Menu_Manager_Downgrader_VirusTotal_Saved;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save the VirusTotal API key");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_Downgrader_VirusTotal_SaveFailed, MessageBoxImage.Warning);
            }
        }

        private void ClearVirusTotalKey()
        {
            try
            {
                VirusTotalService.ClearKey();
                RefreshVirusTotalKeyState();
                StatusText = Strings.Menu_Manager_Downgrader_VirusTotal_Cleared;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to clear the VirusTotal API key");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_Downgrader_VirusTotal_SaveFailed, MessageBoxImage.Warning);
            }
        }

        private async Task BackToLatestAsync()
        {
            if (IsBusy || !HasPin)
                return;

            if (IsPlayerRunning())
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_RunningWarning, MessageBoxImage.Warning);
                return;
            }

            string scope = SelectedInstance?.Name ?? Strings.Menu_Manager_Instance_DefaultName_Entry;
            string confirm = String.Format(Strings.Menu_Manager_Downgrader_BackToLatestConfirm, scope);

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            VersionDiskManager.ReloadDistributionStates();
            _currentVersionGuid = App.PlayerState.Prop.VersionGuid ?? String.Empty;
            VersionExtrasService.AutoArchiveBeforeSwitch(_currentVersionGuid);

            if (!TryAcquireBusy())
                return;

            try
            {
                if (!SetActivePin(String.Empty))
                {
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_PinFailed, MessageBoxImage.Error);
                    return;
                }

                StatusText = Strings.Menu_Manager_Downgrader_ReturningToLatest;

                string args = "-player -nolaunch -novng";

                args += SelectedInstance is not null
                    ? $" -instance {SelectedInstance.Id}"
                    : " -instance default";

                int exitCode = await RunDeploymentAsync(args);

                RefreshLocal();
                _onStateChanged();

                // the pin is already cleared either way; only claim
                // the return to latest actually happened when the
                // deployment process succeeded
                StatusText = exitCode == 0
                    ? Strings.Menu_Manager_Downgrader_BackToLatestDone
                    : Strings.Menu_Manager_Downgrader_BackToLatestFailed;

                if (exitCode != 0)
                    App.Logger.WriteLine(LOG_IDENT, $"Returning to the latest version ended with exit code {exitCode}; current version is {_currentVersionGuid}");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to return to the latest version");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_Downgrader_BackToLatestFailed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ToggleFavorite(DowngradeTargetEntryViewModel? entry)
        {
            if (entry is null)
                return;

            bool? nowFavorite = VersionExtrasService.ToggleFavorite(entry.VersionGuid);

            if (nowFavorite is null)
            {
                Frontend.ShowMessageBox(
                    Strings.Menu_Manager_VersionExtras_Failed, MessageBoxImage.Error);
                return;
            }

            entry.IsFavorite = nowFavorite.Value;
            RefreshTargetBadges();
            ApplyTargetFilter();
            StatusText = nowFavorite.Value
                ? String.Format(Strings.Menu_Manager_VersionExtras_Favorited, entry.VersionGuid)
                : String.Format(Strings.Menu_Manager_VersionExtras_Unfavorited, entry.VersionGuid);
        }

        /// <summary>Syncs favorite/memo state onto the rows (items 13/19).</summary>
        public void RefreshExtrasBadges()
        {
            try
            {
                var favorites = VersionExtrasService.GetFavorites();
                var memos = VersionExtrasService.GetMemos();

                foreach (var target in Targets)
                {
                    target.IsFavorite = favorites.Contains(target.VersionGuid);
                    target.MemoText = memos.TryGetValue(target.VersionGuid, out string? memo)
                        ? memo
                        : String.Empty;
                }

                RefreshTargetBadges();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to refresh favorite/memo badges");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Item 18: clears pins whose expiry has passed. The expiry is
        /// dropped whether or not clearing succeeded on the first try
        /// only when the pin is actually gone; a failed clear keeps the
        /// expiry so the next refresh retries instead of forgetting.
        /// </summary>
        private void ApplyExpiredPinExpiries()
        {
            try
            {
                var expired = VersionExtrasService.GetExpiredPinExpiries(scope =>
                {
                    if (String.Equals(scope, "default", StringComparison.OrdinalIgnoreCase))
                    {
                        VersionDiskManager.ReloadDistributionStates();
                        return App.PlayerState.Prop.PinnedVersionGuid ?? String.Empty;
                    }

                    var instance = InstanceManager.LoadAll().FirstOrDefault(x =>
                        String.Equals(x.Id, scope, StringComparison.OrdinalIgnoreCase));
                    return instance?.PinnedVersionGuid ?? String.Empty;
                });

                foreach (var entry in expired)
                {
                    if (SetPinForScope(entry.Scope, String.Empty))
                    {
                        VersionExtrasService.SetPinExpiry(entry.Scope, null, null);
                        App.Logger.WriteLine(LOG_IDENT,
                            $"Pin for {entry.Scope} expired ({entry.VersionGuid}); pin cleared");
                        StatusText = String.Format(
                            Strings.Menu_Manager_VersionExtras_PinExpired, entry.VersionGuid);
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Pin expiry check failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private bool SetPinForScope(string scope, string versionGuid)
        {
            if (!String.Equals(scope, "default", StringComparison.OrdinalIgnoreCase))
                return InstanceManager.SetPin(scope, versionGuid);

            // same lock/reload discipline as SetActivePin below, for
            // the default scope even while an instance is selected
            // (an expired default pin must clear either way)
            using var ipl = new InterProcessLock("DistributionState-PlayerState", TimeSpan.FromSeconds(10));

            if (!ipl.IsAcquired)
                return false;

            VersionDiskManager.ReloadDistributionStates();

            if (App.PlayerState.LoadFailed && !App.PlayerState.RecoveredFromBackup)
                return false;

            App.PlayerState.Prop.PinnedVersionGuid = versionGuid;
            App.PlayerState.Save();
            return App.PlayerState.LastSaveSucceeded;
        }

        private bool SetActivePin(string versionGuid)
        {
            if (SelectedInstance is not null)
                return InstanceManager.SetPin(SelectedInstance.Id, versionGuid);

            // same cross-process lock the bootstrapper holds while
            // re-reading the pin and saving deployment state, so
            // the reload+save below cannot interleave with it
            using var ipl = new InterProcessLock("DistributionState-PlayerState", TimeSpan.FromSeconds(10));

            if (!ipl.IsAcquired)
                return false;

            // reload before writing the whole state back, so a
            // deployment that finished in another process since
            // this page loaded is not rolled back by the pin save
            VersionDiskManager.ReloadDistributionStates();

            // unreadable with no readable .bak: writing defaults
            // back would destroy the state. Recovered-from-.bak
            // values are real, and saving them heals the main file.
            if (App.PlayerState.LoadFailed && !App.PlayerState.RecoveredFromBackup)
                return false;

            App.PlayerState.Prop.PinnedVersionGuid = versionGuid;
            App.PlayerState.Save();
            return App.PlayerState.LastSaveSucceeded;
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
