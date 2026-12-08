using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    public class InstanceEntryViewModel : NotifyPropertyChangedViewModel
    {
        private bool _isSelected;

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
                _badgeText = value;
                OnPropertyChanged(nameof(BadgeText));
                OnPropertyChanged(nameof(BadgeVisibility));
            }
        }

        public Visibility BadgeVisibility => String.IsNullOrEmpty(BadgeText) ? Visibility.Collapsed : Visibility.Visible;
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

        public ObservableCollection<InstanceEntryViewModel> Instances { get; } = new();

        public ObservableCollection<DowngradeTargetEntryViewModel> Targets { get; } = new();

        /// <summary>
        /// The rows actually shown: Targets filtered by
        /// TargetSearchText. Same entry objects, so badges and
        /// icons update in place.
        /// </summary>
        public ObservableCollection<DowngradeTargetEntryViewModel> FilteredTargets { get; } = new();

        public ManagerDowngraderViewModel(Action onStateChanged)
        {
            _onStateChanged = onStateChanged;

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

            // keep the filtered view in step however Targets is
            // rebuilt (reload, current/pin rows inserted, ...)
            Targets.CollectionChanged += (_, _) => ApplyTargetFilter();

            RefreshLocal();
            _ = RefreshTargetsAsync();
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                _isBusy = value;
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanAct));
            }
        }

        public bool CanAct => !IsBusy;

        public string StatusText
        {
            get => _statusText;
            private set
            {
                _statusText = value;
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusVisibility));
            }
        }

        public Visibility StatusVisibility => String.IsNullOrEmpty(StatusText) ? Visibility.Collapsed : Visibility.Visible;

        public string NewInstanceName
        {
            get => _newInstanceName;
            set
            {
                _newInstanceName = value;
                OnPropertyChanged(nameof(NewInstanceName));
            }
        }

        public string RenameText
        {
            get => _renameText;
            set
            {
                _renameText = value;
                OnPropertyChanged(nameof(RenameText));
            }
        }

        public string ManualGuidText
        {
            get => _manualGuidText;
            set
            {
                _manualGuidText = value;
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
                if (query.Length == 0
                    || target.VersionGuid.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || target.TitleText.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || target.DetailText.Contains(query, StringComparison.OrdinalIgnoreCase))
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

        /// <summary>
        /// Reloads instances, the current version and the default pin
        /// from disk. Called when the Manager page (re)loads; network
        /// targets refresh separately.
        /// </summary>
        public void RefreshLocal()
        {
            try
            {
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

                if (_targetsLoaded)
                    EnsureCurrentAndPinListed();

                RefreshTargetBadges();

                // a version installed since the list was built gets
                // its real icon now; extraction is cached, so this
                // stays cheap on repeated page loads
                LoadTargetIcons(Targets.ToList(), setPlaceholder: false);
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
                ApplyTargetFilter();
                RefreshTargetBadges();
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
            IsBusy = true;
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

            IsBusy = true;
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

            IsBusy = true;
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

            IsBusy = true;
            StatusText = Strings.Menu_Manager_Instance_Working;

            try
            {
                if (!await Task.Run(() => InstanceManager.Delete(entry.Id)))
                {
                    StatusText = String.Empty;
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_DeleteFailed, MessageBoxImage.Error);
                    return;
                }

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
                Process.Start("explorer.exe", $"\"{mods}\"");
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

            IsBusy = true;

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
                Strings.Menu_Manager_Downgrader_ArchiveConfirm, scope, versionGuid, sourceList);

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
            {
                StatusText = String.Empty;
                return;
            }

            var result = await ArchiveVersionService.DeployChainAsync(
                versionGuid,
                candidates,
                (sourceName, downloaded, total) =>
                {
                    // progress arrives on a background thread
                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        StatusText = downloaded < 0
                            ? String.Format(Strings.Menu_Manager_Downgrader_ArchiveVerifying, versionGuid, sourceName)
                            : String.Format(
                                Strings.Menu_Manager_Downgrader_ArchiveDownloading,
                                versionGuid,
                                sourceName,
                                total > 0 ? downloaded * 100 / total : 0);
                    });
                });

            if (!result.Success)
            {
                StatusText = String.Empty;
                Frontend.ShowMessageBox(
                    result.InsufficientSpace
                        ? Strings.Bootstrapper_NotEnoughSpace
                        : String.Format(
                            result.SignatureRejected
                                ? Strings.Menu_Manager_Downgrader_ArchiveSignatureRejected
                                : Strings.Menu_Manager_Downgrader_ArchiveFailed,
                            versionGuid),
                    MessageBoxImage.Error);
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

            IsBusy = true;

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
