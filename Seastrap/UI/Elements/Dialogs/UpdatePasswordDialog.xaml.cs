using System.Windows;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// Interaction logic for UpdatePasswordDialog.xaml
    /// </summary>
    public partial class UpdatePasswordDialog
    {
        public MessageBoxResult Result = MessageBoxResult.Cancel;

        /// <summary>
        /// The password entered by the user. This is a credential: it must
        /// only be passed to UpdateManager, never logged or displayed.
        /// </summary>
        public string Password => UpdatePasswordBox.Password;

        public UpdatePasswordDialog()
        {
            InitializeComponent();
        }

        private void UpdatePasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
        {
            OKButton.IsEnabled = UpdatePasswordBox.Password.Length > 0;
        }

        private void OKButton_Click(object sender, RoutedEventArgs e)
        {
            Result = MessageBoxResult.OK;
            Close();
        }
    }
}
