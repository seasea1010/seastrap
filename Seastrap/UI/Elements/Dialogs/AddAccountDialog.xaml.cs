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

        /// <summary>Drop the entered cookie from the password box.</summary>
        public void ClearCookie() => CookiePasswordBox.Clear();

        /// <summary>
        /// The cookie storage method the user selected. Defaults to
        /// TPM (the previous automatic preference); when no TPM is
        /// usable the TPM option is disabled with an explanation and
        /// DPAPI is preselected, never silently substituted later.
        /// </summary>
        public CookieProtectionMethod SelectedProtectionMethod =>
            DpapiRadioButton.IsChecked == true ? CookieProtectionMethod.Dpapi : CookieProtectionMethod.Tpm;

        public AddAccountDialog()
        {
            InitializeComponent();

            if (!CookieVault.IsTpmProtectionAvailable())
            {
                TpmRadioButton.IsEnabled = false;
                TpmRadioButton.IsChecked = false;
                DpapiRadioButton.IsChecked = true;
                TpmUnavailableText.Visibility = Visibility.Visible;
            }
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

        protected override void OnClosed(EventArgs e)
        {
            // never leave the credential sitting in the (closed)
            // dialog's password box for the rest of the process
            // lifetime; the caller copies it out before this runs
            // only on the OK path via the Cookie property read that
            // happens after ShowDialog returns... which is after
            // OnClosed, so only clear on cancel here and let the
            // caller clear after reading on OK.
            if (Result != MessageBoxResult.OK)
                ClearCookie();

            base.OnClosed(e);
        }
    }
}
