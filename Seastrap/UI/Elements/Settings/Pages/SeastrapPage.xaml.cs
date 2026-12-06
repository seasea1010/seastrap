using System.Windows;
using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for SeastrapPage.xaml
    /// </summary>
    public partial class SeastrapPage
    {
        // DragEnter/DragLeave also fire when the pointer crosses child
        // elements, so count entries instead of toggling on each event
        private int _dragEnterCount;

        public SeastrapPage()
        {
            DataContext = new SeastrapViewModel();
            InitializeComponent();
        }

        private static bool IsFileDrop(DragEventArgs e)
            => e.Data.GetDataPresent(DataFormats.FileDrop);

        private void Page_DragEnter(object sender, DragEventArgs e)
        {
            if (!IsFileDrop(e))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            _dragEnterCount++;
            DropOverlay.Visibility = Visibility.Visible;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        private void Page_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = IsFileDrop(e) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Page_DragLeave(object sender, DragEventArgs e)
        {
            if (_dragEnterCount > 0)
                _dragEnterCount--;

            if (_dragEnterCount == 0)
                DropOverlay.Visibility = Visibility.Collapsed;

            e.Handled = true;
        }

        private void Page_Drop(object sender, DragEventArgs e)
        {
            _dragEnterCount = 0;
            DropOverlay.Visibility = Visibility.Collapsed;
            e.Handled = true;

            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
                return;

            if (paths.Length > 1)
            {
                Frontend.ShowMessageBox(Strings.Menu_Bloxstrap_SettingsTransfer_DropMultipleFiles, MessageBoxImage.Warning);
                return;
            }

            string path = paths[0];

            if (!String.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            {
                Frontend.ShowMessageBox(Strings.Menu_Bloxstrap_SettingsTransfer_DropNotJsonFile, MessageBoxImage.Warning);
                return;
            }

            // same pipeline as the "Import from file" button: validation,
            // confirmation, secrets preserved, applied/skipped summary.
            // Bloxstrap/Voidstrap-shaped JSON is handled by that pipeline.
            if (DataContext is SeastrapViewModel viewModel)
                viewModel.ImportDroppedSettingsFile(path);
        }
    }
}
