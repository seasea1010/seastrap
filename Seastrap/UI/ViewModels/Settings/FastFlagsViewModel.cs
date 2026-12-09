using System.Windows;
using System.Windows.Input;

using Microsoft.Win32;

using CommunityToolkit.Mvvm.Input;

using Seastrap.Enums.FlagPresets;

namespace Seastrap.UI.ViewModels.Settings
{
    public class FastFlagsViewModel : NotifyPropertyChangedViewModel
    {
        // static on purpose: resetting fires RequestPageReloadEvent, which
        // makes the page throw this view model away and create a new one,
        // so an instance field would lose the snapshot before the user
        // could ever undo the reset
        private static Dictionary<string, object>? _preResetFlags;

        public event EventHandler? RequestPageReloadEvent;
        
        public event EventHandler? OpenFlagEditorEvent;

        private void OpenFastFlagEditor() => OpenFlagEditorEvent?.Invoke(this, EventArgs.Empty);

        public ICommand OpenFastFlagEditorCommand => new RelayCommand(OpenFastFlagEditor);

        public Visibility CanShowFastFlagEditor => App.IsStudioInstalled ? Visibility.Visible : Visibility.Collapsed;

        public bool UseFastFlagManager
        {
            get => App.Settings.Prop.UseFastFlagManager;
            set => App.Settings.Prop.UseFastFlagManager = value;
        }

        public IReadOnlyDictionary<MSAAMode, string?> MSAALevels => FastFlagManager.MSAAModes;

        public MSAAMode SelectedMSAALevel
        {
            get => MSAALevels.FirstOrDefault(x => x.Value == App.FastFlags.GetPreset("Rendering.MSAA")).Key;
            set => App.FastFlags.SetPreset("Rendering.MSAA", MSAALevels[value]);
        }

        public bool FixDisplayScaling
        {
            get => App.FastFlags.GetPreset("Rendering.DisableScaling") == "True";
            set => App.FastFlags.SetPreset("Rendering.DisableScaling", value ? "True" : null);
        }

        public IReadOnlyDictionary<TextureQuality, string?> TextureQualities => FastFlagManager.TextureQualityLevels;

        public TextureQuality SelectedTextureQuality
        {
            get => TextureQualities.Where(x => x.Value == App.FastFlags.GetPreset("Rendering.TextureQuality.Level")).FirstOrDefault().Key;
            set
            {
                if (value == TextureQuality.Default)
                {
                    // clear every key the non-default path sets,
                    // plus the legacy single key
                    App.FastFlags.SetPreset("Rendering.TextureQuality", null);
                    App.FastFlags.SetPreset("Rendering.TextureQuality.OverrideEnabled", null);
                    App.FastFlags.SetPreset("Rendering.TextureQuality.Level", null);
                }
                else
                {
                    App.FastFlags.SetPreset("Rendering.TextureQuality.OverrideEnabled", "True");
                    App.FastFlags.SetPreset("Rendering.TextureQuality.Level", TextureQualities[value]);
                }
            }
        }
        public ICommand ApplyPerformancePresetCommand => new RelayCommand(() => ApplyFlagPreset("Performance"));

        public ICommand ApplyQualityPresetCommand => new RelayCommand(() => ApplyFlagPreset("Quality"));

        public ICommand ResetFlagPresetsCommand => new RelayCommand(() =>
        {
            App.FastFlags.ResetFlagPresets();
            RequestPageReloadEvent?.Invoke(this, EventArgs.Empty);
        });

        private void ApplyFlagPreset(string presetName)
        {
            App.FastFlags.ApplyFlagPreset(presetName);

            // reload the page so the individual preset controls above reflect the new values
            RequestPageReloadEvent?.Invoke(this, EventArgs.Empty);
        }

        #region Import / export

        public ICommand ExportFlagsCommand => new RelayCommand(ExportFlags);

        public ICommand ImportFlagsCommand => new RelayCommand(ImportFlags);

        public ICommand CopyFlagsCommand => new RelayCommand(CopyFlags);

        public ICommand PasteFlagsCommand => new RelayCommand(PasteFlags);

        private static string SerializeFlags() => JsonSerializer.Serialize(App.FastFlags.Prop, new JsonSerializerOptions { WriteIndented = true });

        private void ExportFlags()
        {
            const string LOG_IDENT = "FastFlagsViewModel::ExportFlags";

            var dialog = new SaveFileDialog
            {
                FileName = "ClientAppSettings.json",
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = ".json"
            };

            if (dialog.ShowDialog() != true)
                return;

            try
            {
                File.WriteAllText(dialog.FileName, SerializeFlags());
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to export FastFlags to a file");
                App.Logger.WriteException(LOG_IDENT, ex);

                Frontend.ShowMessageBox(Strings.Menu_FastFlags_ImportExport_ExportFailed, MessageBoxImage.Error);
            }
        }

        private void ImportFlags()
        {
            const string LOG_IDENT = "FastFlagsViewModel::ImportFlags";

            var dialog = new OpenFileDialog
            {
                Filter = "JSON (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = ".json"
            };

            if (dialog.ShowDialog() != true)
                return;

            string json;

            try
            {
                json = File.ReadAllText(dialog.FileName);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the FastFlag file to import");
                App.Logger.WriteException(LOG_IDENT, ex);

                Frontend.ShowMessageBox(Strings.Menu_FastFlags_ImportExport_ImportInvalid, MessageBoxImage.Error);
                return;
            }

            ImportFlagsFromJson(json);
        }

        private void CopyFlags()
        {
            try
            {
                Clipboard.SetText(SerializeFlags());
            }
            catch (Exception ex)
            {
                // the clipboard is a shared resource: another application
                // holding it open makes SetText throw, which must not
                // crash the command handler
                App.Logger.WriteLine("FastFlagsViewModel::CopyFlags", "Failed to copy the flags to the clipboard");
                App.Logger.WriteException("FastFlagsViewModel::CopyFlags", ex);
                return;
            }

            Frontend.ShowMessageBox(Strings.Menu_FastFlagEditor_JsonCopiedToClipboard, MessageBoxImage.Information);
        }

        private void PasteFlags()
        {
            string clipboardText;

            try
            {
                if (!Clipboard.ContainsText())
                {
                    Frontend.ShowMessageBox(Strings.Menu_FastFlags_ImportExport_ImportInvalid, MessageBoxImage.Error);
                    return;
                }

                clipboardText = Clipboard.GetText();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("FastFlagsViewModel::PasteFlags", "Failed to read the flags from the clipboard");
                App.Logger.WriteException("FastFlagsViewModel::PasteFlags", ex);
                return;
            }

            ImportFlagsFromJson(clipboardText);
        }

        /// <summary>
        /// Validate a FastFlag JSON document and apply it through the same
        /// SetValue path the flag editor uses. The whole document is
        /// validated before anything is applied, so an invalid file changes
        /// nothing. Entries whose values are not a bool, number or string
        /// are skipped and counted in the result message.
        /// </summary>
        private void ImportFlagsFromJson(string json)
        {
            const string LOG_IDENT = "FastFlagsViewModel::ImportFlagsFromJson";

            var entries = new List<KeyValuePair<string, string>>();
            int skipped = 0;

            try
            {
                using var document = JsonDocument.Parse(json);

                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new JsonException("Root element is not a JSON object");

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    string? value = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.True => "True",
                        JsonValueKind.False => "False",
                        JsonValueKind.Number => property.Value.GetRawText(),
                        _ => null
                    };

                    // Same shareable-flag gate as share codes: credential,
                    // endpoint and security/integrity flags from an imported
                    // document are never applied.
                    if (value is null || entries.Count >= 1024
                        || !FastFlagShareCode.IsShareableFlag(property.Name, value))
                    {
                        skipped++;
                        continue;
                    }

                    entries.Add(new KeyValuePair<string, string>(property.Name, value));
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to parse FastFlag JSON");
                App.Logger.WriteException(LOG_IDENT, ex);

                Frontend.ShowMessageBox(Strings.Menu_FastFlags_ImportExport_ImportInvalid, MessageBoxImage.Error);
                return;
            }

            foreach (var entry in entries)
                App.FastFlags.SetValue(entry.Key, entry.Value);

            Frontend.ShowMessageBox(
                String.Format(Strings.Menu_FastFlags_ImportExport_ImportResult, entries.Count, skipped),
                MessageBoxImage.Information);

            RequestPageReloadEvent?.Invoke(this, EventArgs.Empty);
        }

        #endregion

        #region Preset suggestion

        private readonly PresetRecommendation _recommendation = MachineSpecs.GetFastFlagRecommendation();

        public Visibility SuggestionVisibility =>
            !App.Settings.Prop.FastFlagSuggestionDismissed && _recommendation != PresetRecommendation.None
                ? Visibility.Visible
                : Visibility.Collapsed;

        public string SuggestionText => String.Format(
            Strings.Menu_FastFlags_Suggestion_Text,
            _recommendation == PresetRecommendation.Performance
                ? Strings.Menu_FastFlags_Presets_Performance_Title
                : Strings.Menu_FastFlags_Presets_Quality_Title);

        public ICommand ApplySuggestionCommand => new RelayCommand(ApplySuggestion);

        public ICommand DismissSuggestionCommand => new RelayCommand(DismissSuggestion);

        private void ApplySuggestion()
        {
            ApplyFlagPreset(_recommendation == PresetRecommendation.Performance ? "Performance" : "Quality");
        }

        private void DismissSuggestion()
        {
            App.Settings.Prop.FastFlagSuggestionDismissed = true;

            OnPropertyChanged(nameof(SuggestionVisibility));
        }

        #endregion

        #region Catalog, share codes, history (items 41-43)

        private string _catalogFilter = String.Empty;
        private List<string>? _catalogEntriesCache;
        private List<string>? _historyEntriesCache;

        public string CatalogFilter
        {
            get => _catalogFilter;
            set
            {
                _catalogFilter = value ?? String.Empty;
                _catalogEntriesCache = null;
                OnPropertyChanged(nameof(CatalogFilter));
                OnPropertyChanged(nameof(CatalogEntries));
                OnPropertyChanged(nameof(CatalogEmptyVisibility));
            }
        }

        // cached: bindings re-read this getter on every layout
        // pass, and DescribeCurrent walks the whole catalog
        public List<string> CatalogEntries => _catalogEntriesCache ??= FastFlagCatalog
            .DescribeCurrent(App.FastFlags.Prop, _catalogFilter)
            .Select(row => $"{row.Entry.Name} = {row.Value}  [{row.Entry.DangerText}]\n{row.Entry.Description}")
            .ToList();

        public Visibility CatalogEmptyVisibility
            => CatalogEntries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        private string _shareCodeInput = String.Empty;

        public string ShareCodeInput
        {
            get => _shareCodeInput;
            set
            {
                _shareCodeInput = value ?? String.Empty;
                OnPropertyChanged(nameof(ShareCodeInput));
            }
        }

        public ICommand CopyShareCodeCommand => new RelayCommand(CopyShareCode);
        public ICommand ImportShareCodeCommand => new RelayCommand(ImportShareCode);

        private void CopyShareCode()
        {
            string code = FastFlagShareCode.Encode(App.FastFlags.Prop);
            ShareCodeInput = code;

            try
            {
                Clipboard.SetText(code);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("FastFlagsViewModel::CopyShareCode", "Failed to copy the share code");
                App.Logger.WriteException("FastFlagsViewModel::CopyShareCode", ex);
                return;
            }

            Frontend.ShowMessageBox(Strings.Menu_FastFlags_ShareCode_Copied, MessageBoxImage.Information);
        }

        private void ImportShareCode()
        {
            string? json = FastFlagShareCode.TryDecode(_shareCodeInput);

            if (json is null)
            {
                Frontend.ShowMessageBox(Strings.Menu_FastFlags_ShareCode_Invalid, MessageBoxImage.Error);
                return;
            }

            // decoded JSON goes through the exact same validated import
            // path as a file/clipboard import
            ImportFlagsFromJson(json);
        }

        private List<FastFlagSnapshot> _historySnapshots = FastFlagHistory.Load();

        public List<string> HistoryEntries => _historyEntriesCache ??= _historySnapshots
            .Select(s => String.Format(
                Strings.Menu_FastFlags_History_EntryLine,
                s.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture),
                s.Flags.Count,
                s.ChangedKeys.Count == 0 ? "-" : String.Join(", ", s.ChangedKeys.Take(6))))
            .ToList();

        public Visibility HistoryEmptyVisibility
            => _historySnapshots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public int SelectedHistoryIndex { get; set; } = -1;

        public ICommand RefreshHistoryCommand => new RelayCommand(RefreshHistory);
        public ICommand RollbackHistoryCommand => new RelayCommand(RollbackHistory);
        public ICommand ClearHistoryCommand => new RelayCommand(ClearHistory);

        private void RefreshHistory()
        {
            _historySnapshots = FastFlagHistory.Load();
            _historyEntriesCache = null;
            _catalogEntriesCache = null;
            SelectedHistoryIndex = _historySnapshots.Count > 0 ? 0 : -1;
            OnPropertyChanged(nameof(HistoryEntries));
            OnPropertyChanged(nameof(HistoryEmptyVisibility));
            OnPropertyChanged(nameof(SelectedHistoryIndex));
            OnPropertyChanged(nameof(CatalogEntries));
            OnPropertyChanged(nameof(CatalogEmptyVisibility));
        }

        private void RollbackHistory()
        {
            if (SelectedHistoryIndex < 0 || SelectedHistoryIndex >= _historySnapshots.Count)
                return;

            var snapshot = _historySnapshots[SelectedHistoryIndex];

            var result = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_FastFlags_History_ConfirmRollback,
                    snapshot.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture),
                    snapshot.Flags.Count),
                MessageBoxImage.Question, MessageBoxButton.YesNo, MessageBoxResult.No);

            if (result != MessageBoxResult.Yes)
                return;

            App.FastFlags.Prop = snapshot.Flags.ToDictionary(
                pair => pair.Key, pair => (object)pair.Value);

            Frontend.ShowMessageBox(Strings.Menu_FastFlags_History_RolledBack, MessageBoxImage.Information);
            RequestPageReloadEvent?.Invoke(this, EventArgs.Empty);
        }

        private void ClearHistory()
        {
            var result = Frontend.ShowMessageBox(
                Strings.Menu_FastFlags_History_ConfirmClear,
                MessageBoxImage.Question, MessageBoxButton.YesNo, MessageBoxResult.No);

            if (result != MessageBoxResult.Yes)
                return;

            FastFlagHistory.Clear();
            RefreshHistory();
        }

        #endregion

        public bool ResetConfiguration
        {
            get => _preResetFlags is not null;

            set
            {
                if (value)
                {
                    if (_preResetFlags is not null)
                        return;

                    _preResetFlags = new(App.FastFlags.Prop);
                    App.FastFlags.Prop.Clear();
                }
                else
                {
                    // no snapshot: nothing to restore, and assigning
                    // null would wipe the live flag store
                    if (_preResetFlags is null)
                    {
                        OnPropertyChanged(nameof(ResetConfiguration));
                        return;
                    }

                    App.FastFlags.Prop = _preResetFlags;
                    _preResetFlags = null;
                }

                RequestPageReloadEvent?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
