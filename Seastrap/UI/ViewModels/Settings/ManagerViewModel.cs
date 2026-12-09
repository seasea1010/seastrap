using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using CommunityToolkit.Mvvm.Input;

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
        Broken
    }

    public class ManagerInstallEntryViewModel : NotifyPropertyChangedViewModel
    {
        private readonly Action _gateChangedHandler;

        public ManagerInstallEntryViewModel()
        {
            _gateChangedHandler = () =>
            {
                OnPropertyChanged(nameof(CanUsePrimaryAction));
                OnPropertyChanged(nameof(CanDelete));
            };
            ManagerOperationGate.Subscribe(_gateChangedHandler);
        }

        private ManagerInstallStatus _status;
        private string _sizeText = String.Empty;
        private bool _isBusy;

        public ManagerProduct Product { get; set; }

        public string ProductName { get; set; } = String.Empty;

        public string Description { get; set; } = String.Empty;

        public string VersionGuid { get; set; } = String.Empty;

        public string DirectoryPath { get; set; } = String.Empty;

        public bool IsInstalled { get; set; }

        private bool _isIncomplete;

        /// <summary>
        /// The install on disk is incomplete (missing files, or the
        /// recorded current version is not on disk at all). Kept separate
        /// from Status so the broken banner and the "Reinstall / Repair"
        /// primary label cannot drift apart when Status moves through
        /// Checking/UpToDate/UpdateAvailable: an incomplete install must
        /// always offer repair, for every product.
        /// </summary>
        public bool IsIncomplete
        {
            get => _isIncomplete;
            set
            {
                _isIncomplete = value;
                OnPropertyChanged(nameof(IsIncomplete));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(PrimaryActionText));
            }
        }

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

        public string StatusText => IsIncomplete
            ? Strings.Menu_Manager_StatusBroken
            : Status switch
            {
                ManagerInstallStatus.NotInstalled => Strings.Menu_Manager_StatusNotInstalled,
                ManagerInstallStatus.Installed => Strings.Menu_Manager_StatusInstalled,
                ManagerInstallStatus.Current => Strings.Menu_Manager_StatusCurrent,
                ManagerInstallStatus.Checking => Strings.Menu_Manager_StatusChecking,
                ManagerInstallStatus.UpToDate => Strings.Menu_Manager_StatusUpToDate,
                ManagerInstallStatus.UpdateAvailable => Strings.Menu_Manager_StatusUpdateAvailable,
                ManagerInstallStatus.Broken => Strings.Menu_Manager_StatusBroken,
                _ => String.Empty
            };

        public string SizeText
        {
            get => _sizeText;
            set
            {
                _sizeText = value ?? String.Empty;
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

                // Same label the classic repair button uses: an
                // incomplete install (any product) offers repair, a
                // complete one keeps plain "Reinstall" below.
                if (IsIncomplete || Status == ManagerInstallStatus.Broken)
                    return Strings.Menu_Manager_Repair;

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

        public bool CanUsePrimaryAction => !IsBusy && !ManagerOperationGate.IsHeld;

        public bool CanDelete => IsInstalled && !IsBusy && !ManagerOperationGate.IsHeld;
    }

    public class ClassicClientEntryViewModel : NotifyPropertyChangedViewModel
    {
        private readonly Action _gateChangedHandler;

        public ClassicClientEntryViewModel()
        {
            _gateChangedHandler = () => OnPropertyChanged(nameof(CanAct));
            ManagerOperationGate.Subscribe(_gateChangedHandler);
        }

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

        public bool CanAct => !IsBusy && !ManagerOperationGate.IsHeld;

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

    /// <summary>
    /// One old (non-current) version folder in the disk-usage section,
    /// with the reason it is safe to delete or must be kept.
    /// </summary>
    public class DiskOldVersionEntryViewModel : NotifyPropertyChangedViewModel
    {
        public string Name { get; set; } = String.Empty;

        public string RootName { get; set; } = String.Empty;

        public string DetailText { get; set; } = String.Empty;

        public string ReasonText { get; set; } = String.Empty;

        public string SizeText { get; set; } = String.Empty;

        public bool IsSafeToDelete { get; set; }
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
        private bool _classicReloadQueued;
        private bool _classicLoadFailed;
        private bool _classicRedirectWarning;
        private string _classicNewClientsText = String.Empty;
        private string _githubAccountLogin = String.Empty;
        private ImageSource? _githubAvatar;
        private int _githubAccountRefreshSeq;
        private bool _switchingSelection;
        private readonly HashSet<string> _classicBusyCodes = new(StringComparer.OrdinalIgnoreCase);
        private VersionDiskScan? _diskScan;
        private int _diskScanSeq;
        private bool _isScanningDisk;
        private bool _isCleaningDisk;
        private bool _isCheckingUpdates;
        private int _updateCheckSeq;
        private string _diskStatusText = String.Empty;

        public ObservableCollection<ManagerInstallEntryViewModel> FilteredInstalls { get; } = new();

        public ObservableCollection<DiskOldVersionEntryViewModel> OldVersionFolders { get; } = new();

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
                _searchText = value ?? String.Empty;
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
                if (!ReferenceEquals(_selectedInstall, value))
                {
                    if (_selectedInstall is not null)
                        _selectedInstall.PropertyChanged -= OnSelectedInstallPropertyChanged;

                    _selectedInstall = value;

                    if (_selectedInstall is not null)
                        _selectedInstall.PropertyChanged += OnSelectedInstallPropertyChanged;
                }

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
                if (!ReferenceEquals(_selectedClassic, value))
                {
                    if (_selectedClassic is not null)
                        _selectedClassic.PropertyChanged -= OnSelectedClassicPropertyChanged;

                    _selectedClassic = value;

                    if (_selectedClassic is not null)
                        _selectedClassic.PropertyChanged += OnSelectedClassicPropertyChanged;
                }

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

        // the detail pane buttons bind to these view-model
        // properties, so entry state changes (busy, status) must
        // re-raise them or the buttons keep their old enabled state
        private void OnSelectedInstallPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
            OnPropertyChanged(nameof(CanDeleteSelected));
            OnPropertyChanged(nameof(CanCleanupOldVersions));
        }

        private void OnSelectedClassicPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(HasClassicSelection));
            OnPropertyChanged(nameof(ClassicDetailVisibility));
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
                _classicStatusText = value ?? String.Empty;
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

        /// <summary>
        /// A stale classic host redirect could not be cleared without
        /// administrator rights, so roblox.com still points at this PC.
        /// Surfaced with a button instead of only being logged.
        /// </summary>
        public bool ClassicRedirectWarning
        {
            get => _classicRedirectWarning;
            private set
            {
                _classicRedirectWarning = value;
                OnPropertyChanged(nameof(ClassicRedirectWarning));
                OnPropertyChanged(nameof(ClassicRedirectWarningVisibility));
            }
        }

        public Visibility ClassicRedirectWarningVisibility => ClassicRedirectWarning ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Subtle in-section badge naming classic clients that newly
        /// appeared in the catalog. Empty (collapsed) when there is
        /// nothing new to announce; never a dialog.
        /// </summary>
        public string ClassicNewClientsText
        {
            get => _classicNewClientsText;
            private set
            {
                _classicNewClientsText = value ?? String.Empty;
                OnPropertyChanged(nameof(ClassicNewClientsText));
                OnPropertyChanged(nameof(ClassicNewClientsVisibility));
            }
        }

        public Visibility ClassicNewClientsVisibility => String.IsNullOrEmpty(ClassicNewClientsText) ? Visibility.Collapsed : Visibility.Visible;

        public ICommand DismissClassicNewClientsCommand => new RelayCommand(() =>
        {
            ClassicNewClientNotice.Dismiss();
            ClassicNewClientsText = String.Empty;
        });

        public ICommand ClearClassicRedirectCommand => new AsyncRelayCommand(ClearClassicRedirectAsync);

        private async Task ClearClassicRedirectAsync()
        {
            try
            {
                ClassicSetupMode.DeleteStaleResult();

                using var setup = Process.Start(new ProcessStartInfo(Paths.Process, "-classic-setup -classic-clear")
                {
                    Verb = "runas",
                    UseShellExecute = true
                });

                if (setup is null)
                    throw new InvalidOperationException("The classic setup process did not start.");

                await setup.WaitForExitAsync();

                var failures = ClassicSetupMode.ReadFailures();

                if (failures.Count > 0)
                    throw new InvalidOperationException(String.Join("\n", failures));

                ClassicRedirectWarning = ClassicHostRedirect.HasAnyMarker();
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // user declined the elevation prompt; keep the warning
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to clear the classic host redirect");
                App.Logger.WriteException(LOG_IDENT, ex);
                ShowActionFailed(ex);
            }
        }

        public bool HasGithubApiToken => GithubApi.HasToken;

        public string GithubApiTokenStatusText => HasGithubApiToken
            ? Strings.Menu_Manager_GithubApiKey_Configured
            : Strings.Menu_Manager_GithubApiKey_NotConfigured;

        public Visibility ClearGithubApiTokenVisibility => HasGithubApiToken ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Login name of the GitHub account the stored API key belongs
        /// to. Empty (display hidden) when there is no key, the key was
        /// rejected, or the account has not been fetched yet.
        /// </summary>
        public string GithubAccountLogin
        {
            get => _githubAccountLogin;
            private set
            {
                _githubAccountLogin = value ?? String.Empty;
                OnPropertyChanged(nameof(GithubAccountLogin));
                OnPropertyChanged(nameof(GithubAccountText));
                OnPropertyChanged(nameof(GithubAccountVisibility));
            }
        }

        public string GithubAccountText => String.IsNullOrEmpty(GithubAccountLogin)
            ? String.Empty
            : String.Format(Strings.Menu_Manager_GithubApiKey_SignedInAs, GithubAccountLogin);

        public ImageSource? GithubAvatar
        {
            get => _githubAvatar;
            private set
            {
                _githubAvatar = value;
                OnPropertyChanged(nameof(GithubAvatar));
            }
        }

        public Visibility GithubAccountVisibility => String.IsNullOrEmpty(GithubAccountLogin) ? Visibility.Collapsed : Visibility.Visible;

        // Manual refresh stays available whenever a key is stored, even
        // while the account display itself is hidden (e.g. after a
        // rejected key was replaced outside this page).
        public Visibility GithubAccountRefreshVisibility => HasGithubApiToken ? Visibility.Visible : Visibility.Collapsed;

        public ICommand RefreshGithubAccountCommand => new AsyncRelayCommand(() => RefreshGithubAccountAsync());

        private void ApplyGithubAccount(GithubAccountDisplay.AccountInfo? info)
        {
            GithubAccountLogin = info?.Login ?? String.Empty;
            GithubAvatar = info?.AvatarBytes is byte[] bytes ? DecodeAvatar(bytes) : null;
        }

        private static ImageSource? DecodeAvatar(byte[] bytes)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = new MemoryStream(bytes);
                image.DecodePixelWidth = 96;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The GitHub avatar could not be decoded; showing the login only");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Shows the cached account instantly, then fetches only when
        /// there is no cache for the current key. Refreshes after that
        /// happen when the key changes or via the manual refresh button,
        /// not on every page open.
        /// </summary>
        private void LoadGithubAccount()
        {
            var cached = GithubAccountDisplay.LoadCached();
            ApplyGithubAccount(cached);
            OnPropertyChanged(nameof(GithubAccountRefreshVisibility));

            if (cached is null && GithubApi.HasToken)
                _ = RefreshGithubAccountAsync();
        }

        private async Task RefreshGithubAccountAsync()
        {
            int seq = ++_githubAccountRefreshSeq;
            var result = await GithubAccountDisplay.RefreshAsync();

            // A newer refresh (or a key save/clear) superseded this one.
            if (seq != _githubAccountRefreshSeq)
                return;

            if (result.Info is not null)
                ApplyGithubAccount(result.Info);
            else if (result.KeyRejected)
                ApplyGithubAccount(null);
            // Transient failure: keep whatever is already shown.
        }

        public void SaveGithubApiToken(string token)
        {
            GithubApi.SaveToken(token);
            OnPropertyChanged(nameof(HasGithubApiToken));
            OnPropertyChanged(nameof(GithubApiTokenStatusText));
            OnPropertyChanged(nameof(ClearGithubApiTokenVisibility));
            OnPropertyChanged(nameof(GithubAccountRefreshVisibility));

            // The key changed: the previous account must not linger
            // while the new one is fetched.
            _githubAccountRefreshSeq++;
            ApplyGithubAccount(null);
            _ = RefreshGithubAccountAsync();

            ClassicCatalogLoaded = false;
            _ = LoadClassicAsync(force: true);
        }

        public bool HasClassicMaps => ClassicMaps.Count > 0;

        public Visibility ClassicMapEmptyVisibility => ClassicMaps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility NoResultsVisibility => FilteredInstalls.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public string ActionStatusText
        {
            get => _actionStatusText;
            set
            {
                _actionStatusText = value ?? String.Empty;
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

        /// <summary>
        /// Unmissable, non-modal banner naming every product with a new
        /// version available. Empty (collapsed) when everything checked
        /// is up to date; the per-card badge and the detail pane's
        /// Update button stay as they were.
        /// </summary>
        public string UpdateBannerText
        {
            get
            {
                var products = _allInstalls
                    .Where(x => x.Status == ManagerInstallStatus.UpdateAvailable)
                    .Select(x => x.ProductName)
                    .Distinct()
                    .ToList();

                return products.Count == 0
                    ? String.Empty
                    : String.Format(Strings.Menu_Manager_UpdateBanner, String.Join(", ", products));
            }
        }

        public Visibility UpdateBannerVisibility => String.IsNullOrEmpty(UpdateBannerText) ? Visibility.Collapsed : Visibility.Visible;

        private void RaiseUpdateBanner()
        {
            OnPropertyChanged(nameof(UpdateBannerText));
            OnPropertyChanged(nameof(UpdateBannerVisibility));
        }

        public ICommand UpdateBannerCommand => new RelayCommand(() =>
        {
            var entry = _allInstalls.FirstOrDefault(x => x.Status == ManagerInstallStatus.UpdateAvailable);

            if (entry is not null)
                SelectAndDeploy(entry);
        });

        public string DiskVersionsUsageText => DiskRootUsageText(VersionRootKind.Versions);

        public string DiskVngUsageText => DiskRootUsageText(VersionRootKind.VersionsVng);

        private string DiskRootUsageText(VersionRootKind kind)
        {
            string rootName = kind == VersionRootKind.VersionsVng ? "Versions-VNG" : "Versions";
            var root = _diskScan?.Roots.FirstOrDefault(x => x.Kind == kind);

            if (root is null)
                return String.Format(Strings.Menu_Manager_Disk_RootUsage, rootName, Strings.Menu_Manager_CalculatingSize);

            // A linked root is not traversed, so its usage is unknown
            // rather than zero; the warning below explains why.
            string size = root.IsReparsePoint
                ? "—"
                : FormatSize(root.TotalBytes) + (root.SizeIsPartial ? "+" : String.Empty);

            return String.Format(Strings.Menu_Manager_Disk_RootUsage, rootName, size);
        }

        public string DiskOtherKeptText => _diskScan is null || _diskScan.OtherBytes == 0
            ? String.Empty
            : String.Format(Strings.Menu_Manager_Disk_OtherKept, FormatSize(_diskScan.OtherBytes));

        public Visibility DiskOtherKeptVisibility => String.IsNullOrEmpty(DiskOtherKeptText) ? Visibility.Collapsed : Visibility.Visible;

        public string DiskWarningText
        {
            get
            {
                if (_diskScan is null)
                    return String.Empty;

                var warnings = new List<string>();

                if (_diskScan.DeploymentInProgress)
                    warnings.Add(Strings.Menu_Manager_Disk_DeploymentInProgress);

                if (_diskScan.StateLoadFailed)
                    warnings.Add(Strings.Menu_Manager_Disk_StateUnavailable);

                if (_diskScan.HasReparseRoot)
                    warnings.Add(Strings.Menu_Manager_Disk_RootLinkWarning);

                return String.Join("\n", warnings);
            }
        }

        public Visibility DiskWarningVisibility => String.IsNullOrEmpty(DiskWarningText) ? Visibility.Collapsed : Visibility.Visible;

        public string DiskStatusText
        {
            get => _diskStatusText;
            private set
            {
                _diskStatusText = value ?? String.Empty;
                OnPropertyChanged(nameof(DiskStatusText));
                OnPropertyChanged(nameof(DiskStatusVisibility));
            }
        }

        public Visibility DiskStatusVisibility => String.IsNullOrEmpty(DiskStatusText) ? Visibility.Collapsed : Visibility.Visible;

        public Visibility DiskEmptyVisibility => _diskScan is not null && !_isScanningDisk && OldVersionFolders.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        public string CleanupButtonText
        {
            get
            {
                var safe = _diskScan?.SafeFolders;
                return String.Format(
                    Strings.Menu_Manager_Disk_CleanupButton,
                    safe?.Count ?? 0,
                    FormatSize(_diskScan?.SafeBytes ?? 0));
            }
        }

        /// <summary>
        /// Cleanup is offered only with a finished scan, a finished
        /// update check (so the latest-version folders are known and
        /// protected), and no deployment started from this page. The
        /// service re-validates everything again at delete time.
        /// </summary>
        public bool CanCleanupOldVersions => _diskScan is not null
            && _diskScan.SafeFolders.Count > 0
            && !_isScanningDisk
            && !_isCleaningDisk
            && !_isCheckingUpdates
            && !ManagerOperationGate.IsHeldByOther(this)
            && !_allInstalls.Any(x => x.IsBusy);

        public ICommand CleanupOldVersionsCommand => new AsyncRelayCommand(CleanupOldVersionsAsync);

        private void RaiseDiskProperties()
        {
            OnPropertyChanged(nameof(DiskVersionsUsageText));
            OnPropertyChanged(nameof(DiskVngUsageText));
            OnPropertyChanged(nameof(DiskOtherKeptText));
            OnPropertyChanged(nameof(DiskOtherKeptVisibility));
            OnPropertyChanged(nameof(DiskWarningText));
            OnPropertyChanged(nameof(DiskWarningVisibility));
            OnPropertyChanged(nameof(DiskEmptyVisibility));
            OnPropertyChanged(nameof(CleanupButtonText));
            OnPropertyChanged(nameof(CanCleanupOldVersions));
        }

        private static VersionProduct ToVersionProduct(ManagerProduct product)
            => product switch
            {
                ManagerProduct.Studio => VersionProduct.Studio,
                ManagerProduct.Vng => VersionProduct.Vng,
                _ => VersionProduct.Player
            };

        private Dictionary<VersionProduct, string?> LatestGuidsSnapshot()
        {
            var latest = new Dictionary<VersionProduct, string?>();

            foreach (var entry in _allInstalls.Where(x => x.IsCurrent && !String.IsNullOrEmpty(x.LatestGuid)))
                latest[ToVersionProduct(entry.Product)] = entry.LatestGuid;

            return latest;
        }

        private async Task RefreshDiskAsync()
        {
            int seq = ++_diskScanSeq;
            _isScanningDisk = true;
            RaiseDiskProperties();

            try
            {
                var latestGuids = LatestGuidsSnapshot();
                var scan = await Task.Run(() => VersionDiskManager.Scan(latestGuids));

                // A newer scan superseded this one; its result wins.
                if (seq != _diskScanSeq)
                    return;

                _diskScan = scan;
                ApplyDiskScan(scan);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to scan the version folders for disk usage");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                if (seq == _diskScanSeq)
                {
                    _isScanningDisk = false;
                    RaiseDiskProperties();
                }
            }
        }

        private void ApplyDiskScan(VersionDiskScan scan)
        {
            OldVersionFolders.Clear();

            // Old versions only: current folders already have their
            // cards above, and non-version folders are never listed as
            // cleanup candidates (their size is in the kept-as-is line).
            foreach (var folder in scan.Folders
                .Where(x => VersionDiskManager.IsVersionFolderName(x.Name) && x.CurrentFor.Count == 0)
                .OrderBy(x => x.RootKind)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var contents = new List<string>();

                if (folder.RootKind == VersionRootKind.VersionsVng)
                {
                    if (folder.HasPlayerExe)
                        contents.Add(Strings.Menu_Manager_ProductVng);
                }
                else
                {
                    if (folder.HasPlayerExe)
                        contents.Add(Strings.Menu_Manager_ProductPlayer);

                    if (folder.HasStudioExe)
                        contents.Add(Strings.Menu_Manager_ProductStudio);
                }

                if (folder.IsIncomplete)
                    contents.Add(Strings.Menu_Manager_Disk_IncompleteFolder);

                string reason = folder.Protection switch
                {
                    VersionFolderProtection.None => Strings.Menu_Manager_Disk_SafeToDelete,
                    VersionFolderProtection.LatestVersion => Strings.Menu_Manager_Disk_KeptLatest,
                    VersionFolderProtection.RunningProcess => Strings.Menu_Manager_Disk_KeptRunning,
                    VersionFolderProtection.DeploymentInProgress => Strings.Menu_Manager_Disk_KeptDeployment,
                    VersionFolderProtection.ReparsePoint => Strings.Menu_Manager_Disk_KeptLink,
                    VersionFolderProtection.ContainsReparsePoint => Strings.Menu_Manager_Disk_KeptLink,
                    VersionFolderProtection.StateUnavailable => Strings.Menu_Manager_Disk_KeptStateUnavailable,
                    VersionFolderProtection.PinnedVersion => Strings.Menu_Manager_Disk_KeptPinned,
                    VersionFolderProtection.FavoriteVersion => Strings.Menu_Manager_VersionExtras_KeptFavorite,
                    VersionFolderProtection.ArchivedVersion => Strings.Menu_Manager_VersionExtras_KeptArchived,
                    _ => Strings.Menu_Manager_Disk_KeptStateUnavailable
                };

                OldVersionFolders.Add(new DiskOldVersionEntryViewModel
                {
                    Name = folder.Name,
                    RootName = Path.GetFileName(folder.RootPath),
                    DetailText = String.Join(" · ", contents),
                    ReasonText = reason,
                    SizeText = FormatSize(folder.SizeBytes) + (folder.SizeIsPartial ? "+" : String.Empty),
                    IsSafeToDelete = folder.IsSafeToDelete
                });
            }
        }

        private async Task CleanupOldVersionsAsync()
        {
            if (_isCleaningDisk || _isScanningDisk || _isCheckingUpdates || _diskScan is null
                || ManagerOperationGate.IsHeldByOther(this))
                return;

            if (_allInstalls.Any(x => x.IsBusy))
            {
                DiskStatusText = Strings.Menu_Manager_Disk_DeploymentInProgress;
                return;
            }

            var safe = _diskScan.SafeFolders;

            if (safe.Count == 0)
            {
                DiskStatusText = Strings.Menu_Manager_Disk_CleanupNone;
                return;
            }

            string message = String.Format(
                Strings.Menu_Manager_Disk_CleanupConfirm,
                safe.Count,
                FormatSize(_diskScan.SafeBytes));

            if (Frontend.ShowMessageBox(message, MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            // re-check after the confirmation dialog
            if (!ManagerOperationGate.TryEnter(this))
                return;

            _isCleaningDisk = true;
            RaiseDiskProperties();

            try
            {
                var paths = safe.Select(x => x.FullPath).ToList();
                var latestGuids = LatestGuidsSnapshot();
                var result = await Task.Run(() => VersionDiskManager.Cleanup(paths, latestGuids));

                int kept = result.FailedCount + result.SkippedCount;

                DiskStatusText = kept == 0
                    ? String.Format(
                        Strings.Menu_Manager_Disk_CleanupDone,
                        result.DeletedCount,
                        FormatSize(result.FreedBytes))
                    : String.Format(
                        Strings.Menu_Manager_Disk_CleanupPartial,
                        result.DeletedCount,
                        FormatSize(result.FreedBytes),
                        kept);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to clean up old version folders");
                App.Logger.WriteException(LOG_IDENT, ex);
                ShowActionFailed(ex);
            }
            finally
            {
                _isCleaningDisk = false;
                ManagerOperationGate.Exit(this);
                RaiseDiskProperties();
            }

            // Refresh entries, sizes, update state, and the disk section
            // so what is on screen matches what is left on disk. The
            // result text above survives the reload.
            Load();
        }

        public ICommand OpenInstallFolderCommand => new RelayCommand(OpenInstallFolder);

        public ICommand RefreshCommand => new RelayCommand(() => Load(forceClassicRefresh: true));

        public ICommand OpenFolderCommand => new RelayCommand(OpenFolder);

        public ICommand CopyPathCommand => new RelayCommand(CopyPath);

        public ICommand PrimaryActionCommand => new RelayCommand(RunPrimaryAction);

        public ICommand SelectAndDeployCommand => new RelayCommand<ManagerInstallEntryViewModel>(SelectAndDeploy);

        public ICommand DeleteCommand { get; }

        public ICommand InstallClassicCommand => new AsyncRelayCommand<ClassicClientEntryViewModel>(entry => InstallClassicAsync(entry));

        public ICommand RepairClassicCommand => new AsyncRelayCommand<ClassicClientEntryViewModel>(entry => InstallClassicAsync(entry, forceReinstall: true));

        public ICommand ClassicCardActionCommand => new AsyncRelayCommand<ClassicClientEntryViewModel>(SelectAndActClassicAsync);

        public ICommand LaunchClassicCommand => new AsyncRelayCommand(LaunchClassicAsync);

        public ICommand DeleteClassicCommand => new AsyncRelayCommand(DeleteClassicAsync);

        public ICommand RetryClassicCommand => new AsyncRelayCommand(() => LoadClassicAsync(force: true));

        public ICommand ClearGithubApiTokenCommand => new RelayCommand(() =>
        {
            GithubApi.ClearToken();
            OnPropertyChanged(nameof(HasGithubApiToken));
            OnPropertyChanged(nameof(GithubApiTokenStatusText));
            OnPropertyChanged(nameof(ClearGithubApiTokenVisibility));
            OnPropertyChanged(nameof(GithubAccountRefreshVisibility));

            _githubAccountRefreshSeq++;
            GithubAccountDisplay.ClearCache();
            ApplyGithubAccount(null);

            ClassicCatalogLoaded = false;
            _ = LoadClassicAsync(force: true);
        });

        /// <summary>
        /// Instances + version downgrader sections. Reloads the
        /// install cards after a deployment changes the current
        /// version.
        /// </summary>
        public ManagerDowngraderViewModel Downgrader { get; }

        private readonly Action _gateChangedHandler;

        public ManagerViewModel()
        {
            DeleteCommand = new AsyncRelayCommand(DeleteAsync);

            _gateChangedHandler = () =>
            {
                OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                OnPropertyChanged(nameof(CanDeleteSelected));
                OnPropertyChanged(nameof(CanCleanupOldVersions));
            };
            ManagerOperationGate.Subscribe(_gateChangedHandler);

            Downgrader = new ManagerDowngraderViewModel(() => Load());
            Load();
        }

        private void Load(bool forceClassicRefresh = false)
        {
            if (IsLoading)
                return;

            IsLoading = true;

            try
            {
                // A deployment in another process may have changed the
                // recorded current versions since this page last loaded.
                VersionDiskManager.ReloadDistributionStates();

                // a reload (manual refresh, another section's state
                // change) must not drop the busy state of a card
                // mid-deployment/delete, or its buttons re-enable
                // and a second operation can start on it
                var busyKeys = _allInstalls
                    .Where(x => x.IsBusy)
                    .Select(x => (x.Product, x.VersionGuid, x.DirectoryPath))
                    .ToHashSet();
                var selectedKey = _selectedInstall is null
                    ? ((ManagerProduct, string, string)?)null
                    : (_selectedInstall.Product, _selectedInstall.VersionGuid, _selectedInstall.DirectoryPath);

                _allInstalls.Clear();
                _allInstalls.AddRange(BuildEntries());

                foreach (var entry in _allInstalls)
                {
                    if (busyKeys.Contains((entry.Product, entry.VersionGuid, entry.DirectoryPath)))
                        entry.IsBusy = true;
                }

                ApplyFilter();

                if (selectedKey is { } key)
                {
                    var restored = FilteredInstalls.FirstOrDefault(x =>
                        x.Product == key.Item1
                        && x.VersionGuid == key.Item2
                        && x.DirectoryPath == key.Item3);

                    if (restored is not null && !ReferenceEquals(restored, SelectedInstall))
                        SelectedInstall = restored;
                }
                RaiseUpdateBanner();
                Downgrader.RefreshLocal();
            }
            finally
            {
                IsLoading = false;
            }

            _ = ComputeSizesAsync();
            _ = CheckUpdatesAsync();
            _ = RefreshDiskAsync();
            LoadGithubAccount();

            try
            {
                // Off the UI thread (hosts read + process scan + DNS flush
                // can take seconds), and never while a classic operation
                // is in flight: clearing the redirect mid-launch would
                // send the player to the real site.
                if (_classicBusyCodes.Count == 0)
                {
                    _ = Task.Run(() =>
                    {
                        var cleanup = ClassicHostRedirect.CleanupStale();

                        if (cleanup.Kind == ClassicRedirectResultKind.ElevationRequired)
                        {
                            Application.Current?.Dispatcher.BeginInvoke(() => ClassicRedirectWarning = true);
                        }
                    });
                }

                _ = LoadClassicAsync(force: forceClassicRefresh);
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
                    // GitHub uses 403 for both a bad token and rate
                    // limiting; the headers captured by GithubApi decide,
                    // not merely whether a token happens to be saved
                    if (httpEx is GithubApiRequestException { IsRateLimited: true }
                        || status == HttpStatusCode.TooManyRequests)
                        return Strings.Menu_Manager_Classic_LoadFailedRateLimit;

                    if (status == HttpStatusCode.Unauthorized
                        || (status == HttpStatusCode.Forbidden && GithubApi.HasToken))
                        return Strings.Menu_Manager_Classic_LoadFailedInvalidGithubApiKey;

                    if (status == HttpStatusCode.Forbidden)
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

        private void ReplaceClassicEntries(IEnumerable<OrcClientInfo> clients, HashSet<string> installedCodes)
        {
            string? selectedCode = SelectedClassic?.Code;
            var entries = new List<ClassicClientEntryViewModel>();

            foreach (var client in clients.OrderBy(x => x.Code, StringComparer.OrdinalIgnoreCase))
            {
                bool isInstalled = installedCodes.Contains(client.Code);

                entries.Add(new ClassicClientEntryViewModel
                {
                    Code = client.Code,
                    Name = String.IsNullOrWhiteSpace(client.Name) ? client.Code : client.Name,
                    Description = client.Description ?? String.Empty,
                    SizeBytes = client.Size,
                    IsInstalled = isInstalled,
                    IsBusy = _classicBusyCodes.Contains(client.Code),
                    PosterIcon = GetClassicPosterIcon(client.Code, isInstalled)
                });
            }

            ClassicClients.Clear();

            foreach (var entry in entries)
                ClassicClients.Add(entry);

            if (selectedCode is not null)
                SelectedClassic = ClassicClients.FirstOrDefault(x => String.Equals(x.Code, selectedCode, StringComparison.OrdinalIgnoreCase));
        }

        private async Task LoadClassicAsync(bool force = false)
        {
            if (IsLoadingClassic)
            {
                // A refresh requested during a load (e.g. right after saving
                // a GitHub API key) used to be dropped, leaving the result
                // of the old-token load in place. Queue one more pass.
                if (force)
                    _classicReloadQueued = true;

                return;
            }

            if (ClassicCatalogLoaded && !force)
                return;

            IsLoadingClassic = true;
            ClassicLoadFailed = false;

            // Phase 0: downloaded clients are playable from local state
            // alone. Render them before any network request so a GitHub
            // rate limit (or no connection at all) can never hide them.
            List<OrcClientInfo> localClients;

            try
            {
                localClients = Seastrap.ClassicClients.GetLocallyInstalledClients();

                if (localClients.Count > 0)
                {
                    var localCodes = new HashSet<string>(localClients.Select(x => x.Code), StringComparer.OrdinalIgnoreCase);
                    ReplaceClassicEntries(localClients, localCodes);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to list locally installed classic clients");
                App.Logger.WriteException(LOG_IDENT, ex);
                localClients = new List<OrcClientInfo>();
            }

            ClassicStatusText = Strings.Menu_Manager_Classic_Loading;

            // Snapshot the previous catalog before the fetch overwrites
            // catalog-cache.json, so newly added clients can be told
            // apart from ones that were already there.
            var previousCatalogCodes = ClassicNewClientNotice.SnapshotCachedCatalogCodes();

            try
            {
                Seastrap.ClassicClients.ClassicCatalogResult result;

                try
                {
                    result = await Seastrap.ClassicClients.FetchCatalogWithFallbackAsync(forceRefresh: force);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to load the classic client catalog");
                    App.Logger.WriteException(LOG_IDENT, ex);

                    // No catalog and no disk cache: keep whatever complete
                    // clients are already on disk and make only the
                    // catalog part an error.
                    if (localClients.Count > 0)
                    {
                        ClassicStatusText = String.Format(
                            Strings.Menu_Manager_Classic_LocalOnly,
                            DescribeClassicError(ex));
                    }
                    else
                    {
                        ClassicClients.Clear();
                        ClassicStatusText = DescribeClassicError(ex);
                    }

                    ClassicCatalogLoaded = false;
                    ClassicLoadFailed = true;
                    return;
                }

                var catalog = result.Manifest;
                var merged = new Dictionary<string, OrcClientInfo>(StringComparer.OrdinalIgnoreCase);

                foreach (var client in catalog.Clients)
                {
                    if (!String.IsNullOrEmpty(client.Code))
                        merged[client.Code] = client;
                }

                // A downloaded client must not disappear merely because a
                // newer/older catalog no longer lists it.
                foreach (var client in localClients)
                    merged.TryAdd(client.Code, client);

                HashSet<string> installedCodes;

                try
                {
                    installedCodes = Seastrap.ClassicClients.GetInstalledClientCodes(merged.Keys);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to read the classic install states");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    installedCodes = new HashSet<string>(localClients.Select(x => x.Code), StringComparer.OrdinalIgnoreCase);
                }

                ReplaceClassicEntries(merged.Values, installedCodes);
                ClassicCatalogLoaded = true;

                // Announce clients that newly appeared in the catalog
                // (the catalog itself, not locally installed extras) as
                // a subtle badge; first-ever load announces nothing.
                var newClients = ClassicNewClientNotice.ObserveCatalog(catalog.Clients, previousCatalogCodes);

                ClassicNewClientsText = newClients.Count switch
                {
                    0 => String.Empty,
                    1 => String.Format(Strings.Menu_Manager_Classic_NewClient, newClients[0].Name),
                    _ => String.Format(
                        Strings.Menu_Manager_Classic_NewClients,
                        String.Join(", ", newClients.Select(x => x.Name)))
                };

                if (result.IsFromCache)
                {
                    string fetchedAt = result.FetchedAt?.ToString("yyyy-MM-dd HH:mm") ?? String.Empty;
                    ClassicStatusText = String.Format(Strings.Menu_Manager_Classic_CachedCatalog, fetchedAt);

                    // Surface why the refresh failed (e.g. an invalid API
                    // key) instead of hiding it behind the cache note.
                    if (result.RefreshError is not null)
                        ClassicStatusText += " " + DescribeClassicError(result.RefreshError);

                    ClassicLoadFailed = result.RefreshError is not null;
                }
                else
                {
                    ClassicStatusText = String.Empty;
                    ClassicLoadFailed = false;
                }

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

                if (_classicReloadQueued)
                {
                    _classicReloadQueued = false;
                    _ = LoadClassicAsync(force: true);
                }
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

                // keep the user's map when it exists for this client too;
                // resetting to the first map on every refresh silently
                // changed what the next launch would load
                if (SelectedClassicMap is null || !ClassicMaps.Contains(SelectedClassicMap))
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
            // The list may have been rebuilt while the operation ran; update
            // the entry currently on screen, not only the captured one.
            entry = ClassicClients.FirstOrDefault(x => String.Equals(x.Code, entry.Code, StringComparison.OrdinalIgnoreCase)) ?? entry;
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

        private void ClearClassicBusy(ClassicClientEntryViewModel entry)
        {
            ManagerOperationGate.Exit(this);
            _classicBusyCodes.Remove(entry.Code);
            entry.IsBusy = false;

            // The list may have been rebuilt during the operation; clear
            // the on-screen entry too or it stays busy forever.
            foreach (var current in ClassicClients.Where(x => String.Equals(x.Code, entry.Code, StringComparison.OrdinalIgnoreCase)))
                current.IsBusy = false;
        }

        private async Task InstallClassicAsync(ClassicClientEntryViewModel? entry, bool forceReinstall = false)
        {
            if (entry is null || entry.IsBusy || _classicBusyCodes.Count > 0)
                return;

            if (forceReinstall && Seastrap.ClassicClients.IsWebServerRunning())
            {
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Manager_RunningWarning, entry.Name),
                    MessageBoxImage.Warning);
                return;
            }

            if (!ManagerOperationGate.TryEnter(this))
                return;

            entry.IsBusy = true;
            _classicBusyCodes.Add(entry.Code);

            try
            {
                var progress = new Progress<string>(text => ActionStatusText = text);

                // extraction, CRC checks and expand.exe are synchronous
                // work; running them on the UI thread froze the page for
                // the whole install
                await Task.Run(() => Seastrap.ClassicClients.InstallClientAsync(entry.Code, progress, default, forceReinstall));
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
                ClearClassicBusy(entry);
                RefreshClassicMaps();
            }
        }

        private async Task LaunchClassicAsync()
        {
            var entry = SelectedClassic;

            if (entry is null || entry.IsBusy || _classicBusyCodes.Count > 0)
                return;

            if (!ManagerOperationGate.TryEnter(this))
                return;

            entry.IsBusy = true;
            _classicBusyCodes.Add(entry.Code);

            try
            {
                await LaunchClassicCoreAsync(entry, allowElevationRetry: true);
                ActionStatusText = String.Empty;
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
                ClearClassicBusy(entry);
            }
        }

        private async Task LaunchClassicCoreAsync(ClassicClientEntryViewModel entry, bool allowElevationRetry)
        {
            try
            {
                string? map = SelectedClassicMap;
                var progress = new Progress<string>(text => ActionStatusText = text);

                // runtime deployment and server startup include
                // synchronous work that must not freeze the page
                await Task.Run(() => Seastrap.ClassicClients.LaunchAsync(entry.Code, map, progress));
            }
            catch (ClassicAdminRequiredException) when (allowElevationRetry)
            {
                if (Frontend.ShowMessageBox(Strings.Menu_Manager_Classic_AdminPrompt, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                    return;

                ClassicSetupMode.DeleteStaleResult();

                Process? setup;

                try
                {
                    setup = Process.Start(new ProcessStartInfo(Paths.Process, "-classic-setup")
                    {
                        Verb = "runas",
                        UseShellExecute = true
                    });
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    // user declined the elevation prompt: not an error
                    return;
                }

                if (setup is null)
                    throw new InvalidOperationException("The classic setup process did not start.");

                using (setup)
                    await setup.WaitForExitAsync();

                // The setup process reports hosts/urlacl failures in its
                // result file; ignoring it turned a failed setup into a
                // confusing second failure (or a silent wrong state).
                var failures = ClassicSetupMode.ReadFailures();

                if (failures.Count > 0)
                {
                    throw new InvalidOperationException(String.Format(
                        Strings.Menu_Manager_Classic_SetupFailed, String.Join("\n", failures)));
                }

                await LaunchClassicCoreAsync(entry, allowElevationRetry: false);
            }
        }

        private async Task DeleteClassicAsync()
        {
            var entry = SelectedClassic;

            if (entry is null || !entry.IsInstalled || entry.IsBusy || _classicBusyCodes.Count > 0)
                return;

            if (Seastrap.ClassicClients.IsWebServerRunning())
            {
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Manager_RunningWarning, entry.Name),
                    MessageBoxImage.Warning);
                return;
            }

            string message = String.Format(Strings.Menu_Manager_Classic_DeleteConfirm, entry.Name, entry.SizeText);

            if (Frontend.ShowMessageBox(message, MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            // re-validate after the confirmation: the web server
            // may have been started while the dialog was open
            if (Seastrap.ClassicClients.IsWebServerRunning())
            {
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Manager_RunningWarning, entry.Name),
                    MessageBoxImage.Warning);
                return;
            }

            if (!ManagerOperationGate.TryEnter(this))
                return;

            entry.IsBusy = true;
            _classicBusyCodes.Add(entry.Code);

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
                ClearClassicBusy(entry);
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
        internal static BitmapSource GetFallbackIcon(ManagerProduct product)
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

                    bool incomplete = VersionDiskManager.IsIncompleteInstall(dir.Path, usePlayerExe);

                    entries.Add(new ManagerInstallEntryViewModel
                    {
                        Product = product,
                        ProductName = productName,
                        Description = description,
                        VersionGuid = dir.Name,
                        DirectoryPath = dir.Path,
                        IsInstalled = true,
                        IsIncomplete = incomplete,
                        IsCurrent = isCurrent,
                        IsSharedFolder = shared,
                        Status = incomplete ? ManagerInstallStatus.Broken : isCurrent ? ManagerInstallStatus.Current : ManagerInstallStatus.Installed,
                        SizeText = Strings.Menu_Manager_CalculatingSize,
                        ImagePath = imagePath,
                        PosterIcon = GetPosterIcon(product, exePath),
                        ProcessName = processName,
                        FileVersionText = GetFileVersionText(exePath)
                    });
                }

                if (!String.IsNullOrEmpty(currentGuid)
                    && !entries.Any(x => x.Product == product && String.Equals(x.VersionGuid, currentGuid, StringComparison.OrdinalIgnoreCase)))
                {
                    any = true;
                    entries.Add(new ManagerInstallEntryViewModel
                    {
                        Product = product,
                        ProductName = productName,
                        Description = description,
                        VersionGuid = currentGuid,
                        DirectoryPath = Path.Combine(rootPath, currentGuid),
                        IsInstalled = true,
                        IsIncomplete = true,
                        IsCurrent = true,
                        IsSharedFolder = false,
                        Status = ManagerInstallStatus.Broken,
                        SizeText = String.Empty,
                        ImagePath = imagePath,
                        PosterIcon = GetFallbackIcon(product),
                        ProcessName = processName,
                        FileVersionText = String.Empty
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

                try
                {
                    long size = await Task.Run(() => ComputeDirectorySize(path));

                    entry.SizeBytes = size;
                    entry.SizeText = FormatSize(size);
                    entry.OnPropertyChanged(nameof(ManagerInstallEntryViewModel.SizeBytes));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to compute the size of {path}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    entry.SizeText = String.Empty;
                }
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
            int seq = ++_updateCheckSeq;
            _isCheckingUpdates = true;
            RaiseDiskProperties();

            try
            {
                foreach (var entry in _allInstalls.Where(x => x.IsInstalled && x.IsCurrent && !x.IsIncomplete && x.Status != ManagerInstallStatus.Broken).ToList())
                {
                    entry.Status = ManagerInstallStatus.Checking;

                    try
                    {
                        // FetchLatestGuidAsync validates the GUID shape;
                        // an invalid response throws and lands below.
                        string latest = await VersionDiskManager.FetchLatestGuidAsync(ToVersionProduct(entry.Product));

                        entry.LatestGuid = latest;

                        // a default-install version pin deliberately
                        // holds the player on this build: reporting an
                        // update would nag forever, and the update
                        // action redeploys the pin instead of updating
                        // (returning to latest is the downgrader's job)
                        bool heldByPin = entry.Product == ManagerProduct.Player
                            && InstanceManager.IsUsableVersionGuid(App.PlayerState.Prop.PinnedVersionGuid)
                            && String.Equals(App.PlayerState.Prop.PinnedVersionGuid, entry.VersionGuid, StringComparison.OrdinalIgnoreCase);

                        entry.Status = String.Equals(latest, entry.VersionGuid, StringComparison.OrdinalIgnoreCase)
                            ? ManagerInstallStatus.UpToDate
                            : heldByPin
                                ? ManagerInstallStatus.Current
                                : ManagerInstallStatus.UpdateAvailable;
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to check for updates for {entry.ProductName}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        entry.Status = ManagerInstallStatus.Current;
                    }

                    RaiseUpdateBanner();

                    if (SelectedInstall == entry)
                    {
                        OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                        OnPropertyChanged(nameof(CanDeleteSelected));
                    }
                }
            }
            finally
            {
                // A reload may have started a newer check while this
                // one was in flight; only the newest check may clear
                // the flag (and thereby enable cleanup) or rescan.
                if (seq == _updateCheckSeq)
                {
                    _isCheckingUpdates = false;
                    RaiseUpdateBanner();

                    // The latest-version folders are only known now, so a
                    // scan that ran before the check may have marked the
                    // newest version's folder as safe to delete. Rescan
                    // before cleanup becomes available again (the rescan
                    // raises the busy flag synchronously, so there is no
                    // window where cleanup is enabled on the stale scan).
                    if (_allInstalls.Any(x => x.Status == ManagerInstallStatus.UpdateAvailable))
                        _ = RefreshDiskAsync();

                    RaiseDiskProperties();
                }
            }
        }

        private static bool IsProductRunning(ManagerInstallEntryViewModel entry)
        {
            if (String.IsNullOrEmpty(entry.ProcessName))
                return false;

            try
            {
                var processes = Process.GetProcessesByName(entry.ProcessName);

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

        private static void ShowActionFailed(Exception ex)
        {
            Frontend.ShowMessageBox(String.Format(Strings.Menu_Manager_ActionFailed, ex.Message), MessageBoxImage.Error);
        }

        private void OpenInstallFolder()
        {
            try
            {
                Directory.CreateDirectory(Paths.Versions);
                Utilities.OpenInExplorer(Paths.Versions);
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

                Utilities.OpenInExplorer(path);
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

        private void ClearBusyFor(ManagerInstallEntryViewModel entry)
        {
            entry.IsBusy = false;

            // a reload during the operation rebuilt the list; the
            // on-screen copy carries the restored busy flag
            foreach (var current in _allInstalls.Where(x =>
                x.Product == entry.Product
                && x.VersionGuid == entry.VersionGuid
                && x.DirectoryPath == entry.DirectoryPath))
                current.IsBusy = false;
        }

        private void RunPrimaryAction()
        {
            var entry = SelectedInstall;

            if (entry is null || entry.IsBusy || ManagerOperationGate.IsHeldByOther(this))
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

                // this card deploys/repairs the default Player
                // install: without an explicit instance the
                // bootstrapper would resolve the selected instance,
                // applying its mods (and, for install/update, its
                // version pin) to a deployment that is not its own
                if (entry.Product == ManagerProduct.Player)
                    args += " -instance default -novng";

                if (!ManagerOperationGate.TryEnter(this))
                    return;

                Process? deployment;

                try
                {
                    deployment = Process.Start(Paths.Process, args);

                    if (deployment is null)
                        throw new InvalidOperationException("The deployment process did not start.");
                }
                catch
                {
                    ManagerOperationGate.Exit(this);
                    throw;
                }

                ActionStatusText = Strings.Menu_Manager_DeploymentStarted;

                {

                    // Keep the card busy until the deployment process
                    // exits: the old code left every action enabled, so a
                    // second click spawned a second deployment and Delete
                    // could remove the folder mid-deploy.
                    entry.IsBusy = true;
                    OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                    OnPropertyChanged(nameof(CanDeleteSelected));
            OnPropertyChanged(nameof(CanCleanupOldVersions));

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await deployment.WaitForExitAsync();
                        }
                        catch
                        {
                            // process already gone
                        }
                        finally
                        {
                            deployment.Dispose();
                            Application.Current?.Dispatcher.BeginInvoke(() =>
                            {
                                ClearBusyFor(entry);
                                ManagerOperationGate.Exit(this);

                                // the deployment may have switched the
                                // current version: reload so the cards
                                // and the downgrader's current/pinned
                                // badges match disk instead of asking
                                // the user to refresh by hand. Another
                                // card mid-deployment keeps its busy
                                // state, which a reload would drop, so
                                // only the downgrader is refreshed then.
                                if (_allInstalls.Any(x => x.IsBusy))
                                {
                                    Downgrader.RefreshLocal();
                                    OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                                    OnPropertyChanged(nameof(CanDeleteSelected));
                                    OnPropertyChanged(nameof(CanCleanupOldVersions));
                                }
                                else
                                {
                                    Load();
                                    ActionStatusText = String.Empty;
                                }
                            });
                        }
                    });
                }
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

            // The folder name ultimately comes from the saved state file.
            // Only ever delete a direct child of the versions roots with a
            // well-formed version GUID name: a corrupted state value such
            // as "." or "..\..\something" must not turn Delete into an
            // arbitrary directory removal.
            string versionsRoot = entry.Product == ManagerProduct.Vng ? Paths.VersionsVng : Paths.Versions;
            string fullPath = Path.GetFullPath(entry.DirectoryPath);
            string rootFullPath = Path.GetFullPath(versionsRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!fullPath.StartsWith(rootFullPath, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(Path.GetDirectoryName(fullPath), rootFullPath.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || !Regex.IsMatch(Path.GetFileName(fullPath), @"^version-[0-9a-zA-Z-]+$"))
            {
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Manager_InvalidInstallPath, entry.DirectoryPath),
                    MessageBoxImage.Error);
                return;
            }

            string message = String.Format(Strings.Menu_Manager_DeleteConfirm, entry.ProductName, entry.SizeText);

            if (entry.IsSharedFolder)
                message += "\n\n" + Strings.Menu_Manager_DeleteSharedWarning;

            // deleting a pinned version leaves the pin dangling: the
            // next launch redeploys it if the CDN still serves it,
            // and cannot launch at all if it no longer does
            if (entry.Product == ManagerProduct.Player
                && InstanceManager.GetAllPinnedVersionGuids().Contains(Path.GetFileName(fullPath)))
            {
                message += "\n\n" + Strings.Menu_Manager_DeletePinnedWarning;
            }

            if (Frontend.ShowMessageBox(message, MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            // re-validate after the confirmation: the product may
            // have been launched while the dialog was open, and
            // another Manager section may have started operating
            if (IsProductRunning(entry))
            {
                Frontend.ShowMessageBox(String.Format(Strings.Menu_Manager_RunningWarning, entry.ProductName), MessageBoxImage.Warning);
                return;
            }

            if (!ManagerOperationGate.TryEnter(this))
                return;

            entry.IsBusy = true;
            OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
            OnPropertyChanged(nameof(CanDeleteSelected));
            OnPropertyChanged(nameof(CanCleanupOldVersions));

            string path = fullPath;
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

                    await Task.Run(() => SafeDirectoryDelete.DeleteRecursive(path));
                    deleted = true;
                }
                catch (Exception ex)
                {
                    lastError = ex;

                    if (attempt < 2)
                        await Task.Delay(500);
                }
            }

            ClearBusyFor(entry);
            ManagerOperationGate.Exit(this);

            if (!deleted)
            {
                Frontend.ShowMessageBox(String.Format(Strings.Menu_Manager_DeleteFailed, entry.ProductName, lastError?.Message ?? String.Empty), MessageBoxImage.Error);
                OnPropertyChanged(nameof(CanUseSelectedPrimaryAction));
                OnPropertyChanged(nameof(CanDeleteSelected));
            OnPropertyChanged(nameof(CanCleanupOldVersions));
                return;
            }

            // Only clear the state of the product that owned this folder:
            // VNG can share the regular player's GUID, and clearing every
            // state by GUID would wipe the other product's install record.
            bool stateCleared;

            if (entry.Product == ManagerProduct.Vng)
                stateCleared = ClearStateForGuid(() => App.VngState, folderName);
            else if (entry.Product == ManagerProduct.Studio)
                stateCleared = ClearStateForGuid(() => App.StudioState, folderName);
            else
                stateCleared = ClearStateForGuid(() => App.PlayerState, folderName);

            if (entry.IsSharedFolder)
            {
                stateCleared &= ClearStateForGuid(() => App.PlayerState, folderName);
                stateCleared &= ClearStateForGuid(() => App.StudioState, folderName);
            }

            Load();

            if (!stateCleared)
            {
                // the folder is gone but the saved state still points at
                // it, so the entry reappears as broken; say so instead of
                // reporting a clean delete
                ActionStatusText = Strings.Menu_Manager_DeleteStateNotCleared;
            }
        }

        private static bool ClearStateForGuid(Func<LazyJsonManager<DistributionState>> getState, string folderName)
        {
            try
            {
                var state = getState();

                if (String.Equals(state.Prop.VersionGuid, folderName, StringComparison.OrdinalIgnoreCase))
                {
                    state.Prop.VersionGuid = String.Empty;
                    state.Prop.PackageHashes.Clear();
                    state.Prop.ModManifest.Clear();
                    state.Prop.Size = 0;
                    state.Save();
                }

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to clear the distribution state after a delete");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }
    }
}
