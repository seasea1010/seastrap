using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>
    /// One inventory item in the grid. The thumbnail arrives after the
    /// item itself (batched, see AccountAssetsViewModel), so the tile
    /// keeps a fixed-size placeholder until then.
    /// </summary>
    public class AccountAssetEntryViewModel : NotifyPropertyChangedViewModel
    {
        public long AssetId { get; }

        public string Name { get; }

        /// <summary>Localized asset type label shown under the name.</summary>
        public string AssetTypeText { get; }

        /// <summary>Raw Roblox AssetType name, e.g. "HairAccessory".</summary>
        public string RawAssetType { get; }

        public string ToolTipText => String.IsNullOrEmpty(RawAssetType)
            ? Name
            : $"{Name} ({RawAssetType})";

        private ImageSource? _thumbnail;

        public ImageSource? Thumbnail
        {
            get => _thumbnail;
            internal set
            {
                _thumbnail = value;
                OnPropertyChanged(nameof(Thumbnail));
            }
        }

        public AccountAssetEntryViewModel(AccountInventoryItem item)
        {
            AssetId = item.AssetId;
            RawAssetType = item.AssetType;

            // never render a blank tile title
            Name = String.IsNullOrWhiteSpace(item.Name)
                ? String.Format(Strings.Menu_AccountAssets_UnknownItem, item.AssetId)
                : item.Name;

            AssetTypeText = LocalizeAssetType(item.AssetType);
        }

        private static string LocalizeAssetType(string assetType) => assetType switch
        {
            "Hat" => Strings.Menu_AccountAssets_TypeHat,
            "HairAccessory" => Strings.Menu_AccountAssets_TypeHair,
            "FaceAccessory" => Strings.Menu_AccountAssets_TypeFaceAccessory,
            "NeckAccessory" => Strings.Menu_AccountAssets_TypeNeckAccessory,
            "ShoulderAccessory" => Strings.Menu_AccountAssets_TypeShoulderAccessory,
            "FrontAccessory" => Strings.Menu_AccountAssets_TypeFrontAccessory,
            "BackAccessory" => Strings.Menu_AccountAssets_TypeBackAccessory,
            "WaistAccessory" => Strings.Menu_AccountAssets_TypeWaistAccessory,
            "EyebrowAccessory" => Strings.Menu_AccountAssets_TypeEyebrowAccessory,
            "EyelashAccessory" => Strings.Menu_AccountAssets_TypeEyelashAccessory,
            "TShirt" => Strings.Menu_AccountAssets_TypeTShirt,
            "Shirt" => Strings.Menu_AccountAssets_TypeShirt,
            "Pants" => Strings.Menu_AccountAssets_TypePants,
            "TShirtAccessory" or "ShirtAccessory" or "PantsAccessory"
                or "JacketAccessory" or "SweaterAccessory" or "ShortsAccessory"
                or "LeftShoeAccessory" or "RightShoeAccessory" or "DressSkirtAccessory"
                => Strings.Menu_AccountAssets_TypeLayeredClothing,
            "Head" => Strings.Menu_AccountAssets_TypeHead,
            "Face" => Strings.Menu_AccountAssets_TypeFace,
            "Torso" or "RightArm" or "LeftArm" or "LeftLeg" or "RightLeg"
                => Strings.Menu_AccountAssets_TypeBodyPart,
            "Package" => Strings.Menu_AccountAssets_TypePackage,
            "DynamicHead" => Strings.Menu_AccountAssets_TypeDynamicHead,
            "Gear" => Strings.Menu_AccountAssets_TypeGear,
            "EmoteAnimation" => Strings.Menu_AccountAssets_TypeEmote,
            "Animation" or "ClimbAnimation" or "DeathAnimation"
                or "FallAnimation" or "IdleAnimation" or "JumpAnimation"
                or "RunAnimation" or "SwimAnimation" or "WalkAnimation"
                or "PoseAnimation" or "MoodAnimation"
                => Strings.Menu_AccountAssets_TypeAnimation,
            "Audio" => Strings.Menu_AccountAssets_TypeAudio,
            "Model" => Strings.Menu_AccountAssets_TypeModel,
            "Decal" => Strings.Menu_AccountAssets_TypeDecal,
            "Plugin" => Strings.Menu_AccountAssets_TypePlugin,
            "MeshPart" => Strings.Menu_AccountAssets_TypeMeshPart,
            "Video" => Strings.Menu_AccountAssets_TypeVideo,
            // an unmapped type is shown as Roblox names it rather
            // than being hidden behind a generic label
            _ => String.IsNullOrWhiteSpace(assetType)
                ? Strings.Menu_AccountAssets_TypeOther
                : assetType
        };
    }

    /// <summary>
    /// One entry of the inventory category picker.
    /// </summary>
    public class AccountAssetFilterOption
    {
        public AccountAssetFilter Filter { get; }

        public string Label { get; }

        public AccountAssetFilterOption(AccountAssetFilter filter, string label)
        {
            Filter = filter;
            Label = label;
        }
    }

    /// <summary>
    /// Robux balance and inventory of the active account, for
    /// AccountAssetsControl (hosted by the profile page).
    ///
    /// Loading is explicit: the control calls
    /// <see cref="EnsureLoadedAsync"/> when it appears, so creating
    /// the view model (or the XAML designer) never touches the
    /// network, and reappearing with the same account does not
    /// refetch. Balance and inventory fail independently; see
    /// AccountAssetsService for the endpoints and privacy rules.
    /// Nothing here logs the balance or item details.
    /// </summary>
    public class AccountAssetsViewModel : NotifyPropertyChangedViewModel
    {
        public ObservableCollection<AccountAssetEntryViewModel> Items { get; } = new();

        public IReadOnlyList<AccountAssetFilterOption> Filters { get; }

        private AccountAssetFilterOption _selectedFilter;

        public AccountAssetFilterOption SelectedFilter
        {
            get => _selectedFilter;
            set
            {
                if (value is null || value.Filter == _selectedFilter.Filter)
                    return;

                _selectedFilter = value;
                OnPropertyChanged(nameof(SelectedFilter));

                // before the first load completes there is no balance
                // to preserve, so reload everything; afterwards only
                // the inventory page is refetched
                if (_hasLoadedOnce)
                    ReloadInventory();
                else
                    Refresh();
            }
        }

        private long? _robux;

        public string BalanceText => _robux is long robux
            ? String.Format(
                Strings.Menu_AccountAssets_BalanceFormat,
                robux.ToString("N0", CultureInfo.CurrentCulture))
            : "—";

        public string StatusText { get; private set; } = string.Empty;

        public Visibility StatusVisibility =>
            String.IsNullOrEmpty(StatusText) ? Visibility.Collapsed : Visibility.Visible;

        public bool IsBusy { get; private set; }

        public bool IsLoadingMore { get; private set; }

        public Visibility LoadingVisibility =>
            IsBusy && !IsLoadingMore ? Visibility.Visible : Visibility.Collapsed;

        public Visibility LoadingMoreVisibility =>
            IsLoadingMore ? Visibility.Visible : Visibility.Collapsed;

        public Visibility InventoryVisibility =>
            Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility EmptyVisibility =>
            !IsBusy && Items.Count == 0 && _inventoryStatus == AccountAssetsStatus.Success
                ? Visibility.Visible
                : Visibility.Collapsed;

        // refreshing is disabled while a load runs so repeated clicks
        // cannot stack requests against a rate-limited endpoint
        public bool RefreshEnabled => !IsBusy;

        public bool CanLoadMore => _nextCursor is not null && !IsBusy;

        public Visibility LoadMoreVisibility =>
            _nextCursor is not null ? Visibility.Visible : Visibility.Collapsed;

        public ICommand RefreshCommand { get; }

        public ICommand LoadMoreCommand { get; }

        // account the currently shown balance/items belong to (0 = none)
        private long _loadedUserId;

        private AccountAssetFilter _loadedFilter = AccountAssetFilter.All;

        private string? _nextCursor;

        private AccountAssetsStatus? _inventoryStatus;

        private bool _hasAttemptedLoad;

        private bool _hasLoadedOnce;

        // each operation cancels and supersedes the previous one;
        // results from a superseded generation are never applied
        private int _generation;

        private CancellationTokenSource? _cancellation;

        // thumbnail batches run one at a time so rapid refreshes do
        // not stack batch requests against the thumbnail endpoint
        private readonly SemaphoreSlim _thumbnailGate = new(1, 1);

        public AccountAssetsViewModel()
        {
            Filters = new[]
            {
                new AccountAssetFilterOption(AccountAssetFilter.All, Strings.Menu_AccountAssets_FilterAll),
                new AccountAssetFilterOption(AccountAssetFilter.Accessories, Strings.Menu_AccountAssets_FilterAccessories),
                new AccountAssetFilterOption(AccountAssetFilter.Clothing, Strings.Menu_AccountAssets_FilterClothing),
                new AccountAssetFilterOption(AccountAssetFilter.Body, Strings.Menu_AccountAssets_FilterBody),
                new AccountAssetFilterOption(AccountAssetFilter.Gear, Strings.Menu_AccountAssets_FilterGear),
                new AccountAssetFilterOption(AccountAssetFilter.Animations, Strings.Menu_AccountAssets_FilterAnimations),
                new AccountAssetFilterOption(AccountAssetFilter.Emotes, Strings.Menu_AccountAssets_FilterEmotes),
                new AccountAssetFilterOption(AccountAssetFilter.Creations, Strings.Menu_AccountAssets_FilterCreations)
            };

            _selectedFilter = Filters[0];

            RefreshCommand = new RelayCommand(Refresh);
            LoadMoreCommand = new RelayCommand(LoadMore);
        }

        /// <summary>
        /// Load when the control appears, but only when nothing has
        /// been loaded yet or the active account changed since (for
        /// example an account was just added, or switched, on the
        /// accounts page). A failed load is retried with the refresh
        /// button, not by merely revisiting the page, so revisits
        /// cannot hammer a rate-limited endpoint.
        /// </summary>
        public async Task EnsureLoadedAsync()
        {
            if (IsBusy)
                return;

            long activeUserId;

            try
            {
                activeUserId = App.Accounts.ActiveAccount?.UserId ?? 0;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountAssetsViewModel::EnsureLoaded",
                    $"Failed to read the active account ({ex.GetType().Name})");
                activeUserId = -1; // force a load attempt; the service reports the error
            }

            if (!_hasAttemptedLoad || activeUserId != _loadedUserId)
                await RefreshAsync();
        }

        /// <summary>
        /// Cancel an in-flight load when the control leaves the
        /// screen. Already shown items stay; a first load that never
        /// completed is retried on the next appearance.
        /// </summary>
        public void CancelPending()
        {
            if (!IsBusy)
                return;

            _generation++;
            _cancellation?.Cancel();

            IsBusy = false;
            IsLoadingMore = false;

            if (!_hasLoadedOnce)
                _hasAttemptedLoad = false;

            if (StatusText == Strings.Common_Loading)
                StatusText = Items.Count > 0
                    ? String.Format(Strings.Menu_AccountAssets_ShownCount, Items.Count)
                    : string.Empty;

            NotifyState();
        }

        private async void Refresh()
        {
            await RefreshAsync();
        }

        private async void ReloadInventory()
        {
            await ReloadInventoryAsync();
        }

        private async void LoadMore()
        {
            await LoadMoreAsync();
        }

        /// <summary>
        /// Reload balance and the first inventory page for the
        /// currently selected filter.
        /// </summary>
        public async Task RefreshAsync()
        {
            var (generation, token) = BeginOperation(loadingMore: false);
            AccountAssetFilter filter = _selectedFilter.Filter;
            _hasAttemptedLoad = true;

            try
            {
                var snapshot = await AccountAssetsService.LoadAsync(filter, token);

                if (!IsCurrent(generation))
                    return;

                ApplySnapshot(snapshot, filter);
            }
            catch (OperationCanceledException) when (!IsCurrent(generation))
            {
                // superseded or cancelled on unload; nothing to show
            }
            catch (Exception ex)
            {
                if (!IsCurrent(generation))
                    return;

                App.Logger.WriteLine("AccountAssetsViewModel::Refresh",
                    $"Failed to load account assets ({ex.GetType().Name})");
                SetStatus(Strings.Menu_AccountAssets_InventoryLoadFailed);
            }
            finally
            {
                EndOperation(generation);
            }
        }

        private async Task ReloadInventoryAsync()
        {
            var (generation, token) = BeginOperation(loadingMore: false);
            AccountAssetFilter filter = _selectedFilter.Filter;

            // the previous category's items must not stay under the
            // new filter, even if this load then fails
            Items.Clear();
            _nextCursor = null;
            _loadedFilter = filter;
            _inventoryStatus = null;
            SetStatus(Strings.Common_Loading);
            NotifyState();

            try
            {
                var page = await AccountAssetsService.LoadInventoryPageAsync(
                    filter, cursor: null, _loadedUserId, token);

                if (!IsCurrent(generation))
                    return;

                if (page.Status == AccountAssetsStatus.AccountChanged
                    || (page.Status == AccountAssetsStatus.Success && page.UserId != _loadedUserId))
                {
                    // the balance on screen belongs to another (or no)
                    // account; reload everything for the new one
                    await RefreshAsync();
                    return;
                }

                ApplyInventoryPage(page, append: false);
            }
            catch (OperationCanceledException) when (!IsCurrent(generation))
            {
            }
            catch (Exception ex)
            {
                if (!IsCurrent(generation))
                    return;

                App.Logger.WriteLine("AccountAssetsViewModel::ReloadInventory",
                    $"Failed to load inventory ({ex.GetType().Name})");
                _inventoryStatus = AccountAssetsStatus.Error;
                SetStatus(Strings.Menu_AccountAssets_InventoryLoadFailed);
            }
            finally
            {
                EndOperation(generation);
            }
        }

        private async Task LoadMoreAsync()
        {
            if (_nextCursor is null || IsBusy)
                return;

            var (generation, token) = BeginOperation(loadingMore: true);
            AccountAssetFilter filter = _loadedFilter;
            string cursor = _nextCursor;

            try
            {
                var page = await AccountAssetsService.LoadInventoryPageAsync(
                    filter, cursor, _loadedUserId, token);

                if (!IsCurrent(generation))
                    return;

                if (page.Status == AccountAssetsStatus.AccountChanged)
                {
                    await RefreshAsync();
                    return;
                }

                ApplyInventoryPage(page, append: true);
            }
            catch (OperationCanceledException) when (!IsCurrent(generation))
            {
            }
            catch (Exception ex)
            {
                if (!IsCurrent(generation))
                    return;

                App.Logger.WriteLine("AccountAssetsViewModel::LoadMore",
                    $"Failed to load more inventory ({ex.GetType().Name})");
                _inventoryStatus = AccountAssetsStatus.Error;
                SetStatus(Strings.Menu_AccountAssets_InventoryLoadFailed);
            }
            finally
            {
                EndOperation(generation);
            }
        }

        private void ApplySnapshot(AccountAssetsSnapshot snapshot, AccountAssetFilter filter)
        {
            bool sameAccount = snapshot.UserId != 0 && snapshot.UserId == _loadedUserId;
            bool sameFilter = filter == _loadedFilter;

            if (!sameAccount)
            {
                // never leave another account's balance or items on
                // screen, whatever this load's outcome was
                Items.Clear();
                _nextCursor = null;
                _robux = null;
            }

            _loadedUserId = snapshot.UserId;
            _loadedFilter = filter;
            _hasLoadedOnce = true;
            _inventoryStatus = snapshot.InventoryStatus;

            if (snapshot.BalanceStatus == AccountAssetsStatus.Success)
            {
                _robux = snapshot.Robux;
            }
            else if (snapshot.BalanceStatus is AccountAssetsStatus.NoAccount
                or AccountAssetsStatus.InvalidCookie)
            {
                _robux = null;
            }
            // rate-limited / transient balance failure with the same
            // account keeps the last known balance on screen

            List<AccountAssetEntryViewModel>? newEntries = null;

            if (snapshot.InventoryStatus == AccountAssetsStatus.Success)
            {
                Items.Clear();
                newEntries = snapshot.Items.Select(x => new AccountAssetEntryViewModel(x)).ToList();

                foreach (var entry in newEntries)
                    Items.Add(entry);

                _nextCursor = snapshot.NextCursor;
            }
            else if (snapshot.InventoryStatus is AccountAssetsStatus.NoAccount
                or AccountAssetsStatus.InvalidCookie
                or AccountAssetsStatus.PrivacyRestricted
                || !sameAccount
                || !sameFilter)
            {
                Items.Clear();
                _nextCursor = null;
            }
            // rate-limited / transient inventory failure for the same
            // account and filter keeps the shown items and cursor, so
            // load-more can simply be retried

            SetStatus(ComposeStatus(
                snapshot.BalanceStatus, snapshot.InventoryStatus, snapshot.RetryAfterSeconds));
            NotifyState();

            if (newEntries is { Count: > 0 })
                _ = LoadThumbnailsAsync(newEntries);
        }

        private void ApplyInventoryPage(AccountInventoryPage page, bool append)
        {
            _inventoryStatus = page.Status;

            if (page.Status == AccountAssetsStatus.Success)
            {
                _loadedUserId = page.UserId;

                var newEntries = page.Items.Select(x => new AccountAssetEntryViewModel(x)).ToList();

                if (!append)
                    Items.Clear();

                foreach (var entry in newEntries)
                    Items.Add(entry);

                _nextCursor = page.NextCursor;

                SetStatus(ComposeStatus(null, page.Status, page.RetryAfterSeconds));
                NotifyState();

                if (newEntries.Count > 0)
                    _ = LoadThumbnailsAsync(newEntries);

                return;
            }

            if (page.Status is AccountAssetsStatus.NoAccount
                or AccountAssetsStatus.InvalidCookie
                or AccountAssetsStatus.PrivacyRestricted)
            {
                // the items on screen are no longer the active
                // account's to show
                Items.Clear();
                _nextCursor = null;

                if (page.Status != AccountAssetsStatus.PrivacyRestricted)
                    _robux = null;

                if (page.Status == AccountAssetsStatus.NoAccount)
                    _loadedUserId = 0;
            }
            // rate-limited / transient failure keeps the shown items
            // and cursor for a manual retry

            AccountAssetsStatus? balanceStatus =
                page.Status is AccountAssetsStatus.NoAccount or AccountAssetsStatus.InvalidCookie
                    ? page.Status
                    : null;

            SetStatus(ComposeStatus(balanceStatus, page.Status, page.RetryAfterSeconds));
            NotifyState();
        }

        private string ComposeStatus(
            AccountAssetsStatus? balanceStatus,
            AccountAssetsStatus inventoryStatus,
            int? retryAfterSeconds)
        {
            if (balanceStatus == AccountAssetsStatus.NoAccount
                || inventoryStatus == AccountAssetsStatus.NoAccount)
            {
                return Strings.Menu_AccountAssets_NoAccount;
            }

            if (balanceStatus == AccountAssetsStatus.InvalidCookie
                || inventoryStatus == AccountAssetsStatus.InvalidCookie)
            {
                return Strings.Menu_AccountAssets_InvalidCookie;
            }

            if (inventoryStatus == AccountAssetsStatus.PrivacyRestricted)
                return Strings.Menu_AccountAssets_PrivacyRestricted;

            if (balanceStatus == AccountAssetsStatus.RateLimited
                || inventoryStatus == AccountAssetsStatus.RateLimited)
            {
                return retryAfterSeconds is int seconds
                    ? String.Format(
                        Strings.Menu_AccountAssets_RateLimitedRetryAfter,
                        seconds.ToString("N0", CultureInfo.CurrentCulture))
                    : Strings.Menu_AccountAssets_RateLimited;
            }

            var failures = new List<string>();

            if (balanceStatus == AccountAssetsStatus.Error)
                failures.Add(Strings.Menu_AccountAssets_BalanceLoadFailed);

            if (inventoryStatus == AccountAssetsStatus.Error)
                failures.Add(Strings.Menu_AccountAssets_InventoryLoadFailed);

            if (failures.Count > 0)
                return String.Join("\n", failures);

            return Items.Count > 0
                ? String.Format(Strings.Menu_AccountAssets_ShownCount, Items.Count)
                : string.Empty;
        }

        /// <summary>
        /// Resolve one page's thumbnails in a single batch request,
        /// then download them through the shared image cache (which
        /// validates the CDN host, caps the size and caches on disk).
        /// Failures leave placeholders; they never fail the inventory.
        /// </summary>
        private async Task LoadThumbnailsAsync(List<AccountAssetEntryViewModel> entries)
        {
            await _thumbnailGate.WaitAsync();

            try
            {
                // a refresh/filter change may have replaced these
                // entries while this batch waited its turn
                var current = entries.Where(x => Items.Contains(x)).ToList();

                if (current.Count == 0)
                    return;

                var urls = await AccountAssetsService.GetAssetThumbnailUrlsAsync(
                    current.Select(x => x.AssetId).ToList());

                await Task.WhenAll(current.Select(async entry =>
                {
                    if (!urls.TryGetValue(entry.AssetId, out string? url))
                        return;

                    try
                    {
                        entry.Thumbnail = await RobloxRemoteImageCache.GetImageFromUrlAsync(url, 150);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine("AccountAssetsViewModel::LoadThumbnails",
                            $"Failed to load an item thumbnail ({ex.GetType().Name})");
                    }
                }));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AccountAssetsViewModel::LoadThumbnails",
                    $"Failed to resolve item thumbnails ({ex.GetType().Name})");
            }
            finally
            {
                _thumbnailGate.Release();
            }
        }

        #region Operation bookkeeping

        private (int Generation, CancellationToken Token) BeginOperation(bool loadingMore)
        {
            _generation++;
            _cancellation?.Cancel();
            _cancellation = new CancellationTokenSource();

            IsBusy = true;
            IsLoadingMore = loadingMore;

            if (!loadingMore && Items.Count == 0 && _robux is null)
                SetStatus(Strings.Common_Loading);

            NotifyState();

            return (_generation, _cancellation.Token);
        }

        private bool IsCurrent(int generation) => generation == _generation;

        private void EndOperation(int generation)
        {
            if (!IsCurrent(generation))
                return;

            IsBusy = false;
            IsLoadingMore = false;
            NotifyState();
        }

        private void SetStatus(string status)
        {
            StatusText = status;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusVisibility));
        }

        private void NotifyState()
        {
            OnPropertyChanged(nameof(BalanceText));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusVisibility));
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsLoadingMore));
            OnPropertyChanged(nameof(LoadingVisibility));
            OnPropertyChanged(nameof(LoadingMoreVisibility));
            OnPropertyChanged(nameof(InventoryVisibility));
            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(RefreshEnabled));
            OnPropertyChanged(nameof(CanLoadMore));
            OnPropertyChanged(nameof(LoadMoreVisibility));
        }

        #endregion
    }
}
