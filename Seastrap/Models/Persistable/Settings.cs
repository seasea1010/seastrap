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
        // Tide's own appearance (see Utility/AppThemeApplier.cs).
        // Empty accent/background color means "follow Windows/theme".
        public string AppAccentColor { get; set; } = "";
        public AppBackdrop AppBackdrop { get; set; } = AppBackdrop.Mica;
        public string AppBackgroundColor { get; set; } = "";
        public string AppBackgroundImagePath { get; set; } = "";
        public int AppBackgroundImageDimPercent { get; set; } = 40;
        public bool AppBackgroundImageBlur { get; set; } = false;
        public string AppThemePreset { get; set; } = "";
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
        // settings-plus (items 71-80). None of these are secrets, so
        // they travel with exports/backups/profiles like any other
        // setting; search history and shortcut bindings deliberately
        // live in SettingsUiState.json instead and never travel.
        public bool SettingsBackupAutoEnabled { get; set; } = true;
        public int SettingsBackupKeepCount { get; set; } = 10;
        /// <summary>
        /// User-chosen extra backup folder (item 74), e.g. a folder
        /// a OneDrive / Google Drive desktop client syncs. Empty
        /// means no extra destination. Import only accepts it when
        /// the folder exists on this machine.
        /// </summary>
        public string SettingsBackupFolder { get; set; } = "";
        /// <summary>
        /// Navigation tag of the page the settings window opens on
        /// (item 77), or "last" for the previously opened page.
        /// </summary>
        public string StartupSettingsPage { get; set; } = "integrations";
        public int UiFontScalePercent { get; set; } = 100;
        public bool UiHighContrast { get; set; } = false;

        /// <summary>
        /// Id of the selected Roblox instance (see InstanceManager), or
        /// empty for the default install. The selected instance's pinned
        /// version and Modifications folder apply to Player launches.
        /// </summary>
        public string SelectedInstanceId { get; set; } = "";

        // version extras (items 14/17/20, see
        // Utility/VersionExtrasService.cs)
        /// <summary>Archive (record + cleanup-protect) the current
        /// Player version before the downgrader switches versions.</summary>
        public bool VersionAutoArchiveBeforeSwitch { get; set; } = false;
        /// <summary>Run the old-version capacity rules when the
        /// Manager opens.</summary>
        public bool VersionCleanupEnabled { get; set; } = false;
        /// <summary>Newest old versions the capacity rules always keep.</summary>
        public int VersionCleanupKeepCount { get; set; } = 3;
        /// <summary>Versions-folder size limit in GB; 0 = no limit.</summary>
        public int VersionCleanupMaxGigabytes { get; set; } = 0;
        /// <summary>Delete safe old versions older than this; 0 = off.</summary>
        public int VersionCleanupMaxAgeDays { get; set; } = 0;
        /// <summary>Balloon notification when Roblox publishes a new
        /// version (checked when Tide opens).</summary>
        public bool NewVersionNotificationsEnabled { get; set; } = true;

        /// <summary>Tray-resident quick launch (item 97): when on, a
        /// separate -tray process is started alongside settings.</summary>
        public bool TrayResidentEnabled { get; set; } = false;

        /// <summary>Ids of declarative plugins the user disabled
        /// (item 95). Plugins not listed here are enabled.</summary>
        public List<string> DisabledPluginIds { get; set; } = new();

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
        /// <summary>
        /// Publish the current game to Fluxer as a custom status.
        /// Fluxer has no Rich Presence IPC yet, so this uses the
        /// account's custom status API and needs a user token.
        /// Off by default because it requires that token.
        /// </summary>
        public bool UseFluxerPresence { get; set; } = false;
        /// <summary>
        /// Optional Fluxer user session token (flx_...),
        /// CookieVault-protected, never plaintext. Only ever sent
        /// to api.fluxer.app by FluxerPresence.
        /// </summary>
        public string FluxerToken { get; set; } = "";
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
        public bool FriendProfileChangeNotificationsEnabled { get; set; } = false;
        public bool GroupNewsNotificationsEnabled { get; set; } = false;
        public bool FavoriteGameNotificationsEnabled { get; set; } = false;
        public bool FavoriteGameEventNotificationsEnabled { get; set; } = true;
        public bool FavoriteGamePlayingSpikeNotificationsEnabled { get; set; } = false;
        public int FavoriteGameNotificationPollIntervalMinutes { get; set; } = 30;
        /// <summary>Notify when a new friend request arrives for the
        /// active account (opt-in; polled only while an interactive Tide
        /// process is alive).</summary>
        public bool FriendRequestNotificationsEnabled { get; set; } = false;

        // account switch hotkey (opt-in global hotkey cycling the active
        // account; spec like "Ctrl+Alt+A", see AccountSwitchHotkeyService)
        public bool AccountSwitchHotkeyEnabled { get; set; } = false;
        public string AccountSwitchHotkey { get; set; } = "Ctrl+Alt+A";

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

        // item 50: scheduled update checks for GitHub-installed mods
        // and themes (badge only, never auto-install)
        public bool ModThemeAutoUpdateEnabled { get; set; } = false;
        public int ModThemeAutoUpdateIntervalHours { get; set; } = 24;
        public DateTimeOffset? ModThemeAutoUpdateLastCheckUtc { get; set; } = null;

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

            if (!Enum.IsDefined(AppBackdrop))
                AppBackdrop = AppBackdrop.Mica;

            AppAccentColor = NormalizeHexColor(AppAccentColor);
            AppBackgroundColor = NormalizeHexColor(AppBackgroundColor);
            AppBackgroundImagePath = (AppBackgroundImagePath ?? "").Trim();
            if (AppBackgroundImagePath.Length > 1024)
                AppBackgroundImagePath = "";
            AppBackgroundImageDimPercent = Math.Clamp(AppBackgroundImageDimPercent, 0, 90);
            AppThemePreset = (AppThemePreset ?? "").Trim();
            if (AppThemePreset.Length > 64)
                AppThemePreset = "";

            if (!Enum.IsDefined(WebEnvironment))
                WebEnvironment = WebEnvironment.Production;

            if (!Enum.IsDefined(ServerLocationProvider))
                ServerLocationProvider = ServerLocationProvider.IpInfo;

            // an empty/whitespace title is corruption, not a choice
            // (the import path rejects it for the same reason); cap
            // the length like the import does
            BootstrapperTitle = (BootstrapperTitle ?? "").Trim();
            if (BootstrapperTitle.Length == 0)
                BootstrapperTitle = App.ProjectName;
            else if (BootstrapperTitle.Length > 256)
                BootstrapperTitle = BootstrapperTitle[..256];
            BootstrapperIconCustomLocation ??= "";
            AutoUpdatePassword ??= "";
            GithubApiToken ??= "";
            IpGeolocationApiKey ??= "";
            VirusTotalApiKey ??= "";
            FluxerToken ??= "";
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

            // canonicalise to a shipped locale: an unknown or
            // differently-cased value would otherwise survive here
            // and then throw in the language selectors, which index
            // Locale.SupportedLocales by this string
            Locale = (Locale ?? "").Trim();
            Locale = Seastrap.Locale.SupportedLocales.Keys
                .FirstOrDefault(key => String.Equals(key, Locale, StringComparison.OrdinalIgnoreCase))
                ?? "nil";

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

            ModThemeAutoUpdateIntervalHours = Math.Clamp(ModThemeAutoUpdateIntervalHours, 1, 168);

            AccountSwitchHotkey = (AccountSwitchHotkey ?? "").Trim();
            if (AccountSwitchHotkey.Length == 0)
                AccountSwitchHotkey = "Ctrl+Alt+A";
            else if (AccountSwitchHotkey.Length > 40)
                AccountSwitchHotkey = AccountSwitchHotkey[..40];

            FriendNotificationPollIntervalMinutes = Math.Clamp(FriendNotificationPollIntervalMinutes, 2, 15);
            VersionCleanupKeepCount = Math.Clamp(VersionCleanupKeepCount, 0, 100);
            VersionCleanupMaxGigabytes = Math.Clamp(VersionCleanupMaxGigabytes, 0, 10000);
            VersionCleanupMaxAgeDays = Math.Clamp(VersionCleanupMaxAgeDays, 0, 3650);
            FavoriteGameNotificationPollIntervalMinutes = Math.Clamp(FavoriteGameNotificationPollIntervalMinutes, 15, 240);

            if (Double.IsNaN(RobloxVolumePercent) || Double.IsInfinity(RobloxVolumePercent))
                RobloxVolumePercent = 100;
            else
                RobloxVolumePercent = Math.Clamp(RobloxVolumePercent, 0, 100);

            PinnedSettingsPages ??= new();

            DisabledPluginIds = (DisabledPluginIds ?? new())
                .Where(id => !String.IsNullOrWhiteSpace(id) && id.Trim().Length <= 256)
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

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
                .Where(tag => !String.IsNullOrWhiteSpace(tag) && tag.Trim().Length <= 64)
                .Select(tag => tag.Trim())
                .Select(tag => tag switch
                {
                    "profile" or "assets" => "accounts",
                    "gameexplorer" or "statistics" or "media" => "games",
                    _ => tag
                })
                .Where(tag => seenPins.Add(tag))
                .ToList();

            SettingsBackupKeepCount = Math.Clamp(SettingsBackupKeepCount, 1, 50);
            SettingsBackupFolder = (SettingsBackupFolder ?? "").Trim();
            if (SettingsBackupFolder.Length > 1024)
                SettingsBackupFolder = "";

            StartupSettingsPage = (StartupSettingsPage ?? "").Trim().ToLowerInvariant();
            if (StartupSettingsPage is not ("integrations" or "games" or "appearance"
                    or "mods" or "fastflags" or "shortcuts" or "accounts" or "manager"
                    or "bootstrapper" or "pcspecs" or "tide" or "last"))
                StartupSettingsPage = "integrations";

            UiFontScalePercent = Math.Clamp(UiFontScalePercent, 80, 150);

            // a last-check stamp far in the future (hand edit, clock
            // moved backwards) would suppress scheduled checks until
            // that date plus the interval; treat it as never checked
            if (ModThemeAutoUpdateLastCheckUtc is { } lastCheck
                && lastCheck > DateTimeOffset.UtcNow.AddDays(1))
                ModThemeAutoUpdateLastCheckUtc = null;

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
        private static string NormalizeHexColor(string? value)
        {
            value = (value ?? "").Trim();
            if (value.Length == 0)
                return "";

            string hex = value.StartsWith('#') ? value[1..] : value;
            if (hex.Length is not (6 or 8) || hex.Any(c => !Uri.IsHexDigit(c)))
                return "";

            return "#" + hex.ToUpperInvariant();
        }

    }
}
