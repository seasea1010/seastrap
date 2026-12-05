namespace Seastrap.Models.Persistable
{
    public class State
    {
        public bool PromptWebView2Install { get; set; } = true;

        public bool ForceReinstall { get; set; } = false;

        public string PendingUpdateNoticeVersion { get; set; } = "";

        public string LastManualUpdateVersion { get; set; } = "";

        public string PendingBakCleanupVersion { get; set; } = "";

        public WindowState SettingsWindow { get; set; } = new();
    }
}
