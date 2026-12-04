using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.Win32;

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

        public bool UpdateCheckingEnabled
        {
            get => App.Settings.Prop.CheckForUpdates;
            set => App.Settings.Prop.CheckForUpdates = value;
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
        /// Font families offered by both font pickers: a "default" entry,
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

        public bool ClientFontEnabled
        {
            get => App.Settings.Prop.ClientFontEnabled;
            set => App.Settings.Prop.ClientFontEnabled = value;
        }

        public string ClientFontFamilyName
        {
            get => App.Settings.Prop.ClientFontFamilyName;
            set
            {
                string newValue = value ?? String.Empty;

                if (App.Settings.Prop.ClientFontFamilyName == newValue)
                    return;

                App.Settings.Prop.ClientFontFamilyName = newValue;

                OnPropertyChanged(nameof(ClientFontFamilyName));
                OnPropertyChanged(nameof(ClientFontPreviewFamily));
            }
        }

        /// <summary>
        /// The resolved font family for the client font preview line, or
        /// null when the default font is selected (the preview then renders
        /// in the normal UI font).
        /// </summary>
        public FontFamily? ClientFontPreviewFamily => ResolvePreviewFontFamily(ClientFontFamilyName);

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

        public ICommand RestoreClientFontCommand => new RelayCommand(RestoreClientFont);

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

            // make the combo boxes re-read their selected values, in case a
            // selection only became available now (e.g. a fresh download)
            OnPropertyChanged(nameof(AppFontFamilyName));
            OnPropertyChanged(nameof(ClientFontFamilyName));
        }

        private async void AddGoogleFont()
        {
            string familyName = GoogleFontFamilyInput.Trim();

            if (String.IsNullOrEmpty(familyName))
                return;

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
        }

        private void RestoreClientFont()
        {
            bool restored = ClientFontChanger.RestoreInstalled();

            Frontend.ShowMessageBox(
                restored ? Strings.Menu_Bloxstrap_ClientFont_Restored : Strings.Menu_Bloxstrap_ClientFont_NothingToRestore,
                restored ? MessageBoxImage.Information : MessageBoxImage.Warning);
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

            using var outputStream = File.OpenWrite(dialog.FileName);
            memStream.CopyTo(outputStream);

            Process.Start("explorer.exe", $"/select,\"{dialog.FileName}\"");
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
