using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

using Microsoft.Win32;

namespace Seastrap.UI.ViewModels.Settings
{
    public enum ManagerProduct
    {
        Player,
        Studio,
        Vng
    }

    public enum ManagerInstallStatus
    {
        NotInstalled,
        Installed,
        Current,
        Checking,
        UpToDate,
        UpdateAvailable,
        Unsupported
    }

    public class ManagerInstallEntryViewModel : NotifyPropertyChangedViewModel
    {
        private ManagerInstallStatus _status;
        private string _sizeText = String.Empty;
        private bool _isBusy;

        public ManagerProduct Product { get; set; }

        public string ProductName { get; set; } = String.Empty;

        public string Description { get; set; } = String.Empty;

        public string VersionGuid { get; set; } = String.Empty;

        public string DirectoryPath { get; set; } = String.Empty;

        public bool IsInstalled { get; set; }

        public bool IsCurrent { get; set; }

        public bool IsSharedFolder { get; set; }

        public long? SizeBytes { get; set; }

        public string? ImagePath { get; set; }

        public string ProcessName { get; set; } = String.Empty;

        public string FileVersionText { get; set; } = String.Empty;

        public string? LatestGuid { get; set; }

        public ManagerInstallStatus Status
        {
            get => _status;
            set
            {
                _status = value;
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(PrimaryActionText));
                OnPropertyChanged(nameof(CanUsePrimaryAction));
                OnPropertyChanged(nameof(UpdateBadgeVisibility));
                OnPropertyChanged(nameof(InstalledBadgeVisibility));
            }
        }

        public string StatusText => Status switch
        {
            ManagerInstallStatus.NotInstalled => Strings.Menu_Manager_StatusNotInstalled,
            ManagerInstallStatus.Installed => Strings.Menu_Manager_StatusInstalled,
            ManagerInstallStatus.Current => Strings.Menu_Manager_StatusCurrent,
            ManagerInstallStatus.Checking => Strings.Menu_Manager_StatusChecking,
            ManagerInstallStatus.UpToDate => Strings.Menu_Manager_StatusUpToDate,
            ManagerInstallStatus.UpdateAvailable => Strings.Menu_Manager_StatusUpdateAvailable,
            ManagerInstallStatus.Unsupported => Strings.Menu_Manager_StatusUnsupported,
            _ => String.Empty
        };

        public string SizeText
        {
            get => _sizeText;
            set
            {
                _sizeText = value;
                OnPropertyChanged(nameof(SizeText));
                OnPropertyChanged(nameof(SizeRowVisibility));
            }
        }

        public Visibility SizeRowVisibility => String.IsNullOrEmpty(SizeText) ? Visibility.Collapsed : Visibility.Visible;

        public bool HasImage => !String.IsNullOrEmpty(ImagePath);

        public Visibility ImageVisibility => HasImage ? Visibility.Visible : Visibility.Collapsed;

        public Visibility NoImageVisibility => HasImage ? Visibility.Collapsed : Visibility.Visible;

        public string ProductShortText => Product == ManagerProduct.Vng ? "VNG" : String.Empty;

        public Visibility UpdateBadgeVisibility => Status == ManagerInstallStatus.UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;

        public Visibility InstalledBadgeVisibility => IsInstalled && Status != ManagerInstallStatus.UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;

        public string VersionText => IsInstalled ? VersionGuid : Strings.Menu_Manager_StatusNotInstalled;

        public string PrimaryActionText
        {
            get
            {
                if (Product == ManagerProduct.Vng)
                    return String.Empty;

                if (!IsInstalled)
                    return Strings.Menu_Manager_Install;

                if (Status == ManagerInstallStatus.UpdateAvailable)
                    return Strings.Menu_Manager_Update;

                return Strings.Menu_Manager_Reinstall;
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                _isBusy = value;
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanUsePrimaryAction));
                OnPropertyChanged(nameof(CanDelete));
            }
        }

        public bool CanUsePrimaryAction => Product != ManagerProduct.Vng && !IsBusy;

        public bool CanDelete => IsInstalled && !IsBusy;
    }

    public class ManagerFilterOptionViewModel : NotifyPropertyChangedViewModel
    {
        public string Text { get; set; } = String.Empty;

        public ManagerFilterKind Kind { get; set; }
    }

    public enum ManagerFilterKind
    {
        Everything,
        Player,
        Studio,
        Vng,
        Installed,
        NotInstalled
    }

    public class ManagerViewModel : NotifyPropertyChangedViewModel
    {
        private const string LOG_IDENT = "ManagerViewModel";

        private readonly List<ManagerInstallEntryViewModel> _allInstalls = new();

        private string _searchText = String.Empty;
        private int _selectedFilterIndex;
        private ManagerInstallEntryViewModel? _selectedInstall;
        private string _actionStatusText = String.Empty;
        private bool _isLoading;

        public ObservableCollection<ManagerInstallEntryViewModel> FilteredInstalls { get; } = new();

        public List<ManagerFilterOptionViewModel> FilterOptions { get; } = new()
        {
            new ManagerFilterOptionViewModel { Text = Strings.Menu_Manager_FilterEverything, Kind = ManagerFilterKind.Everything },
            new ManagerFilterOptionViewModel { Text = Strings.Menu_Manager_ProductPlayer, Kind = ManagerFilterKind.Player },
            new ManagerFilterOptionViewModel { Text = Strings.Menu_Manager_ProductStudio, Kind = ManagerFilterKind.Studio },
            new ManagerFilterOptionViewModel { Text = Strings.Menu_Manager_ProductVng, Kind = ManagerFilterKind.Vng },
            new ManagerFilterOptionViewModel { Text = Strings.Menu_Manager_FilterInstalled, Kind = ManagerFilterKind.Installed },
            new ManagerFilterOptionViewModel { Text = Strings.Menu_Manager_FilterNotInstalled, Kind = ManagerFilterKind.NotInstalled }
        };

        public string SearchText
        {
            get => _searchText;
            set
            {
                _searchText = value;
                OnPropertyChanged(nameof(SearchText));
                ApplyFilter();
            }
        }

        public int SelectedFilterIndex
        {
            get => _selectedFilterIndex;
            set
            {
                _selectedFilterIndex = value;
                OnPropertyChanged(nameof(SelectedFilterIndex));
                ApplyFilter();
            }
        }

        public ManagerInstallEntryViewModel? SelectedInstall
        {
            get => _selectedInstall;
            set
            {
                _selectedInstall = value;
                OnPropertyChanged(nameof(SelectedInstall));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                OnPropertyChanged(nameof(CanDeleteSelected));
                OnPropertyChanged(nameof(DetailVisibility));
                OnPropertyChanged(nameof(EmptyDetailVisibility));
            }
        }

        public bool HasSelection => SelectedInstall is not null;

        public bool CanUseSelectedPrimaryAction => SelectedInstall is not null && SelectedInstall.CanUsePrimaryAction;

        public bool CanDeleteSelected => SelectedInstall is not null && SelectedInstall.CanDelete;

        public Visibility DetailVisibility => SelectedInstall is not null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility EmptyDetailVisibility => SelectedInstall is null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility NoResultsVisibility => FilteredInstalls.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public string ActionStatusText
        {
            get => _actionStatusText;
            set
            {
                _actionStatusText = value;
                OnPropertyChanged(nameof(ActionStatusText));
                OnPropertyChanged(nameof(ActionStatusVisibility));
            }
        }

        public Visibility ActionStatusVisibility => String.IsNullOrEmpty(ActionStatusText) ? Visibility.Collapsed : Visibility.Visible;

        public bool IsLoading
        {
            get => _isLoading;
            private set
            {
                _isLoading = value;
                OnPropertyChanged(nameof(IsLoading));
            }
        }

        public ICommand OpenInstallFolderCommand => new RelayCommand(OpenInstallFolder);

        public ICommand RefreshCommand => new RelayCommand(Load);

        public ICommand OpenFolderCommand => new RelayCommand(OpenFolder);

        public ICommand CopyPathCommand => new RelayCommand(CopyPath);

        public ICommand PrimaryActionCommand => new RelayCommand(RunPrimaryAction);

        public ICommand SelectAndDeployCommand => new RelayCommand<ManagerInstallEntryViewModel>(SelectAndDeploy);

        public ICommand DeleteCommand => new AsyncRelayCommand(DeleteAsync);

        public ManagerViewModel()
        {
            Load();
        }

        private void Load()
        {
            if (IsLoading)
                return;

            IsLoading = true;

            try
            {
                _allInstalls.Clear();
                _allInstalls.AddRange(BuildEntries());
                ApplyFilter();
            }
            finally
            {
                IsLoading = false;
            }

            _ = ComputeSizesAsync();
            _ = CheckUpdatesAsync();
        }

        private static string GetCurrentGuid(Func<string> getter)
        {
            try
            {
                return getter() ?? String.Empty;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the current version GUID");
                App.Logger.WriteException(LOG_IDENT, ex);
                return String.Empty;
            }
        }

        private static string GetFileVersionText(string exePath)
        {
            try
            {
                return FileVersionInfo.GetVersionInfo(exePath).ProductVersion ?? String.Empty;
            }
            catch
            {
                return String.Empty;
            }
        }

        private static List<ManagerInstallEntryViewModel> BuildEntries()
        {
            string playerGuid = GetCurrentGuid(() => App.PlayerState.Prop.VersionGuid);
            string studioGuid = GetCurrentGuid(() => App.StudioState.Prop.VersionGuid);

            var scanned = new List<(string Name, string Path, bool HasPlayer, bool HasStudio)>();

            try
            {
                if (Directory.Exists(Paths.Versions))
                {
                    foreach (string dir in Directory.GetDirectories(Paths.Versions))
                    {
                        bool hasPlayer = File.Exists(Path.Combine(dir, "RobloxPlayerBeta.exe"));
                        bool hasStudio = File.Exists(Path.Combine(dir, "RobloxStudioBeta.exe"));

                        if (!hasPlayer && !hasStudio)
                            continue;

                        scanned.Add((Path.GetFileName(dir), dir, hasPlayer, hasStudio));
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to scan the versions folder");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            var entries = new List<ManagerInstallEntryViewModel>();

            void AddProductEntries(ManagerProduct product, string currentGuid, bool usePlayerExe)
            {
                bool any = false;

                foreach (var dir in scanned)
                {
                    bool hasExe = usePlayerExe ? dir.HasPlayer : dir.HasStudio;

                    if (!hasExe)
                        continue;

                    any = true;
                    bool isCurrent = !String.IsNullOrEmpty(currentGuid) && String.Equals(dir.Name, currentGuid, StringComparison.OrdinalIgnoreCase);
                    bool shared = dir.HasPlayer && dir.HasStudio;
                    string exePath = Path.Combine(dir.Path, usePlayerExe ? "RobloxPlayerBeta.exe" : "RobloxStudioBeta.exe");

                    entries.Add(new ManagerInstallEntryViewModel
                    {
                        Product = product,
                        ProductName = product == ManagerProduct.Player ? Strings.Menu_Manager_ProductPlayer : Strings.Menu_Manager_ProductStudio,
                        Description = product == ManagerProduct.Player ? Strings.Menu_Manager_ProductPlayerDescription : Strings.Menu_Manager_ProductStudioDescription,
                        VersionGuid = dir.Name,
                        DirectoryPath = dir.Path,
                        IsInstalled = true,
                        IsCurrent = isCurrent,
                        IsSharedFolder = shared,
                        Status = isCurrent ? ManagerInstallStatus.Current : ManagerInstallStatus.Installed,
                        SizeText = Strings.Menu_Manager_CalculatingSize,
                        ImagePath = product == ManagerProduct.Player
                            ? "pack://application:,,,/Resources/RobloxPlayer.png"
                            : "pack://application:,,,/Resources/RobloxStudio.png",
                        ProcessName = product == ManagerProduct.Player ? "RobloxPlayerBeta" : "RobloxStudioBeta",
                        FileVersionText = GetFileVersionText(exePath)
                    });
                }

                if (!any)
                {
                    entries.Add(new ManagerInstallEntryViewModel
                    {
                        Product = product,
                        ProductName = product == ManagerProduct.Player ? Strings.Menu_Manager_ProductPlayer : Strings.Menu_Manager_ProductStudio,
                        Description = product == ManagerProduct.Player ? Strings.Menu_Manager_ProductPlayerDescription : Strings.Menu_Manager_ProductStudioDescription,
                        VersionGuid = String.Empty,
                        DirectoryPath = Paths.Versions,
                        IsInstalled = false,
                        IsCurrent = false,
                        IsSharedFolder = false,
                        Status = ManagerInstallStatus.NotInstalled,
                        SizeText = String.Empty,
                        ImagePath = product == ManagerProduct.Player
                            ? "pack://application:,,,/Resources/RobloxPlayer.png"
                            : "pack://application:,,,/Resources/RobloxStudio.png",
                        ProcessName = product == ManagerProduct.Player ? "RobloxPlayerBeta" : "RobloxStudioBeta",
                        FileVersionText = String.Empty
                    });
                }
            }

            AddProductEntries(ManagerProduct.Player, playerGuid, true);
            AddProductEntries(ManagerProduct.Studio, studioGuid, false);

            entries.Add(new ManagerInstallEntryViewModel
            {
                Product = ManagerProduct.Vng,
                ProductName = Strings.Menu_Manager_ProductVng,
                Description = Strings.Menu_Manager_ProductVngDescription,
                VersionGuid = String.Empty,
                DirectoryPath = Path.Combine(Paths.Versions, "VNG"),
                IsInstalled = false,
                IsCurrent = false,
                IsSharedFolder = false,
                Status = ManagerInstallStatus.Unsupported,
                SizeText = String.Empty,
                ImagePath = null,
                ProcessName = String.Empty,
                FileVersionText = String.Empty
            });

            return entries
                .OrderBy(x => x.Product)
                .ThenByDescending(x => x.IsCurrent)
                .ThenBy(x => Path.GetFileName(x.DirectoryPath), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void ApplyFilter()
        {
            var kind = FilterOptions.Count > 0 && SelectedFilterIndex >= 0 && SelectedFilterIndex < FilterOptions.Count
                ? FilterOptions[SelectedFilterIndex].Kind
                : ManagerFilterKind.Everything;

            string search = SearchText?.Trim() ?? String.Empty;
            var previous = SelectedInstall;

            FilteredInstalls.Clear();

            foreach (var entry in _allInstalls)
            {
                bool matchesKind = kind switch
                {
                    ManagerFilterKind.Everything => true,
                    ManagerFilterKind.Player => entry.Product == ManagerProduct.Player,
                    ManagerFilterKind.Studio => entry.Product == ManagerProduct.Studio,
                    ManagerFilterKind.Vng => entry.Product == ManagerProduct.Vng,
                    ManagerFilterKind.Installed => entry.IsInstalled,
                    ManagerFilterKind.NotInstalled => !entry.IsInstalled,
                    _ => true
                };

                if (!matchesKind)
                    continue;

                if (!String.IsNullOrEmpty(search))
                {
                    string haystack = $"{entry.ProductName} {entry.VersionGuid} {entry.DirectoryPath}";

                    if (!haystack.Contains(search, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                FilteredInstalls.Add(entry);
            }

            OnPropertyChanged(nameof(NoResultsVisibility));

            if (previous is not null && FilteredInstalls.Contains(previous))
                SelectedInstall = previous;
            else if (FilteredInstalls.Count > 0)
                SelectedInstall = FilteredInstalls[0];
            else
                SelectedInstall = null;
        }

        private async Task ComputeSizesAsync()
        {
            foreach (var entry in _allInstalls.Where(x => x.IsInstalled).ToList())
            {
                string path = entry.DirectoryPath;

                long size = await Task.Run(() => ComputeDirectorySize(path));

                entry.SizeBytes = size;
                entry.SizeText = FormatSize(size);
                entry.OnPropertyChanged(nameof(ManagerInstallEntryViewModel.SizeBytes));
            }
        }

        private static long ComputeDirectorySize(string path)
        {
            long total = 0;
            var pending = new Stack<string>();
            pending.Push(path);

            while (pending.Count > 0)
            {
                string current = pending.Pop();

                try
                {
                    foreach (string file in Directory.EnumerateFiles(current))
                    {
                        try
                        {
                            total += new FileInfo(file).Length;
                        }
                        catch (IOException)
                        {
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }

                try
                {
                    foreach (string sub in Directory.EnumerateDirectories(current))
                        pending.Push(sub);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            return total;
        }

        public static string FormatSize(long bytes)
        {
            const long kilobyte = 1024;
            const long megabyte = kilobyte * 1024;
            const long gigabyte = megabyte * 1024;

            if (bytes < kilobyte)
                return String.Format(CultureInfo.InvariantCulture, "{0} B", bytes);

            if (bytes < megabyte)
                return String.Format(CultureInfo.InvariantCulture, "{0} KB", bytes / kilobyte);

            if (bytes < gigabyte)
                return String.Format(CultureInfo.InvariantCulture, "{0} MB", bytes / megabyte);

            return String.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", (double)bytes / gigabyte);
        }

        private async Task CheckUpdatesAsync()
        {
            foreach (var entry in _allInstalls.Where(x => x.IsInstalled && x.IsCurrent && x.Product != ManagerProduct.Vng).ToList())
            {
                entry.Status = ManagerInstallStatus.Checking;

                try
                {
                    string latest = await FetchLatestGuidAsync(entry.Product);

                    entry.LatestGuid = latest;
                    entry.Status = String.Equals(latest, entry.VersionGuid, StringComparison.OrdinalIgnoreCase)
                        ? ManagerInstallStatus.UpToDate
                        : ManagerInstallStatus.UpdateAvailable;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to check for updates for {entry.ProductName}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    entry.Status = ManagerInstallStatus.Current;
                }

                if (SelectedInstall == entry)
                {
                    OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                    OnPropertyChanged(nameof(CanDeleteSelected));
                }
            }
        }

        private static async Task<string> FetchLatestGuidAsync(ManagerProduct product)
        {
            string binaryType = product == ManagerProduct.Player ? "WindowsPlayer" : "WindowsStudio64";
            string registryName = product == ManagerProduct.Player ? "RobloxPlayer" : "RobloxStudio";
            string channel = "production";

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\ROBLOX Corporation\Environments\" + registryName + @"\Channel");

                if (key?.GetValue("www.roblox.com") is string value && !String.IsNullOrEmpty(value))
                    channel = value;
            }
            catch
            {
                // fall back to the production channel
            }

            string path = $"/v2/client-version/{binaryType}";

            if (!String.Equals(channel, "production", StringComparison.OrdinalIgnoreCase))
                path += $"/channel/{channel}";

            try
            {
                var info = await Http.GetJson<ClientVersion>("https://clientsettingscdn.roblox.com" + path);
                return info.VersionGuid;
            }
            catch
            {
                var info = await Http.GetJson<ClientVersion>("https://clientsettings.roblox.com" + path);
                return info.VersionGuid;
            }
        }

        private static bool IsProductRunning(ManagerInstallEntryViewModel entry)
        {
            if (String.IsNullOrEmpty(entry.ProcessName))
                return false;

            try
            {
                return Process.GetProcessesByName(entry.ProcessName).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static void ShowActionFailed(Exception ex)
        {
            Frontend.ShowMessageBox(String.Format(Strings.Menu_Manager_ActionFailed, ex.Message), MessageBoxImage.Error);
        }

        private void OpenInstallFolder()
        {
            try
            {
                Directory.CreateDirectory(Paths.Versions);
                Process.Start("explorer.exe", Paths.Versions);
            }
            catch (Exception ex)
            {
                ShowActionFailed(ex);
            }
        }

        private void OpenFolder()
        {
            if (SelectedInstall is null)
                return;

            try
            {
                string path = SelectedInstall.DirectoryPath;

                if (String.Equals(path, Paths.Versions, StringComparison.OrdinalIgnoreCase))
                    Directory.CreateDirectory(path);

                if (!Directory.Exists(path))
                    throw new DirectoryNotFoundException(path);

                Process.Start("explorer.exe", path);
            }
            catch (Exception ex)
            {
                ShowActionFailed(ex);
            }
        }

        private void CopyPath()
        {
            if (SelectedInstall is null)
                return;

            try
            {
                Clipboard.SetText(SelectedInstall.DirectoryPath);
                ActionStatusText = Strings.Menu_Manager_PathCopied;
            }
            catch (Exception ex)
            {
                ShowActionFailed(ex);
            }
        }

        private void SelectAndDeploy(ManagerInstallEntryViewModel? entry)
        {
            if (entry is null)
                return;

            SelectedInstall = entry;
            RunPrimaryAction();
        }

        private void RunPrimaryAction()
        {
            var entry = SelectedInstall;

            if (entry is null || entry.Product == ManagerProduct.Vng)
                return;

            try
            {
                if (IsProductRunning(entry))
                {
                    Frontend.ShowMessageBox(String.Format(Strings.Menu_Manager_RunningWarning, entry.ProductName), MessageBoxImage.Warning);
                    return;
                }

                bool isPlayer = entry.Product == ManagerProduct.Player;
                string flag = isPlayer ? "-player" : "-studio";
                string args;

                if (!entry.IsInstalled)
                {
                    args = $"{flag} -nolaunch";
                }
                else if (entry.Status == ManagerInstallStatus.UpdateAvailable)
                {
                    args = $"{flag} -force -nolaunch";
                }
                else
                {
                    if (!Regex.IsMatch(entry.VersionGuid ?? String.Empty, @"^version-[0-9a-zA-Z-]+$"))
                        throw new InvalidOperationException(entry.VersionGuid);

                    args = $"{flag} -version {entry.VersionGuid} -force -nolaunch";
                }

                Process.Start(Paths.Process, args);
                ActionStatusText = Strings.Menu_Manager_DeploymentStarted;
            }
            catch (Exception ex)
            {
                ShowActionFailed(ex);
            }
        }

        private async Task DeleteAsync()
        {
            var entry = SelectedInstall;

            if (entry is null || !entry.IsInstalled || entry.IsBusy)
                return;

            if (IsProductRunning(entry))
            {
                Frontend.ShowMessageBox(String.Format(Strings.Menu_Manager_RunningWarning, entry.ProductName), MessageBoxImage.Warning);
                return;
            }

            string message = String.Format(Strings.Menu_Manager_DeleteConfirm, entry.ProductName, entry.SizeText);

            if (entry.IsSharedFolder)
                message += "\n\n" + Strings.Menu_Manager_DeleteSharedWarning;

            if (Frontend.ShowMessageBox(message, MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            entry.IsBusy = true;
            OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
            OnPropertyChanged(nameof(CanDeleteSelected));

            string path = entry.DirectoryPath;
            string folderName = Path.GetFileName(path);
            Exception? lastError = null;
            bool deleted = false;

            for (int attempt = 0; attempt < 3 && !deleted; attempt++)
            {
                try
                {
                    try
                    {
                        Filesystem.AssertReadOnlyDirectory(path);
                    }
                    catch
                    {
                        // clearing read-only attributes is best effort
                    }

                    Directory.Delete(path, true);
                    deleted = true;
                }
                catch (Exception ex)
                {
                    lastError = ex;

                    if (attempt < 2)
                        await Task.Delay(500);
                }
            }

            entry.IsBusy = false;

            if (!deleted)
            {
                Frontend.ShowMessageBox(String.Format(Strings.Menu_Manager_DeleteFailed, entry.ProductName, lastError?.Message ?? String.Empty), MessageBoxImage.Error);
                OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                OnPropertyChanged(nameof(CanDeleteSelected));
                return;
            }

            ClearStateForGuid(() => App.PlayerState, folderName);
            ClearStateForGuid(() => App.StudioState, folderName);

            Load();
        }

        private static void ClearStateForGuid(Func<LazyJsonManager<DistributionState>> getState, string folderName)
        {
            try
            {
                var state = getState();

                if (String.Equals(state.Prop.VersionGuid, folderName, StringComparison.OrdinalIgnoreCase))
                {
                    state.Prop.VersionGuid = String.Empty;
                    state.Prop.PackageHashes.Clear();
                    state.Prop.Size = 0;
                    state.Save();
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to clear the distribution state after a delete");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
