using System.Windows.Controls;
using System.Windows.Input;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Controls
{
    /// <summary>
    /// Settings-plus cards (items 71-80) hosted on the Tide settings
    /// page. Owns its own view model so the host page's view model
    /// stays untouched; shortcut capture key presses are intercepted
    /// here before they can trigger the window-level shortcuts.
    /// </summary>
    public partial class SettingsPlusControl : UserControl
    {
        private readonly SettingsPlusViewModel _viewModel = new();

        public SettingsPlusControl()
        {
            DataContext = _viewModel;
            InitializeComponent();
            Loaded += (_, _) => _viewModel.Refresh();

            // losing keyboard focus (clicking elsewhere, switching
            // page/window) cancels a pending shortcut capture so a
            // later key press is not swallowed as a binding
            LostKeyboardFocus += (_, e) =>
            {
                if (!IsKeyboardFocusWithin)
                    _viewModel.CancelCapture();
            };
            Unloaded += (_, _) => _viewModel.CancelCapture();
        }

        private void Control_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_viewModel.IsCapturingShortcut && _viewModel.HandleCaptureKey(e))
                e.Handled = true;
        }
    }
}
