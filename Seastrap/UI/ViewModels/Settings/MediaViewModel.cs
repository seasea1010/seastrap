using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    public class MediaEntryViewModel : NotifyPropertyChangedViewModel
    {
        public MediaItem Item { get; }

        public string FileName => Item.FileName;

        public string DetailText { get; }

        public bool IsVideo => Item.Kind == MediaKind.Video;

        public Visibility VideoVisibility => IsVideo ? Visibility.Visible : Visibility.Collapsed;

        public string KindText => IsVideo ? Strings.Menu_Media_KindVideo : Strings.Menu_Media_KindImage;

        public Visibility VideoPlaceholderVisibility
            => IsVideo && _thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ImagePlaceholderVisibility
            => !IsVideo && _thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

        private ImageSource? _thumbnail;

        public ImageSource? Thumbnail
        {
            get => _thumbnail;
            private set
            {
                _thumbnail = value;
                OnPropertyChanged(nameof(Thumbnail));
                OnPropertyChanged(nameof(ThumbnailVisibility));
                OnPropertyChanged(nameof(PlaceholderVisibility));
                OnPropertyChanged(nameof(VideoPlaceholderVisibility));
                OnPropertyChanged(nameof(ImagePlaceholderVisibility));
            }
        }

        public Visibility ThumbnailVisibility => _thumbnail is not null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility PlaceholderVisibility => _thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

        private string _tagText = string.Empty;

        /// <summary>Auto-tag line: game name (when a recorded session
        /// overlaps the file time) and date.</summary>
        public string TagText
        {
            get => _tagText;
            private set
            {
                _tagText = value ?? String.Empty;
                OnPropertyChanged(nameof(TagText));
                OnPropertyChanged(nameof(TagVisibility));
            }
        }

        public Visibility TagVisibility => String.IsNullOrEmpty(_tagText) ? Visibility.Collapsed : Visibility.Visible;

        public MediaTag? Tag { get; private set; }

        public void SetTag(MediaTag? tag)
        {
            Tag = tag;
            TagText = tag is null
                ? string.Empty
                : String.IsNullOrEmpty(tag.GameName) ? tag.Date : $"{tag.GameName} • {tag.Date}";
        }

        public MediaEntryViewModel(MediaItem item)
        {
            Item = item;
            DetailText = $"{item.LastWriteTime:g} • {FormatSize(item.Length)} • {KindText}";
        }

        public async Task LoadThumbnailAsync(CancellationToken cancellationToken)
        {
            if (IsVideo || _thumbnail is not null)
                return;

            var thumbnail = await MediaGalleryService.LoadThumbnailAsync(Item, cancellationToken: cancellationToken);

            if (thumbnail is not null)
                Thumbnail = thumbnail;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024)
                return $"{bytes} B";

            if (bytes < 1024 * 1024)
                return $"{bytes / 1024.0:0.#} KB";

            if (bytes < 1024L * 1024 * 1024)
                return $"{bytes / (1024.0 * 1024):0.#} MB";

            return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
        }
    }

    /// <summary>
    /// Media page: screenshot/recording gallery plus the Roblox-only
    /// volume control.
    ///
    /// Volume model: the slider shows the desired level while
    /// "keep Roblox at this volume" is on (persisted in settings and
    /// reapplied whenever a new Roblox audio session appears), and mirrors
    /// the live session volume while it is off (moving it then sets the
    /// live volume only). While the page is open a 2-second poll keeps the
    /// status current and applies the desired level to newly appeared
    /// sessions; <see cref="RobloxAudioService.StartDesiredVolumeWatcher"/>
    /// covers the page-closed case when the coordinator starts it.
    /// </summary>
    public class MediaViewModel : NotifyPropertyChangedViewModel
    {
        #region Gallery

        public ObservableCollection<MediaEntryViewModel> Items { get; } = new();

        private List<MediaEntryViewModel> _allEntries = new();
        private int _loadGeneration;
        private CancellationTokenSource? _thumbnailCancellation;
        private bool _isLoading;

        public bool IsLoading
        {
            get => _isLoading;
            private set
            {
                _isLoading = value;
                OnPropertyChanged(nameof(IsLoading));
                OnPropertyChanged(nameof(LoadingVisibility));
                OnPropertyChanged(nameof(EmptyVisibility));
            }
        }

        public Visibility LoadingVisibility => _isLoading ? Visibility.Visible : Visibility.Collapsed;

        public Visibility EmptyVisibility => !_isLoading && Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility ListVisibility => Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        private string _galleryStatusText = String.Empty;

        public string GalleryStatusText
        {
            get => _galleryStatusText;
            private set
            {
                _galleryStatusText = value ?? String.Empty;
                OnPropertyChanged(nameof(GalleryStatusText));
                OnPropertyChanged(nameof(GalleryStatusVisibility));
            }
        }

        public Visibility GalleryStatusVisibility
            => String.IsNullOrEmpty(_galleryStatusText) ? Visibility.Collapsed : Visibility.Visible;

        private string _rootsText = String.Empty;

        public string RootsText
        {
            get => _rootsText;
            private set
            {
                _rootsText = value ?? String.Empty;
                OnPropertyChanged(nameof(RootsText));
                OnPropertyChanged(nameof(RootsVisibility));
            }
        }

        public Visibility RootsVisibility
            => String.IsNullOrEmpty(_rootsText) ? Visibility.Collapsed : Visibility.Visible;

        // 0 = all, 1 = images, 2 = videos
        private int _filterIndex;

        public int FilterIndex
        {
            get => _filterIndex;
            set
            {
                if (_filterIndex == value)
                    return;

                _filterIndex = value;
                OnPropertyChanged(nameof(FilterIndex));
                ApplyFilter();
            }
        }

        private string _searchText = string.Empty;

        public string SearchText
        {
            get => _searchText;
            set
            {
                value ??= String.Empty;

                if (_searchText == value)
                    return;
                _searchText = value;
                OnPropertyChanged(nameof(SearchText));
                ApplyFilter();
            }
        }

        private string _trimStartText = "0:00";
        private string _trimDurationText = "0:30";

        public string TrimStartText
        {
            get => _trimStartText;
            set { _trimStartText = value ?? String.Empty; OnPropertyChanged(nameof(TrimStartText)); }
        }

        public string TrimDurationText
        {
            get => _trimDurationText;
            set { _trimDurationText = value ?? String.Empty; OnPropertyChanged(nameof(TrimDurationText)); }
        }

        public ICommand ConvertJpegCommand => new RelayCommand(() => _ = ConvertShownAsync(MediaToolsService.ConvertFormat.Jpeg));

        public ICommand ConvertPngCommand => new RelayCommand(() => _ = ConvertShownAsync(MediaToolsService.ConvertFormat.Png));

        public ICommand TrimMediaCommand => new RelayCommand<MediaEntryViewModel>(entry => _ = TrimMediaAsync(entry));

        private bool _converting;

        private async Task ConvertShownAsync(MediaToolsService.ConvertFormat format)
        {
            if (_converting)
                return;

            // claim the guard before the folder dialog opens, so a
            // second click behind the dialog cannot start another run
            _converting = true;

            var images = Items.Where(x => !x.IsVideo).Select(x => x.Item).ToList();
            if (images.Count == 0)
            {
                _converting = false;
                Frontend.ShowMessageBox(Strings.Menu_Media_ConvertNone, MessageBoxImage.Information);
                return;
            }

            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = Strings.Menu_Media_ConvertPickFolder,
                UseDescriptionForTitle = true,
                SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
            };
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK
                || String.IsNullOrEmpty(dialog.SelectedPath))
            {
                _converting = false;
                return;
            }

            try
            {
                var tags = Items.Where(x => x.Tag is not null)
                    .ToDictionary(x => x.Item.FullPath, x => x.Tag!);
                var (converted, failed) = await MediaToolsService.ConvertImagesAsync(
                    images, tags, format, dialog.SelectedPath);
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Media_ConvertDone, converted, failed, dialog.SelectedPath),
                    failed > 0 && converted == 0 ? MessageBoxImage.Error : MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaViewModel::ConvertShown", "Bulk conversion failed");
                App.Logger.WriteException("MediaViewModel::ConvertShown", ex);
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Media_ConvertDone, 0, images.Count, dialog.SelectedPath),
                    MessageBoxImage.Error);
            }
            finally
            {
                _converting = false;
            }
        }

        private bool _trimming;

        private async Task TrimMediaAsync(MediaEntryViewModel? entry)
        {
            if (entry is null || !entry.IsVideo || _trimming)
                return;

            _trimming = true;

            try
            {
                await TrimMediaCoreAsync(entry);
            }
            finally
            {
                _trimming = false;
            }
        }

        private async Task TrimMediaCoreAsync(MediaEntryViewModel entry)
        {

            if (!MediaToolsService.TryParseTime(TrimStartText, out var start)
                || !MediaToolsService.TryParseTime(TrimDurationText, out var duration)
                || duration <= TimeSpan.Zero)
            {
                Frontend.ShowMessageBox(Strings.Menu_Media_TrimInvalidTime, MessageBoxImage.Warning);
                return;
            }

            if (MediaToolsService.FindFfmpeg() is null)
            {
                Frontend.ShowMessageBox(Strings.Menu_Media_TrimNoFfmpeg, MessageBoxImage.Information);
                return;
            }

            var (outputPath, error) = await MediaToolsService.TrimVideoAsync(entry.Item, start, duration);
            if (outputPath is not null)
            {
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Media_TrimDone, outputPath), MessageBoxImage.Information);
                _ = RefreshGalleryAsync();
            }
            else
            {
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Media_TrimFailed, error ?? string.Empty), MessageBoxImage.Error);
            }
        }

        public ICommand RefreshGalleryCommand => new RelayCommand(() => _ = RefreshGalleryAsync());

        public ICommand OpenMediaCommand => new RelayCommand<MediaEntryViewModel>(OpenMedia);

        public ICommand RevealMediaCommand => new RelayCommand<MediaEntryViewModel>(RevealMedia);

        public ICommand DeleteMediaCommand => new RelayCommand<MediaEntryViewModel>(DeleteMedia);

        public async Task RefreshGalleryAsync()
        {
            int generation = ++_loadGeneration;

            // thumbnails of the previous load are no longer wanted
            _thumbnailCancellation?.Cancel();
            _thumbnailCancellation?.Dispose();
            _thumbnailCancellation = new CancellationTokenSource();
            IsLoading = true;
            GalleryStatusText = String.Empty;

            try
            {
                var result = await Task.Run(() => MediaGalleryService.Scan());

                if (generation != _loadGeneration)
                    return;

                _allEntries = result.Items.Select(x => new MediaEntryViewModel(x)).ToList();

                // auto-tag with date + the game from the overlapping
                // recorded session; names resolve in the background
                var tags = await Task.Run(() => MediaToolsService.TagItems(result.Items));
                foreach (var entry in _allEntries)
                {
                    if (tags.TryGetValue(entry.Item.FullPath, out var tag))
                        entry.SetTag(tag);
                }
                _ = ResolveTagNamesAsync(generation, tags);

                RootsText = result.Roots.Count > 0
                    ? String.Format(Strings.Menu_Media_SearchedFolders, String.Join("\n", result.Roots))
                    : Strings.Menu_Media_NoFolders;

                if (result.ErrorMessage is not null)
                    GalleryStatusText = String.Format(Strings.Menu_Media_Error, result.ErrorMessage);
                else if (result.Truncated)
                    GalleryStatusText = String.Format(Strings.Menu_Media_Truncated, result.Items.Count, result.TotalFound);
                else if (result.TotalFound > 0)
                    GalleryStatusText = String.Format(Strings.Menu_Media_Count, result.TotalFound);

                ApplyFilter(generation);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaViewModel::RefreshGalleryAsync", "Failed to load the media gallery");
                App.Logger.WriteException("MediaViewModel::RefreshGalleryAsync", ex);

                if (generation == _loadGeneration)
                    GalleryStatusText = String.Format(Strings.Menu_Media_Error, ex.Message);
            }
            finally
            {
                if (generation == _loadGeneration)
                    IsLoading = false;
            }
        }

        private async Task ResolveTagNamesAsync(int generation, Dictionary<string, MediaTag> tags)
        {
            try
            {
                await MediaToolsService.ResolveGameNamesAsync(tags);
                if (generation != _loadGeneration)
                    return;
                foreach (var entry in _allEntries)
                {
                    if (tags.TryGetValue(entry.Item.FullPath, out var tag))
                        entry.SetTag(tag);
                }
                if (!String.IsNullOrWhiteSpace(_searchText))
                    ApplyFilter(generation);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaViewModel::ResolveTagNames", "Failed to resolve media tag game names");
                App.Logger.WriteException("MediaViewModel::ResolveTagNames", ex);
            }
        }

        private void ApplyFilter() => ApplyFilter(_loadGeneration);

        private void ApplyFilter(int generation)
        {
            Items.Clear();

            foreach (var entry in _allEntries)
            {
                if (_filterIndex == 1 && entry.IsVideo)
                    continue;

                if (_filterIndex == 2 && !entry.IsVideo)
                    continue;

                string search = _searchText.Trim();
                if (search.Length > 0
                    && entry.FileName.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) < 0
                    && entry.TagText.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) < 0)
                    continue;

                Items.Add(entry);
            }

            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(ListVisibility));

            // a new filter pass supersedes the previous thumbnail
            // batch; cancel it instead of decoding off-screen rows
            _thumbnailCancellation?.Cancel();
            _thumbnailCancellation?.Dispose();
            _thumbnailCancellation = new CancellationTokenSource();

            _ = LoadThumbnailsAsync(generation, Items.ToList(), _thumbnailCancellation.Token);
        }

        private async Task LoadThumbnailsAsync(int generation, List<MediaEntryViewModel> entries, CancellationToken cancellationToken)
        {
            // decode a few at a time; the service caches, so re-filtering
            // or refreshing mostly hits the cache
            using var gate = new SemaphoreSlim(4);

            var tasks = entries
                .Where(x => !x.IsVideo)
                .Select(async entry =>
                {
                    try
                    {
                        await gate.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        if (generation != _loadGeneration || cancellationToken.IsCancellationRequested)
                            return;

                        await entry.LoadThumbnailAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // superseded by a newer load/filter pass
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine("MediaViewModel::LoadThumbnailsAsync", $"Failed to load a thumbnail for '{entry.FileName}'");
                        App.Logger.WriteException("MediaViewModel::LoadThumbnailsAsync", ex);
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

            await Task.WhenAll(tasks);
        }

        private void OpenMedia(MediaEntryViewModel? entry)
        {
            if (entry is null)
                return;

            if (!MediaGalleryService.TryOpen(entry.Item, out string? error))
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Media_OpenFailed, error ?? String.Empty),
                    MessageBoxImage.Error);
        }

        private void RevealMedia(MediaEntryViewModel? entry)
        {
            if (entry is null)
                return;

            if (!MediaGalleryService.TryReveal(entry.Item, out string? error))
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Media_RevealFailed, error ?? String.Empty),
                    MessageBoxImage.Error);
        }

        private void DeleteMedia(MediaEntryViewModel? entry)
        {
            if (entry is null)
                return;

            var confirmation = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Media_DeleteConfirm, entry.FileName),
                MessageBoxImage.Warning,
                MessageBoxButton.YesNo,
                MessageBoxResult.No);

            if (confirmation != MessageBoxResult.Yes)
                return;

            if (MediaGalleryService.TryDeleteToRecycleBin(entry.Item, out string? recycleError))
            {
                RemoveEntry(entry);
                return;
            }

            // the Recycle Bin refused (e.g. the file is on a volume
            // without one): permanent deletion only after its own
            // explicit confirmation, never as a silent fallback
            var permanentConfirmation = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Media_DeletePermanentConfirm, entry.FileName, recycleError ?? String.Empty),
                MessageBoxImage.Warning,
                MessageBoxButton.YesNo,
                MessageBoxResult.No);

            if (permanentConfirmation != MessageBoxResult.Yes)
                return;

            if (MediaGalleryService.TryDeletePermanently(entry.Item, out string? deleteError))
            {
                RemoveEntry(entry);
                return;
            }

            Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Media_DeleteFailed, deleteError ?? String.Empty),
                MessageBoxImage.Error);
        }

        private void RemoveEntry(MediaEntryViewModel entry)
        {
            _allEntries.Remove(entry);
            Items.Remove(entry);
            OnPropertyChanged(nameof(EmptyVisibility));
            OnPropertyChanged(nameof(ListVisibility));
        }

        #endregion

        #region Roblox volume

        private readonly DispatcherTimer _audioPollTimer;
        private readonly HashSet<string> _seenSessionIds = new();
        private bool _audioPollInProgress;
        private bool _suppressVolumeApply;
        private DateTime _lastUserVolumeChange = DateTime.MinValue;

        // coalesces slider drags: apply live quickly, persist settings
        // once the user settles
        private readonly DispatcherTimer _volumeApplyTimer;
        private readonly DispatcherTimer _settingsSaveTimer;

        public bool VolumeControlEnabled
        {
            get => App.Settings.Prop.RobloxVolumeControlEnabled;
            set
            {
                if (App.Settings.Prop.RobloxVolumeControlEnabled == value)
                    return;

                App.Settings.Prop.RobloxVolumeControlEnabled = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(VolumeControlEnabled));
                OnPropertyChanged(nameof(VolumeControlsEnabled));

                if (value)
                {
                    // turning it on applies the shown level right away and
                    // to every session that appears from now on
                    _seenSessionIds.Clear();
                    ScheduleVolumeApply();
                }

                _ = RefreshAudioAsync();
            }
        }

        private double _volumePercent = 100;

        /// <summary>Slider value, 0..100.</summary>
        public double VolumePercent
        {
            get => _volumePercent;
            set
            {
                double clamped = Math.Clamp(Math.Round(value), 0, 100);

                if (Math.Abs(_volumePercent - clamped) < 0.01)
                    return;

                _volumePercent = clamped;
                OnPropertyChanged(nameof(VolumePercent));
                OnPropertyChanged(nameof(VolumePercentText));

                if (_suppressVolumeApply)
                    return;

                _lastUserVolumeChange = DateTime.UtcNow;
                ScheduleVolumeApply();

                if (VolumeControlEnabled)
                {
                    App.Settings.Prop.RobloxVolumePercent = clamped;
                    ScheduleSettingsSave();
                }
            }
        }

        public string VolumePercentText => $"{_volumePercent:0}%";

        private bool _isMuted;

        public bool IsMuted
        {
            get => _isMuted;
            set
            {
                if (_isMuted == value)
                    return;

                _isMuted = value;
                OnPropertyChanged(nameof(IsMuted));

                if (_suppressVolumeApply)
                    return;

                _lastUserVolumeChange = DateTime.UtcNow;
                ScheduleVolumeApply();

                if (VolumeControlEnabled)
                {
                    App.Settings.Prop.RobloxVolumeMuted = value;
                    ScheduleSettingsSave();
                }
            }
        }

        private string _audioStatusText = String.Empty;

        public string AudioStatusText
        {
            get => _audioStatusText;
            private set
            {
                _audioStatusText = value ?? String.Empty;
                OnPropertyChanged(nameof(AudioStatusText));
            }
        }

        private bool _hasAudioSession;

        /// <summary>
        /// The slider/mute controls are usable when keeping a desired
        /// level (even with Roblox closed, it applies on next launch) or
        /// when a live session exists to adjust.
        /// </summary>
        public bool VolumeControlsEnabled => VolumeControlEnabled || _hasAudioSession;

        public ICommand RefreshAudioCommand => new RelayCommand(() => _ = RefreshAudioAsync());

        private void ScheduleVolumeApply()
        {
            _volumeApplyTimer.Stop();
            _volumeApplyTimer.Start();
        }

        private void ScheduleSettingsSave()
        {
            _settingsSaveTimer.Stop();
            _settingsSaveTimer.Start();
        }

        private async Task ApplyVolumeAsync()
        {
            float volume = (float)(_volumePercent / 100.0);
            bool muted = _isMuted;

            try
            {
                int applied = await Task.Run(() => RobloxAudioService.TrySetVolume(volume, muted, out _));

                if (applied > 0)
                    await RefreshAudioAsync();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaViewModel::ApplyVolumeAsync", "Failed to set the Roblox volume");
                App.Logger.WriteException("MediaViewModel::ApplyVolumeAsync", ex);
            }
        }

        public async Task RefreshAudioAsync()
        {
            if (_audioPollInProgress)
                return;

            _audioPollInProgress = true;

            try
            {
                var state = await Task.Run(RobloxAudioService.GetState);

                _hasAudioSession = state.HasSession;
                OnPropertyChanged(nameof(VolumeControlsEnabled));

                if (state.ErrorMessage is not null)
                {
                    AudioStatusText = String.Format(Strings.Menu_Media_Volume_StatusError, state.ErrorMessage);
                    return;
                }

                if (!state.IsProcessRunning)
                {
                    _seenSessionIds.Clear();
                    AudioStatusText = Strings.Menu_Media_Volume_StatusNotRunning;
                    return;
                }

                if (!state.HasSession)
                {
                    AudioStatusText = Strings.Menu_Media_Volume_StatusNoSession;
                    return;
                }

                AudioStatusText = String.Format(Strings.Menu_Media_Volume_StatusRunning, state.SessionCount);

                bool hasNewSession = state.SessionInstanceIds.Any(id => !_seenSessionIds.Contains(id));

                _seenSessionIds.Clear();
                foreach (string id in state.SessionInstanceIds)
                    _seenSessionIds.Add(id);

                if (VolumeControlEnabled)
                {
                    // a session that just appeared gets the desired level;
                    // sessions already seen are left alone so changes made
                    // in the Windows volume mixer are not fought
                    if (hasNewSession)
                        ScheduleVolumeApply();

                    return;
                }

                // control off: mirror the live session, unless the user
                // is in the middle of dragging the slider
                if (DateTime.UtcNow - _lastUserVolumeChange < TimeSpan.FromSeconds(2))
                    return;

                _suppressVolumeApply = true;

                try
                {
                    if (state.Volume is float volume)
                        VolumePercent = volume * 100.0;

                    IsMuted = state.IsMuted;
                }
                finally
                {
                    _suppressVolumeApply = false;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MediaViewModel::RefreshAudioAsync", "Failed to read the Roblox volume");
                App.Logger.WriteException("MediaViewModel::RefreshAudioAsync", ex);
                AudioStatusText = String.Format(Strings.Menu_Media_Volume_StatusError, ex.Message);
            }
            finally
            {
                _audioPollInProgress = false;
            }
        }

        #endregion

        public MediaViewModel()
        {
            // start from the persisted desired level; the first audio
            // refresh mirrors the live session instead when the keep-
            // volume control is off
            _volumePercent = Math.Clamp(App.Settings.Prop.RobloxVolumePercent, 0, 100);
            _isMuted = App.Settings.Prop.RobloxVolumeMuted;
            _audioStatusText = Strings.Menu_Media_Volume_StatusChecking;

            _audioPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _audioPollTimer.Tick += (_, _) => _ = RefreshAudioAsync();

            _volumeApplyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
            _volumeApplyTimer.Tick += (_, _) =>
            {
                _volumeApplyTimer.Stop();
                _ = ApplyVolumeAsync();
            };

            _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _settingsSaveTimer.Tick += (_, _) =>
            {
                _settingsSaveTimer.Stop();
                App.Settings.Save();
            };

            _ = RefreshGalleryAsync();
            _ = RefreshAudioAsync();
        }

        /// <summary>Called by the page when it becomes visible.</summary>
        public void OnPageLoaded()
        {
            _audioPollTimer.Start();
            _ = RefreshAudioAsync();
        }

        /// <summary>Called by the page when it leaves the visual tree.</summary>
        public void OnPageUnloaded()
        {
            _audioPollTimer.Stop();
            _volumeApplyTimer.Stop();

            // stop decoding thumbnails for a page nobody sees
            _thumbnailCancellation?.Cancel();

            // flush a pending desired-level save instead of losing it
            if (_settingsSaveTimer.IsEnabled)
            {
                _settingsSaveTimer.Stop();
                App.Settings.Save();
            }
        }
    }
}
