using System.ComponentModel;
using System.Windows;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// Interaction logic for ManualUpdateProgressDialog.xaml
    ///
    /// Shown while a manual update replaces the installed executable. The
    /// replace operation reports its stage through <see cref="SetStatus"/>
    /// and watches <see cref="CancelSource"/> between stages; once the copy
    /// itself starts the operation calls <see cref="SetCancellable"/> with
    /// false, after which neither the Cancel button nor the window's close
    /// button can interrupt it. The owner sets <see cref="AllowClose"/>
    /// when the operation is finished and the window may actually close.
    /// </summary>
    public partial class ManualUpdateProgressDialog
    {
        public CancellationTokenSource CancelSource { get; } = new();

        public bool AllowClose { get; set; } = false;

        private bool _cancellable = true;

        public ManualUpdateProgressDialog()
        {
            InitializeComponent();
        }

        public void SetStatus(string status)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => StatusText.Text = status);
                return;
            }

            StatusText.Text = status;
        }

        public void SetCancellable(bool cancellable)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(() => SetCancellable(cancellable));
                return;
            }

            _cancellable = cancellable;
            CancelButton.IsEnabled = cancellable;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            CancelSource.Cancel();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (AllowClose)
                return;

            // never let the window disappear from under the replace
            // operation: while it can still be cancelled, a close request
            // is turned into a cancellation and the operation itself
            // closes the window once it has wound down
            e.Cancel = true;

            if (_cancellable)
                CancelSource.Cancel();
        }
    }
}
