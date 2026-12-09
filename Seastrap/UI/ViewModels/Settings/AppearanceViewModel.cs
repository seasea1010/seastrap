using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;
using ICSharpCode.SharpZipLib.Zip;

using Microsoft.Win32;

using Seastrap.UI.Elements.Settings;
using Seastrap.UI.Elements.Editor;
using Seastrap.UI.Elements.Dialogs;

namespace Seastrap.UI.ViewModels.Settings
{
    public class AppearanceViewModel : NotifyPropertyChangedViewModel
    {
        private readonly Page _page;

        public ICommand PreviewBootstrapperCommand => new RelayCommand(PreviewBootstrapper);
        public ICommand BrowseCustomIconLocationCommand => new RelayCommand(BrowseCustomIconLocation);

        public ICommand AddCustomThemeCommand => new RelayCommand(AddCustomTheme);
        public ICommand DeleteCustomThemeCommand => new RelayCommand(DeleteCustomTheme);
        public ICommand RenameCustomThemeCommand => new RelayCommand(RenameCustomTheme);
        public ICommand EditCustomThemeCommand => new RelayCommand(EditCustomTheme);
        public ICommand ExportCustomThemeCommand => new RelayCommand(ExportCustomTheme);

        private void PreviewBootstrapper()
        {
            IBootstrapperDialog dialog = App.Settings.Prop.BootstrapperStyle.GetNew();

            if (App.Settings.Prop.BootstrapperStyle == BootstrapperStyle.ByfronDialog)
                dialog.Message = Strings.Bootstrapper_StylePreview_ImageCancel;
            else
                dialog.Message = Strings.Bootstrapper_StylePreview_TextCancel;

            dialog.CancelEnabled = true;
            dialog.ShowBootstrapper();
        }

        private void BrowseCustomIconLocation()
        {
            var dialog = new OpenFileDialog
            {
                Filter = $"{Strings.Menu_IconFiles}|*.ico"
            };

            if (dialog.ShowDialog() != true)
                return;

            CustomIconLocation = dialog.FileName;
            OnPropertyChanged(nameof(CustomIconLocation));
        }

        public AppearanceViewModel(Page page)
        {
            _page = page;

            foreach (var entry in BootstrapperIconEx.Selections)
                Icons.Add(new BootstrapperIconEntry { IconType = entry });

            PopulateCustomThemes();

            _previewTheme = App.Settings.Prop.Theme;

            GithubThemePackages = new GithubPackagesViewModel(GithubPackageKind.Theme, OnGithubThemeInstalled);
        }

        /// <summary>Install-from-GitHub card (custom themes) shown on this page.</summary>
        public GithubPackagesViewModel GithubThemePackages { get; }

        private void OnGithubThemeInstalled(string themeName)
        {
            if (!CustomThemes.Contains(themeName))
                CustomThemes.Add(themeName);

            // the confirmation dialog says the installed theme becomes
            // the selected one, so select it here
            SelectedCustomTheme = themeName;
            SelectedCustomThemeName = themeName;
            SelectedCustomThemeIndex = CustomThemes.IndexOf(themeName);

            OnPropertyChanged(nameof(SelectedCustomTheme));
            OnPropertyChanged(nameof(SelectedCustomThemeName));
            OnPropertyChanged(nameof(SelectedCustomThemeIndex));
            OnPropertyChanged(nameof(IsCustomThemeSelected));
        }

        public IEnumerable<Theme> Themes { get; } = Enum.GetValues(typeof(Theme)).Cast<Theme>();

        public Theme Theme
        {
            get => App.Settings.Prop.Theme;
            set
            {
                App.Settings.Prop.Theme = value;
                ((MainWindow)Window.GetWindow(_page)!).ApplyTheme();
            }
        }

        public static List<string> Languages => Locale.GetLanguages();

        public string SelectedLanguage 
        { 
            get => Locale.SupportedLocales[App.Settings.Prop.Locale]; 
            set => App.Settings.Prop.Locale = Locale.GetIdentifierFromName(value);
        }

        public IEnumerable<BootstrapperStyle> Dialogs { get; } = BootstrapperStyleEx.Selections;

        public BootstrapperStyle Dialog
        {
            get => App.Settings.Prop.BootstrapperStyle;
            set
            {
                App.Settings.Prop.BootstrapperStyle = value;
                OnPropertyChanged(nameof(CustomThemesExpanded)); // TODO: only fire when needed
            }
        }

        public bool CustomThemesExpanded => App.Settings.Prop.BootstrapperStyle == BootstrapperStyle.CustomDialog;

        public ObservableCollection<BootstrapperIconEntry> Icons { get; set; } = new();

        public BootstrapperIcon Icon
        {
            get => App.Settings.Prop.BootstrapperIcon;
            set => App.Settings.Prop.BootstrapperIcon = value; 
        }

        public string Title
        {
            get => App.Settings.Prop.BootstrapperTitle;
            set => App.Settings.Prop.BootstrapperTitle = value;
        }

        public string CustomIconLocation
        {
            get => App.Settings.Prop.BootstrapperIconCustomLocation;
            set
            {
                if (String.IsNullOrEmpty(value))
                {
                    if (App.Settings.Prop.BootstrapperIcon == BootstrapperIcon.IconCustom)
                        App.Settings.Prop.BootstrapperIcon = BootstrapperIcon.IconBloxstrap;
                }
                else
                {
                    App.Settings.Prop.BootstrapperIcon = BootstrapperIcon.IconCustom;
                }

                App.Settings.Prop.BootstrapperIconCustomLocation = value;

                OnPropertyChanged(nameof(Icon));
                OnPropertyChanged(nameof(Icons));
            }
        }

        private void DeleteCustomThemeStructure(string name)
        {
            string dir = Path.Combine(Paths.CustomThemes, name);

            // the selected name can come from Settings.json, so verify
            // the normalized path is strictly inside the custom themes
            // folder before recursively deleting it (".." would resolve
            // to the install folder itself)
            if (!PathValidator.IsContainedUnder(Paths.CustomThemes, dir))
                throw new InvalidOperationException($"Custom theme name '{name}' resolves outside the custom themes folder.");

            Directory.Delete(dir, true);
        }

        private void RenameCustomThemeStructure(string oldName, string newName)
        {
            string oldDir = Path.Combine(Paths.CustomThemes, oldName);
            string newDir = Path.Combine(Paths.CustomThemes, newName);

            if (!PathValidator.IsContainedUnder(Paths.CustomThemes, oldDir)
                || !PathValidator.IsContainedUnder(Paths.CustomThemes, newDir))
                throw new InvalidOperationException($"Custom theme rename '{oldName}' -> '{newName}' resolves outside the custom themes folder.");

            Directory.Move(oldDir, newDir);
        }

        private void AddCustomTheme()
        {
            var dialog = new AddCustomThemeDialog();
            dialog.ShowDialog();

            if (dialog.Created)
            {
                CustomThemes.Add(dialog.ThemeName);
                SelectedCustomThemeIndex = CustomThemes.Count - 1;

                OnPropertyChanged(nameof(SelectedCustomThemeIndex));
                OnPropertyChanged(nameof(IsCustomThemeSelected));

                if (dialog.OpenEditor)
                    EditCustomTheme();
            }
        }

        private void DeleteCustomTheme()
        {
            if (SelectedCustomTheme is null)
                return;

            try
            {
                DeleteCustomThemeStructure(SelectedCustomTheme);
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("AppearanceViewModel::DeleteCustomTheme", ex);
                Frontend.ShowMessageBox(string.Format(Strings.Menu_Appearance_CustomThemes_DeleteFailed, SelectedCustomTheme, ex.Message), MessageBoxImage.Error);
                return;
            }

            // keep the GitHub package registry in step so a deleted
            // theme is not still update-checked (or reinstalled by an
            // update) afterwards
            GithubPackageService.ForgetThemeByInstallName(SelectedCustomTheme);
            GithubThemePackages.ReloadEntries();

            CustomThemes.Remove(SelectedCustomTheme);

            if (CustomThemes.Any())
            {
                SelectedCustomThemeIndex = CustomThemes.Count - 1;
            }
            else
            {
                // nothing left to select: clear the selection instead of
                // leaving the deleted theme recorded as selected
                SelectedCustomThemeIndex = -1;
                SelectedCustomTheme = null;
                SelectedCustomThemeName = "";
                OnPropertyChanged(nameof(SelectedCustomThemeName));
            }

            OnPropertyChanged(nameof(SelectedCustomThemeIndex));
            OnPropertyChanged(nameof(IsCustomThemeSelected));
        }

        private void RenameCustomTheme()
        {
            const string LOG_IDENT = "AppearanceViewModel::RenameCustomTheme";

            if (SelectedCustomTheme is null || SelectedCustomTheme == SelectedCustomThemeName)
                return;

            if (string.IsNullOrEmpty(SelectedCustomThemeName))
            {
                Frontend.ShowMessageBox(Strings.CustomTheme_Add_Errors_NameEmpty, MessageBoxImage.Error);
                return;
            }

            var validationResult = PathValidator.IsFileNameValid(SelectedCustomThemeName);

            if (validationResult != PathValidator.ValidationResult.Ok)
            {
                switch (validationResult)
                {
                    case PathValidator.ValidationResult.IllegalCharacter:
                        Frontend.ShowMessageBox(Strings.CustomTheme_Add_Errors_NameIllegalCharacters, MessageBoxImage.Error);
                        break;
                    case PathValidator.ValidationResult.ReservedFileName:
                        Frontend.ShowMessageBox(Strings.CustomTheme_Add_Errors_NameReserved, MessageBoxImage.Error);
                        break;
                    default:
                        App.Logger.WriteLine(LOG_IDENT, $"Got unhandled PathValidator::ValidationResult {validationResult}");
                        Debug.Assert(false);

                        Frontend.ShowMessageBox(Strings.CustomTheme_Add_Errors_Unknown, MessageBoxImage.Error);
                        break;
                }

                return;
            }

            // better to check for the file instead of the directory so broken themes can be overwritten
            string path = Path.Combine(Paths.CustomThemes, SelectedCustomThemeName, "Theme.xml");
            if (File.Exists(path))
            {
                Frontend.ShowMessageBox(Strings.CustomTheme_Add_Errors_NameTaken, MessageBoxImage.Error);
                return;
            }

            try
            {
                RenameCustomThemeStructure(SelectedCustomTheme, SelectedCustomThemeName);
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(string.Format(Strings.Menu_Appearance_CustomThemes_RenameFailed, SelectedCustomTheme, ex.Message), MessageBoxImage.Error);
                return;
            }

            // keep the GitHub package registry pointing at the renamed
            // theme folder
            GithubPackageService.RenameThemeEntry(SelectedCustomTheme, SelectedCustomThemeName);
            GithubThemePackages.ReloadEntries();

            int idx = CustomThemes.IndexOf(SelectedCustomTheme);
            CustomThemes[idx] = SelectedCustomThemeName;

            SelectedCustomThemeIndex = idx;
            OnPropertyChanged(nameof(SelectedCustomThemeIndex));
        }

        private void EditCustomTheme()
        {
            if (SelectedCustomTheme is null)
                return;

            new BootstrapperEditorWindow(SelectedCustomTheme).ShowDialog();
        }

        private void ExportCustomTheme()
        {
            if (SelectedCustomTheme is null)
                return;

            var dialog = new SaveFileDialog
            {
                FileName = $"{SelectedCustomTheme}.zip",
                Filter = $"{Strings.FileTypes_ZipArchive}|*.zip"
            };

            if (dialog.ShowDialog() != true)
                return;

            string themeDir = Path.Combine(Paths.CustomThemes, SelectedCustomTheme);

            try
            {
                using var memStream = new MemoryStream();
                using var zipStream = new ZipOutputStream(memStream);

                foreach (var filePath in Directory.EnumerateFiles(themeDir, "*.*", SearchOption.AllDirectories))
                {
                    string relativePath = filePath[(themeDir.Length + 1)..];

                    var entry = new ZipEntry(relativePath);
                    entry.DateTime = DateTime.Now;

                    zipStream.PutNextEntry(entry);

                    using var fileStream = File.OpenRead(filePath);
                    fileStream.CopyTo(zipStream);
                }

                zipStream.CloseEntry();
                zipStream.Finish();
                memStream.Position = 0;

                // FileMode.Create, not File.OpenWrite: overwriting a larger
                // existing export must not leave trailing old bytes behind
                // and corrupt the zip
                using var outputStream = new FileStream(dialog.FileName, FileMode.Create, FileAccess.Write);
                memStream.CopyTo(outputStream);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AppearanceViewModel::ExportCustomTheme", "Failed to export the custom theme");
                App.Logger.WriteException("AppearanceViewModel::ExportCustomTheme", ex);
                return;
            }

            Utilities.OpenInExplorer(dialog.FileName, select: true);
        }


        #region Tide appearance theme (accent / backdrop / background)

        public sealed class AppThemePresetEntry
        {
            public string Id { get; init; } = "";
            public string Name { get; init; } = "";
            public Theme Theme { get; init; }
            public string AccentHex { get; init; } = "";
            public AppBackdrop Backdrop { get; init; } = AppBackdrop.Mica;
            public string BackgroundHex { get; init; } = "";
            public System.Windows.Media.Brush SwatchBrush { get; init; } = System.Windows.Media.Brushes.Gray;
            public System.Windows.Media.Brush BackgroundBrush { get; init; } = System.Windows.Media.Brushes.Gray;
        }

        public sealed class AccentSwatchEntry
        {
            public string Hex { get; init; } = "";
            public System.Windows.Media.Brush Brush { get; init; } = System.Windows.Media.Brushes.Gray;
        }

        private static System.Windows.Media.Brush Swatch(string hex) => Brush(hex);

        // flat, plain palettes; "ocean" is the Tide default look
        public List<AppThemePresetEntry> AppThemePresets { get; } = new()
        {
            new() { Id = "ocean", Name = Strings.Menu_Appearance_AppTheme_PresetOcean, Theme = Theme.Default, AccentHex = "#0E7C86", Backdrop = AppBackdrop.Mica, BackgroundHex = "", SwatchBrush = Swatch("#0E7C86"), BackgroundBrush = Swatch("#16323A") },
            new() { Id = "dark", Name = Strings.Menu_Appearance_AppTheme_PresetDark, Theme = Theme.Dark, AccentHex = "#4CC2FF", Backdrop = AppBackdrop.Mica, BackgroundHex = "", SwatchBrush = Swatch("#4CC2FF"), BackgroundBrush = Swatch("#202020") },
            new() { Id = "light", Name = Strings.Menu_Appearance_AppTheme_PresetLight, Theme = Theme.Light, AccentHex = "#0067C0", Backdrop = AppBackdrop.Mica, BackgroundHex = "", SwatchBrush = Swatch("#0067C0"), BackgroundBrush = Swatch("#F3F3F3") },
            new() { Id = "purple", Name = Strings.Menu_Appearance_AppTheme_PresetPurple, Theme = Theme.Dark, AccentHex = "#8764B8", Backdrop = AppBackdrop.Acrylic, BackgroundHex = "#241B33", SwatchBrush = Swatch("#8764B8"), BackgroundBrush = Swatch("#241B33") },
            new() { Id = "green", Name = Strings.Menu_Appearance_AppTheme_PresetGreen, Theme = Theme.Dark, AccentHex = "#3A9E6E", Backdrop = AppBackdrop.Mica, BackgroundHex = "#16261E", SwatchBrush = Swatch("#3A9E6E"), BackgroundBrush = Swatch("#16261E") },
            new() { Id = "sunset", Name = Strings.Menu_Appearance_AppTheme_PresetSunset, Theme = Theme.Dark, AccentHex = "#D96C33", Backdrop = AppBackdrop.Acrylic, BackgroundHex = "#2E1D16", SwatchBrush = Swatch("#D96C33"), BackgroundBrush = Swatch("#2E1D16") },
        };

        public List<AccentSwatchEntry> AccentSwatches { get; } = new[]
        {
            "#0E7C86", "#0067C0", "#4CC2FF", "#8764B8", "#B146C2", "#C2396B",
            "#D13438", "#D96C33", "#CA8A04", "#3A9E6E", "#107C41", "#5D5D5D"
        }.Select(hex => new AccentSwatchEntry { Hex = hex, Brush = Swatch(hex) }).ToList();

        private void RefreshAppTheme()
        {
            if (Window.GetWindow(_page) is MainWindow window)
                window.ApplyTheme();

            // surface background-image failures instead of silently
            // dropping the image
            string? error = Seastrap.Utility.AppThemeApplier.ApplyBackground();
            AppThemeStatusText = error is null
                ? String.Empty
                : String.Format(Strings.Menu_Appearance_AppTheme_BackgroundImageFailed, error);
            OnPropertyChanged(nameof(AppThemeStatusText));
            OnPropertyChanged(nameof(AppAccentHex));
            OnPropertyChanged(nameof(AppBackgroundHex));
            OnPropertyChanged(nameof(AppBackdropChoice));
            OnPropertyChanged(nameof(Theme));
        }

        public string AppThemeStatusText { get; private set; } = "";

        public ICommand ApplyAppThemePresetCommand => new RelayCommand<AppThemePresetEntry>(preset =>
        {
            if (preset is null)
                return;

            App.Settings.Prop.AppThemePreset = preset.Id;
            App.Settings.Prop.Theme = preset.Theme;
            App.Settings.Prop.AppAccentColor = preset.AccentHex;
            App.Settings.Prop.AppBackdrop = preset.Backdrop;
            App.Settings.Prop.AppBackgroundColor = preset.BackgroundHex;
            RefreshAppTheme();
        });

        public ICommand ApplyAccentSwatchCommand => new RelayCommand<AccentSwatchEntry>(swatch =>
        {
            if (swatch is null)
                return;

            App.Settings.Prop.AppAccentColor = swatch.Hex;
            App.Settings.Prop.AppThemePreset = "";
            RefreshAppTheme();
        });

        public string AppAccentHex
        {
            get => App.Settings.Prop.AppAccentColor;
            set
            {
                if (String.IsNullOrWhiteSpace(value))
                {
                    App.Settings.Prop.AppAccentColor = "";
                }
                else if (Seastrap.Utility.AppThemeApplier.ParseHexColor(value) is { } color)
                {
                    App.Settings.Prop.AppAccentColor = Seastrap.Utility.AppThemeApplier.ToHex(color);
                }
                else
                {
                    AppThemeStatusText = Strings.Menu_Appearance_AppTheme_InvalidColor;
                    OnPropertyChanged(nameof(AppThemeStatusText));
                    return;
                }

                App.Settings.Prop.AppThemePreset = "";
                RefreshAppTheme();
            }
        }

        public ICommand FollowSystemAccentCommand => new RelayCommand(() =>
        {
            App.Settings.Prop.AppAccentColor = "";
            App.Settings.Prop.AppThemePreset = "";
            RefreshAppTheme();
        });

        public IEnumerable<AppBackdrop> AppBackdrops { get; } = Enum.GetValues(typeof(AppBackdrop)).Cast<AppBackdrop>();

        public AppBackdrop AppBackdropChoice
        {
            get => App.Settings.Prop.AppBackdrop;
            set
            {
                App.Settings.Prop.AppBackdrop = value;
                RefreshAppTheme();
            }
        }

        public string AppBackgroundHex
        {
            get => App.Settings.Prop.AppBackgroundColor;
            set
            {
                if (String.IsNullOrWhiteSpace(value))
                {
                    App.Settings.Prop.AppBackgroundColor = "";
                }
                else if (Seastrap.Utility.AppThemeApplier.ParseHexColor(value) is { } color)
                {
                    App.Settings.Prop.AppBackgroundColor = Seastrap.Utility.AppThemeApplier.ToHex(color);
                }
                else
                {
                    AppThemeStatusText = Strings.Menu_Appearance_AppTheme_InvalidColor;
                    OnPropertyChanged(nameof(AppThemeStatusText));
                    return;
                }

                App.Settings.Prop.AppThemePreset = "";
                RefreshAppTheme();
            }
        }

        public string AppBackgroundImagePath
        {
            get => App.Settings.Prop.AppBackgroundImagePath;
            set
            {
                App.Settings.Prop.AppBackgroundImagePath = (value ?? "").Trim();
                RefreshAppTheme();
            }
        }

        public ICommand BrowseBackgroundImageCommand => new RelayCommand(() =>
        {
            var dialog = new OpenFileDialog
            {
                Filter = $"{Strings.Menu_Appearance_AppTheme_ImageFiles}|*.png;*.jpg;*.jpeg;*.bmp;*.webp"
            };

            if (dialog.ShowDialog() != true)
                return;

            AppBackgroundImagePath = dialog.FileName;
            OnPropertyChanged(nameof(AppBackgroundImagePath));
        });

        public ICommand ClearBackgroundImageCommand => new RelayCommand(() =>
        {
            AppBackgroundImagePath = "";
            OnPropertyChanged(nameof(AppBackgroundImagePath));
        });

        public double AppBackgroundImageDimPercent
        {
            get => App.Settings.Prop.AppBackgroundImageDimPercent;
            set
            {
                App.Settings.Prop.AppBackgroundImageDimPercent = (int)Math.Clamp(Math.Round(value), 0, 90);
                RefreshAppTheme();
            }
        }

        public bool AppBackgroundImageBlur
        {
            get => App.Settings.Prop.AppBackgroundImageBlur;
            set
            {
                App.Settings.Prop.AppBackgroundImageBlur = value;
                RefreshAppTheme();
            }
        }

        #endregion

        #region Theme preview + auto-update (items 46, 50)

        private Theme _previewTheme;

        /// <summary>
        /// Item 46: the theme being previewed. Selecting it only
        /// recolors the preview sample below; nothing is applied (or
        /// saved) until ApplyPreviewThemeCommand runs.
        /// </summary>
        public Theme PreviewTheme
        {
            get => _previewTheme;
            set
            {
                _previewTheme = value;
                OnPropertyChanged(nameof(PreviewTheme));
                OnPropertyChanged(nameof(PreviewBackgroundBrush));
                OnPropertyChanged(nameof(PreviewSurfaceBrush));
                OnPropertyChanged(nameof(PreviewTextBrush));
                OnPropertyChanged(nameof(PreviewSecondaryTextBrush));
                OnPropertyChanged(nameof(PreviewAccentBrush));
                OnPropertyChanged(nameof(PreviewIsCurrentText));
            }
        }

        private bool PreviewIsDark => _previewTheme.GetFinal() == Theme.Dark;

        private static System.Windows.Media.SolidColorBrush Brush(string hex)
        {
            var brush = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        // flat Fluent-style swatches matching the Light/Dark app themes
        public System.Windows.Media.Brush PreviewBackgroundBrush => Brush(PreviewIsDark ? "#202020" : "#F3F3F3");
        public System.Windows.Media.Brush PreviewSurfaceBrush => Brush(PreviewIsDark ? "#2C2C2C" : "#FFFFFF");
        public System.Windows.Media.Brush PreviewTextBrush => Brush(PreviewIsDark ? "#FFFFFF" : "#1B1B1B");
        public System.Windows.Media.Brush PreviewSecondaryTextBrush => Brush(PreviewIsDark ? "#C8C8C8" : "#5D5D5D");
        public System.Windows.Media.Brush PreviewAccentBrush => Brush(PreviewIsDark ? "#4CC2FF" : "#0067C0");

        public string PreviewIsCurrentText => _previewTheme == App.Settings.Prop.Theme
            ? Strings.Menu_Appearance_ThemePreview_IsCurrent
            : String.Empty;

        public ICommand ApplyPreviewThemeCommand => new RelayCommand(() =>
        {
            Theme = _previewTheme;
            OnPropertyChanged(nameof(Theme));
            OnPropertyChanged(nameof(PreviewIsCurrentText));
        });

        // item 50 surface (same settings as the Mods page card)
        public bool ModThemeAutoUpdateEnabled
        {
            get => App.Settings.Prop.ModThemeAutoUpdateEnabled;
            set => App.Settings.Prop.ModThemeAutoUpdateEnabled = value;
        }

        public string ModThemeAutoUpdateLastCheckText => App.Settings.Prop.ModThemeAutoUpdateLastCheckUtc is { } last
            ? String.Format(Strings.Menu_Mods_AutoUpdate_LastCheck,
                last.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture))
            : Strings.Menu_Mods_AutoUpdate_NeverChecked;

        #endregion

        private void PopulateCustomThemes()
        {
            string? selected = App.Settings.Prop.SelectedCustomTheme;

            Directory.CreateDirectory(Paths.CustomThemes);

            foreach (string directory in Directory.GetDirectories(Paths.CustomThemes))
            {
                if (!File.Exists(Path.Combine(directory, "Theme.xml")))
                    continue; // missing the main theme file, ignore

                string name = Path.GetFileName(directory);
                CustomThemes.Add(name);
            }

            if (selected != null)
            {
                int idx = CustomThemes.IndexOf(selected);

                if (idx != -1)
                {
                    SelectedCustomThemeIndex = idx;
                    SelectedCustomThemeName = selected;
                }
                else
                {
                    SelectedCustomTheme = null;
                    SelectedCustomThemeIndex = -1;
                }
            }
            else
            {
                // no theme was selected: keep it that way. The index
                // defaults to -1 so merely opening this page does not
                // select (and record) the first theme.
                SelectedCustomThemeIndex = -1;
            }
        }

        public string? SelectedCustomTheme
        {
            get => App.Settings.Prop.SelectedCustomTheme;
            set => App.Settings.Prop.SelectedCustomTheme = value;
        }

        public string SelectedCustomThemeName { get; set; } = "";

        // -1 = nothing selected; defaulting to 0 made the ListBox select
        // the first theme on page open and record it as the selection
        public int SelectedCustomThemeIndex { get; set; } = -1;

        public ObservableCollection<string> CustomThemes { get; set; } = new();
        public bool IsCustomThemeSelected => SelectedCustomTheme is not null;
    }
}
