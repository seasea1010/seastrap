using Seastrap.Enums;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using System.Windows;

namespace Seastrap
{
    public class LaunchSettings
    {
        public LaunchFlag MenuFlag                  { get; } = new("preferences,menu,settings");

        public LaunchFlag WatcherFlag               { get; } = new("watcher");

        public LaunchFlag PerGameFastFlagWatcherFlag { get; } = new("pergamefastflagwatcher");

        public LaunchFlag BackgroundUpdaterFlag     { get; } = new("backgroundupdater");

        public LaunchFlag QuietFlag                 { get; } = new("quiet");

        public LaunchFlag UninstallFlag             { get; } = new("uninstall");

        public LaunchFlag NoLaunchFlag              { get; } = new("nolaunch");
        
        public LaunchFlag TestModeFlag              { get; } = new("testmode");

        public LaunchFlag NoGPUFlag                 { get; } = new("nogpu");

        public LaunchFlag UpgradeFlag               { get; } = new("upgrade");
        
        public LaunchFlag PlayerFlag                { get; } = new("player");

        // protocol-handler entry points, registered in WindowsRegistry
        // instead of -player/-studio: a browser-supplied URI is placed
        // inside quotes in the handler command line, but a URI that
        // itself contains a quote can break out of that quoting and
        // append further Tide flags (e.g. -uninstall -quiet, -instance,
        // -version, -portable). These dedicated flags let the parser
        // tell an externally supplied launch apart from an internal
        // one and ignore every other flag that rode along.
        public LaunchFlag ProtocolPlayerFlag        { get; } = new("protocol-player");

        public LaunchFlag ProtocolStudioFlag        { get; } = new("protocol-studio");
        
        public LaunchFlag StudioFlag                { get; } = new("studio");

        public LaunchFlag VersionFlag               { get; } = new("version");

        public LaunchFlag ChannelFlag               { get; } = new("channel");

        public LaunchFlag ForceFlag                 { get; } = new("force");

        public LaunchFlag VngFlag                   { get; } = new("vng");

        // force the regular player even when the UseVng setting is
        // on: manager/downgrader deployments target the regular
        // install explicitly and must not be redirected to VNG
        public LaunchFlag NoVngFlag                 { get; } = new("novng");

        public LaunchFlag ClassicSetupFlag          { get; } = new("classic-setup");

        // companion to -classic-setup (remove the redirect instead of
        // applying it); parsed as a real flag so the exclusivity rule
        // below can switch it off, instead of only being scanned for
        // in the raw arguments by ClassicSetupMode
        public LaunchFlag ClassicClearFlag          { get; } = new("classic-clear");

        public LaunchFlag InstanceFlag              { get; } = new("instance");

        // companion process that measures one Player launch and
        // watches for a crash (see Utility/LaunchMonitor.cs);
        // spawned by LaunchHandler, never a user-facing flag
        public LaunchFlag LaunchMonitorFlag         { get; } = new("launchmonitor");

        // companion process that runs the post-launch behaviour
        // watch (see Utility/ProcessWatch.cs); the bootstrapper
        // process exits seconds after launch, so the watch cannot
        // live in it. Spawned by ProcessWatch, never user-facing
        public LaunchFlag ProcessWatchFlag          { get; } = new("processwatch");

        // platform batch (items 93-97): portable data folder, tray
        // resident, notification center, help page and CLI commands.
        // See Utility/CliCommands.cs for the documented surface.
        public LaunchFlag PortableFlag              { get; } = new("portable");

        public LaunchFlag TrayFlag                  { get; } = new("tray");

        public LaunchFlag HelpFlag                  { get; } = new("help");

        public LaunchFlag HelpPageFlag              { get; } = new("help-page");

        public LaunchFlag NotificationsFlag         { get; } = new("notifications");

        public LaunchFlag DiagnosticsFlag           { get; } = new("diagnostics");

        public LaunchFlag CheckUpdateFlag           { get; } = new("check-update");

        public LaunchFlag MakeDeltaFlag             { get; } = new("make-delta");

#if DEBUG
        public bool BypassUpdateCheck => true;
#else
        public bool BypassUpdateCheck => UninstallFlag.Active || WatcherFlag.Active || PerGameFastFlagWatcherFlag.Active || LaunchMonitorFlag.Active || ProcessWatchFlag.Active;
#endif

        public LaunchMode RobloxLaunchMode { get; set; } = LaunchMode.None;

        public string RobloxLaunchArgs { get; set; } = "";

        /// <summary>
        /// Original launch arguments
        /// </summary>
        public string[] Args { get; private set; }

        public LaunchSettings(string[] args)
        {
            const string LOG_IDENT = "LaunchSettings::LaunchSettings";

#if DEBUG
            // Never log raw arguments: launch URIs carry auth tickets.
            App.Logger.WriteLine(LOG_IDENT, $"Launched with {args.Length} argument(s)");
#endif

            Args = args;

            Dictionary<string, LaunchFlag> flagMap = new();

            // build flag map
            foreach (var prop in this.GetType().GetProperties())
            {
                if (prop.PropertyType != typeof(LaunchFlag))
                    continue;

                if (prop.GetValue(this) is not LaunchFlag flag)
                    continue;

                foreach (string identifier in flag.Identifiers.Split(','))
                    flagMap.Add(identifier, flag);
            }

            int startIdx = 0;
            string? firstProtocolFlag = null;

            // infer roblox launch uris
            if (Args.Length >= 1)
            {
                string arg = Args[0];

                if (arg.StartsWith("roblox:", StringComparison.OrdinalIgnoreCase) 
                    || arg.StartsWith("roblox-player:", StringComparison.OrdinalIgnoreCase))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Got Roblox player argument");
                    RobloxLaunchMode = LaunchMode.Player;
                    RobloxLaunchArgs = arg;
                    startIdx = 1;
                }
                else if (arg.StartsWith("version-"))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Got version argument");
                    VersionFlag.Active = true;
                    VersionFlag.Data = arg;
                    startIdx = 1;
                }
            }

            // parse
            for (int i = startIdx; i < Args.Length; i++)
            {
                string arg = Args[i];

                if (!arg.StartsWith('-'))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Invalid argument (redacted)");
                    continue;
                }

                string identifier = arg[1..];

                if (!flagMap.TryGetValue(identifier, out LaunchFlag? flag) || flag is null)
                {
                    // never log the identifier itself: an externally
                    // supplied argument can carry a ticket or token
                    App.Logger.WriteLine(LOG_IDENT, "Unknown argument (redacted)");
                    continue;
                }

                if (flag.Active)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Tried to set {identifier} flag twice");
                    continue;
                }

                flag.Active = true;

                if (firstProtocolFlag is null
                    && (identifier == "protocol-player" || identifier == "protocol-studio"))
                    firstProtocolFlag = identifier;

                if (i < Args.Length - 1 && Args[i+1] is string nextArg && !nextArg.StartsWith('-'))
                {
                    flag.Data = nextArg;
                    i++;
                    App.Logger.WriteLine(LOG_IDENT, $"Identifier '{identifier}' is active with data");
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Identifier '{identifier}' is active");
                }
            }

            // A protocol launch is externally supplied (any website can
            // trigger it, and a quote inside the URI can append flags),
            // so it must be exactly a player/studio launch with that
            // URI and nothing else: every other flag -- including
            // -portable, -instance, -version, -channel and -menu -- is
            // switched off, whichever side of the URI it appeared on.
            // When an injected second protocol flag is present, the
            // first one (the one the registry handler wrote) wins.
            if (firstProtocolFlag is not null)
            {
                string? protocolData = firstProtocolFlag == "protocol-player"
                    ? ProtocolPlayerFlag.Data
                    : ProtocolStudioFlag.Data;

                foreach (var prop in this.GetType().GetProperties())
                {
                    if (prop.PropertyType != typeof(LaunchFlag))
                        continue;

                    if (prop.GetValue(this) is LaunchFlag otherFlag)
                    {
                        otherFlag.Active = false;
                        otherFlag.Data = null;
                    }
                }

                if (firstProtocolFlag == "protocol-player")
                {
                    PlayerFlag.Active = true;
                    PlayerFlag.Data = protocolData;
                }
                else
                {
                    StudioFlag.Active = true;
                    StudioFlag.Data = protocolData;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Protocol launch via -{firstProtocolFlag}; ignoring any other launch flags");
            }

            // A player/studio launch is the externally reachable entry
            // point (the roblox:/roblox-player:/roblox-studio:
            // protocol handlers and file association land here), so it
            // must never double as a maintenance operation: when
            // -player/-studio (or a bare player URI as the first
            // argument) is present, the dangerous flags are ignored
            // outright instead of winning over the launch further
            // down the line. Companion flags a normal launch carries
            // (-instance, -channel, -version, -force, -nolaunch,
            // -vng/-novng, ...) are unaffected.
            if (PlayerFlag.Active || StudioFlag.Active || RobloxLaunchMode == LaunchMode.Player)
            {
                foreach (var (flag, identifier) in new[]
                {
                    (UninstallFlag, "uninstall"),
                    (QuietFlag, "quiet"),
                    (ClassicSetupFlag, "classic-setup"),
                    (ClassicClearFlag, "classic-clear"),
                    (WatcherFlag, "watcher"),
                    (LaunchMonitorFlag, "launchmonitor"),
                    (ProcessWatchFlag, "processwatch"),
                    (BackgroundUpdaterFlag, "backgroundupdater"),
                    (UpgradeFlag, "upgrade"),
                    // platform/CLI commands must not ride along on a
                    // player/studio launch either. -portable is exempt
                    // here because internal launches may carry it;
                    // protocol launches already had it stripped above
                    (TrayFlag, "tray"),
                    (HelpFlag, "help"),
                    (HelpPageFlag, "help-page"),
                    (NotificationsFlag, "notifications"),
                    (DiagnosticsFlag, "diagnostics"),
                    (CheckUpdateFlag, "check-update"),
                    (MakeDeltaFlag, "make-delta"),
                    // settings/watcher entry points must not win over
                    // the launch in ProcessLaunchArgs either
                    (MenuFlag, "menu"),
                    (PerGameFastFlagWatcherFlag, "pergamefastflagwatcher")
                })
                {
                    if (!flag.Active)
                        continue;

                    flag.Active = false;
                    flag.Data = null;
                    App.Logger.WriteLine(LOG_IDENT, $"Ignoring -{identifier} alongside a player/studio launch");
                }
            }

            if (VersionFlag.Active)
                RobloxLaunchMode = LaunchMode.Unknown; // determine in bootstrapper

            if (PlayerFlag.Active)
                ParsePlayer(PlayerFlag.Data);
            else if (StudioFlag.Active)
                ParseStudio(StudioFlag.Data);
        }

        private void ParsePlayer(string? data)
        {
            const string LOG_IDENT = "LaunchSettings::ParsePlayer";

            RobloxLaunchMode = LaunchMode.Player;

            if (String.IsNullOrEmpty(data))
            {
                App.Logger.WriteLine(LOG_IDENT, "No Roblox launch arguments were provided");
            }
            else if (data.StartsWith("roblox:", StringComparison.OrdinalIgnoreCase)
                || data.StartsWith("roblox-player:", StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, "Got Roblox launch arguments");
                RobloxLaunchArgs = data;
            }
            else
            {
                // anything else (a local path, another scheme, a raw
                // argument string) is not a player launch URI and
                // must not be forwarded to the Roblox client as its
                // command line; fall back to a plain player launch.
                // The data itself is never logged: a real launch URI
                // can carry an auth ticket.
                App.Logger.WriteLine(LOG_IDENT, "Ignoring player launch data with an unrecognised scheme");
                RobloxLaunchArgs = "";
            }
        }

        private void ParseStudio(string? data)
        {
            const string LOG_IDENT = "LaunchSettings::ParseStudio";

            RobloxLaunchMode = LaunchMode.Studio;

            if (String.IsNullOrEmpty(data))
            {
                App.Logger.WriteLine(LOG_IDENT, "No Roblox launch arguments were provided");
                return;
            }

            if (data.StartsWith("roblox-studio:", StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, "Got Roblox Studio launch arguments");
                RobloxLaunchArgs = data;
            }
            else if (data.StartsWith("roblox-studio-auth:", StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, "Got Roblox Studio Auth launch arguments");
                RobloxLaunchMode = LaunchMode.StudioAuth;
                RobloxLaunchArgs = data;
            }
            else if (data.Any(c => c == '"' || Char.IsControl(c)))
            {
                // the path is embedded in a quoted argument string for
                // Studio; a quote/control character in it could break
                // out and append arbitrary Studio task arguments. A
                // real Windows file name cannot contain either.
                App.Logger.WriteLine(LOG_IDENT, "Ignoring Studio local place file path with quote/control characters");
                RobloxLaunchArgs = "";
            }
            else
            {
                // likely a local path
                App.Logger.WriteLine(LOG_IDENT, "Got Roblox Studio local place file");
                RobloxLaunchArgs = $"-task EditFile -localPlaceFile \"{data}\"";
            }
        }
    }
}
