using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using Microsoft.Win32;

using Windows.Win32;
using Windows.Win32.UI.Shell;
using Windows.Win32.Foundation;

using CommunityToolkit.Mvvm.Input;

using Seastrap.Models.SettingTasks;
using Seastrap.AppData;

using FontFamily = System.Windows.Media.FontFamily;

namespace Seastrap.UI.ViewModels.Settings
{
    public class ModsViewModel : NotifyPropertyChangedViewModel
    {
        public ModsViewModel()
        {
            RefreshDownloadedGoogleFonts();
        }

        /// <summary>Install-from-GitHub card (mods) shown on this page.</summary>
        public GithubPackagesViewModel GithubModPackages { get; } = new(GithubPackageKind.Mod);

        private void OpenModsFolder() => Process.Start("explorer.exe", Paths.Modifications);

        // known single-font magic bytes, accepted regardless of the
        // file extension: a TrueType-outline .otf starts with
        // 0x00010000, older TrueType files with 'true'/'typ1', and an
        // .ttf can carry CFF outlines ('OTTO'). Same set
        // GoogleFontsService.IsFontFile accepts. The 'ttcf' collection
        // magic is deliberately absent.
        private readonly byte[][] FontHeaders = new[]
        {
            new byte[4] { 0x00, 0x01, 0x00, 0x00 },
            new byte[4] { 0x4F, 0x54, 0x54, 0x4F }, // OTTO
            new byte[4] { 0x74, 0x72, 0x75, 0x65 }, // true
            new byte[4] { 0x74, 0x79, 0x70, 0x31 }  // typ1
        };

        private void ManageCustomFont()
        {
            if (!String.IsNullOrEmpty(TextFontTask.NewState))
            {
                TextFontTask.BoldSourcePath = null;
                TextFontTask.NewState = "";
            }
            else
            {
                var dialog = new OpenFileDialog
                {
                    Filter = $"{Strings.Menu_FontFiles}|*.ttf;*.otf;*.ttc"
                };

                if (dialog.ShowDialog() != true)
                    return;

                string type = Path.GetExtension(dialog.FileName).TrimStart('.').ToLowerInvariant();

                // font collections hold several fonts in one file and the
                // client cannot use them as a single face, so reject them
                // outright instead of silently applying a file that will
                // never take effect
                if (type == "ttc")
                {
                    Frontend.ShowMessageBox(Strings.Menu_Mods_Misc_CustomFont_TtcNotSupported, MessageBoxImage.Error);
                    return;
                }

                // any known font magic is accepted whatever the
                // extension says (see FontHeaders); only the first four
                // bytes are read, and an unreadable file gets the same
                // invalid-font error instead of crashing this handler
                bool valid = false;

                try
                {
                    using var stream = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);

                    byte[] header = new byte[4];

                    valid = stream.Read(header, 0, header.Length) == header.Length
                        && FontHeaders.Any(x => header.SequenceEqual(x));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine("ModsViewModel::ManageCustomFont", $"Could not read the header of '{dialog.FileName}'");
                    App.Logger.WriteException("ModsViewModel::ManageCustomFont", ex);
                }

                if (!valid)
                {
                    Frontend.ShowMessageBox(Strings.Menu_Mods_Misc_CustomFont_Invalid, MessageBoxImage.Error);
                    return;
                }

                // a local file pick has no separate bold file
                TextFontTask.BoldSourcePath = null;
                TextFontTask.NewState = dialog.FileName;
            }

            OnPropertyChanged(nameof(ChooseCustomFontVisibility));
            OnPropertyChanged(nameof(DeleteCustomFontVisibility));
            OnPropertyChanged(nameof(AppliedCustomFontDescription));
        }

        /// <summary>
        /// Description text for the custom font card: the name of the font
        /// that is currently set to be applied (when one is), plus the
        /// note about where a custom font structurally cannot apply, so
        /// the card never promises more than the mod can do.
        /// </summary>
        public string? AppliedCustomFontDescription
        {
            get
            {
                string? name = GetCustomFontFamilyName();

                if (name is null)
                    return Strings.Menu_Mods_Misc_CustomFont_Limitations;

                return String.Format(Strings.Menu_Mods_Misc_CustomFont_AppliedFont, name) + "\n" + Strings.Menu_Mods_Misc_CustomFont_Limitations;
            }
        }

        /// <summary>
        /// The family name of the font the custom font mod will apply,
        /// read from the font file itself so it stays truthful for
        /// file-dialog picks and across restarts. TextFontTask.NewState is
        /// the file the mod copies into the Modifications fonts folder
        /// when settings are saved; right after this page loads it points at the applied
        /// font file itself (Paths.GetAppliedCustomFont()), so this
        /// reflects the applied font in every state the card can be in.
        /// Falls back to the file name when the family name cannot be
        /// read.
        /// </summary>
        private string? GetCustomFontFamilyName()
        {
            const string LOG_IDENT = "ModsViewModel::GetCustomFontFamilyName";

            string? path = TextFontTask.NewState;

            if (String.IsNullOrEmpty(path) || !File.Exists(path))
                return null;

            try
            {
                // build a proper file URI instead of passing the raw path
                // to new Uri, which misparses legal file names containing
                // '#' or '%'
                var uriBuilder = new UriBuilder
                {
                    Scheme = Uri.UriSchemeFile,
                    Host = String.Empty,
                    Path = Path.GetFullPath(path)
                };

                var glyphTypeface = new System.Windows.Media.GlyphTypeface(uriBuilder.Uri);

                if (glyphTypeface.FamilyNames.TryGetValue(CultureInfo.GetCultureInfo("en-US"), out string? englishName) && !String.IsNullOrEmpty(englishName))
                    return englishName;

                string? anyName = glyphTypeface.FamilyNames.Values.FirstOrDefault();

                if (!String.IsNullOrEmpty(anyName))
                    return anyName;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not read a family name from '{path}'");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return Path.GetFileName(path);
        }

        public ICommand OpenModsFolderCommand => new RelayCommand(OpenModsFolder);

        public Visibility ChooseCustomFontVisibility => !String.IsNullOrEmpty(TextFontTask.NewState) ? Visibility.Collapsed : Visibility.Visible;

        public Visibility DeleteCustomFontVisibility => !String.IsNullOrEmpty(TextFontTask.NewState) ? Visibility.Visible : Visibility.Collapsed;

        public ICommand ManageCustomFontCommand => new RelayCommand(ManageCustomFont);

        #region Google Fonts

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

        /// <summary>
        /// Names of the Google Fonts families that have already been
        /// downloaded, offered on the custom font card so one can be
        /// re-applied without downloading it again.
        /// </summary>
        public ObservableCollection<string> DownloadedGoogleFonts { get; } = new();

        /// <summary>
        /// Acts purely as a picker: setting this applies the chosen
        /// downloaded family as the custom font, and the value then reads
        /// back as null so the same family can be picked again later.
        /// </summary>
        public string? SelectedGoogleFontName
        {
            get => null;
            set
            {
                if (!String.IsNullOrEmpty(value))
                    ApplyDownloadedGoogleFont(value);

                OnPropertyChanged(nameof(SelectedGoogleFontName));
            }
        }

        // the picker above resets its own selection back to null as soon as
        // a family is applied, so the family to preview has to be kept in
        // its own state here; it is updated from ApplyDownloadedGoogleFont,
        // the one path both picking from the list and adding a new family
        // go through
        private string? _googleFontPreviewFamilyName;

        /// <summary>
        /// The resolved font family for the preview line, or null when no
        /// family has been picked yet or it cannot be resolved (the preview
        /// then renders in the normal UI font).
        /// </summary>
        public FontFamily? GoogleFontPreviewFamily => _googleFontPreviewFamilyName is null ? null : ResolvePreviewFontFamily(_googleFontPreviewFamilyName);

        /// <summary>
        /// The preview line stays hidden until a family has actually been
        /// picked or added, so the card doesn't show a meaningless preview
        /// in the default font before anything has been chosen.
        /// </summary>
        public Visibility GoogleFontPreviewVisibility => _googleFontPreviewFamilyName is null ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>
        /// Resolve a family name to a font family for previewing.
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
                App.Logger.WriteLine("ModsViewModel::ResolvePreviewFontFamily", $"Failed to resolve a preview font for '{familyName}'");
                App.Logger.WriteException("ModsViewModel::ResolvePreviewFontFamily", ex);

                return null;
            }
        }

        public ICommand AddGoogleFontCommand => new RelayCommand(AddGoogleFont);

        private void RefreshDownloadedGoogleFonts()
        {
            DownloadedGoogleFonts.Clear();

            foreach (string name in GoogleFontsService.DownloadedFamilies.Select(x => x.Name).OrderBy(x => x))
                DownloadedGoogleFonts.Add(name);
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

                RefreshDownloadedGoogleFonts();

                ApplyDownloadedGoogleFont(family.Name);
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("ModsViewModel::AddGoogleFont", ex);

                Frontend.ShowMessageBox($"{Strings.Menu_Mods_Misc_CustomFont_GoogleFonts_Failed}\n\n{ex.Message}", MessageBoxImage.Error);
            }
            finally
            {
                _addingGoogleFont = false;
            }
        }

        private void ApplyDownloadedGoogleFont(string familyName)
        {
            var family = GoogleFontsService.FindFamily(familyName);

            // the custom font mod only needs the regular (400) file; fall
            // back to whatever file the family has if 400 is missing
            string? filePath = family is null ? null
                : GoogleFontsService.GetFontFilePath(family, 400) ?? GoogleFontsService.GetFirstFontFilePath(family);

            if (filePath is null)
            {
                Frontend.ShowMessageBox(Strings.Menu_Mods_Misc_CustomFont_GoogleFonts_Failed, MessageBoxImage.Error);
                return;
            }

            // the downloaded bold (700) file goes along as the task's
            // bold source, so heavy faces can point at a real bold file
            // instead of being flattened onto the regular one
            string? boldFilePath = family is null ? null : GoogleFontsService.GetFontFilePath(family, 700);

            // the built-in custom font mod just consumes a font file on
            // disk: pointing the task's state at the downloaded file is
            // all it takes for it to be applied when settings are saved,
            // exactly like a file picked through the file dialog
            TextFontTask.BoldSourcePath = boldFilePath;
            TextFontTask.NewState = filePath;

            _googleFontPreviewFamilyName = familyName;

            OnPropertyChanged(nameof(ChooseCustomFontVisibility));
            OnPropertyChanged(nameof(DeleteCustomFontVisibility));
            OnPropertyChanged(nameof(AppliedCustomFontDescription));
            OnPropertyChanged(nameof(GoogleFontPreviewFamily));
            OnPropertyChanged(nameof(GoogleFontPreviewVisibility));
        }

        #endregion

        public ICommand OpenCompatSettingsCommand => new RelayCommand(OpenCompatSettings);

        public ModPresetTask OldAvatarBackgroundTask { get; } = new("OldAvatarBackground", @"ExtraContent\places\Mobile.rbxl", "OldAvatarBackground.rbxl");

        public ModPresetTask OldCharacterSoundsTask { get; } = new("OldCharacterSounds", new()
        {
            { @"content\sounds\action_footsteps_plastic.mp3", "Sounds.OldWalk.mp3"  },
            { @"content\sounds\action_jump.mp3",              "Sounds.OldJump.mp3"  },
            { @"content\sounds\action_get_up.mp3",            "Sounds.OldGetUp.mp3" },
            { @"content\sounds\action_falling.mp3",           "Sounds.Empty.mp3"    },
            { @"content\sounds\action_jump_land.mp3",         "Sounds.Empty.mp3"    },
            { @"content\sounds\action_swim.mp3",              "Sounds.Empty.mp3"    },
            { @"content\sounds\impact_water.mp3",             "Sounds.Empty.mp3"    }
        });

        public EmojiModPresetTask EmojiFontTask { get; } = new();

        public EnumModPresetTask<Enums.CursorType> CursorTypeTask { get; } = new("CursorType", new()
        {
            {
                Enums.CursorType.From2006, new()
                {
                    { @"content\textures\Cursors\KeyboardMouse\ArrowCursor.png",    "Cursor.From2006.ArrowCursor.png"    },
                    { @"content\textures\Cursors\KeyboardMouse\ArrowFarCursor.png", "Cursor.From2006.ArrowFarCursor.png" }
                }
            },
            {
                Enums.CursorType.From2013, new()
                {
                    { @"content\textures\Cursors\KeyboardMouse\ArrowCursor.png",    "Cursor.From2013.ArrowCursor.png"    },
                    { @"content\textures\Cursors\KeyboardMouse\ArrowFarCursor.png", "Cursor.From2013.ArrowFarCursor.png" }
                }
            }
        });

        public FontModPresetTask TextFontTask { get; } = new();

        private void OpenCompatSettings()
        {
            string path = new RobloxPlayerData().ExecutablePath;

            if (File.Exists(path))
                PInvoke.SHObjectProperties(HWND.Null, SHOP_TYPE.SHOP_FILEPATH, path, "Compatibility");
            else
                Frontend.ShowMessageBox(Strings.Common_RobloxNotInstalled, MessageBoxImage.Error);

        }
    }
}
