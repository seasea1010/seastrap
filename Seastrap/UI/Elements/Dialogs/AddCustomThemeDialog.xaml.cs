using Seastrap.UI.Elements.Base;
using Seastrap.UI.ViewModels.Dialogs;
using Microsoft.Win32;
using System.IO.Compression;
using System.Windows;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// Interaction logic for AddCustomThemeDialog.xaml
    /// </summary>
    public partial class AddCustomThemeDialog : WpfUiWindow
    {
        private const int CreateNewTabId = 0;
        private const int ImportTabId = 1;

        private readonly AddCustomThemeViewModel _viewModel;

        public bool Created { get; private set; } = false;
        public string ThemeName { get; private set; } = "";
        public bool OpenEditor { get; private set; } = false;

        public AddCustomThemeDialog()
        {
            _viewModel = new AddCustomThemeViewModel();
            _viewModel.Name = GenerateRandomName();

            DataContext = _viewModel;

            InitializeComponent();
        }

        private static string GetThemePath(string name)
        {
            return Path.Combine(Paths.CustomThemes, name, "Theme.xml");
        }

        private static string GenerateRandomName()
        {
            int count = Directory.GetDirectories(Paths.CustomThemes).Count();

            int i = count + 1;
            string name = string.Format(Strings.CustomTheme_DefaultName, i);

            // TODO: this sucks
            if (File.Exists(GetThemePath(name)))
                name = string.Format(Strings.CustomTheme_DefaultName, $"{i}-{Random.Shared.Next(1, 100000)}"); // easy

            return name;
        }

        private static string GetUniqueName(string name)
        {
            const int maxTries = 100;

            if (!File.Exists(GetThemePath(name)))
                return name;

            for (int i = 1; i <= maxTries; i++)
            {
                string newName = $"{name}_{i}";
                if (!File.Exists(GetThemePath(newName)))
                    return newName;
            }

            // last resort
            return $"{name}_{Random.Shared.Next(maxTries+1, 1_000_000)}";
        }

        private static void CreateCustomTheme(string name, CustomThemeTemplate template)
        {
            string dir = Path.Combine(Paths.CustomThemes, name);

            // defense in depth behind the name validation: never
            // recursively delete anything that is not strictly inside
            // the custom themes folder (a name like ".." would resolve
            // to the install folder itself)
            if (!PathValidator.IsContainedUnder(Paths.CustomThemes, dir))
                throw new InvalidOperationException($"Custom theme name '{name}' resolves outside the custom themes folder.");

            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);

            string themeFilePath = Path.Combine(dir, "Theme.xml");

            string templateContent = template.GetFileContents();

            File.WriteAllText(themeFilePath, templateContent);
        }

        private bool ValidateCreateNew()
        {
            const string LOG_IDENT = "AddCustomThemeDialog::ValidateCreateNew";

            if (string.IsNullOrEmpty(_viewModel.Name))
            {
                _viewModel.NameError = Strings.CustomTheme_Add_Errors_NameEmpty;
                return false;
            }

            var validationResult = PathValidator.IsFileNameValid(_viewModel.Name);

            if (validationResult != PathValidator.ValidationResult.Ok)
            {
                switch (validationResult)
                {
                    case PathValidator.ValidationResult.IllegalCharacter:
                        _viewModel.NameError = Strings.CustomTheme_Add_Errors_NameIllegalCharacters;
                        break;
                    case PathValidator.ValidationResult.ReservedFileName:
                        _viewModel.NameError = Strings.CustomTheme_Add_Errors_NameReserved;
                        break;
                    default:
                        App.Logger.WriteLine(LOG_IDENT, $"Got unhandled PathValidator::ValidationResult {validationResult}");
                        Debug.Assert(false);

                        _viewModel.NameError = Strings.CustomTheme_Add_Errors_Unknown;
                        break;
                }

                return false;
            }

            // better to check for the file instead of the directory so broken themes can be overwritten
            string path = Path.Combine(Paths.CustomThemes, _viewModel.Name, "Theme.xml");
            if (File.Exists(path))
            {
                _viewModel.NameError = Strings.CustomTheme_Add_Errors_NameTaken;
                return false;
            }    

            return true;
        }

        private bool ValidateImport()
        {
            const string LOG_IDENT = "AddCustomThemeDialog::ValidateImport";

            string filename = Path.GetFileName(_viewModel.FilePath);

            if (!filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                _viewModel.FileError = Strings.CustomTheme_Add_Errors_FileNotZip;
                return false;
            }

            if (filename.StartsWith("."))
            {
                // i'm lazy and this probably doesn't warrant a whole
                // new error message with 20 different translations for
                // attempted abuse
                _viewModel.FileError = Strings.CustomTheme_Add_Errors_FileNotZip;
                return false;
            }

            try
            {
                using var zipFile = ZipFile.OpenRead(_viewModel.FilePath);
                var entries = zipFile.Entries;

                bool foundThemeFile = false;

                foreach (var entry in entries)
                {
                    if (entry.FullName == "Theme.xml")
                    {
                        foundThemeFile = true;
                        break;
                    }
                }

                if (!foundThemeFile)
                {
                    _viewModel.FileError = Strings.CustomTheme_Add_Errors_ZipMissingThemeFile;
                    return false;
                }

                return true;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                // invalid archive, or the file vanished / became
                // unreadable between picking and validating it
                App.Logger.WriteLine(LOG_IDENT, "Could not read the theme archive");
                App.Logger.WriteException(LOG_IDENT, ex);

                _viewModel.FileError = Strings.CustomTheme_Add_Errors_ZipInvalidData;
                return false;
            }
        }

        private void CreateNew()
        {
            if (!ValidateCreateNew())
                return;

            try
            {
                CreateCustomTheme(_viewModel.Name, _viewModel.Template);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("AddCustomThemeDialog::CreateNew", "Failed to create the custom theme");
                App.Logger.WriteException("AddCustomThemeDialog::CreateNew", ex);

                _viewModel.NameError = Strings.CustomTheme_Add_Errors_Unknown;
                return;
            }

            Created = true;
            ThemeName = _viewModel.Name;
            OpenEditor = true;

            Close();
        }

        private void Import()
        {
            const string LOG_IDENT = "AddCustomThemeDialog::Import";

            if (!ValidateImport())
                return;

            // validate the archive's entry names and sizes before anything is
            // extracted, so a malicious or oversized theme zip never touches disk
            if (!ZipSafety.ValidateArchive(_viewModel.FilePath, 500, 256 * 1024 * 1024, LOG_IDENT))
            {
                _viewModel.FileError = Strings.CustomTheme_Add_Errors_ZipInvalidData;
                return;
            }

            // a theme is only ever read as XML/images/fonts; an
            // executable or script inside the archive has no business
            // being dropped into the themes folder (same rule the
            // GitHub theme install applies)
            try
            {
                using var zipFile = ZipFile.OpenRead(_viewModel.FilePath);

                if (zipFile.Entries.Any(entry =>
                        GithubPackageService.ExecutableExtensions.Contains(Path.GetExtension(entry.FullName))))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Refusing theme archive containing an executable/script file");
                    _viewModel.FileError = Strings.CustomTheme_Add_Errors_ZipInvalidData;
                    return;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read the theme archive");
                App.Logger.WriteException(LOG_IDENT, ex);
                _viewModel.FileError = Strings.CustomTheme_Add_Errors_ZipInvalidData;
                return;
            }

            string fileName = Path.GetFileNameWithoutExtension(_viewModel.FilePath);
            string name = GetUniqueName(fileName);

            string directory = Path.Combine(Paths.CustomThemes, name);

            // the name comes from the archive's file name, so apply the
            // same containment check as theme creation before deleting
            // or extracting anything
            if (!PathValidator.IsContainedUnder(Paths.CustomThemes, directory))
            {
                _viewModel.FileError = Strings.CustomTheme_Add_Errors_ZipInvalidData;
                return;
            }

            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, true);
                Directory.CreateDirectory(directory);

                var fastZip = new ICSharpCode.SharpZipLib.Zip.FastZip();
                fastZip.ExtractZip(_viewModel.FilePath, directory, null);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to extract the theme archive");
                App.Logger.WriteException(LOG_IDENT, ex);

                // do not leave a half-extracted theme behind
                try
                {
                    if (Directory.Exists(directory))
                        Directory.Delete(directory, true);
                }
                catch
                {
                    // best effort cleanup only
                }

                _viewModel.FileError = Strings.CustomTheme_Add_Errors_ZipInvalidData;
                return;
            }

            Created = true;
            ThemeName = name;
            OpenEditor = false;

            Close();
        }

        private void OnOkButtonClicked(object sender, RoutedEventArgs e)
        {
            if (_viewModel.SelectedTab == CreateNewTabId)
                CreateNew();
            else
                Import();
        }

        private void OnImportButtonClicked(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = $"{Strings.FileTypes_ZipArchive}|*.zip"
            };

            if (dialog.ShowDialog() != true)
                return;

            _viewModel.FilePath = dialog.FileName;
        }
    }
}
