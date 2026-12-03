using System.Windows;
using System.Windows.Controls;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// Interaction logic for AddFavoriteDialog.xaml
    /// </summary>
    public partial class AddFavoriteDialog
    {
        public MessageBoxResult Result = MessageBoxResult.Cancel;

        /// <summary>
        /// The game URL or place id entered by the user.
        /// </summary>
        public string Input => InputTextBox.Text;

        public AddFavoriteDialog()
        {
            InitializeComponent();
        }

        private void InputTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            OKButton.IsEnabled = InputTextBox.Text.Trim().Length > 0;
        }

        private void OKButton_Click(object sender, RoutedEventArgs e)
        {
            Result = MessageBoxResult.OK;
            Close();
        }
    }
}
