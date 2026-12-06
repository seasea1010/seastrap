using Seastrap.UI.Elements.Bootstrapper.Base;
using Seastrap.UI.ViewModels.Bootstrapper;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace Seastrap.UI.Elements.Bootstrapper
{
    /// <summary>
    /// Interaction logic for FluentDialog.xaml
    /// </summary>
    public partial class FluentDialog : IBootstrapperDialog
    {
        private readonly FluentDialogViewModel _viewModel;

        public Seastrap.Bootstrapper? Bootstrapper { get; set; }

        private bool _isClosing;

        #region UI Elements
        public string Message
        {
            get => _viewModel.Message;
            set
            {
                _viewModel.Message = value;
                _viewModel.OnPropertyChanged(nameof(_viewModel.Message));
            }
        }

        public ProgressBarStyle ProgressStyle
        {
            get => _viewModel.ProgressIndeterminate ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
            set
            {
                _viewModel.ProgressIndeterminate = (value == ProgressBarStyle.Marquee);
                _viewModel.OnPropertyChanged(nameof(_viewModel.ProgressIndeterminate));
            }
        }

        public int ProgressMaximum
        {
            get => _viewModel.ProgressMaximum;
            set
            {
                _viewModel.ProgressMaximum = value;
                _viewModel.OnPropertyChanged(nameof(_viewModel.ProgressMaximum));
            }
        }

        public int ProgressValue
        {
            get => _viewModel.ProgressValue;
            set
            {
                _viewModel.ProgressValue = value;
                _viewModel.OnPropertyChanged(nameof(_viewModel.ProgressValue));
            }
        }

        public TaskbarItemProgressState TaskbarProgressState
        {
            get => _viewModel.TaskbarProgressState;
            set
            {
                _viewModel.TaskbarProgressState = value;
                _viewModel.OnPropertyChanged(nameof(_viewModel.TaskbarProgressState));
            }
        }

        public double TaskbarProgressValue
        {
            get => _viewModel.TaskbarProgressValue;
            set
            {
                _viewModel.TaskbarProgressValue = value;
                _viewModel.OnPropertyChanged(nameof(_viewModel.TaskbarProgressValue));
            }
        }

        public bool CancelEnabled
        {
            get => _viewModel.CancelEnabled;
            set
            {
                _viewModel.CancelEnabled = value;

                _viewModel.OnPropertyChanged(nameof(_viewModel.CancelButtonVisibility));
                _viewModel.OnPropertyChanged(nameof(_viewModel.CancelEnabled));
            }
        }
        #endregion

        public FluentDialog(bool aero)
        {
            // AllowsTransparency must be set before the window is shown and
            // requires WindowStyle=None (already set in XAML).
            if (aero)
                AllowsTransparency = true;

            InitializeComponent();

            // Set the backdrop/title-bar state deterministically in code,
            // BEFORE DataContext is assigned. This used to be a OneTime
            // XAML binding to the view model: OneTime bindings re-transfer
            // whenever DataContext changes, so a backdrop value could be
            // (re-)applied after ExtendsContentIntoTitleBar was set to
            // false below, which made Wpf.Ui throw
            // "Cannot apply backdrop effect if ExtendsContentIntoTitleBar
            // is false" at client launch. With no binding, nothing can
            // re-apply a backdrop behind our back.
            if (aero)
            {
                // Disable (rather than None) avoids Wpf.Ui restoring the
                // opaque application background.
                WindowBackdropType = Wpf.Ui.Appearance.BackgroundType.Disable;
                Background = System.Windows.Media.Brushes.Transparent;
                // Remove Wpf.Ui's WindowChrome (GlassFrameThickness=-1):
                // with a layered transparent window it can paint the whole
                // client area black. The TitleBar still drags via DragMove.
                ExtendsContentIntoTitleBar = false;

                // Alpha=1: visually transparent, but layered-window
                // hit-testing still receives clicks for dragging. Clear
                // the XAML OneTime binding first so assigning DataContext
                // below cannot re-transfer the alpha=0 brush over this.
                BindingOperations.ClearBinding(RootGrid, System.Windows.Controls.Panel.BackgroundProperty);
                RootGrid.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0));
            }
            else
            {
                // ExtendsContentIntoTitleBar is already true from XAML,
                // so applying Mica here satisfies Wpf.Ui's invariant.
                WindowBackdropType = Wpf.Ui.Appearance.BackgroundType.Mica;
            }

            _viewModel = new FluentDialogViewModel(this, aero);
            DataContext = _viewModel;
            Title = App.Settings.Prop.BootstrapperTitle;
            Icon = App.Settings.Prop.BootstrapperIcon.GetIcon().GetImageSource();
        }

        private void UiWindow_Closing(object sender, CancelEventArgs e)
        {
            if (!_isClosing)
                Bootstrapper?.Cancel();
        }

        #region IBootstrapperDialog Methods
        public void ShowBootstrapper() => this.ShowDialog();

        public void CloseBootstrapper()
        {
            _isClosing = true;
            Dispatcher.BeginInvoke(this.Close);
        }

        public void ShowSuccess(string message, Action? callback) => BaseFunctions.ShowSuccess(message, callback);
        #endregion
    }
}