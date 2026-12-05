namespace Seastrap.UI.ViewModels.Installer
{
    public class WelcomeViewModel : NotifyPropertyChangedViewModel
    {
        // formatting is done here instead of in xaml, it's just a bit easier
        public string MainText => String.Format(
            Strings.Installer_Welcome_MainText,
            $"[github.com/seasea1010/seastrap]({StaticContent.DownloadURL})",
            $"[github.com/seasea1010/seastrap/releases]({StaticContent.DownloadURL}/releases)"
        );

        public string VersionNotice { get; private set; } = "";

        public bool CanContinue { get; set; } = false;

        public event EventHandler? CanContinueEvent;

        // called by codebehind on page load
        // the GitHub release check was removed with the old updater; update
        // checks are now handled by UpdateManager
        public void DoChecks()
        {
            CanContinue = true;
            OnPropertyChanged(nameof(CanContinue));

            CanContinueEvent?.Invoke(this, new EventArgs());
        }
    }
}
