using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>One saved profile in the profile list.</summary>
    public class PerGameFastFlagProfileRow : NotifyPropertyChangedViewModel
    {
        private bool _enabled;
        private bool _suppressToggle;

        /// <summary>Raised when the user flips the enabled toggle (not on refresh).</summary>
        public event EventHandler<bool>? EnabledToggled;

        public long PlaceId { get; }
        public string GameName { get; }
        public int FlagCount { get; }
        public DateTime UpdatedUtc { get; }

        public string DisplayName => String.IsNullOrWhiteSpace(GameName)
            ? String.Format(Strings.Menu_PerGameFastFlags_PlaceIdValue, PlaceId)
            : GameName;

        public string DetailText => String.Format(
            Strings.Menu_PerGameFastFlags_ProfileDetail,
            PlaceId,
            FlagCount);

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                    return;

                _enabled = value;
                OnPropertyChanged(nameof(Enabled));

                if (!_suppressToggle)
                    EnabledToggled?.Invoke(this, value);
            }
        }

        public PerGameFastFlagProfileRow(PerGameFastFlagProfile profile)
        {
            PlaceId = profile.PlaceId;
            GameName = profile.GameName;
            FlagCount = profile.Flags.Count;
            UpdatedUtc = profile.UpdatedUtc;
            _suppressToggle = true;
            _enabled = profile.Enabled;
            _suppressToggle = false;
        }

        /// <summary>Set the toggle without raising <see cref="EnabledToggled"/> (revert on failure).</summary>
        public void SetEnabledSilently(bool enabled)
        {
            _suppressToggle = true;
            Enabled = enabled;
            _suppressToggle = false;
        }
    }

    /// <summary>
    /// A game the user can pick a profile for, from favorites and/or
    /// play history. History entries carry no name, so the name comes
    /// from a favorite or an existing profile when available.
    /// </summary>
    public class PerGameFastFlagCandidateRow
    {
        public long PlaceId { get; }
        public string GameName { get; }
        public string SourceText { get; }

        public string DisplayName => String.IsNullOrWhiteSpace(GameName)
            ? String.Format(Strings.Menu_PerGameFastFlags_PlaceIdValue, PlaceId)
            : GameName;

        public string DetailText => SourceText;

        public PerGameFastFlagCandidateRow(long placeId, string gameName, string sourceText)
        {
            PlaceId = placeId;
            GameName = gameName ?? string.Empty;
            SourceText = sourceText ?? string.Empty;
        }
    }

    /// <summary>One editable flag row; IsRemoval means "remove the global flag for this game".</summary>
    public class PerGameFastFlagFlagRow : NotifyPropertyChangedViewModel
    {
        private string _key = string.Empty;
        private string _value = string.Empty;
        private bool _isRemoval;

        public string Key
        {
            get => _key;
            set
            {
                _key = value ?? string.Empty;
                OnPropertyChanged(nameof(Key));
            }
        }

        public string Value
        {
            get => _value;
            set
            {
                _value = value ?? string.Empty;
                OnPropertyChanged(nameof(Value));
            }
        }

        public bool IsRemoval
        {
            get => _isRemoval;
            set
            {
                _isRemoval = value;
                OnPropertyChanged(nameof(IsRemoval));
            }
        }

        public PerGameFastFlagFlagRow()
        {
        }

        public PerGameFastFlagFlagRow(string key, string? value)
        {
            _key = key;
            _value = value ?? string.Empty;
            _isRemoval = value is null;
        }
    }

    /// <summary>
    /// Editor for per-game FastFlag profiles: pick a game from
    /// favorites/history or type a place id (or game URL), then edit
    /// its flags as validated rows or as JSON. All persistence and
    /// validation go through PerGameFastFlagService; this view model
    /// only holds editor state and turns service errors into messages.
    /// </summary>
    public class PerGameFastFlagsViewModel : NotifyPropertyChangedViewModel, IDisposable
    {
        private PerGameFastFlagProfileRow? _selectedProfile;
        private PerGameFastFlagCandidateRow? _selectedCandidate;
        private string _placeIdText = string.Empty;
        private string _gameName = string.Empty;
        private bool _isEnabled = true;
        private bool _useJsonMode;
        private string _jsonText = "{}";
        private string _statusMessage = string.Empty;
        private string _validationMessage = string.Empty;
        private bool _isBusy;
        private bool _loadingEditor;
        private bool _disposed;

        public ObservableCollection<PerGameFastFlagProfileRow> Profiles { get; } = new();
        public ObservableCollection<PerGameFastFlagCandidateRow> Candidates { get; } = new();
        public ObservableCollection<PerGameFastFlagFlagRow> FlagRows { get; } = new();

        public bool HasProfiles => Profiles.Count > 0;
        public bool HasCandidates => Candidates.Count > 0;

        public PerGameFastFlagProfileRow? SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                _selectedProfile = value;
                OnPropertyChanged(nameof(SelectedProfile));

                if (value is not null && !_loadingEditor)
                    LoadProfileIntoEditor(value.PlaceId);
            }
        }

        public PerGameFastFlagCandidateRow? SelectedCandidate
        {
            get => _selectedCandidate;
            set
            {
                _selectedCandidate = value;
                OnPropertyChanged(nameof(SelectedCandidate));

                if (value is not null && !_loadingEditor)
                    LoadCandidateIntoEditor(value);
            }
        }

        public string PlaceIdText
        {
            get => _placeIdText;
            set
            {
                _placeIdText = value ?? string.Empty;
                OnPropertyChanged(nameof(PlaceIdText));
            }
        }

        public string GameName
        {
            get => _gameName;
            set
            {
                _gameName = value ?? string.Empty;
                OnPropertyChanged(nameof(GameName));
            }
        }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                _isEnabled = value;
                OnPropertyChanged(nameof(IsEnabled));
            }
        }

        /// <summary>
        /// Row editor vs JSON editor. Switching to JSON serialises the
        /// rows; switching back parses the JSON (and stays in JSON mode
        /// with an error message when it does not validate).
        /// </summary>
        public bool UseJsonMode
        {
            get => _useJsonMode;
            set
            {
                if (_useJsonMode == value)
                    return;

                if (value)
                {
                    if (TryCollectFlagsFromRows(out var flags, out var errors))
                    {
                        JsonText = PerGameFastFlagService.SerializeFlagsJson(flags);
                        ValidationMessage = string.Empty;
                    }
                    else
                    {
                        // still show the JSON editor, seeded from the
                        // raw rows, so the user can fix it there
                        JsonText = PerGameFastFlagService.SerializeFlagsJson(RawFlagsFromRows());
                        ValidationMessage = String.Join("\n", errors);
                    }
                }
                else
                {
                    if (!PerGameFastFlagService.TryParseFlagsJson(JsonText, out var flags, out var errors))
                    {
                        ValidationMessage = String.Format(
                            Strings.Menu_PerGameFastFlags_StatusInvalid,
                            String.Join("\n", errors));
                        OnPropertyChanged(nameof(UseJsonMode));
                        return;
                    }

                    SetFlagRows(flags);
                    ValidationMessage = string.Empty;
                }

                _useJsonMode = value;
                OnPropertyChanged(nameof(UseJsonMode));
            }
        }

        public string JsonText
        {
            get => _jsonText;
            set
            {
                _jsonText = value ?? string.Empty;
                OnPropertyChanged(nameof(JsonText));
            }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            set
            {
                _statusMessage = value ?? string.Empty;
                OnPropertyChanged(nameof(StatusMessage));
            }
        }

        public string ValidationMessage
        {
            get => _validationMessage;
            set
            {
                _validationMessage = value ?? string.Empty;
                OnPropertyChanged(nameof(ValidationMessage));
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                _isBusy = value;
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(IsNotBusy));
            }
        }

        public bool IsNotBusy => !_isBusy;

        public ICommand RefreshCommand { get; }
        public ICommand NewProfileCommand { get; }
        public ICommand SaveProfileCommand { get; }
        public ICommand DeleteProfileCommand { get; }
        public ICommand AddFlagRowCommand { get; }
        public ICommand RemoveFlagRowCommand { get; }
        public ICommand ValidateCommand { get; }
        public ICommand CopyGlobalFlagsCommand { get; }
        public ICommand ResolveNameCommand { get; }

        private readonly Dispatcher? _dispatcher;
        private int _candidatesGeneration;

        public PerGameFastFlagsViewModel()
        {
            _dispatcher = Application.Current?.Dispatcher;

            RefreshCommand = new RelayCommand(Refresh);
            NewProfileCommand = new RelayCommand(NewProfile);
            SaveProfileCommand = new RelayCommand(SaveProfile);
            DeleteProfileCommand = new RelayCommand(DeleteProfile);
            AddFlagRowCommand = new RelayCommand(() => FlagRows.Add(new PerGameFastFlagFlagRow()));
            RemoveFlagRowCommand = new RelayCommand<PerGameFastFlagFlagRow>(row =>
            {
                if (row is not null)
                    FlagRows.Remove(row);
            });
            ValidateCommand = new RelayCommand(ValidateEditor);
            CopyGlobalFlagsCommand = new RelayCommand(CopyGlobalFlags);
            ResolveNameCommand = new AsyncRelayCommand(ResolveNameAsync);

            PerGameFastFlagService.ProfilesChanged += OnProfilesChanged;
            Refresh();
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            PerGameFastFlagService.ProfilesChanged -= OnProfilesChanged;
        }

        private void OnProfilesChanged(object? sender, EventArgs e)
        {
            // our own saves already refresh; this covers changes made
            // elsewhere in the process without disturbing the editor.
            // The event can arrive on a background thread (launch
            // path), while RefreshProfiles touches bound collections.
            if (_disposed)
                return;

            if (_dispatcher is not null && !_dispatcher.CheckAccess())
            {
                if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (!_disposed)
                            RefreshProfiles(keepSelection: true);
                    });

                return;
            }

            RefreshProfiles(keepSelection: true);
        }

        public void Refresh()
        {
            RefreshProfiles(keepSelection: true);
            RefreshCandidates();
            ShowPendingRecoveryWarning();
        }

        private void RefreshProfiles(bool keepSelection)
        {
            long? selectedPlaceId = keepSelection ? _selectedProfile?.PlaceId : null;

            try
            {
                var profiles = PerGameFastFlagService.GetProfiles();

                _loadingEditor = true;
                Profiles.Clear();

                foreach (var profile in profiles)
                {
                    var row = new PerGameFastFlagProfileRow(profile);
                    row.EnabledToggled += OnRowEnabledToggled;
                    Profiles.Add(row);
                }

                _selectedProfile = selectedPlaceId is long placeId
                    ? Profiles.FirstOrDefault(x => x.PlaceId == placeId)
                    : null;
                OnPropertyChanged(nameof(SelectedProfile));
                OnPropertyChanged(nameof(HasProfiles));
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
            finally
            {
                _loadingEditor = false;
            }
        }

        private void RefreshCandidates()
        {
            // history reads take an inter-process lock and can take
            // seconds; build the rows off the UI thread and apply
            // them back on it (generation-guarded)
            int generation = ++_candidatesGeneration;
            var profileNames = Profiles
                .Where(x => !String.IsNullOrWhiteSpace(x.GameName))
                .GroupBy(x => x.PlaceId)
                .ToDictionary(x => x.Key, x => x.First().GameName);

            _ = RefreshCandidatesAsync(generation, profileNames);
        }

        private async Task RefreshCandidatesAsync(
            int generation, Dictionary<long, string> profileNames)
        {
            List<PerGameFastFlagCandidateRow> rows;

            try
            {
                rows = await Task.Run(() => BuildCandidateRows(profileNames));
            }
            catch (Exception ex)
            {
                if (generation == _candidatesGeneration && !_disposed)
                    ReportFailure(ex);

                return;
            }

            if (generation != _candidatesGeneration || _disposed)
                return;

            _loadingEditor = true;
            Candidates.Clear();

            foreach (var row in rows)
                Candidates.Add(row);

            _selectedCandidate = null;
            OnPropertyChanged(nameof(SelectedCandidate));
            OnPropertyChanged(nameof(HasCandidates));
            _loadingEditor = false;
        }

        private static List<PerGameFastFlagCandidateRow> BuildCandidateRows(
            Dictionary<long, string> profileNames)
        {
            var names = new Dictionary<long, string>();
            var sources = new Dictionary<long, (bool Favorite, DateTime? LastPlayed)>();

            foreach (var favorite in App.Favorites.Favorites)
            {
                if (favorite.PlaceId <= 0)
                    continue;

                if (!String.IsNullOrWhiteSpace(favorite.Name))
                    names[favorite.PlaceId] = favorite.Name;

                sources[favorite.PlaceId] = (true, sources.TryGetValue(favorite.PlaceId, out var s) ? s.LastPlayed : null);
            }

            foreach (var entry in ActivityHistoryManager.GetEntries())
            {
                if (entry.PlaceId <= 0)
                    continue;

                // entries are newest first, so the first sighting
                // of a place is its most recent session
                if (sources.TryGetValue(entry.PlaceId, out var existing))
                {
                    if (existing.LastPlayed is null)
                        sources[entry.PlaceId] = (existing.Favorite, entry.TimeJoined);
                }
                else
                {
                    sources[entry.PlaceId] = (false, entry.TimeJoined);
                }
            }

            // existing profiles lend their cached names to
            // history-only candidates
            foreach (var pair in profileNames)
            {
                if (!names.ContainsKey(pair.Key))
                    names[pair.Key] = pair.Value;
            }

            var rows = new List<PerGameFastFlagCandidateRow>();

            foreach (var pair in sources
                .OrderByDescending(x => x.Value.LastPlayed ?? DateTime.MinValue)
                .ThenBy(x => names.TryGetValue(x.Key, out string? n) ? n : string.Empty, StringComparer.CurrentCultureIgnoreCase))
            {
                string sourceText;

                if (pair.Value.Favorite && pair.Value.LastPlayed is DateTime played)
                    sourceText = String.Format(Strings.Menu_PerGameFastFlags_SourceBoth, played);
                else if (pair.Value.Favorite)
                    sourceText = Strings.Menu_PerGameFastFlags_SourceFavorite;
                else
                    sourceText = String.Format(Strings.Menu_PerGameFastFlags_SourceHistory, pair.Value.LastPlayed ?? DateTime.MinValue);

                rows.Add(new PerGameFastFlagCandidateRow(
                    pair.Key,
                    names.TryGetValue(pair.Key, out string? name) ? name : string.Empty,
                    sourceText));
            }

            return rows;
        }

        private void ShowPendingRecoveryWarning()
        {
            try
            {
                var pending = PerGameFastFlagService.GetPendingRecovery();

                if (pending is null)
                    return;

                StatusMessage = pending.IsCorrupt
                    ? Strings.Menu_PerGameFastFlags_PendingRecoveryCorrupt
                    : String.Format(
                        Strings.Menu_PerGameFastFlags_PendingRecovery,
                        String.IsNullOrWhiteSpace(pending.GameName)
                            ? String.Format(Strings.Menu_PerGameFastFlags_PlaceIdValue, pending.PlaceId)
                            : pending.GameName);
            }
            catch
            {
                // the warning is advisory only
            }
        }

        private void OnRowEnabledToggled(object? sender, bool enabled)
        {
            if (sender is not PerGameFastFlagProfileRow row)
                return;

            try
            {
                PerGameFastFlagService.SetProfileEnabled(row.PlaceId, enabled);

                if (_selectedProfile?.PlaceId == row.PlaceId)
                    IsEnabled = enabled;

                StatusMessage = String.Format(
                    enabled
                        ? Strings.Menu_PerGameFastFlags_StatusEnabled
                        : Strings.Menu_PerGameFastFlags_StatusDisabled,
                    row.DisplayName);
            }
            catch (Exception ex)
            {
                row.SetEnabledSilently(!enabled);
                ReportFailure(ex);
            }
        }

        private void LoadProfileIntoEditor(long placeId)
        {
            try
            {
                if (!PerGameFastFlagService.TryGetProfile(placeId, out var profile) || profile is null)
                    return;

                _loadingEditor = true;
                PlaceIdText = profile.PlaceId.ToString(CultureInfo.InvariantCulture);
                GameName = profile.GameName;
                IsEnabled = profile.Enabled;
                SetFlagRows(profile.Flags);
                JsonText = PerGameFastFlagService.SerializeFlagsJson(profile.Flags);
                ValidationMessage = string.Empty;
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
            finally
            {
                _loadingEditor = false;
            }
        }

        private void LoadCandidateIntoEditor(PerGameFastFlagCandidateRow candidate)
        {
            // a candidate that already has a profile edits that profile;
            // otherwise it starts a new one with the cached name
            var existing = Profiles.FirstOrDefault(x => x.PlaceId == candidate.PlaceId);

            if (existing is not null)
            {
                SelectedProfile = existing;
                return;
            }

            _loadingEditor = true;
            _selectedProfile = null;
            OnPropertyChanged(nameof(SelectedProfile));
            PlaceIdText = candidate.PlaceId.ToString(CultureInfo.InvariantCulture);
            GameName = candidate.GameName;
            IsEnabled = true;
            SetFlagRows(new Dictionary<string, string?>());
            JsonText = "{}";
            ValidationMessage = string.Empty;
            _loadingEditor = false;
        }

        private void NewProfile()
        {
            _loadingEditor = true;
            _selectedProfile = null;
            _selectedCandidate = null;
            OnPropertyChanged(nameof(SelectedProfile));
            OnPropertyChanged(nameof(SelectedCandidate));
            PlaceIdText = string.Empty;
            GameName = string.Empty;
            IsEnabled = true;
            SetFlagRows(new Dictionary<string, string?>());
            JsonText = "{}";
            ValidationMessage = string.Empty;
            StatusMessage = string.Empty;
            _loadingEditor = false;
        }

        private void SetFlagRows(IReadOnlyDictionary<string, string?> flags)
        {
            FlagRows.Clear();

            foreach (var pair in flags.OrderBy(x => x.Key, StringComparer.Ordinal))
                FlagRows.Add(new PerGameFastFlagFlagRow(pair.Key, pair.Value));

            if (FlagRows.Count == 0)
                FlagRows.Add(new PerGameFastFlagFlagRow());
        }

        private Dictionary<string, string?> RawFlagsFromRows()
        {
            var flags = new Dictionary<string, string?>(StringComparer.Ordinal);

            foreach (var row in FlagRows)
            {
                string key = row.Key.Trim();

                if (key.Length == 0)
                    continue;

                flags[key] = row.IsRemoval ? null : row.Value;
            }

            return flags;
        }

        private bool TryCollectFlagsFromRows(out Dictionary<string, string?> flags, out IReadOnlyList<string> errors)
        {
            flags = new Dictionary<string, string?>(StringComparer.Ordinal);
            var errorList = new List<string>();

            foreach (var row in FlagRows)
            {
                string key = row.Key.Trim();
                bool blank = key.Length == 0 && String.IsNullOrWhiteSpace(row.Value) && !row.IsRemoval;

                if (blank)
                    continue;

                if (key.Length == 0)
                {
                    errorList.Add(Strings.Menu_PerGameFastFlags_ValidationEmptyFlagName);
                    continue;
                }

                if (flags.ContainsKey(key))
                {
                    errorList.Add(String.Format(Strings.Menu_PerGameFastFlags_ValidationDuplicateFlag, key));
                    continue;
                }

                // bool/int values tolerate stray spaces from typing;
                // string values are kept verbatim
                string value = row.Value;
                if (key.StartsWith("FFlag", StringComparison.Ordinal)
                    || key.StartsWith("DFFlag", StringComparison.Ordinal)
                    || key.StartsWith("SFFlag", StringComparison.Ordinal)
                    || key.StartsWith("FInt", StringComparison.Ordinal)
                    || key.StartsWith("DFInt", StringComparison.Ordinal)
                    || key.StartsWith("SFInt", StringComparison.Ordinal))
                {
                    value = value.Trim();
                }

                flags[key] = row.IsRemoval ? null : value;
            }

            errorList.AddRange(PerGameFastFlagService.ValidateFlags(flags));
            errors = errorList;

            if (errorList.Count > 0)
                return false;

            flags = PerGameFastFlagService.CanonicalizeFlags(flags);
            return true;
        }

        private bool TryCollectEditorFlags(out Dictionary<string, string?> flags)
        {
            if (UseJsonMode)
            {
                if (PerGameFastFlagService.TryParseFlagsJson(JsonText, out flags, out var errors))
                {
                    ValidationMessage = string.Empty;
                    return true;
                }

                ValidationMessage = String.Format(
                    Strings.Menu_PerGameFastFlags_StatusInvalid,
                    String.Join("\n", errors));
                return false;
            }

            if (TryCollectFlagsFromRows(out flags, out var rowErrors))
            {
                ValidationMessage = string.Empty;
                return true;
            }

            ValidationMessage = String.Format(
                Strings.Menu_PerGameFastFlags_StatusInvalid,
                String.Join("\n", rowErrors));
            return false;
        }

        private void ValidateEditor()
        {
            if (TryCollectEditorFlags(out var flags))
            {
                StatusMessage = String.Format(Strings.Menu_PerGameFastFlags_StatusValid, flags.Count);
            }
        }

        private void SaveProfile()
        {
            if (!RobloxPlaceInfo.TryParsePlaceId(PlaceIdText, out long placeId))
            {
                ValidationMessage = Strings.Menu_PerGameFastFlags_InvalidPlaceId;
                return;
            }

            if (!TryCollectEditorFlags(out var flags))
                return;

            try
            {
                // overwriting a different existing profile (typed a
                // place id that already has one) needs confirmation;
                // saving the profile loaded in the editor does not
                if (_selectedProfile?.PlaceId != placeId
                    && PerGameFastFlagService.TryGetProfile(placeId, out var existing)
                    && existing is not null)
                {
                    string display = String.IsNullOrWhiteSpace(existing.GameName)
                        ? String.Format(Strings.Menu_PerGameFastFlags_PlaceIdValue, placeId)
                        : existing.GameName;

                    if (Frontend.ShowMessageBox(
                            String.Format(Strings.Menu_PerGameFastFlags_ConfirmOverwrite, display),
                            MessageBoxImage.Warning, MessageBoxButton.YesNo, MessageBoxResult.No)
                        != MessageBoxResult.Yes)
                        return;
                }

                var saved = PerGameFastFlagService.SaveProfile(new PerGameFastFlagProfile
                {
                    PlaceId = placeId,
                    GameName = GameName.Trim(),
                    Enabled = IsEnabled,
                    Flags = flags
                });

                // normalise the editor to what was actually stored
                // (canonical values, sanitised name) and select the row
                _loadingEditor = true;
                PlaceIdText = saved.PlaceId.ToString(CultureInfo.InvariantCulture);
                GameName = saved.GameName;
                SetFlagRows(saved.Flags);
                JsonText = PerGameFastFlagService.SerializeFlagsJson(saved.Flags);
                _loadingEditor = false;

                RefreshProfiles(keepSelection: false);
                _loadingEditor = true;
                _selectedProfile = Profiles.FirstOrDefault(x => x.PlaceId == saved.PlaceId);
                OnPropertyChanged(nameof(SelectedProfile));
                _loadingEditor = false;

                StatusMessage = String.Format(
                    Strings.Menu_PerGameFastFlags_StatusSaved,
                    String.IsNullOrWhiteSpace(saved.GameName)
                        ? String.Format(Strings.Menu_PerGameFastFlags_PlaceIdValue, saved.PlaceId)
                        : saved.GameName);
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }

        private void DeleteProfile()
        {
            if (!RobloxPlaceInfo.TryParsePlaceId(PlaceIdText, out long placeId))
            {
                ValidationMessage = Strings.Menu_PerGameFastFlags_InvalidPlaceId;
                return;
            }

            string deleteDisplay = _selectedProfile?.PlaceId == placeId
                ? _selectedProfile.DisplayName
                : String.Format(Strings.Menu_PerGameFastFlags_PlaceIdValue, placeId);

            if (Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_PerGameFastFlags_ConfirmDelete, deleteDisplay),
                    MessageBoxImage.Warning, MessageBoxButton.YesNo, MessageBoxResult.No)
                != MessageBoxResult.Yes)
                return;

            try
            {
                if (PerGameFastFlagService.DeleteProfile(placeId))
                {
                    StatusMessage = String.Format(
                        Strings.Menu_PerGameFastFlags_StatusDeleted,
                        String.Format(Strings.Menu_PerGameFastFlags_PlaceIdValue, placeId));
                    NewProfile();
                    RefreshProfiles(keepSelection: false);
                }
                else
                {
                    StatusMessage = Strings.Menu_PerGameFastFlags_StatusNothingToDelete;
                }
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }

        private void CopyGlobalFlags()
        {
            try
            {
                var flags = new Dictionary<string, string?>(StringComparer.Ordinal);
                int skipped = 0;

                foreach (var pair in App.FastFlags.Prop)
                {
                    if (pair.Value is null)
                    {
                        skipped++;
                        continue;
                    }

                    var single = new Dictionary<string, string?> { { pair.Key, pair.Value.ToString() } };

                    if (PerGameFastFlagService.ValidateFlags(single).Count > 0)
                    {
                        skipped++;
                        continue;
                    }

                    flags[pair.Key] = PerGameFastFlagService.CanonicalizeFlags(single)[pair.Key];
                }

                SetFlagRows(flags);
                JsonText = PerGameFastFlagService.SerializeFlagsJson(flags);
                ValidationMessage = string.Empty;
                StatusMessage = String.Format(Strings.Menu_PerGameFastFlags_StatusGlobalCopied, flags.Count, skipped);
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
            }
        }

        private async Task ResolveNameAsync()
        {
            if (!RobloxPlaceInfo.TryParsePlaceId(PlaceIdText, out long placeId))
            {
                ValidationMessage = Strings.Menu_PerGameFastFlags_InvalidPlaceId;
                return;
            }

            IsBusy = true;

            try
            {
                var info = await RobloxPlaceInfo.ResolveAsync(placeId);

                // the editor moved to another game meanwhile: do not
                // stamp this game's name onto it
                if (!RobloxPlaceInfo.TryParsePlaceId(PlaceIdText, out long currentPlaceId)
                    || currentPlaceId != placeId)
                    return;

                GameName = info.Name;
                StatusMessage = String.Format(Strings.Menu_PerGameFastFlags_StatusNameResolved, info.Name);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("PerGameFastFlagsViewModel::ResolveNameAsync", $"Failed to resolve the name for place {placeId}");
                App.Logger.WriteException("PerGameFastFlagsViewModel::ResolveNameAsync", ex);
                StatusMessage = Strings.Menu_PerGameFastFlags_StatusNameResolveFailed;
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ReportFailure(Exception ex)
        {
            App.Logger.WriteLine("PerGameFastFlagsViewModel", "Per-game FastFlag operation failed");
            App.Logger.WriteException("PerGameFastFlagsViewModel", ex);
            StatusMessage = String.Format(Strings.Menu_PerGameFastFlags_OperationFailed, ex.Message);
        }
    }
}
