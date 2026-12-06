using System.Collections.ObjectModel;

namespace Seastrap.Models.Persistable
{
    public class Settings
    {
        // seastrap configuration
        public BootstrapperStyle BootstrapperStyle { get; set; } = BootstrapperStyle.FluentDialog;
        public BootstrapperIcon BootstrapperIcon { get; set; } = BootstrapperIcon.IconBloxstrap;
        public string BootstrapperTitle { get; set; } = App.ProjectName;
        public string BootstrapperIconCustomLocation { get; set; } = "";
        public Theme Theme { get; set; } = Theme.Default;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool DeveloperMode { get; set; } = false;
        public bool AutoUpdateEnabled { get; set; } = false;
        /// <summary>
        /// The update server password, protected with CookieVault. This only
        /// ever holds a CookieVault-protected blob, never plaintext.
        /// </summary>
        public string AutoUpdatePassword { get; set; } = "";
        /// <summary>
        /// Optional GitHub personal access token used only for
        /// api.github.com requests. CookieVault-protected, never plaintext.
        /// </summary>
        public string GithubApiToken { get; set; } = "";
        public bool ConfirmLaunches { get; set; } = false;
        public bool UseVng { get; set; } = false;
        public bool EnableMultiInstance { get; set; } = false;
        public bool EnableBestServerSelection { get; set; } = false;
        public string Locale { get; set; } = "nil";
        public bool UseFastFlagManager { get; set; } = true;
        public bool FastFlagSuggestionDismissed { get; set; } = false;
        public bool WPFSoftwareRender { get; set; } = false;
        public bool EnableAnalytics { get; set; } = true;
        public bool BackgroundUpdatesEnabled { get; set; } = false;
        public bool DebugDisableVersionPackageCleanup { get; set; } = false;
        public string? SelectedCustomTheme { get; set; } = null;
        public WebEnvironment WebEnvironment { get; set; } = WebEnvironment.Production;
        public bool ShowNewsfeed { get; set; } = true;
        public string AppFontFamilyName { get; set; } = "";

        // integration configuration
        public bool EnableActivityTracking { get; set; } = true;
        public bool UseDiscordRichPresence { get; set; } = true;
        public bool HideRPCButtons { get; set; } = true;
        public bool ShowAccountOnRichPresence { get; set; } = false;
        public bool ShowServerDetails { get; set; } = false;
        public ObservableCollection<CustomIntegration> CustomIntegrations { get; set; } = new();

        // mod preset configuration
        public bool UseDisableAppPatch { get; set; } = false;

        /// <summary>
        /// Repair values a hand-edited or partially written Settings.json
        /// can produce but the rest of the app assumes impossible: null
        /// strings (e.g. Locale, which startup looks up in a dictionary),
        /// undefined enum values (e.g. "Theme": 99, which would build a
        /// style path that does not exist and throw on every window),
        /// and null collections. Called once after load, before anything
        /// reads the settings.
        /// </summary>
        public void Normalize()
        {
            if (!Enum.IsDefined(BootstrapperStyle))
                BootstrapperStyle = BootstrapperStyle.FluentDialog;

            if (!Enum.IsDefined(BootstrapperIcon))
                BootstrapperIcon = BootstrapperIcon.IconBloxstrap;

            if (!Enum.IsDefined(Theme))
                Theme = Theme.Default;

            if (!Enum.IsDefined(WebEnvironment))
                WebEnvironment = WebEnvironment.Production;

            BootstrapperTitle ??= App.ProjectName;
            BootstrapperIconCustomLocation ??= "";
            AutoUpdatePassword ??= "";
            GithubApiToken ??= "";
            AppFontFamilyName ??= "";

            if (String.IsNullOrEmpty(Locale))
                Locale = "nil";

            // SelectedCustomTheme is legitimately null (no theme picked),
            // but an empty name can only be corruption
            if (SelectedCustomTheme == "")
                SelectedCustomTheme = null;

            CustomIntegrations ??= new();

            for (int i = CustomIntegrations.Count - 1; i >= 0; i--)
            {
                if (CustomIntegrations[i] is null)
                    CustomIntegrations.RemoveAt(i);
            }

            foreach (var integration in CustomIntegrations)
            {
                integration.Name ??= "";
                integration.Location ??= "";
                integration.LaunchArgs ??= "";
            }
        }
    }
}
