using System.Windows;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// Everything the manual update confirmation dialog needs to show,
    /// gathered by <see cref="Installer.HandleUpgrade"/> beforehand.
    /// </summary>
    public class ManualUpdateDialogOptions
    {
        public string InstalledVersion { get; set; } = "";

        public string NewVersion { get; set; } = "";

        public string FileSizeText { get; set; } = "";

        public string SignerName { get; set; } = "";

        public bool IsDowngrade { get; set; } = false;

        public bool SignerMismatch { get; set; } = false;

        public bool IsReinstall { get; set; } = false;
    }

    /// <summary>
    /// Interaction logic for ManualUpdateDialog.xaml
    /// </summary>
    public partial class ManualUpdateDialog
    {
        public MessageBoxResult Result = MessageBoxResult.Cancel;

        private readonly ManualUpdateDialogOptions _options;

        public ManualUpdateDialog(ManualUpdateDialogOptions options)
        {
            _options = options;

            InitializeComponent();

            if (_options.IsReinstall)
            {
                VersionArrowText.Visibility = Visibility.Collapsed;
                ReinstallText.Visibility = Visibility.Visible;
            }
            else
            {
                VersionArrowText.Text = $"v{_options.InstalledVersion} → v{_options.NewVersion}";
            }

            VersionValueText.Text = _options.NewVersion;
            SizeValueText.Text = _options.FileSizeText;
            SignerValueText.Text = _options.SignerName;

            if (_options.IsDowngrade)
                DowngradeBand.Visibility = Visibility.Visible;

            if (_options.SignerMismatch)
            {
                SignerBand.Visibility = Visibility.Visible;
                UpdateButton.IsEnabled = false;
            }
        }

        private void SignerCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            UpdateButton.IsEnabled = SignerCheckBox.IsChecked == true;
        }

        private void UpdateButton_Click(object sender, RoutedEventArgs e)
        {
            Result = MessageBoxResult.OK;
            Close();
        }
    }
}
