using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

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
        UpdateAvailable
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

        /// <summary>
        /// Poster artwork for this entry: the genuine icon extracted from the
        /// installed client exe when available, otherwise the bundled official
        /// logo. Set once when the entry is built.
        /// </summary>
        public ImageSource? PosterIcon { get; set; }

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

        public bool IsPlayerArt => Product == ManagerProduct.Player;

        public bool IsStudioArt => Product == ManagerProduct.Studio;

        public bool IsVngArt => Product == ManagerProduct.Vng;

        public string PrimaryActionText
        {
            get
            {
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

        public bool CanUsePrimaryAction => !IsBusy;

        public bool CanDelete => IsInstalled && !IsBusy;
    }

    public class ClassicClientEntryViewModel : NotifyPropertyChangedViewModel
    {
        private bool _isInstalled;
        private bool _isBusy;
        private ImageSource? _posterIcon;

        public string Code { get; set; } = String.Empty;

        public string Name { get; set; } = String.Empty;

        public string Description { get; set; } = String.Empty;

        public long SizeBytes { get; set; }

        public string SizeText => ManagerViewModel.FormatSize(SizeBytes);

        public bool IsInstalled
        {
            get => _isInstalled;
            set
            {
                _isInstalled = value;
                OnPropertyChanged(nameof(IsInstalled));
                OnPropertyChanged(nameof(StatusText));
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                _isBusy = value;
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanAct));
            }
        }

        public bool CanAct => !IsBusy;

        /// <summary>
        /// Poster artwork for this client: the genuine era icon of the
        /// client's own player executable (from the install-time cache or a
        /// live extraction), otherwise the bundled genuine classic emblem.
        /// </summary>
        public ImageSource? PosterIcon
        {
            get => _posterIcon;
            set
            {
                _posterIcon = value;
                OnPropertyChanged(nameof(PosterIcon));
            }
        }

        public string StatusText => IsInstalled
            ? Strings.Menu_Manager_Classic_StatusInstalled
            : Strings.Menu_Manager_Classic_StatusNotInstalled;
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
        private ClassicClientEntryViewModel? _selectedClassic;
        private string? _selectedClassicMap;
        private string _actionStatusText = String.Empty;
        private string _classicStatusText = String.Empty;
        private bool _isLoading;
        private bool _classicCatalogLoaded;
        private bool _isLoadingClassic;
        private bool _classicLoadFailed;
        private bool _switchingSelection;

        public ObservableCollection<ManagerInstallEntryViewModel> FilteredInstalls { get; } = new();

        public ObservableCollection<ClassicClientEntryViewModel> ClassicClients { get; } = new();

        public ObservableCollection<string> ClassicMaps { get; } = new();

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

                if (value is not null && !_switchingSelection)
                {
                    _switchingSelection = true;
                    SelectedClassic = null;
                    _switchingSelection = false;
                }

                OnPropertyChanged(nameof(SelectedInstall));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(HasProductSelection));
                OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                OnPropertyChanged(nameof(CanDeleteSelected));
                OnPropertyChanged(nameof(DetailVisibility));
                OnPropertyChanged(nameof(EmptyDetailVisibility));
                OnPropertyChanged(nameof(ProductDetailVisibility));
                OnPropertyChanged(nameof(IsSelectedVng));
                OnPropertyChanged(nameof(VngExtrasVisibility));
            }
        }

        public ClassicClientEntryViewModel? SelectedClassic
        {
            get => _selectedClassic;
            set
            {
                _selectedClassic = value;

                if (value is not null && !_switchingSelection)
                {
                    _switchingSelection = true;
                    SelectedInstall = null;
                    _switchingSelection = false;
                }

                OnPropertyChanged(nameof(SelectedClassic));
                OnPropertyChanged(nameof(HasClassicSelection));
                OnPropertyChanged(nameof(DetailVisibility));
                OnPropertyChanged(nameof(EmptyDetailVisibility));
                OnPropertyChanged(nameof(ClassicDetailVisibility));

                RefreshClassicMaps();
            }
        }

        public string? SelectedClassicMap
        {
            get => _selectedClassicMap;
            set
            {
                _selectedClassicMap = value;
                OnPropertyChanged(nameof(SelectedClassicMap));
            }
        }

        public bool HasSelection => SelectedInstall is not null;

        public bool HasProductSelection => SelectedInstall is not null;

        public bool HasClassicSelection => SelectedClassic is not null;

        public bool CanUseSelectedPrimaryAction => SelectedInstall is not null && SelectedInstall.CanUsePrimaryAction;

        public bool CanDeleteSelected => SelectedInstall is not null && SelectedInstall.CanDelete;

        public Visibility DetailVisibility => SelectedInstall is not null || SelectedClassic is not null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility EmptyDetailVisibility => SelectedInstall is null && SelectedClassic is null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ProductDetailVisibility => SelectedInstall is not null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ClassicDetailVisibility => SelectedClassic is not null ? Visibility.Visible : Visibility.Collapsed;

        public bool IsSelectedVng => SelectedInstall?.Product == ManagerProduct.Vng;

        public Visibility VngExtrasVisibility => IsSelectedVng ? Visibility.Visible : Visibility.Collapsed;

        public bool UseVngForPlayerLaunches
        {
            get => App.Settings.Prop.UseVng;
            set
            {
                App.Settings.Prop.UseVng = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(UseVngForPlayerLaunches));
            }
        }

        public bool ClassicCatalogLoaded
        {
            get => _classicCatalogLoaded;
            private set
            {
                _classicCatalogLoaded = value;
                OnPropertyChanged(nameof(ClassicCatalogLoaded));
            }
        }

        public string ClassicStatusText
        {
            get => _classicStatusText;
            set
            {
                _classicStatusText = value;
                OnPropertyChanged(nameof(ClassicStatusText));
                OnPropertyChanged(nameof(ClassicStatusVisibility));
            }
        }

        public Visibility ClassicStatusVisibility => String.IsNullOrEmpty(ClassicStatusText) ? Visibility.Collapsed : Visibility.Visible;

        public bool IsLoadingClassic
        {
            get => _isLoadingClassic;
            private set
            {
                _isLoadingClassic = value;
                OnPropertyChanged(nameof(IsLoadingClassic));
            }
        }

        public bool ClassicLoadFailed
        {
            get => _classicLoadFailed;
            private set
            {
                _classicLoadFailed = value;
                OnPropertyChanged(nameof(ClassicLoadFailed));
                OnPropertyChanged(nameof(ClassicRetryVisibility));
            }
        }

        public Visibility ClassicRetryVisibility => ClassicLoadFailed ? Visibility.Visible : Visibility.Collapsed;

        public bool HasClassicMaps => ClassicMaps.Count > 0;

        public Visibility ClassicMapEmptyVisibility => ClassicMaps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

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

        public ICommand InstallClassicCommand => new AsyncRelayCommand<ClassicClientEntryViewModel>(InstallClassicAsync);

        public ICommand ClassicCardActionCommand => new AsyncRelayCommand<ClassicClientEntryViewModel>(SelectAndActClassicAsync);

        public ICommand LaunchClassicCommand => new AsyncRelayCommand(LaunchClassicAsync);

        public ICommand DeleteClassicCommand => new AsyncRelayCommand(DeleteClassicAsync);

        public ICommand RetryClassicCommand => new AsyncRelayCommand(() => LoadClassicAsync(force: true));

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

            try
            {
                ClassicHostRedirect.CleanupStale();
                _ = LoadClassicAsync();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to start the classic client load");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static string DescribeClassicError(Exception ex)
        {
            if (ex is HttpRequestException httpEx)
            {
                if (httpEx.StatusCode is HttpStatusCode status)
                {
                    if (status == HttpStatusCode.Forbidden || status == HttpStatusCode.TooManyRequests)
                        return Strings.Menu_Manager_Classic_LoadFailedRateLimit;

                    return String.Format(Strings.Menu_Manager_Classic_LoadFailedDetail, $"HTTP {(int)status}");
                }

                return Strings.Menu_Manager_Classic_LoadFailedNetwork;
            }

            if (ex is TaskCanceledException or OperationCanceledException or TimeoutException)
                return Strings.Menu_Manager_Classic_LoadFailedNetwork;

            if (ex is InvalidDataException)
                return String.Format(Strings.Menu_Manager_Classic_LoadFailedDetail, ex.Message);

            return String.Format(Strings.Menu_Manager_Classic_LoadFailedDetail, ex.Message);
        }

        private async Task LoadClassicAsync(bool force = false)
        {
            if (IsLoadingClassic)
                return;

            if (ClassicCatalogLoaded && !force)
                return;

            IsLoadingClassic = true;
            ClassicLoadFailed = false;
            ClassicStatusText = Strings.Menu_Manager_Classic_Loading;

            try
            {
                // Phase 1: the list depends only on the catalog fetch. Any
                // failure here is reported with a specific message and a
                // retry affordance; nothing else runs.
                OrcManifest catalog;

                try
                {
                    catalog = await Seastrap.ClassicClients.FetchCatalogAsync();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to load the classic client catalog");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    ClassicClients.Clear();
                    ClassicStatusText = DescribeClassicError(ex);
                    ClassicLoadFailed = true;
                    return;
                }

                // Phase 2: build the entries from a single ledger snapshot,
                // so one bad entry cannot take the whole list down.
                HashSet<string> installedCodes;

                try
                {
                    var codes = catalog.Clients.Select(x => x.Code).ToList();
                    installedCodes = Seastrap.ClassicClients.GetInstalledClientCodes(codes);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to read the classic install states, treating every client as not installed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    installedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                ClassicClients.Clear();

                foreach (var client in catalog.Clients.OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase))
                {
                    bool isInstalled = false;

                    try
                    {
                        isInstalled = installedCodes.Contains(client.Code);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to determine the install state of client {client.Code}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        isInstalled = false;
                    }

                    ClassicClients.Add(new ClassicClientEntryViewModel
                    {
                        Code = client.Code,
                        Name = client.Name,
                        Description = client.Description,
                        SizeBytes = client.Size,
                        IsInstalled = isInstalled,
                        PosterIcon = GetClassicPosterIcon(client.Code, isInstalled)
                    });
                }

                ClassicCatalogLoaded = true;
                ClassicLoadFailed = false;
                ClassicStatusText = String.Empty;

                // Phase 3: maps/engine/ledger degradation must never blank
                // the client list, so a failure here is only logged.
                try
                {
                    RefreshClassicMaps();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to refresh the classic maps");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
            finally
            {
                IsLoadingClassic = false;
            }
        }

        private void RefreshClassicMaps()
        {
            try
            {
                ClassicMaps.Clear();

                string? code = SelectedClassic?.Code;

                if (code is null)
                {
                    // No selection yet (e.g. right after the catalog loads):
                    // fall back to the first installed client so the header
                    // map dropdown is not empty when maps exist on disk.
                    code = ClassicClients.FirstOrDefault(x => x.IsInstalled)?.Code;
                }

                if (code is not null)
                {
                    foreach (string map in Seastrap.ClassicClients.AvailableMaps(code))
                        ClassicMaps.Add(map);
                }

                SelectedClassicMap = ClassicMaps.Count > 0 ? ClassicMaps[0] : null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to refresh the classic maps");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                OnPropertyChanged(nameof(HasClassicMaps));
                OnPropertyChanged(nameof(ClassicMapEmptyVisibility));
            }
        }

        private void RefreshClassicEntry(ClassicClientEntryViewModel entry)
        {
            entry.IsInstalled = Seastrap.ClassicClients.IsClientInstalled(entry.Code);
            entry.PosterIcon = GetClassicPosterIcon(entry.Code, entry.IsInstalled);
            entry.OnPropertyChanged(nameof(ClassicClientEntryViewModel.SizeText));
        }

        private async Task SelectAndActClassicAsync(ClassicClientEntryViewModel? entry)
        {
            if (entry is null || entry.IsBusy)
                return;

            SelectedClassic = entry;

            if (entry.IsInstalled)
                await LaunchClassicAsync();
            else
                await InstallClassicAsync(entry);
        }

        private async Task InstallClassicAsync(ClassicClientEntryViewModel? entry)
        {
            if (entry is null || entry.IsBusy)
                return;

            entry.IsBusy = true;

            try
            {
                var progress = new Progress<string>(text => ActionStatusText = text);
                await Seastrap.ClassicClients.InstallClientAsync(entry.Code, progress);
                ActionStatusText = String.Empty;
                RefreshClassicEntry(entry);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to install the classic client {entry.Code}");
                App.Logger.WriteException(LOG_IDENT, ex);
                ShowActionFailed(ex);
            }
            finally
            {
                entry.IsBusy = false;
            }
        }

        private async Task LaunchClassicAsync()
        {
            var entry = SelectedClassic;

            if (entry is null || entry.IsBusy)
                return;

            entry.IsBusy = true;

            try
            {
                await LaunchClassicCoreAsync(entry, allowElevationRetry: true);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to launch the classic client {entry.Code}");
                App.Logger.WriteException(LOG_IDENT, ex);

                string message = String.Format(Strings.Menu_Manager_Classic_LaunchFailed, ex.Message);

                // ERROR_SXS_CANT_START (14001): the era client's Visual C++
                // runtime could not be loaded. Name the reason category
                // plainly instead of leaving only Windows' side-by-side
                // wording.
                if (ex is System.ComponentModel.Win32Exception { NativeErrorCode: 14001 })
                    message += $"\n\n{Strings.Menu_Manager_Classic_SideBySideFailed}";

                Frontend.ShowMessageBox(message, MessageBoxImage.Error);
            }
            finally
            {
                entry.IsBusy = false;
            }
        }

        private async Task LaunchClassicCoreAsync(ClassicClientEntryViewModel entry, bool allowElevationRetry)
        {
            try
            {
                await Seastrap.ClassicClients.LaunchAsync(entry.Code, SelectedClassicMap);
            }
            catch (ClassicAdminRequiredException) when (allowElevationRetry)
            {
                if (Frontend.ShowMessageBox(Strings.Menu_Manager_Classic_AdminPrompt, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                    return;

                var setup = Process.Start(new ProcessStartInfo(Paths.Process, "-classic-setup")
                {
                    Verb = "runas",
                    UseShellExecute = true
                });

                if (setup is not null)
                    await setup.WaitForExitAsync();

                await LaunchClassicCoreAsync(entry, allowElevationRetry: false);
            }
        }

        private async Task DeleteClassicAsync()
        {
            var entry = SelectedClassic;

            if (entry is null || !entry.IsInstalled || entry.IsBusy)
                return;

            string message = String.Format(Strings.Menu_Manager_Classic_DeleteConfirm, entry.Name, entry.SizeText);

            if (Frontend.ShowMessageBox(message, MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            entry.IsBusy = true;

            try
            {
                await Task.Run(() => Seastrap.ClassicClients.DeleteClient(entry.Code));
                RefreshClassicEntry(entry);
                RefreshClassicMaps();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to delete the classic client {entry.Code}");
                App.Logger.WriteException(LOG_IDENT, ex);
                ShowActionFailed(ex);
            }
            finally
            {
                entry.IsBusy = false;
            }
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

        private static List<(string Name, string Path, bool HasPlayer, bool HasStudio)> ScanVersionsRoot(string root)
        {
            var scanned = new List<(string Name, string Path, bool HasPlayer, bool HasStudio)>();

            try
            {
                if (Directory.Exists(root))
                {
                    foreach (string dir in Directory.GetDirectories(root))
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
                App.Logger.WriteLine(LOG_IDENT, $"Failed to scan the versions folder at {root}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return scanned;
        }

        private static BitmapSource? _playerFallbackIcon;
        private static BitmapSource? _studioFallbackIcon;
        private static BitmapSource? _vngFallbackIcon;
        private static readonly object _fallbackIconLock = new();

        /// <summary>
        /// The bundled official logo used when a product is not installed (or
        /// its icon cannot be extracted). These are genuine Roblox artworks
        /// shipped with the app, not redrawn imitations.
        /// </summary>
        private static BitmapSource GetFallbackIcon(ManagerProduct product)
        {
            lock (_fallbackIconLock)
            {
                return product switch
                {
                    ManagerProduct.Studio => _studioFallbackIcon ??= LoadBundledIcon("RobloxStudioIcon.png"),
                    ManagerProduct.Vng => _vngFallbackIcon ??= LoadBundledIcon("RobloxVngIcon.png"),
                    _ => _playerFallbackIcon ??= LoadBundledIcon("RobloxPlayerIcon.png")
                };
            }
        }

        private static BitmapSource LoadBundledIcon(string fileName)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri($"pack://application:,,,/Resources/Manager/{fileName}");
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }

        // the smallest genuinely stored icon resolution that still looks
        // sharp at poster size; below this the shell's 256px jumbo canvas
        // is just an upscale and the bundled official art wins
        private const int MinimumPosterIconResolution = 128;

        /// <summary>
        /// Poster artwork for an entry: prefer the genuine icon of the
        /// installed client exe itself, but only when the exe genuinely
        /// stores it at poster quality (at least 128px) and the shell
        /// hands back a canvas of that size. When the stored icon is
        /// below poster quality (or cannot be decoded at that size), the
        /// bundled official art is used instead of a blurry upscale.
        /// </summary>
        private static ImageSource GetPosterIcon(ManagerProduct product, string? exePath)
        {
            if (!String.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                int genuineResolution = IconExtractor.GetGenuineIconResolution(exePath);

                if (genuineResolution >= MinimumPosterIconResolution)
                {
                    // decode the stored icon directly first: the shell
                    // jumbo canvas can hold an upscale even when the exe
                    // stores a large icon
                    var extracted = IconExtractor.GetLargestStoredIcon(exePath)
                        ?? IconExtractor.GetJumboIcon(exePath);

                    if (extracted is not null && extracted.PixelWidth >= MinimumPosterIconResolution)
                        return extracted;
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"The {product} exe stores its icon at {genuineResolution}px, below poster quality; using the bundled official art");
                }
            }

            return GetFallbackIcon(product);
        }

        private static BitmapSource? _classicFallbackIcon;

        /// <summary>
        /// The bundled classic emblem, used before a client is installed.
        /// This is genuine Roblox artwork: the icon embedded in the era
        /// clients' own executables (extracted from the archive's 2012
        /// client), not a redrawn imitation.
        /// </summary>
        private static BitmapSource GetClassicFallbackIcon()
        {
            lock (_fallbackIconLock)
            {
                return _classicFallbackIcon ??= LoadBundledIcon("RobloxClassicIcon.png");
            }
        }

        private static BitmapSource? _classicLowResFallbackIcon;

        /// <summary>
        /// The high-resolution era R emblem used when a classic client's
        /// own exe icon is stored below poster quality (March 2007 stores
        /// only 48px, which stretches into a blur full-bleed). This is the
        /// genuine 2007 wordmark's R, isolated from a 3000px rendering of
        /// the official logo; it matches the 2007E exe icon's design
        /// exactly (white fill, thick red outline, red-outlined counter).
        /// </summary>
        private static BitmapSource GetClassicLowResFallbackIcon()
        {
            lock (_fallbackIconLock)
            {
                return _classicLowResFallbackIcon ??= LoadBundledIcon("RobloxClassicLowResIcon.png");
            }
        }

        private static BitmapSource? LoadFileIcon(string path)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(path);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to load the cached icon at {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Poster artwork for a classic client, most genuine first: the
        /// install-time icon cache (the client's own exe icon, extracted when
        /// it was installed), then a live extraction for clients installed
        /// before the cache existed (which also backfills the cache), then
        /// the bundled genuine classic emblem.
        ///
        /// The cache and the live extraction are only trusted when the exe
        /// genuinely stores its icon at poster quality (at least 128px):
        /// the shell's jumbo canvas is 256px either way, so a client like
        /// March 2007 (48px stored) would otherwise cache and show an
        /// upscale. Those clients get the bundled high-resolution era R
        /// emblem instead, ahead of any stale blurry cache.
        /// </summary>
        private static ImageSource GetClassicPosterIcon(string code, bool isInstalled)
        {
            string? exePath = isInstalled
                ? Seastrap.ClassicClients.GetClientPlayerExePath(code)
                : null;

            if (!String.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                int genuineResolution = IconExtractor.GetGenuineIconResolution(exePath);

                if (genuineResolution < MinimumPosterIconResolution)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Classic client {code} stores its icon at {genuineResolution}px, below poster quality; using the bundled era emblem");
                    return GetClassicLowResFallbackIcon();
                }
            }

            try
            {
                string cachePath = Seastrap.ClassicClients.ClientIconCachePath(code);

                if (File.Exists(cachePath))
                {
                    var cached = LoadFileIcon(cachePath);

                    if (cached is not null && cached.PixelWidth >= MinimumPosterIconResolution)
                        return cached;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to read the icon cache of client {code}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            if (!String.IsNullOrEmpty(exePath))
            {
                var extracted = IconExtractor.GetLargestStoredIcon(exePath)
                    ?? IconExtractor.GetJumboIcon(exePath);

                if (extracted is not null && extracted.PixelWidth >= MinimumPosterIconResolution)
                {
                    Seastrap.ClassicClients.SaveClientIconCache(code, extracted);
                    return extracted;
                }
            }

            return GetClassicFallbackIcon();
        }

        private static List<ManagerInstallEntryViewModel> BuildEntries()
        {
            string playerGuid = GetCurrentGuid(() => App.PlayerState.Prop.VersionGuid);
            string studioGuid = GetCurrentGuid(() => App.StudioState.Prop.VersionGuid);
            string vngGuid = GetCurrentGuid(() => App.VngState.Prop.VersionGuid);

            var scanned = ScanVersionsRoot(Paths.Versions);
            var scannedVng = ScanVersionsRoot(Paths.VersionsVng);

            var entries = new List<ManagerInstallEntryViewModel>();

            void AddProductEntries(ManagerProduct product, string currentGuid, bool usePlayerExe,
                List<(string Name, string Path, bool HasPlayer, bool HasStudio)> source, string rootPath)
            {
                string productName = product switch
                {
                    ManagerProduct.Player => Strings.Menu_Manager_ProductPlayer,
                    ManagerProduct.Studio => Strings.Menu_Manager_ProductStudio,
                    _ => Strings.Menu_Manager_ProductVng
                };

                string description = product switch
                {
                    ManagerProduct.Player => Strings.Menu_Manager_ProductPlayerDescription,
                    ManagerProduct.Studio => Strings.Menu_Manager_ProductStudioDescription,
                    _ => Strings.Menu_Manager_ProductVngDescription
                };

                string imagePath = product == ManagerProduct.Studio
                    ? "pack://application:,,,/Resources/RobloxStudio.png"
                    : "pack://application:,,,/Resources/RobloxPlayer.png";

                string processName = product == ManagerProduct.Studio ? "RobloxStudioBeta" : "RobloxPlayerBeta";

                bool any = false;

                foreach (var dir in source)
                {
                    bool hasExe = usePlayerExe ? dir.HasPlayer : dir.HasStudio;

                    if (!hasExe)
                        continue;

                    any = true;
                    bool isCurrent = !String.IsNullOrEmpty(currentGuid) && String.Equals(dir.Name, currentGuid, StringComparison.OrdinalIgnoreCase);
                    bool shared = product != ManagerProduct.Vng && dir.HasPlayer && dir.HasStudio;
                    string exePath = Path.Combine(dir.Path, usePlayerExe ? "RobloxPlayerBeta.exe" : "RobloxStudioBeta.exe");

                    entries.Add(new ManagerInstallEntryViewModel
                    {
                        Product = product,
                        ProductName = productName,
                        Description = description,
                        VersionGuid = dir.Name,
                        DirectoryPath = dir.Path,
                        IsInstalled = true,
                        IsCurrent = isCurrent,
                        IsSharedFolder = shared,
                        Status = isCurrent ? ManagerInstallStatus.Current : ManagerInstallStatus.Installed,
                        SizeText = Strings.Menu_Manager_CalculatingSize,
                        ImagePath = imagePath,
                        PosterIcon = GetPosterIcon(product, exePath),
                        ProcessName = processName,
                        FileVersionText = GetFileVersionText(exePath)
                    });
                }

                if (!any)
                {
                    entries.Add(new ManagerInstallEntryViewModel
                    {
                        Product = product,
                        ProductName = productName,
                        Description = description,
                        VersionGuid = String.Empty,
                        DirectoryPath = rootPath,
                        IsInstalled = false,
                        IsCurrent = false,
                        IsSharedFolder = false,
                        Status = ManagerInstallStatus.NotInstalled,
                        SizeText = String.Empty,
                        ImagePath = imagePath,
                        PosterIcon = GetFallbackIcon(product),
                        ProcessName = processName,
                        FileVersionText = String.Empty
                    });
                }
            }

            AddProductEntries(ManagerProduct.Player, playerGuid, true, scanned, Paths.Versions);
            AddProductEntries(ManagerProduct.Studio, studioGuid, false, scanned, Paths.Versions);
            AddProductEntries(ManagerProduct.Vng, vngGuid, true, scannedVng, Paths.VersionsVng);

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
            foreach (var entry in _allInstalls.Where(x => x.IsInstalled && x.IsCurrent).ToList())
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
            string binaryType = product == ManagerProduct.Studio ? "WindowsStudio64" : "WindowsPlayer";
            string registryName = product == ManagerProduct.Player ? "RobloxPlayer" : "RobloxStudio";
            string channel = "production";

            // VNG always tracks the production channel of the regular player
            // endpoint, and its channel is never read from the registry
            if (product != ManagerProduct.Vng)
            {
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

                if (String.Equals(path, Paths.Versions, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(path, Paths.VersionsVng, StringComparison.OrdinalIgnoreCase))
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

            if (entry is null)
                return;

            try
            {
                if (IsProductRunning(entry))
                {
                    Frontend.ShowMessageBox(String.Format(Strings.Menu_Manager_RunningWarning, entry.ProductName), MessageBoxImage.Warning);
                    return;
                }

                bool isPlayer = entry.Product != ManagerProduct.Studio;
                string flag = isPlayer ? "-player" : "-studio";
                string prefix = entry.Product == ManagerProduct.Vng ? "-vng " : String.Empty;
                string args;

                if (!entry.IsInstalled)
                {
                    args = $"{prefix}{flag} -nolaunch";
                }
                else if (entry.Status == ManagerInstallStatus.UpdateAvailable)
                {
                    args = $"{prefix}{flag} -force -nolaunch";
                }
                else
                {
                    if (!Regex.IsMatch(entry.VersionGuid ?? String.Empty, @"^version-[0-9a-zA-Z-]+$"))
                        throw new InvalidOperationException(entry.VersionGuid);

                    args = $"{prefix}{flag} -version {entry.VersionGuid} -force -nolaunch";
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
            ClearStateForGuid(() => App.VngState, folderName);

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
