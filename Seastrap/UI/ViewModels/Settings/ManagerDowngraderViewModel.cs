using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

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
        public string VersionGuid { get; set; } = String.Empty;

        public string TitleText { get; set; } = String.Empty;

        public string DetailText { get; set; } = String.Empty;

        public string BadgeText { get; set; } = String.Empty;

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
        private bool _targetsLoaded;
        private string _statusText = String.Empty;
        private string _newInstanceName = String.Empty;
        private string _renameText = String.Empty;
        private string _manualGuidText = String.Empty;
        private bool _copyModsOnCreate = true;
        private bool _pinCurrentOnCreate = true;
        private InstanceEntryViewModel? _selectedInstance;
        private string _currentVersionGuid = String.Empty;
        private string _defaultPinGuid = String.Empty;

        public ObservableCollection<InstanceEntryViewModel> Instances { get; } = new();

        public ObservableCollection<DowngradeTargetEntryViewModel> Targets { get; } = new();

        public ManagerDowngraderViewModel(Action onStateChanged)
        {
            _onStateChanged = onStateChanged;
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

        public ICommand RefreshTargetsCommand => new AsyncRelayCommand(RefreshTargetsAsync);

        public ICommand CreateInstanceCommand => new RelayCommand(CreateInstance);

        public ICommand SelectDefaultCommand => new RelayCommand(() => SelectInstance(null));

        public ICommand SelectInstanceCommand => new RelayCommand<InstanceEntryViewModel>(entry => SelectInstance(entry));

        public ICommand RenameInstanceCommand => new RelayCommand(RenameInstance);

        public ICommand DuplicateInstanceCommand => new RelayCommand(DuplicateInstance);

        public ICommand DeleteInstanceCommand => new RelayCommand(DeleteInstance);

        public ICommand OpenInstanceFolderCommand => new RelayCommand(OpenInstanceFolder);

        public ICommand ApplyTargetCommand => new AsyncRelayCommand<DowngradeTargetEntryViewModel>(
            entry => entry is null ? Task.CompletedTask : ApplyVersionAsync(entry.VersionGuid));

        public ICommand ApplyManualGuidCommand => new AsyncRelayCommand(
            () => ApplyVersionAsync((ManualGuidText ?? String.Empty).Trim()));

        public ICommand BackToLatestCommand => new AsyncRelayCommand(BackToLatestAsync);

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
                _defaultPinGuid = App.PlayerState.Prop.PinnedVersionGuid ?? String.Empty;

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
                RefreshTargetBadges();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to refresh instances");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private async Task RefreshTargetsAsync()
        {
            if (IsBusy)
                return;

            IsBusy = true;
            StatusText = Strings.Menu_Manager_Downgrader_LoadingTargets;

            try
            {
                var candidates = await VersionHistoryService.GetCandidatesAsync();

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

                _targetsLoaded = true;
                RefreshTargetBadges();
                OnPropertyChanged(nameof(NoTargetsVisibility));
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
                IsBusy = false;
            }
        }

        private static string SourceText(VersionHistorySource source) => source switch
        {
            VersionHistorySource.Installed => Strings.Menu_Manager_Downgrader_SourceInstalled,
            VersionHistorySource.Previous => Strings.Menu_Manager_Downgrader_SourcePrevious,
            VersionHistorySource.DeployHistory => Strings.Menu_Manager_Downgrader_SourceDeployHistory,
            VersionHistorySource.Manual => Strings.Menu_Manager_Downgrader_SourceManual,
            _ => Strings.Menu_Manager_Downgrader_SourceLocal
        };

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

                if (File.Exists(Path.Combine(dir, "RobloxPlayerBeta.exe"))
                    && File.Exists(Path.Combine(dir, "AppSettings.xml")))
                    badges.Add(Strings.Menu_Manager_Downgrader_BadgeInstalled);

                target.BadgeText = String.Join(" · ", badges);
            }
        }

        private void SelectInstance(InstanceEntryViewModel? entry)
        {
            if (IsBusy)
                return;

            App.Settings.Prop.SelectedInstanceId = entry?.Id ?? String.Empty;
            App.Settings.Save();

            foreach (var instance in Instances)
                instance.IsSelected = entry is not null && instance.Id == entry.Id;

            SelectedInstance = entry;
            RefreshTargetBadges();
            StatusText = entry is null
                ? Strings.Menu_Manager_Instance_SelectedDefault
                : String.Format(Strings.Menu_Manager_Instance_Selected, entry.Name);
        }

        private void CreateInstance()
        {
            if (IsBusy)
                return;

            string name = InstanceManager.SanitizeName(NewInstanceName);

            if (String.IsNullOrEmpty(name))
                name = String.Format(Strings.Menu_Manager_Instance_DefaultName, Instances.Count + 1);

            string pin = PinCurrentOnCreate && InstanceManager.IsUsableVersionGuid(_currentVersionGuid)
                ? _currentVersionGuid
                : String.Empty;

            var created = InstanceManager.Create(name, pin, CopyModsOnCreate);

            if (created is null)
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_CreateFailed, MessageBoxImage.Error);
                return;
            }

            NewInstanceName = String.Empty;
            RefreshLocal();
            SelectInstance(Instances.FirstOrDefault(x => x.Id == created.Id));
        }

        private void RenameInstance()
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

            if (!InstanceManager.Rename(entry.Id, name))
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_RenameFailed, MessageBoxImage.Error);
                return;
            }

            RefreshLocal();
            StatusText = String.Format(Strings.Menu_Manager_Instance_Renamed, name);
        }

        private void DuplicateInstance()
        {
            var entry = SelectedInstance;

            if (entry is null || IsBusy)
                return;

            string name = String.Format(Strings.Menu_Manager_Instance_CopyName, entry.Name);
            var copy = InstanceManager.Duplicate(entry.Id, name);

            if (copy is null)
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_DuplicateFailed, MessageBoxImage.Error);
                return;
            }

            RefreshLocal();
            SelectInstance(Instances.FirstOrDefault(x => x.Id == copy.Id));
        }

        private void DeleteInstance()
        {
            var entry = SelectedInstance;

            if (entry is null || IsBusy)
                return;

            string message = String.Format(Strings.Menu_Manager_Instance_DeleteConfirm, entry.Name);

            if (Frontend.ShowMessageBox(message, MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            if (!InstanceManager.Delete(entry.Id))
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Instance_DeleteFailed, MessageBoxImage.Error);
                return;
            }

            RefreshLocal();
            StatusText = String.Format(Strings.Menu_Manager_Instance_Deleted, entry.Name);
        }

        private void OpenInstanceFolder()
        {
            var entry = SelectedInstance;

            if (entry is null)
                return;

            try
            {
                var instance = InstanceManager.LoadAll()
                    .FirstOrDefault(x => String.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase));

                if (instance is null)
                    return;

                string mods = InstanceManager.ModificationsDirectory(instance);
                Directory.CreateDirectory(mods);
                Process.Start("explorer.exe", mods);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to open the instance folder");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static bool IsPlayerRunning()
        {
            try
            {
                return Process.GetProcessesByName("RobloxPlayerBeta").Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private async Task ApplyVersionAsync(string versionGuid)
        {
            if (IsBusy)
                return;

            if (!InstanceManager.IsUsableVersionGuid(versionGuid))
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_InvalidGuid, MessageBoxImage.Warning);
                return;
            }

            string scope = SelectedInstance?.Name ?? Strings.Menu_Manager_Instance_DefaultName_Entry;
            string confirm = String.Format(Strings.Menu_Manager_Downgrader_ApplyConfirm, scope, versionGuid);

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            if (IsPlayerRunning())
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_RunningWarning, MessageBoxImage.Warning);
                return;
            }

            IsBusy = true;

            try
            {
                StatusText = Strings.Menu_Manager_Downgrader_CheckingManifest;

                if (!await VersionHistoryService.IsManifestAvailableAsync(versionGuid))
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

                bool alreadyCurrent = String.Equals(versionGuid, _currentVersionGuid, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(Path.Combine(Paths.Versions, versionGuid, "RobloxPlayerBeta.exe"));

                if (alreadyCurrent)
                {
                    StatusText = String.Format(Strings.Menu_Manager_Downgrader_PinnedOnly, versionGuid);
                    RefreshLocal();
                    return;
                }

                StatusText = String.Format(Strings.Menu_Manager_Downgrader_Deploying, versionGuid);

                string args = $"-player -version {versionGuid} -force -nolaunch";

                if (SelectedInstance is not null)
                    args += $" -instance {SelectedInstance.Id}";

                int exitCode = await RunDeploymentAsync(args);

                RefreshLocal();
                _onStateChanged();

                if (String.Equals(_currentVersionGuid, versionGuid, StringComparison.OrdinalIgnoreCase))
                {
                    StatusText = String.Format(Strings.Menu_Manager_Downgrader_Applied, versionGuid);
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
                    String.Format(Strings.Menu_Manager_Downgrader_ArchiveFailed, versionGuid),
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
                App.PlayerState.Prop.VersionGuid = versionGuid;
                App.PlayerState.Save();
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

            string scope = SelectedInstance?.Name ?? Strings.Menu_Manager_Instance_DefaultName_Entry;
            string confirm = String.Format(Strings.Menu_Manager_Downgrader_BackToLatestConfirm, scope);

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            if (IsPlayerRunning())
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_RunningWarning, MessageBoxImage.Warning);
                return;
            }

            IsBusy = true;

            try
            {
                if (!SetActivePin(String.Empty))
                {
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Downgrader_PinFailed, MessageBoxImage.Error);
                    return;
                }

                StatusText = Strings.Menu_Manager_Downgrader_ReturningToLatest;

                string args = "-player -nolaunch";

                if (SelectedInstance is not null)
                    args += $" -instance {SelectedInstance.Id}";

                await RunDeploymentAsync(args);

                RefreshLocal();
                _onStateChanged();
                StatusText = Strings.Menu_Manager_Downgrader_BackToLatestDone;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to return to the latest version");
                App.Logger.WriteException(LOG_IDENT, ex);
                StatusText = Strings.Menu_Manager_Downgrader_DeployFailed;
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
