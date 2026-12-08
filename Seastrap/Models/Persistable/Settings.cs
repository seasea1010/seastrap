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
        /// <summary>
        /// Avatar display mode: true shows the interactive 3D avatar on
        /// the profile page (and full-body renders in the friends list),
        /// false shows the flat 2D avatar image (headshots in the
        /// friends list).
        /// </summary>
        public bool AvatarDisplayUse3D { get; set; } = true;
        /// <summary>
        /// Tags of settings pages pinned to the top of the settings
        /// navigation, in pin order (e.g. "games", "manager").
        /// </summary>
        public List<string> PinnedSettingsPages { get; set; } = new();
        /// <summary>
        /// Id of the selected Roblox instance (see InstanceManager), or
        /// empty for the default install. The selected instance's pinned
        /// version and Modifications folder apply to Player launches.
        /// </summary>
        public string SelectedInstanceId { get; set; } = "";

        /// <summary>
        /// Fields a newer Tide wrote that this build does not know,
        /// preserved verbatim on save so running an older Tide does
        /// not strip newer settings. Never exported: SettingsTransfer
        /// allowlists known keys, since an unknown field could be a
        /// future secret this build cannot recognise as one.
        /// </summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }

        // integration configuration
        public bool EnableActivityTracking { get; set; } = true;
        public bool UseDiscordRichPresence { get; set; } = true;
        public bool HideRPCButtons { get; set; } = true;
        public bool ShowAccountOnRichPresence { get; set; } = false;
        public bool ShowServerDetails { get; set; } = false;
        public ServerLocationProvider ServerLocationProvider { get; set; } = ServerLocationProvider.IpInfo;
        /// <summary>
        /// Optional ipgeolocation.io API key, CookieVault-protected,
        /// never plaintext. Only used when ServerLocationProvider is
        /// IpGeolocation.
        /// </summary>
        public string IpGeolocationApiKey { get; set; } = "";
        /// <summary>
        /// Optional VirusTotal API key, CookieVault-protected, never
        /// plaintext. Only used for hash lookups (never uploads) by
        /// VirusTotalService during build integrity checks.
        /// </summary>
        public string VirusTotalApiKey { get; set; } = "";
        public ObservableCollection<CustomIntegration> CustomIntegrations { get; set; } = new();

        // notification configuration (all opt-in; polling only runs
        // while a Tide settings/menu window process is alive)
        public bool FriendStartedPlayingNotificationsEnabled { get; set; } = false;
        public int FriendNotificationPollIntervalMinutes { get; set; } = 3;
        public bool FriendGameChangeNotificationsEnabled { get; set; } = false;
        public bool FavoriteGameNotificationsEnabled { get; set; } = false;
        public bool FavoriteGameEventNotificationsEnabled { get; set; } = true;
        public bool FavoriteGamePlayingSpikeNotificationsEnabled { get; set; } = false;
        public int FavoriteGameNotificationPollIntervalMinutes { get; set; } = 30;

        // Roblox-only audio session volume (opt-in desired level)
        public bool RobloxVolumeControlEnabled { get; set; } = false;
        public double RobloxVolumePercent { get; set; } = 100;
        public bool RobloxVolumeMuted { get; set; } = false;

        // integrity / behaviour watch (see Utility/ProcessWatch.cs
        // and Utility/RestrictedLaunch.cs). The post-launch watch
        // is alert-only and on by default; restricted launch is
        // experimental and strictly opt-in.
        public bool PostLaunchWatchEnabled { get; set; } = true;
        public bool RestrictedLaunchEnabled { get; set; } = false;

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

            if (!Enum.IsDefined(ServerLocationProvider))
                ServerLocationProvider = ServerLocationProvider.IpInfo;

            BootstrapperTitle ??= App.ProjectName;
            BootstrapperIconCustomLocation ??= "";
            AutoUpdatePassword ??= "";
            GithubApiToken ??= "";
            IpGeolocationApiKey ??= "";
            VirusTotalApiKey ??= "";
            AppFontFamilyName ??= "";
            SelectedInstanceId = (SelectedInstanceId ?? "").Trim();

            // instance ids are folder names (ASCII letters/digits,
            // '-' and '_', at most 64 chars; see
            // InstanceManager.IsUsableInstanceId). Anything else can
            // never match a real instance, so clear it instead of
            // carrying a dangling selection forever. A well-formed
            // id that merely has no instance right now is kept: the
            // instance store may be temporarily unreadable.
            if (SelectedInstanceId.Length > 64
                || SelectedInstanceId.Any(c => !(c is >= '0' and <= '9'
                    or >= 'a' and <= 'z'
                    or >= 'A' and <= 'Z'
                    or '-' or '_')))
                SelectedInstanceId = "";

            if (String.IsNullOrEmpty(Locale))
                Locale = "nil";

            // SelectedCustomTheme is legitimately null (no theme picked),
            // but an empty name can only be corruption. The name also
            // becomes a folder under Paths.CustomThemes (and is joined
            // into delete/rename/export paths), so like
            // SelectedInstanceId above it must be a plain name: any
            // separator, traversal segment or other character a plain
            // folder name cannot contain clears it instead of letting
            // a hand-edited Settings.json point theme operations
            // outside the custom themes folder. A well-formed name
            // whose theme is merely missing right now is kept.
            if (SelectedCustomTheme is not null
                && (String.IsNullOrWhiteSpace(SelectedCustomTheme)
                    || SelectedCustomTheme.Length > 255
                    || SelectedCustomTheme is "." or ".."
                    || SelectedCustomTheme.EndsWith('.')
                    || SelectedCustomTheme.EndsWith(' ')
                    || SelectedCustomTheme.IndexOfAny(new[] { '/', '\\' }) >= 0
                    || SelectedCustomTheme.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                SelectedCustomTheme = null;

            FriendNotificationPollIntervalMinutes = Math.Clamp(FriendNotificationPollIntervalMinutes, 2, 15);
            FavoriteGameNotificationPollIntervalMinutes = Math.Clamp(FavoriteGameNotificationPollIntervalMinutes, 15, 240);

            if (Double.IsNaN(RobloxVolumePercent) || Double.IsInfinity(RobloxVolumePercent))
                RobloxVolumePercent = 100;
            else
                RobloxVolumePercent = Math.Clamp(RobloxVolumePercent, 0, 100);

            PinnedSettingsPages ??= new();

            // drop null/blank/duplicate pin tags, keeping pin order;
            // unknown tags are kept (a newer build may know them) and
            // simply ignored by the navigation. The profile/assets
            // pages were consolidated into the account page in
            // v1.5.10, so pins for them map onto "accounts" (and
            // dedupe against an existing accounts pin). Likewise
            // the game explorer / statistics / media pages were
            // consolidated into the games page, so their pins map
            // onto "games".
            var seenPins = new HashSet<string>(StringComparer.Ordinal);
            PinnedSettingsPages = PinnedSettingsPages
                .Where(tag => !String.IsNullOrWhiteSpace(tag))
                .Select(tag => tag.Trim())
                .Select(tag => tag switch
                {
                    "profile" or "assets" => "accounts",
                    "gameexplorer" or "statistics" or "media" => "games",
                    _ => tag
                })
                .Where(tag => seenPins.Add(tag))
                .ToList();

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
