using Seastrap.RobloxInterfaces;

namespace Seastrap.Utility
{
    public enum VersionHistorySource
    {
        Local,
        Installed,
        Previous,
        DeployHistory,
        Manual
    }

    public sealed class VersionHistoryEntry
    {
        public string VersionGuid { get; set; } = String.Empty;

        /// <summary>Human version like 0.750.0.7502041, when known.</summary>
        public string Version { get; set; } = String.Empty;

        public DateTime? DateUtc { get; set; }

        public VersionHistorySource Source { get; set; }

        public bool IsInstalled { get; set; }

        public bool IsCurrent { get; set; }
    }

    internal sealed class VersionHistoryStore
    {
        public List<VersionHistoryEntry> Entries { get; set; } = new();
    }

    /// <summary>
    /// Where downgrade targets come from. Roblox's DeployHistory.txt
    /// stopped publishing version GUIDs in March 2026
    /// ("version-hidden"), so no single official list of recent GUIDs
    /// exists. Tide therefore merges, newest first:
    ///  - its own local history: every GUID the client-version API or
    ///    a deployment showed it, recorded in VersionHistory.json;
    ///  - version folders already on disk;
    ///  - the previous published version (weao.xyz public API);
    ///  - the most recent real GUIDs still present in DeployHistory;
    ///  - a GUID the owner pastes manually.
    /// Downloads always come from the Roblox CDN and are verified by
    /// the normal deployment completeness checks; a listed version
    /// whose packages the CDN no longer serves fails its manifest
    /// check before anything is switched.
    /// </summary>
    internal static class VersionHistoryService
    {
        private const string LOG_IDENT = "VersionHistoryService";
        private const int MaxLocalEntries = 200;
        private const int MaxDeployHistoryEntries = 60;
        private const long MaxDeployHistoryBytes = 16 * 1024 * 1024;

        private static readonly object Lock = new();
        private static JsonManager<VersionHistoryStore>? _store;

        private static JsonManager<VersionHistoryStore> Store
        {
            get
            {
                _store ??= new JsonManager<VersionHistoryStore>(nameof(VersionHistoryStore))
                {
                    SuppressSaveFailureAlert = true
                };
                return _store;
            }
        }

        private static readonly Regex DeployHistoryRegex = new(
            @"^New WindowsPlayer (version-[0-9a-fA-F]+) at ([0-9/]+ [0-9:]+ [AP]M)(?:, file ver(?:s)?ion: ([0-9, ]+))?",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        /// Records a GUID Tide has seen (latest-version lookup or a
        /// finished deployment) so it stays available as a downgrade
        /// target after Roblox moves on. Fire-and-forget safe.
        /// </summary>
        public static void Record(string? versionGuid, string? version)
        {
            if (!Paths.Initialized || !InstanceManager.IsUsableVersionGuid(versionGuid))
                return;

            lock (Lock)
            {
                try
                {
                    var entries = LoadLocalCore();
                    var existing = entries.FirstOrDefault(x =>
                        String.Equals(x.VersionGuid, versionGuid, StringComparison.OrdinalIgnoreCase));

                    if (existing is not null)
                    {
                        if (String.IsNullOrEmpty(existing.Version) && !String.IsNullOrEmpty(version))
                        {
                            existing.Version = version!;
                            SaveLocalCore(entries);
                        }

                        return;
                    }

                    entries.Insert(0, new VersionHistoryEntry
                    {
                        VersionGuid = versionGuid!,
                        Version = version ?? String.Empty,
                        DateUtc = DateTime.UtcNow,
                        Source = VersionHistorySource.Local
                    });

                    if (entries.Count > MaxLocalEntries)
                        entries.RemoveRange(MaxLocalEntries, entries.Count - MaxLocalEntries);

                    SaveLocalCore(entries);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to record a version in the local history");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        private static List<VersionHistoryEntry> LoadLocalCore()
        {
            var result = new List<VersionHistoryEntry>();

            if (!Paths.Initialized)
                return result;

            try
            {
                Store.Load(alertFailure: false);

                if (Store.LoadFailed)
                    return result;

                foreach (var entry in Store.Prop.Entries ?? new List<VersionHistoryEntry>())
                {
                    if (entry is null || !InstanceManager.IsUsableVersionGuid(entry.VersionGuid))
                        continue;

                    entry.Version ??= String.Empty;
                    entry.Source = VersionHistorySource.Local;
                    result.Add(entry);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load the local version history");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        private static void SaveLocalCore(List<VersionHistoryEntry> entries)
        {
            Store.Prop.Entries = entries;
            Store.Save();
        }

        public static List<VersionHistoryEntry> LoadLocal()
        {
            lock (Lock)
            {
                return LoadLocalCore();
            }
        }

        /// <summary>
        /// Merged downgrade candidates, newest first, deduplicated by
        /// GUID. Network sources are best-effort: a failure leaves the
        /// local/installed entries usable offline.
        /// </summary>
        public static async Task<List<VersionHistoryEntry>> GetCandidatesAsync(CancellationToken cancellationToken = default)
        {
            var byGuid = new Dictionary<string, VersionHistoryEntry>(StringComparer.OrdinalIgnoreCase);

            void Merge(VersionHistoryEntry entry)
            {
                if (!InstanceManager.IsUsableVersionGuid(entry.VersionGuid))
                    return;

                if (byGuid.TryGetValue(entry.VersionGuid, out var existing))
                {
                    if (String.IsNullOrEmpty(existing.Version) && !String.IsNullOrEmpty(entry.Version))
                        existing.Version = entry.Version;

                    if (existing.DateUtc is null && entry.DateUtc is not null)
                        existing.DateUtc = entry.DateUtc;

                    existing.IsInstalled |= entry.IsInstalled;
                    existing.IsCurrent |= entry.IsCurrent;
                    return;
                }

                byGuid[entry.VersionGuid] = entry;
            }

            string currentGuid = String.Empty;

            try
            {
                currentGuid = App.PlayerState.Prop.VersionGuid ?? String.Empty;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the current version GUID");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            foreach (var entry in LoadLocal())
                Merge(entry);

            // versions already on disk are always valid targets, even
            // if Tide never recorded them (e.g. deployed before this
            // feature existed)
            try
            {
                if (Directory.Exists(Paths.Versions))
                {
                    foreach (string dir in Directory.GetDirectories(Paths.Versions))
                    {
                        string name = Path.GetFileName(dir);

                        if (!InstanceManager.IsUsableVersionGuid(name))
                            continue;

                        bool complete = File.Exists(Path.Combine(dir, "RobloxPlayerBeta.exe"))
                            && File.Exists(Path.Combine(dir, "AppSettings.xml"));

                        Merge(new VersionHistoryEntry
                        {
                            VersionGuid = name,
                            DateUtc = complete ? File.GetLastWriteTimeUtc(Path.Combine(dir, "RobloxPlayerBeta.exe")) : null,
                            Source = VersionHistorySource.Installed,
                            IsInstalled = complete
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to scan installed version folders");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            foreach (var entry in await FetchPreviousAsync(cancellationToken))
                Merge(entry);

            foreach (var entry in await FetchDeployHistoryAsync(cancellationToken))
                Merge(entry);

            var result = byGuid.Values.ToList();

            foreach (var entry in result)
            {
                entry.IsCurrent = String.Equals(entry.VersionGuid, currentGuid, StringComparison.OrdinalIgnoreCase);

                if (!entry.IsInstalled)
                {
                    string dir = Path.Combine(Paths.Versions, entry.VersionGuid);
                    entry.IsInstalled = File.Exists(Path.Combine(dir, "RobloxPlayerBeta.exe"))
                        && File.Exists(Path.Combine(dir, "AppSettings.xml"));
                }
            }

            result.Sort((a, b) =>
            {
                int byDate = Nullable.Compare(b.DateUtc, a.DateUtc);
                return byDate != 0 ? byDate : String.Compare(b.Version, a.Version, StringComparison.Ordinal);
            });

            return result;
        }

        private sealed class WeaoVersionsResponse
        {
            [JsonPropertyName("Windows")]
            public string? Windows { get; set; }

            [JsonPropertyName("WindowsResponse")]
            public WeaoVersionDetail? WindowsResponse { get; set; }
        }

        private sealed class WeaoVersionDetail
        {
            [JsonPropertyName("version")]
            public string? Version { get; set; }

            [JsonPropertyName("clientVersionUpload")]
            public string? ClientVersionUpload { get; set; }

            [JsonPropertyName("timestamp")]
            public long Timestamp { get; set; }
        }

        /// <summary>
        /// The previously published Windows version from the public
        /// weao.xyz API (the single most common downgrade target).
        /// Only the GUID/version/date are read; packages still come
        /// from the Roblox CDN.
        /// </summary>
        private static async Task<List<VersionHistoryEntry>> FetchPreviousAsync(CancellationToken cancellationToken)
        {
            var result = new List<VersionHistoryEntry>();

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://weao.xyz/api/versions/past");
                // the API documents this user agent for third-party use
                request.Headers.UserAgent.ParseAdd("WEAO-3PService");

                using var response = await App.HttpClient.SendAsync(request, cancellationToken);
                response.EnsureSuccessStatusCode();

                string json = await response.Content.ReadAsStringAsync(cancellationToken);
                var data = JsonSerializer.Deserialize<WeaoVersionsResponse>(json);
                string? guid = data?.WindowsResponse?.ClientVersionUpload ?? data?.Windows;

                if (InstanceManager.IsUsableVersionGuid(guid))
                {
                    result.Add(new VersionHistoryEntry
                    {
                        VersionGuid = guid!,
                        Version = data?.WindowsResponse?.Version ?? String.Empty,
                        DateUtc = data?.WindowsResponse is { Timestamp: > 0 } detail
                            ? DateTimeOffset.FromUnixTimeSeconds(detail.Timestamp).UtcDateTime
                            : null,
                        Source = VersionHistorySource.Previous
                    });
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to fetch the previous version; continuing without it");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        /// <summary>
        /// Most recent WindowsPlayer GUIDs still published in
        /// DeployHistory.txt. GUIDs have been hidden since March 2026,
        /// so these are older builds; whether the CDN still serves
        /// their packages is checked per version before deploying.
        /// </summary>
        private static async Task<List<VersionHistoryEntry>> FetchDeployHistoryAsync(CancellationToken cancellationToken)
        {
            var result = new List<VersionHistoryEntry>();

            try
            {
                using var response = await App.HttpClient.GetAsync(
                    "https://setup.rbxcdn.com/DeployHistory.txt",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                if (response.Content.Headers.ContentLength is > MaxDeployHistoryBytes)
                    throw new InvalidDataException("DeployHistory.txt is unexpectedly large");

                string text = await response.Content.ReadAsStringAsync(cancellationToken);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var entries = new List<VersionHistoryEntry>();

                foreach (string rawLine in text.Split('\n'))
                {
                    var match = DeployHistoryRegex.Match(rawLine.Trim());

                    if (!match.Success)
                        continue;

                    string guid = match.Groups[1].Value;

                    if (!seen.Add(guid))
                        continue;

                    DateTime? date = null;

                    if (DateTime.TryParseExact(
                            match.Groups[2].Value,
                            "M/d/yyyy h:mm:ss tt",
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.None,
                            out DateTime parsed))
                    {
                        date = parsed;
                    }

                    string version = String.Empty;

                    if (match.Groups[3].Success)
                        version = match.Groups[3].Value.Replace(", ", ".").Replace(",", ".").Trim();

                    entries.Add(new VersionHistoryEntry
                    {
                        VersionGuid = guid,
                        Version = version,
                        DateUtc = date,
                        Source = VersionHistorySource.DeployHistory
                    });
                }

                entries.Reverse();
                result.AddRange(entries.Take(MaxDeployHistoryEntries));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to fetch DeployHistory; continuing without it");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        /// <summary>
        /// Whether the Roblox CDN still serves this version's package
        /// manifest. Checked before pinning/deploying so an expired
        /// version fails with a clear message instead of a broken
        /// deployment. Already-installed versions need no manifest.
        /// </summary>
        public static async Task<bool> IsManifestAvailableAsync(string versionGuid, CancellationToken cancellationToken = default)
        {
            if (!InstanceManager.IsUsableVersionGuid(versionGuid))
                return false;

            string dir = Path.Combine(Paths.Versions, versionGuid);

            if (File.Exists(Path.Combine(dir, "RobloxPlayerBeta.exe"))
                && File.Exists(Path.Combine(dir, "AppSettings.xml")))
                return true;

            try
            {
                if (String.IsNullOrEmpty(Deployment.BaseUrl))
                    await Deployment.InitializeConnectivity();

                string url = String.IsNullOrEmpty(Deployment.BaseUrl)
                    ? $"https://setup.rbxcdn.com/channel/common/{versionGuid}-rbxPkgManifest.txt"
                    : Deployment.GetLocation($"/{versionGuid}-rbxPkgManifest.txt");

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await App.HttpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                return response.IsSuccessStatusCode;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Manifest check failed for {versionGuid}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }
    }
}
