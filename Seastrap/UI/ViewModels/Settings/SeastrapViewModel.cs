using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.Win32;

using System.Text.Json;
using System.Text.Json.Nodes;

using Seastrap.UI.Elements.Dialogs;

using FontFamily = System.Windows.Media.FontFamily;

namespace Seastrap.UI.ViewModels.Settings
{
    public class FontFamilyEntryViewModel : NotifyPropertyChangedViewModel
    {
        /// <summary>
        /// The family name that gets stored in settings. Empty means the
        /// default font.
        /// </summary>
        public string Name { get; }

        public string DisplayName { get; }

        private FontFamily? _previewFontFamily;
        private bool _previewFontFamilyResolved;

        /// <summary>
        /// The font family used to render this entry in the picker, resolved
        /// lazily through FontHelper so downloaded Google Fonts families
        /// (which are file-based) render too. Null for the "default" entry
        /// and when the family cannot be resolved, which makes the entry
        /// render in the normal UI font.
        /// </summary>
        public FontFamily? PreviewFontFamily
        {
            get
            {
                if (!_previewFontFamilyResolved)
                {
                    _previewFontFamilyResolved = true;

                    try
                    {
                        _previewFontFamily = FontHelper.ResolveFontFamily(Name);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine("FontFamilyEntryViewModel::PreviewFontFamily", $"Failed to resolve a preview font for '{Name}'");
                        App.Logger.WriteException("FontFamilyEntryViewModel::PreviewFontFamily", ex);

                        _previewFontFamily = null;
                    }
                }

                return _previewFontFamily;
            }
        }

        public FontFamilyEntryViewModel(string name, string displayName)
        {
            Name = name;
            DisplayName = displayName;
        }
    }

    public class SeastrapViewModel : NotifyPropertyChangedViewModel
    {
        public SeastrapViewModel()
        {
            RefreshFontFamilies();
            RefreshGistBackupInfo();
        }

        public WebEnvironment[] WebEnvironments => Enum.GetValues<WebEnvironment>();

        private bool _autoUpdateEnabled = App.Settings.Prop.AutoUpdateEnabled;

        // generation of the latest enable attempt; turning the
        // toggle off (or starting a newer attempt) bumps it so a
        // late verification result cannot switch updates back on
        private int _autoUpdateGeneration;
        private bool _autoUpdateVerifying;

        public bool AutoUpdateToggleEnabled => !_autoUpdateVerifying;

        public bool AutoUpdateEnabled
        {
            get => _autoUpdateEnabled;
            set
            {
                if (value == _autoUpdateEnabled)
                    return;

                if (value)
                {
                    _autoUpdateEnabled = true;
                    OnPropertyChanged(nameof(AutoUpdateEnabled));
                    _ = EnableAutoUpdateAsync(++_autoUpdateGeneration);
                }
                else
                {
                    DisableAutoUpdate();
                }
            }
        }

        private async Task EnableAutoUpdateAsync(int generation)
        {
            _autoUpdateVerifying = true;
            OnPropertyChanged(nameof(AutoUpdateToggleEnabled));

            try
            {
                var dialog = new UpdatePasswordDialog();
                dialog.ShowDialog();

                if (generation != _autoUpdateGeneration)
                    return;

                if (dialog.Result != MessageBoxResult.OK)
                {
                    _autoUpdateEnabled = false;
                    OnPropertyChanged(nameof(AutoUpdateEnabled));
                    return;
                }

                var verification = await UpdateManager.VerifyPasswordAsync(dialog.Password);

                // turned off (or superseded) while verifying: the
                // stale result must not re-enable anything
                if (generation != _autoUpdateGeneration)
                    return;

                if (verification == UpdateManager.PasswordVerificationResult.Verified)
                {
                    UpdateManager.StorePassword(dialog.Password);
                    App.Settings.Prop.AutoUpdateEnabled = true;
                    App.Settings.Save();
                    UpdateManager.Initialize();
                }
                else if (verification == UpdateManager.PasswordVerificationResult.WrongPassword)
                {
                    _autoUpdateEnabled = false;
                    OnPropertyChanged(nameof(AutoUpdateEnabled));
                    Frontend.ShowMessageBox(Strings.Dialog_UpdatePassword_WrongPassword, MessageBoxImage.Error);
                }
                else
                {
                    _autoUpdateEnabled = false;
                    OnPropertyChanged(nameof(AutoUpdateEnabled));
                    Frontend.ShowMessageBox(Strings.Dialog_UpdatePassword_ConnectionFailed, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::EnableAutoUpdateAsync", "Failed to enable automatic updates");
                App.Logger.WriteException("SeastrapViewModel::EnableAutoUpdateAsync", ex);

                if (generation != _autoUpdateGeneration)
                    return;

                _autoUpdateEnabled = false;
                OnPropertyChanged(nameof(AutoUpdateEnabled));
                Frontend.ShowMessageBox(Strings.Dialog_UpdatePassword_ConnectionFailed, MessageBoxImage.Error);
            }
            finally
            {
                if (generation == _autoUpdateGeneration)
                {
                    _autoUpdateVerifying = false;
                    OnPropertyChanged(nameof(AutoUpdateToggleEnabled));
                }
            }
        }

        private void DisableAutoUpdate()
        {
            // invalidate any verification still in flight
            _autoUpdateGeneration++;
            _autoUpdateVerifying = false;
            OnPropertyChanged(nameof(AutoUpdateToggleEnabled));

            App.Settings.Prop.AutoUpdateEnabled = false;
            UpdateManager.ClearStoredPassword();
            App.Settings.Save();
            _autoUpdateEnabled = false;
            OnPropertyChanged(nameof(AutoUpdateEnabled));
        }

        public bool AnalyticsEnabled
        {
            get => App.Settings.Prop.EnableAnalytics;
            set => App.Settings.Prop.EnableAnalytics = value;
        }

        public WebEnvironment WebEnvironment
        {
            get => App.Settings.Prop.WebEnvironment;
            set => App.Settings.Prop.WebEnvironment = value;
        }

        public bool NewsfeedEnabled
        {
            get => App.Settings.Prop.ShowNewsfeed;
            set => App.Settings.Prop.ShowNewsfeed = value;
        }

        public Visibility WebEnvironmentVisibility => App.Settings.Prop.DeveloperMode ? Visibility.Visible : Visibility.Collapsed;

        #region Fonts

        /// <summary>
        /// Font families offered by the app font picker: a "default" entry,
        /// then every installed system font and downloaded Google Fonts
        /// family, sorted by name.
        /// </summary>
        public ObservableCollection<FontFamilyEntryViewModel> FontFamilies { get; } = new();

        public string AppFontFamilyName
        {
            get => App.Settings.Prop.AppFontFamilyName;
            set
            {
                string newValue = value ?? String.Empty;

                if (App.Settings.Prop.AppFontFamilyName == newValue)
                    return;

                App.Settings.Prop.AppFontFamilyName = newValue;

                OnPropertyChanged(nameof(AppFontFamilyName));
                OnPropertyChanged(nameof(AppFontPreviewFamily));

                // apply to all open windows right away; windows opened later
                // get it from the class handler registered in Locale
                FontHelper.ApplyToAllWindows();
            }
        }

        /// <summary>
        /// The resolved font family for the app font preview line, or null
        /// when the default font is selected (the preview then renders in
        /// the normal UI font).
        /// </summary>
        public FontFamily? AppFontPreviewFamily => ResolvePreviewFontFamily(AppFontFamilyName);

        /// <summary>
        /// Resolve a picker selection to a font family for previewing.
        /// Resolution failures fall back to null (the default font) instead
        /// of crashing the settings page.
        /// </summary>
        private static FontFamily? ResolvePreviewFontFamily(string familyName)
        {
            try
            {
                return FontHelper.ResolveFontFamily(familyName);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::ResolvePreviewFontFamily", $"Failed to resolve a preview font for '{familyName}'");
                App.Logger.WriteException("SeastrapViewModel::ResolvePreviewFontFamily", ex);

                return null;
            }
        }

        private string _googleFontFamilyInput = String.Empty;

        public string GoogleFontFamilyInput
        {
            get => _googleFontFamilyInput;
            set
            {
                _googleFontFamilyInput = value ?? String.Empty;
                OnPropertyChanged(nameof(GoogleFontFamilyInput));
            }
        }

        public ICommand AddGoogleFontCommand => new RelayCommand(AddGoogleFont);

        private void RefreshFontFamilies()
        {
            FontFamilies.Clear();

            FontFamilies.Add(new FontFamilyEntryViewModel(String.Empty, Strings.Common_Default));

            var names = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);

            foreach (var family in Fonts.SystemFontFamilies)
            {
                if (!String.IsNullOrWhiteSpace(family.Source))
                    names.Add(family.Source);
            }

            foreach (var family in GoogleFontsService.DownloadedFamilies)
                names.Add(family.Name);

            foreach (string name in names)
                FontFamilies.Add(new FontFamilyEntryViewModel(name, name));

            // make the combo box re-read its selected value, in case the
            // selection only became available now (e.g. a fresh download)
            OnPropertyChanged(nameof(AppFontFamilyName));
        }

        private bool _addingGoogleFont;

        private async void AddGoogleFont()
        {
            // a double-click must not start two downloads of the same
            // family racing each other into the same folder
            if (_addingGoogleFont)
                return;

            string familyName = GoogleFontFamilyInput.Trim();

            if (String.IsNullOrEmpty(familyName))
                return;

            _addingGoogleFont = true;

            try
            {
                var family = await GoogleFontsService.DownloadFamilyAsync(familyName);

                GoogleFontFamilyInput = String.Empty;

                RefreshFontFamilies();

                // select the font we just downloaded in the app font picker
                AppFontFamilyName = family.Name;
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("SeastrapViewModel::AddGoogleFont", ex);

                Frontend.ShowMessageBox($"{Strings.Menu_Bloxstrap_AppFont_GoogleFonts_Failed}\n\n{ex.Message}", MessageBoxImage.Error);
            }
            finally
            {
                _addingGoogleFont = false;
            }
        }

        #endregion

        public bool ShouldExportConfig { get; set; } = true;

        public bool ShouldExportLogs { get; set; } = true;

        public ICommand ExportDataCommand => new RelayCommand(ExportData);

        private void ExportData()
        {
            string timestamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");

            var dialog = new SaveFileDialog 
            { 
                FileName = $"tide-export-{timestamp}.zip",
                Filter = $"{Strings.FileTypes_ZipArchive}|*.zip" 
            };

            if (dialog.ShowDialog() != true)
                return;

            string? sanitizedSettingsDir = null;

            try
            {
                using var memStream = new MemoryStream();
                using var zipStream = new ZipOutputStream(memStream);

                if (ShouldExportConfig)
                {
                    var files = new List<string>()
                    {
                        App.Settings.FileLocation,
                        App.State.FileLocation,
                        App.FastFlags.FileLocation
                    };

                    // an export is something the user may hand to someone
                    // for support: never include stored credentials (the auto-update
                    // password, GitHub/IpGeolocation/VirusTotal API keys; even
                    // vault-protected, they are credential blobs bound to this
                    // machine) or unknown fields a newer build may have written.
                    // Swap the settings file for a sanitized copy built from the
                    // SettingsTransfer allowlist, and leave the settings out
                    // entirely if that copy cannot be made.
                    string? sanitizedSettings = TryCreateSanitizedSettingsCopy();

                    if (sanitizedSettings is null)
                    {
                        files.Remove(App.Settings.FileLocation);
                    }
                    else
                    {
                        sanitizedSettingsDir = Path.GetDirectoryName(sanitizedSettings);
                        files[0] = sanitizedSettings;
                    }

                    AddFilesToZipStream(zipStream, files, "Config/");
                }

                if (ShouldExportLogs && Directory.Exists(Paths.Logs))
                {
                    // only Tide's own logs, same pattern Logger cleanup
                    // uses: anything else the user (or another program)
                    // put in the Logs folder is not ours to hand over
                    var files = Directory.GetFiles(Paths.Logs, $"{App.ProjectName}_*.log")
                        .Where(x => !x.Equals(App.Logger.FileLocation, StringComparison.OrdinalIgnoreCase));

                    // logs in a support zip get the same redaction as
                    // the diagnostics gist: an export is made to be
                    // handed to someone else, so raw logs (which a
                    // careless caller or an older build may have put
                    // a secret into) must not travel in it
                    AddRedactedLogFilesToZipStream(zipStream, files);
                }

                zipStream.CloseEntry();
                zipStream.Finish();
                memStream.Position = 0;

                // FileMode.Create, not File.OpenWrite: overwriting a
                // larger existing export must not leave trailing old
                // bytes behind and corrupt the zip
                using var outputStream = new FileStream(dialog.FileName, FileMode.Create, FileAccess.Write);
                memStream.CopyTo(outputStream);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::ExportData", "Failed to export data");
                App.Logger.WriteException("SeastrapViewModel::ExportData", ex);
                Frontend.ShowMessageBox(
                    String.Format(Strings.Menu_Bloxstrap_SettingsTransfer_ExportFailed, ex.Message),
                    MessageBoxImage.Error);
                return;
            }
            finally
            {
                if (sanitizedSettingsDir is not null)
                {
                    try { Directory.Delete(sanitizedSettingsDir, true); } catch { }
                }
            }

            Utilities.OpenInExplorer(dialog.FileName, select: true);
        }

        #region Settings transfer (export / import)

        public ICommand ExportSettingsCommand => new RelayCommand(ExportSettings);

        public ICommand ImportSettingsCommand => new RelayCommand(ImportSettings);

        public ICommand ImportFromBloxstrapCommand => new RelayCommand(() => ImportFromForeignLauncher(voidstrap: false));

        public ICommand ImportFromVoidstrapCommand => new RelayCommand(() => ImportFromForeignLauncher(voidstrap: true));

        private void ExportSettings()
        {
            string timestamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");

            var dialog = new SaveFileDialog
            {
                FileName = $"tide-settings-{timestamp}.json",
                Filter = $"{Strings.FileTypes_JSONFiles}|*.json"
            };

            if (dialog.ShowDialog() != true)
                return;

            try
            {
                // secrets (auto-update password, GitHub API key) are
                // stripped by SettingsTransfer and never written out
                var node = SettingsTransfer.BuildExportObject(App.Settings.Prop);
                File.WriteAllText(dialog.FileName, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::ExportSettings", "Failed to export settings");
                App.Logger.WriteException("SeastrapViewModel::ExportSettings", ex);
                Frontend.ShowMessageBox(string.Format(Strings.Menu_Bloxstrap_SettingsTransfer_ExportFailed, ex.Message), MessageBoxImage.Error);
                return;
            }

            Frontend.ShowMessageBox(string.Format(Strings.Menu_Bloxstrap_SettingsTransfer_ExportSuccess, dialog.FileName), MessageBoxImage.Information);
        }

        private void ImportSettings()
        {
            var dialog = new OpenFileDialog
            {
                Filter = $"{Strings.FileTypes_JSONFiles}|*.json"
            };

            if (dialog.ShowDialog() != true)
                return;

            ImportSettingsFrom(dialog.FileName, Path.GetFileName(dialog.FileName));
        }

        /// <summary>
        /// Import a settings JSON file dropped onto the Tide settings
        /// page. Goes through the exact same pipeline as the
        /// file-picker import: validation, confirmation before
        /// applying, secrets never overwritten, applied/skipped
        /// summary, UI refresh and the normal save path.
        /// </summary>
        public void ImportDroppedSettingsFile(string path)
        {
            ImportSettingsFrom(path, Path.GetFileName(path));
        }

        private void ImportFromForeignLauncher(bool voidstrap)
        {
            string appName = voidstrap ? "Voidstrap" : "Bloxstrap";
            var candidatePaths = SettingsTransfer.GetForeignSettingsPaths(voidstrap);
            string? settingsPath = candidatePaths.FirstOrDefault(File.Exists);

            if (settingsPath is null)
            {
                Frontend.ShowMessageBox(
                    string.Format(Strings.Menu_Bloxstrap_SettingsTransfer_NotFound, appName, String.Join("\n", candidatePaths)),
                    MessageBoxImage.Warning);
                return;
            }

            ImportSettingsFrom(settingsPath, appName);
        }

        private void ImportSettingsFrom(string path, string sourceDisplayName)
        {
            JsonObject node;

            try
            {
                node = SettingsTransfer.ReadSettingsFile(path);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::ImportSettingsFrom", $"Failed to read settings from '{path}'");
                App.Logger.WriteException("SeastrapViewModel::ImportSettingsFrom", ex);
                Frontend.ShowMessageBox(string.Format(Strings.Menu_Bloxstrap_SettingsTransfer_InvalidFile, ex.Message), MessageBoxImage.Error);
                return;
            }

            ImportSettingsFromObject(node, sourceDisplayName);
        }

        /// <summary>
        /// Shared tail of every settings import (file, dropped file,
        /// foreign launcher, Gist restore): validation, confirmation
        /// before applying, secrets never overwritten, applied/skipped
        /// summary, UI refresh and the normal save path. Callers only
        /// differ in how they obtained the JSON object.
        /// </summary>
        private void ImportSettingsFromObject(JsonObject node, string sourceDisplayName)
        {
            SettingsTransfer.ImportPlan plan;

            try
            {
                plan = SettingsTransfer.PrepareImport(node, App.Settings.Prop);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::ImportSettingsFromObject", "Failed to prepare settings import");
                App.Logger.WriteException("SeastrapViewModel::ImportSettingsFromObject", ex);
                Frontend.ShowMessageBox(string.Format(Strings.Menu_Bloxstrap_SettingsTransfer_InvalidFile, ex.Message), MessageBoxImage.Error);
                return;
            }

            if (plan.ImportedKeys.Count == 0 && plan.FastFlags.Count == 0)
            {
                Frontend.ShowMessageBox(
                    string.Format(Strings.Menu_Bloxstrap_SettingsTransfer_NothingImported,
                        plan.SkippedKeys.Count + plan.SkippedFastFlagKeys.Count),
                    MessageBoxImage.Warning);
                return;
            }

            string fastFlagNote = plan.HasFastFlagsSection
                ? "\n\n" + string.Format(Strings.Menu_Bloxstrap_SettingsTransfer_FastFlagsNote,
                    plan.FastFlags.Count, plan.SkippedFastFlagKeys.Count)
                : "";

            // nothing is applied until the user confirms; stored secrets
            // are never overwritten by an import either way
            var confirmation = Frontend.ShowMessageBox(
                string.Format(
                    Strings.Menu_Bloxstrap_SettingsTransfer_ConfirmMessage,
                    sourceDisplayName,
                    plan.ImportedKeys.Count,
                    plan.SkippedKeys.Count) + fastFlagNote,
                MessageBoxImage.Question,
                MessageBoxButton.YesNo,
                MessageBoxResult.No);

            if (confirmation != MessageBoxResult.Yes)
                return;

            // Custom integrations are programs that will launch with
            // every Roblox launch, so a changed list needs its own
            // confirmation showing every executable and its exact
            // arguments (PrepareImport held the list back; the
            // merged settings still carry the current integrations).
            // Default is No: import everything else, keep the
            // current integrations. Cancel aborts the whole import.
            // The dialog body is shown as plain text and never
            // logged, because arguments can carry secrets and
            // Markdown rendering could disguise what would run.
            if (plan.HasPendingCustomIntegrations)
            {
                var listing = new System.Text.StringBuilder();

                if (plan.PendingCustomIntegrations.Count == 0)
                {
                    listing.Append("\n\n- ");
                    listing.Append(Strings.Menu_Bloxstrap_SettingsTransfer_CustomIntegrationsClearedNote);
                }
                else
                {
                    foreach (var integration in plan.PendingCustomIntegrations)
                    {
                        listing.Append("\n\n- ");
                        listing.Append(SanitizeForConfirmation(integration.Location));

                        if (!String.IsNullOrEmpty(integration.LaunchArgs))
                        {
                            listing.Append("\n  ");
                            listing.Append(SanitizeForConfirmation(integration.LaunchArgs));
                        }
                    }
                }

                var integrationConfirmation = Frontend.ShowPlainMessageBoxWithoutLogging(
                    string.Format(
                        Strings.Menu_Bloxstrap_SettingsTransfer_CustomIntegrationsConfirmMessage,
                        listing.ToString()),
                    MessageBoxImage.Warning,
                    MessageBoxButton.YesNoCancel,
                    MessageBoxResult.No);

                if (integrationConfirmation == MessageBoxResult.Cancel)
                    return;

                if (integrationConfirmation == MessageBoxResult.Yes)
                    plan.AcceptCustomIntegrations();
                else
                    App.Logger.WriteLine("SeastrapViewModel::ImportSettingsFromObject",
                        $"User declined the {plan.PendingCustomIntegrations.Count} imported custom integration(s); keeping the current integrations");
            }

            bool saved;

            try
            {
                SettingsTransfer.ApplyTo(App.Settings.Prop, plan.Merged);
                App.Settings.Save();
                saved = App.Settings.LastSaveSucceeded;

                // wrapper exports can carry FastFlags; they were
                // validated in PrepareImport, so apply them through
                // the normal flag store and persist immediately, the
                // same way the settings above are persisted
                if (plan.FastFlags.Count > 0)
                {
                    foreach (var flag in plan.FastFlags)
                        App.FastFlags.SetValue(flag.Key, flag.Value);

                    App.FastFlags.Save();
                    saved = saved && App.FastFlags.LastSaveSucceeded;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::ImportSettingsFromObject", "Failed to apply imported settings");
                App.Logger.WriteException("SeastrapViewModel::ImportSettingsFromObject", ex);
                saved = false;
            }

            RefreshAfterImport();

            if (!saved)
            {
                // the imported values are live in memory but did not
                // reach disk; do not claim the import succeeded
                Frontend.ShowMessageBox(Strings.Menu_Bloxstrap_SettingsTransfer_SaveFailed, MessageBoxImage.Error);
                return;
            }

            Frontend.ShowMessageBox(
                string.Format(
                    Strings.Menu_Bloxstrap_SettingsTransfer_ResultMessage,
                    plan.ImportedKeys.Count,
                    plan.SkippedKeys.Count) + fastFlagNote
                    + "\n\n" + Strings.Menu_Bloxstrap_SettingsTransfer_RestartNote,
                MessageBoxImage.Information);
        }

        /// <summary>
        /// Make an untrusted path/argument string safe to show in
        /// the integration confirmation: control characters and
        /// Unicode bidi/format characters (which can visually
        /// reorder or hide text, e.g. making "evil.exe" read as a
        /// harmless name) are replaced with a visible marker, so
        /// what the user approves is what would actually run.
        /// </summary>
        private static string SanitizeForConfirmation(string? text)
        {
            if (String.IsNullOrEmpty(text))
                return String.Empty;

            var builder = new System.Text.StringBuilder(text.Length);

            foreach (char c in text)
            {
                bool disguising = Char.IsControl(c)
                    || c is '\u200B' or '\u200C' or '\u200D' or '\u200E' or '\u200F'
                        or '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E'
                        or '\u2066' or '\u2067' or '\u2068' or '\u2069'
                        or '\uFEFF';

                builder.Append(disguising ? '\uFFFD' : c);
            }

            return builder.ToString();
        }

        private void RefreshAfterImport()
        {
            // the auto-update toggle caches its value in a field;
            // an in-flight verification no longer matches the
            // imported state, so its result is discarded
            _autoUpdateGeneration++;
            _autoUpdateVerifying = false;
            _autoUpdateEnabled = App.Settings.Prop.AutoUpdateEnabled;

            // empty property name re-reads every binding on this page;
            // other pages read App.Settings.Prop directly through their
            // getters, and the settings object was mutated in place
            OnPropertyChanged(String.Empty);

            try
            {
                FontHelper.ApplyToAllWindows();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::RefreshAfterImport", "Failed to re-apply the app font after import");
                App.Logger.WriteException("SeastrapViewModel::RefreshAfterImport", ex);
            }
        }

        #endregion

        #region GitHub Gist backup / diagnostics

        // one guard for both cards: a backup, a restore and a
        // diagnostics upload must never run at the same time
        private bool _gistBusy;

        public bool GistActionsEnabled => !_gistBusy;

        public bool GistRestoreSavedEnabled => !_gistBusy && GistSync.HasStoredBackup;

        private void SetGistBusy(bool busy)
        {
            _gistBusy = busy;
            OnPropertyChanged(nameof(GistActionsEnabled));
            OnPropertyChanged(nameof(GistRestoreSavedEnabled));
        }

        private string _gistRestoreInput = String.Empty;

        public string GistRestoreInput
        {
            get => _gistRestoreInput;
            set
            {
                _gistRestoreInput = value ?? String.Empty;
                OnPropertyChanged(nameof(GistRestoreInput));
            }
        }

        private string _gistBackupStatus = String.Empty;

        public string GistBackupStatus
        {
            get => _gistBackupStatus;
            private set
            {
                _gistBackupStatus = value ?? String.Empty;
                OnPropertyChanged(nameof(GistBackupStatus));
                OnPropertyChanged(nameof(GistBackupStatusVisibility));
            }
        }

        public Visibility GistBackupStatusVisibility
            => String.IsNullOrEmpty(_gistBackupStatus) ? Visibility.Collapsed : Visibility.Visible;

        // the backup link is shown in the page textbox and copied to
        // the clipboard only; it must never go through a message box
        // (Frontend.ShowMessageBox logs the message body) or the log
        private string _gistBackupUrl = String.Empty;

        public string GistBackupUrl
        {
            get => _gistBackupUrl;
            private set
            {
                _gistBackupUrl = value ?? String.Empty;
                OnPropertyChanged(nameof(GistBackupUrl));
                OnPropertyChanged(nameof(GistBackupUrlVisibility));
            }
        }

        public Visibility GistBackupUrlVisibility
            => String.IsNullOrEmpty(_gistBackupUrl) ? Visibility.Collapsed : Visibility.Visible;

        public string GistLastBackupText { get; private set; } = Strings.Menu_Bloxstrap_GistBackup_Never;

        private string _diagnosticsGistStatus = String.Empty;

        public string DiagnosticsGistStatus
        {
            get => _diagnosticsGistStatus;
            private set
            {
                _diagnosticsGistStatus = value ?? String.Empty;
                OnPropertyChanged(nameof(DiagnosticsGistStatus));
                OnPropertyChanged(nameof(DiagnosticsGistStatusVisibility));
            }
        }

        public Visibility DiagnosticsGistStatusVisibility
            => String.IsNullOrEmpty(_diagnosticsGistStatus) ? Visibility.Collapsed : Visibility.Visible;

        private string _diagnosticsGistUrl = String.Empty;

        public string DiagnosticsGistUrl
        {
            get => _diagnosticsGistUrl;
            private set
            {
                _diagnosticsGistUrl = value ?? String.Empty;
                OnPropertyChanged(nameof(DiagnosticsGistUrl));
                OnPropertyChanged(nameof(DiagnosticsGistUrlVisibility));
            }
        }

        public Visibility DiagnosticsGistUrlVisibility
            => String.IsNullOrEmpty(_diagnosticsGistUrl) ? Visibility.Collapsed : Visibility.Visible;

        private void RefreshGistBackupInfo()
        {
            var state = GistSync.GetBackupState();

            GistLastBackupText = state.LastBackupUtc is DateTime lastBackup
                ? string.Format(Strings.Menu_Bloxstrap_GistBackup_LastBackup,
                    lastBackup.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture))
                : Strings.Menu_Bloxstrap_GistBackup_Never;

            OnPropertyChanged(nameof(GistLastBackupText));
            OnPropertyChanged(nameof(GistRestoreSavedEnabled));

            if (!String.IsNullOrEmpty(state.GistUrl))
                GistBackupUrl = state.GistUrl;
        }

        public ICommand BackupToGistCommand => new AsyncRelayCommand(BackupToGistAsync);

        public ICommand RestoreFromSavedGistCommand => new AsyncRelayCommand(RestoreFromSavedGistAsync);

        public ICommand RestoreFromGistInputCommand => new AsyncRelayCommand(RestoreFromGistInputAsync);

        public ICommand CopyGistBackupLinkCommand => new RelayCommand(() => CopyGistLink(GistBackupUrl, isDiagnostics: false));

        public ICommand UploadDiagnosticsGistCommand => new AsyncRelayCommand(UploadDiagnosticsGistAsync);

        public ICommand CopyDiagnosticsGistLinkCommand => new RelayCommand(() => CopyGistLink(DiagnosticsGistUrl, isDiagnostics: true));

        private async Task BackupToGistAsync()
        {
            const string LOG_IDENT = "SeastrapViewModel::BackupToGistAsync";

            if (_gistBusy)
                return;

            if (!GithubApi.HasToken)
            {
                GistBackupStatus = Strings.Menu_Bloxstrap_GistBackup_NoToken;
                return;
            }

            // uploads only on explicit user action + confirmation: a
            // secret gist is still readable by anyone holding the link
            var confirmation = Frontend.ShowMessageBox(
                Strings.Menu_Bloxstrap_GistBackup_ConfirmBackup,
                MessageBoxImage.Question,
                MessageBoxButton.YesNo,
                MessageBoxResult.No);

            if (confirmation != MessageBoxResult.Yes)
                return;

            SetGistBusy(true);
            GistBackupStatus = Strings.Menu_Bloxstrap_Gist_Working;

            try
            {
                var result = await GistSync.BackupAsync();

                GistBackupUrl = result.GistUrl;
                RefreshGistBackupInfo();

                GistBackupStatus = TryCopyToClipboard(result.GistUrl)
                    ? Strings.Menu_Bloxstrap_GistBackup_BackupSuccess
                    : Strings.Menu_Bloxstrap_GistBackup_BackupSuccessNoCopy;
            }
            catch (GistSyncException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Gist backup failed: {ex.Kind} (HTTP {ex.StatusCode})");
                GistBackupStatus = DescribeGistError(ex);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Gist backup failed unexpectedly");
                App.Logger.WriteException(LOG_IDENT, ex);
                GistBackupStatus = string.Format(Strings.Menu_Bloxstrap_GistBackup_Failed, ex.GetType().Name);
            }
            finally
            {
                SetGistBusy(false);
            }
        }

        private async Task RestoreFromSavedGistAsync()
        {
            if (_gistBusy)
                return;

            var state = GistSync.GetBackupState();

            if (!GistSync.IsValidGistId(state.GistId))
            {
                GistBackupStatus = Strings.Menu_Bloxstrap_GistBackup_Never;
                return;
            }

            if (!GithubApi.HasToken)
            {
                GistBackupStatus = Strings.Menu_Bloxstrap_GistBackup_NoToken;
                return;
            }

            await RestoreFromGistAsync(state.GistId!);
        }

        private async Task RestoreFromGistInputAsync()
        {
            if (_gistBusy)
                return;

            string? gistId = GistSync.TryParseGistId(GistRestoreInput);

            if (gistId is null)
            {
                GistBackupStatus = Strings.Menu_Bloxstrap_GistBackup_InvalidInput;
                return;
            }

            if (!GithubApi.HasToken)
            {
                GistBackupStatus = Strings.Menu_Bloxstrap_GistBackup_NoToken;
                return;
            }

            // a pasted gist is not adopted as the backup target: it may
            // belong to someone else, and future backups must keep
            // updating the user's own gist
            await RestoreFromGistAsync(gistId);
        }

        private async Task RestoreFromGistAsync(string gistId)
        {
            const string LOG_IDENT = "SeastrapViewModel::RestoreFromGistAsync";

            SetGistBusy(true);
            GistBackupStatus = Strings.Menu_Bloxstrap_Gist_Working;

            try
            {
                JsonObject node = await GistSync.FetchSettingsAsync(gistId);

                GistBackupStatus = String.Empty;

                // identical confirmation, secret protection and summary
                // as the file import; nothing is applied before the
                // user confirms there
                ImportSettingsFromObject(node, Strings.Menu_Bloxstrap_GistBackup_RestoreSource);
            }
            catch (GistSyncException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Gist restore failed: {ex.Kind} (HTTP {ex.StatusCode})");
                GistBackupStatus = DescribeGistError(ex);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Gist restore failed unexpectedly");
                App.Logger.WriteException(LOG_IDENT, ex);
                GistBackupStatus = string.Format(Strings.Menu_Bloxstrap_GistBackup_Failed, ex.GetType().Name);
            }
            finally
            {
                SetGistBusy(false);
            }
        }

        private async Task UploadDiagnosticsGistAsync()
        {
            const string LOG_IDENT = "SeastrapViewModel::UploadDiagnosticsGistAsync";

            if (_gistBusy)
                return;

            if (!GithubApi.HasToken)
            {
                DiagnosticsGistStatus = Strings.Menu_Bloxstrap_GistBackup_NoToken;
                return;
            }

            var confirmation = Frontend.ShowMessageBox(
                Strings.Menu_Bloxstrap_DiagnosticsGist_Confirm,
                MessageBoxImage.Question,
                MessageBoxButton.YesNo,
                MessageBoxResult.No);

            if (confirmation != MessageBoxResult.Yes)
                return;

            SetGistBusy(true);
            DiagnosticsGistStatus = Strings.Menu_Bloxstrap_Gist_Working;

            try
            {
                string url = await GistSync.UploadDiagnosticsAsync();

                DiagnosticsGistUrl = url;

                DiagnosticsGistStatus = TryCopyToClipboard(url)
                    ? Strings.Menu_Bloxstrap_DiagnosticsGist_Success
                    : Strings.Menu_Bloxstrap_DiagnosticsGist_SuccessNoCopy;
            }
            catch (GistSyncException ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Diagnostics gist upload failed: {ex.Kind} (HTTP {ex.StatusCode})");
                DiagnosticsGistStatus = DescribeGistError(ex);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Diagnostics gist upload failed unexpectedly");
                App.Logger.WriteException(LOG_IDENT, ex);
                DiagnosticsGistStatus = string.Format(Strings.Menu_Bloxstrap_GistBackup_Failed, ex.GetType().Name);
            }
            finally
            {
                SetGistBusy(false);
            }
        }

        private void CopyGistLink(string url, bool isDiagnostics)
        {
            if (String.IsNullOrEmpty(url))
                return;

            if (TryCopyToClipboard(url))
                return;

            if (isDiagnostics)
                DiagnosticsGistStatus = Strings.Menu_Bloxstrap_Gist_CopyFailed;
            else
                GistBackupStatus = Strings.Menu_Bloxstrap_Gist_CopyFailed;
        }

        private static bool TryCopyToClipboard(string text)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (Exception ex)
            {
                // the clipboard can be locked by another process; the
                // link stays visible in the page textbox either way.
                // Never log the text itself: it is a secret gist link.
                App.Logger.WriteLine("SeastrapViewModel::TryCopyToClipboard", "Failed to copy a gist link to the clipboard");
                App.Logger.WriteException("SeastrapViewModel::TryCopyToClipboard", ex);
                return false;
            }
        }

        private static string DescribeGistError(GistSyncException ex) => ex.Kind switch
        {
            GistSyncErrorKind.NoToken => Strings.Menu_Bloxstrap_GistBackup_NoToken,
            GistSyncErrorKind.InvalidInput => Strings.Menu_Bloxstrap_GistBackup_InvalidInput,
            GistSyncErrorKind.ScopeDenied => Strings.Menu_Bloxstrap_GistBackup_ScopeError,
            GistSyncErrorKind.RateLimited => Strings.Menu_Bloxstrap_GistBackup_RateLimited,
            GistSyncErrorKind.NotFound => Strings.Menu_Bloxstrap_GistBackup_NotFound,
            GistSyncErrorKind.NoSettingsFile => Strings.Menu_Bloxstrap_GistBackup_NoSettingsFile,
            GistSyncErrorKind.Truncated => Strings.Menu_Bloxstrap_GistBackup_Truncated,
            GistSyncErrorKind.NetworkError => Strings.Menu_Bloxstrap_GistBackup_NetworkError,
            _ => string.Format(Strings.Menu_Bloxstrap_GistBackup_Failed,
                ex.Detail ?? (ex.StatusCode is int code ? $"HTTP {code}" : ex.Kind.ToString()))
        };

        #endregion

        private string? TryCreateSanitizedSettingsCopy()
        {
            const string LOG_IDENT = "SeastrapViewModel::TryCreateSanitizedSettingsCopy";

            try
            {
                // allowlist, not a denylist of known secret keys:
                // BuildExportObject drops every preserved secret
                // (AutoUpdatePassword, GithubApiToken,
                // IpGeolocationApiKey, VirusTotalApiKey), the
                // UnknownFields bag, and any other key this build does
                // not recognise, so a future secret field cannot leak
                // into a support zip just because this copy was made
                // by hand-removing the secrets known today
                var node = SettingsTransfer.BuildExportObject(App.Settings.Prop);

                string directory = Path.Combine(Path.GetTempPath(), $"tide-export-{Guid.NewGuid():N}");
                Directory.CreateDirectory(directory);

                string tempPath = Path.Combine(directory, Path.GetFileName(App.Settings.FileLocation));
                File.WriteAllText(tempPath, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return tempPath;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not create a sanitized settings copy; the settings file will be left out of the export");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Add log files to the export zip with secrets redacted
        /// (GistSync.Redact, the diagnostics-gist scrubbing). A log
        /// that cannot be read or redacted is left out and the user
        /// is told, rather than the raw file being included.
        /// </summary>
        private void AddRedactedLogFilesToZipStream(ZipOutputStream zipStream, IEnumerable<string> files)
        {
            const string LOG_IDENT = "SeastrapViewModel::AddRedactedLogFilesToZipStream";
            int omitted = 0;

            foreach (string file in files)
            {
                try
                {
                    string redacted = GistSync.Redact(File.ReadAllText(file));
                    byte[] bytes = Encoding.UTF8.GetBytes(redacted);

                    var entry = new ZipEntry("Logs/" + Path.GetFileName(file));
                    entry.DateTime = DateTime.Now;
                    zipStream.PutNextEntry(entry);
                    zipStream.Write(bytes, 0, bytes.Length);
                }
                catch (Exception ex)
                {
                    omitted++;
                    App.Logger.WriteLine(LOG_IDENT, "A log file could not be redacted and was left out of the export");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            if (omitted > 0)
                Frontend.ShowMessageBox(Strings.Menu_Bloxstrap_DiagnosticsGist_RedactionFailed, MessageBoxImage.Warning);
        }

        private void AddFilesToZipStream(ZipOutputStream zipStream, IEnumerable<string> files, string directory)
        {
            const string LOG_IDENT = "SeastrapViewModel::AddFilesToZipStream";

            foreach (string file in files)
            {
                if (!File.Exists(file))
                    continue;

                try
                {
                    using FileStream fileStream = File.OpenRead(file);

                    var entry = new ZipEntry(directory + Path.GetFileName(file));
                    entry.DateTime = DateTime.Now;

                    zipStream.PutNextEntry(entry);

                    fileStream.CopyTo(zipStream);
                }
                catch (IOException ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to open '{file}'");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }
    }
}
