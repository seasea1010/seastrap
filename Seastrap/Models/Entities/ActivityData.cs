using System.Web;
using System.Windows;
using System.Windows.Input;
using Seastrap.AppData;
using Seastrap.Models.APIs;
using CommunityToolkit.Mvvm.Input;

namespace Seastrap.Models.Entities
{
    public class ActivityData
    {
        private long _universeId = 0;

        /// <summary>
        /// If the current activity stems from an in-universe teleport, then this will be
        /// set to the activity that corresponds to the initial game join
        /// </summary>
        public ActivityData? RootActivity;

        public long UniverseId
        {
            get => _universeId;
            set
            {
                _universeId = value;
                UniverseDetails = UniverseDetails.LoadFromCache(value);
            }
        }

        public long PlaceId { get; set; } = 0;

        private string _jobId = string.Empty;
        public string JobId { get => _jobId; set => _jobId = value ?? string.Empty; }

        /// <summary>
        /// This will be empty unless the server joined is a private server
        /// </summary>
        private string _accessCode = string.Empty;
        public string AccessCode { get => _accessCode; set => _accessCode = value ?? string.Empty; }
        
        public long UserId { get; set; } = 0;

        private string _machineAddress = string.Empty;
        public string MachineAddress { get => _machineAddress; set => _machineAddress = value ?? string.Empty; }

        public bool MachineAddressValid => !string.IsNullOrEmpty(MachineAddress) && !MachineAddress.StartsWith("10.");

        public bool IsTeleport { get; set; } = false;

        private ServerType _serverType = ServerType.Public;
        public ServerType ServerType
        {
            get => _serverType;
            set => _serverType = Enum.IsDefined(value) ? value : ServerType.Public;
        }

        public DateTime TimeJoined { get; set; }

        public DateTime? TimeLeft { get; set; }

        // everything below here is optional strictly for bloxstraprpc, discord rich presence, or game history

        /// <summary>
        /// This is intended only for other people to use, i.e. context menu invite link, rich presence joining
        /// </summary>
        private string _rPCLaunchData = string.Empty;
        public string RPCLaunchData { get => _rPCLaunchData; set => _rPCLaunchData = value ?? string.Empty; }

        public UniverseDetails? UniverseDetails { get; set; }

        public string GameHistoryDescription
        {
            get
            {
                string desc = string.Format(
                    "{0} • {1} {2} {3}", 
                    UniverseDetails?.Data?.Creator?.Name,
                    TimeJoined.ToString("t"), 
                    Locale.CurrentCulture.Name.StartsWith("ja") ? '~' : '-',
                    TimeLeft?.ToString("t")
                );

                if (ServerType != ServerType.Public)
                    desc += " • " + ServerType.ToTranslatedString();

                return desc;
            }
        }

        public ICommand RejoinServerCommand => new RelayCommand(RejoinServer);

        private SemaphoreSlim serverQuerySemaphore = new(1, 1);

        public string GetInviteDeeplink(bool launchData = true)
        {
            const string LOG_IDENT = "ActivityData::GetInviteDeeplink";

            // PlaceId is a long, so it can only ever render as digits. every
            // other value embedded here comes from Roblox API/log data and
            // must be encoded, as a crafted value could otherwise smuggle in
            // extra deeplink parameters
            string deeplink = $"roblox://experiences/start?placeId={PlaceId}";

            if (ServerType == ServerType.Private && !String.IsNullOrEmpty(AccessCode))
                deeplink += "&accessCode=" + Uri.EscapeDataString(AccessCode);
            else if (Guid.TryParse(JobId, out _))
                deeplink += "&gameInstanceId=" + Uri.EscapeDataString(JobId);
            else
                App.Logger.WriteLine(LOG_IDENT, $"Skipping malformed game instance id for place {PlaceId} in invite deeplink");

            if (launchData && !string.IsNullOrEmpty(RPCLaunchData))
                deeplink += "&launchData=" + HttpUtility.UrlEncode(RPCLaunchData);

            return deeplink;
        }

        public async Task<string?> QueryServerLocation()
        {
            const string LOG_IDENT = "ActivityData::QueryServerLocation";

            if (!MachineAddressValid)
            {
                App.Logger.WriteLine(LOG_IDENT, "Machine address is invalid; skipping server location lookup");
                return null;
            }

            await serverQuerySemaphore.WaitAsync();

            string? location = null;

            try
            {
                string cacheKey = ServerLocationService.CacheKey(MachineAddress);

                if (GlobalCache.ServerLocation.TryGetValue(cacheKey, out location))
                {
                    // same address can host a different instance than
                    // the one that populated the cache
                    if (!String.IsNullOrEmpty(location))
                        GameInsightsStore.RecordKnownRegion(PlaceId, JobId, location);

                    return location;
                }

                location = await ServerLocationService.QueryAsync(MachineAddress);

                if (!String.IsNullOrEmpty(location))
                {
                    GlobalCache.ServerLocation[cacheKey] = location;

                    // remember this server's region for the server
                    // browser's region filter (item 32). Only the
                    // resolved region text is kept, never the address,
                    // and this only runs when the user already enabled
                    // server details (the lookup above is gated on it).
                    GameInsightsStore.RecordKnownRegion(PlaceId, JobId, location);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to get server location for {MachineAddress}");
                App.Logger.WriteException(LOG_IDENT, ex);

                // do not cache the failure: a transient provider error
                // would suppress this server's location for the whole
                // process lifetime
                location = null;

                /*Frontend.ShowConnectivityDialog(
                    string.Format(Strings.Dialog_Connectivity_UnableToConnect, "ipinfo.io"),
                    Strings.ActivityWatcher_LocationQueryFailed,
                    MessageBoxImage.Warning,
                    ex
                );*/
            }
            finally
            {
                // released even if logging or the cache threw; a leaked
                // semaphore would hang every later location query
                serverQuerySemaphore.Release();
            }

            return location;
        }

        public override string ToString() => $"{PlaceId}/{JobId}";

        private void RejoinServer() => TryRejoinServer();

        /// <summary>
        /// Start the player on this activity's server. Returns false (and
        /// logs) instead of throwing when the player cannot be started, so
        /// callers do not close their window as if the rejoin succeeded.
        /// </summary>
        public bool TryRejoinServer()
        {
            const string LOG_IDENT = "ActivityData::TryRejoinServer";

            try
            {
                string playerPath = new RobloxPlayerData().ExecutablePath;

                var startInfo = new ProcessStartInfo
                {
                    FileName = playerPath,
                    UseShellExecute = false
                };

                startInfo.ArgumentList.Add(GetInviteDeeplink(false));

                using var process = Process.Start(startInfo);

                return process is not null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to rejoin place {PlaceId}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }
    }
}
