using System.Windows;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// Interaction logic for AddAccountDialog.xaml
    /// </summary>
    public partial class AddAccountDialog
    {
        public MessageBoxResult Result = MessageBoxResult.Cancel;

        /// <summary>
        /// The cookie entered by the user. This is a credential: it must only be
        /// passed to AccountManager, never logged or displayed.
        /// </summary>
        public string Cookie => CookiePasswordBox.Password;

        public AddAccountDialog()
        {
            InitializeComponent();
        }

        private void CookiePasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            OKButton.IsEnabled = CookiePasswordBox.Password.Length > 0;
        }

        private void OKButton_Click(object sender, RoutedEventArgs e)
        {
            Result = MessageBoxResult.OK;
            Close();
        }
    }
}
