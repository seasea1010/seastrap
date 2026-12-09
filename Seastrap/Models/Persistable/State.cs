namespace Seastrap.Models.Persistable
{
    public class State
    {
        public bool PromptWebView2Install { get; set; } = true;

        public bool ForceReinstall { get; set; } = false;

        // null version strings / a null window state from a
        // hand-edited State.json must read as "none", not crash
        // startup or silently disable window-placement restore
        private string _pendingUpdateNoticeVersion = "";
        public string PendingUpdateNoticeVersion
        {
            get => _pendingUpdateNoticeVersion;
            set => _pendingUpdateNoticeVersion = (value ?? "").Trim();
        }

        private string _lastManualUpdateVersion = "";
        public string LastManualUpdateVersion
        {
            get => _lastManualUpdateVersion;
            set => _lastManualUpdateVersion = (value ?? "").Trim();
        }

        private string _pendingBakCleanupVersion = "";
        public string PendingBakCleanupVersion
        {
            get => _pendingBakCleanupVersion;
            set => _pendingBakCleanupVersion = (value ?? "").Trim();
        }

        private WindowState _settingsWindow = new();
        public WindowState SettingsWindow
        {
            get => _settingsWindow;
            set => _settingsWindow = value ?? new WindowState();
        }
    }
}
