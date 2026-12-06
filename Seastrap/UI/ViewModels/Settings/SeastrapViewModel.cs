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
        }

        public WebEnvironment[] WebEnvironments => Enum.GetValues<WebEnvironment>();

        private bool _autoUpdateEnabled = App.Settings.Prop.AutoUpdateEnabled;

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
                    _ = EnableAutoUpdateAsync();
                }
                else
                {
                    DisableAutoUpdate();
                }
            }
        }

        private async Task EnableAutoUpdateAsync()
        {
            try
            {
                var dialog = new UpdatePasswordDialog();
                dialog.ShowDialog();

                if (dialog.Result != MessageBoxResult.OK)
                {
                    _autoUpdateEnabled = false;
                    OnPropertyChanged(nameof(AutoUpdateEnabled));
                    return;
                }

                var verification = await UpdateManager.VerifyPasswordAsync(dialog.Password);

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

                _autoUpdateEnabled = false;
                OnPropertyChanged(nameof(AutoUpdateEnabled));
                Frontend.ShowMessageBox(Strings.Dialog_UpdatePassword_ConnectionFailed, MessageBoxImage.Error);
            }
        }

        private void DisableAutoUpdate()
        {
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
                _googleFontFamilyInput = value;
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
                    // for support: never include stored credentials such as the auto-update
                    // password or GitHub API key (even vault-protected, it is a credential
                    // blob bound to this machine). Swap the settings file
                    // for a sanitized copy, and leave the settings out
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
                    var files = Directory.GetFiles(Paths.Logs)
                        .Where(x => !x.Equals(App.Logger.FileLocation, StringComparison.OrdinalIgnoreCase));

                    AddFilesToZipStream(zipStream, files, "Logs/");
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
                return;
            }
            finally
            {
                if (sanitizedSettingsDir is not null)
                {
                    try { Directory.Delete(sanitizedSettingsDir, true); } catch { }
                }
            }

            Process.Start("explorer.exe", $"/select,\"{dialog.FileName}\"");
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
            SettingsTransfer.ImportPlan plan;

            try
            {
                var node = SettingsTransfer.ReadSettingsFile(path);
                plan = SettingsTransfer.PrepareImport(node, App.Settings.Prop);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("SeastrapViewModel::ImportSettingsFrom", $"Failed to read settings from '{path}'");
                App.Logger.WriteException("SeastrapViewModel::ImportSettingsFrom", ex);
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
                App.Logger.WriteLine("SeastrapViewModel::ImportSettingsFrom", "Failed to apply imported settings");
                App.Logger.WriteException("SeastrapViewModel::ImportSettingsFrom", ex);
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

        private void RefreshAfterImport()
        {
            // the auto-update toggle caches its value in a field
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

        private string? TryCreateSanitizedSettingsCopy()
        {
            const string LOG_IDENT = "SeastrapViewModel::TryCreateSanitizedSettingsCopy";

            try
            {
                var node = JsonNode.Parse(File.ReadAllText(App.Settings.FileLocation)) as JsonObject;

                if (node is null)
                    return null;

                node.Remove("AutoUpdatePassword");
                node.Remove("GithubApiToken");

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
