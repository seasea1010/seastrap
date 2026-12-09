using Seastrap.RobloxInterfaces;

namespace Seastrap.Utility
{
    public enum VersionHistorySource
    {
        Local,
        Installed,
        Previous,
        DeployHistory,
        SetupRbxcdn,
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

        /// <summary>Fields from a newer Tide, preserved on save.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    internal sealed class VersionHistoryStore
    {
        private List<VersionHistoryEntry> _entries = new();

        public List<VersionHistoryEntry> Entries
        {
            get => _entries;
            set => _entries = value ?? new List<VersionHistoryEntry>();
        }

        /// <summary>Fields from a newer Tide, preserved on save.</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? UnknownFields { get; set; }
    }

    /// <summary>
    /// Where downgrade targets come from. Roblox's DeployHistory.txt
    /// stopped publishing version GUIDs in March 2026
    /// ("version-hidden"), so no single official list of recent GUIDs
    /// exists. Tide therefore merges, newest first:
    ///  - its own local history: every GUID the client-version API or
    ///    a deployment showed it, recorded in VersionHistoryStore.json;
    ///  - version folders already on disk;
    ///  - the previous published version (weao.xyz public API);
    ///  - the most recent real GUIDs still present in DeployHistory;
    ///  - the setup-rbxcdn.github.io inverted index, which resolves
    ///    the hidden DeployHistory GUIDs (0.120-0.750);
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
                    // another Tide process may be recording at the
                    // same time; without the cross-process lock the
                    // later save drops the earlier one's entry
                    using var ipl = new InterProcessLock("VersionHistory", TimeSpan.FromSeconds(2));

                    if (!ipl.IsAcquired)
                        return;

                    var entries = LoadLocalCore(out bool loadFailed);

                    // never save the empty guess back over a store
                    // that merely could not be read this time
                    if (loadFailed)
                        return;
                    var existing = entries.FirstOrDefault(x =>
                        String.Equals(x.VersionGuid, versionGuid, StringComparison.OrdinalIgnoreCase));

                    if (existing is not null)
                    {
                        if (String.IsNullOrEmpty(existing.Version) && !String.IsNullOrEmpty(version))
                        {
                            existing.Version = SanitizeVersionString(version);
                            SaveLocalCore(entries);
                        }

                        return;
                    }

                    entries.Insert(0, new VersionHistoryEntry
                    {
                        VersionGuid = versionGuid!.ToLowerInvariant(),
                        Version = SanitizeVersionString(version),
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

        private static List<VersionHistoryEntry> LoadLocalCore(out bool loadFailed)
        {
            var result = new List<VersionHistoryEntry>();
            loadFailed = false;

            if (!Paths.Initialized)
                return result;

            try
            {
                Store.Load(alertFailure: false);

                // values recovered from the .bak copy are real data;
                // only a store with no readable copy at all blocks
                // recording (see InstanceManager.LoadAllCore)
                if (Store.LoadFailed && !Store.RecoveredFromBackup)
                {
                    loadFailed = true;
                    return result;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var entry in Store.Prop.Entries ?? new List<VersionHistoryEntry>())
                {
                    if (entry is null || !InstanceManager.IsUsableVersionGuid(entry.VersionGuid)
                        || !seen.Add(entry.VersionGuid))
                        continue;

                    entry.VersionGuid = entry.VersionGuid.ToLowerInvariant();
                    entry.Version = SanitizeVersionString(entry.Version);
                    entry.Source = VersionHistorySource.Local;

                    // installed/current are computed from disk at
                    // candidate time, never trusted from the store:
                    // a stale true would claim a deleted folder is
                    // still installed
                    entry.IsInstalled = false;
                    entry.IsCurrent = false;

                    // an absurd date (hand-edited, clock skew) would
                    // pin the entry to the top of the list forever
                    if (entry.DateUtc is DateTime date
                        && (date.Year < 2000 || date > DateTime.UtcNow.AddDays(1)))
                        entry.DateUtc = null;

                    result.Add(entry);

                    if (result.Count >= MaxLocalEntries)
                        break;
                }
            }
            catch (Exception ex)
            {
                loadFailed = true;
                App.Logger.WriteLine(LOG_IDENT, "Failed to load the local version history");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        /// <summary>
        /// Human version strings are short ("0.750.0.7502041"); cap
        /// and strip controls so a hand-edited store or a hostile
        /// API response cannot bloat the file or the list UI.
        /// </summary>
        private static string SanitizeVersionString(string? version)
        {
            string cleaned = new((version ?? String.Empty)
                .Where(c => !Char.IsControl(c))
                .Take(64)
                .ToArray());

            return cleaned.Trim();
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
                return LoadLocalCore(out _);
            }
        }

        /// <summary>
        /// Reads a response body with a hard size cap. Content-Length
        /// alone is not a cap: a chunked response has none, and
        /// ReadAsStringAsync would buffer however much arrives.
        /// </summary>
        private static async Task<string> ReadBoundedAsync(
            HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
        {
            if (response.Content.Headers.ContentLength is long length && length > maxBytes)
                throw new InvalidDataException("Response is unexpectedly large");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                    throw new InvalidDataException("Response is unexpectedly large");

                buffer.Write(chunk, 0, read);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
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

                // one canonical spelling, so the row, the pin and
                // the folder name all compare equal as text too
                entry.VersionGuid = entry.VersionGuid.ToLowerInvariant();

                if (byGuid.TryGetValue(entry.VersionGuid, out var existing))
                {
                    if (String.IsNullOrEmpty(existing.Version) && !String.IsNullOrEmpty(entry.Version))
                        existing.Version = entry.Version;

                    if (existing.DateUtc is null && entry.DateUtc is not null)
                        existing.DateUtc = entry.DateUtc;

                    // "previous release" says more than "seen by
                    // Tide" about why this row is offered; the
                    // local record's date still wins for sorting
                    if (existing.Source == VersionHistorySource.Local
                        && entry.Source == VersionHistorySource.Previous)
                        existing.Source = VersionHistorySource.Previous;

                    existing.IsInstalled |= entry.IsInstalled;
                    existing.IsCurrent |= entry.IsCurrent;
                    return;
                }

                byGuid[entry.VersionGuid] = entry;
            }

            string currentGuid = String.Empty;

            try
            {
                // a deployment in another process may have switched
                // the current version since this process loaded it
                VersionDiskManager.ReloadDistributionStates();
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

                        // exe + AppSettings alone also matches a
                        // half-finished deployment; only a complete
                        // folder counts as installed
                        bool complete = ArchiveVersionService.IsCompletePlayerFolder(dir);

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

            // fetch the three network sources in parallel (each can
            // take the shared client's full timeout on a bad network,
            // so sequential fetching tripled the wait), then merge in
            // the original precedence order
            var previousTask = FetchPreviousAsync(cancellationToken);
            var deployHistoryTask = FetchDeployHistoryAsync(cancellationToken);
            var setupRbxcdnTask = FetchSetupRbxcdnAsync(cancellationToken);

            foreach (var entry in await previousTask)
                Merge(entry);

            foreach (var entry in await deployHistoryTask)
                Merge(entry);

            foreach (var entry in await setupRbxcdnTask)
                Merge(entry);

            // the current version and every pin must be in the list
            // even when no source above knows them (folder deleted,
            // pin set from a manual GUID, history pruned): otherwise
            // their badges have nowhere to appear and the pinned
            // build cannot be re-applied from the list
            Merge(new VersionHistoryEntry
            {
                VersionGuid = currentGuid,
                Source = VersionHistorySource.Local
            });

            try
            {
                foreach (string pinnedGuid in InstanceManager.GetAllPinnedVersionGuids())
                {
                    Merge(new VersionHistoryEntry
                    {
                        VersionGuid = pinnedGuid,
                        Source = VersionHistorySource.Local
                    });
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the pinned version GUIDs");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            var result = byGuid.Values.ToList();

            foreach (var entry in result)
            {
                entry.IsCurrent = String.Equals(entry.VersionGuid, currentGuid, StringComparison.OrdinalIgnoreCase);

                // recomputed, not just filled in: a folder deleted
                // while the network sources were loading must not
                // keep its installed badge
                string dir = Path.Combine(Paths.Versions, entry.VersionGuid);
                entry.IsInstalled = ArchiveVersionService.IsCompletePlayerFolder(dir);
            }

            result.Sort((a, b) =>
            {
                int byDate = Nullable.Compare(b.DateUtc, a.DateUtc);
                if (byDate != 0)
                    return byDate;

                // numeric version order ("0.750..." above "0.99..."),
                // which plain string order gets wrong
                if (Version.TryParse(a.Version, out var versionA)
                    && Version.TryParse(b.Version, out var versionB))
                {
                    int byVersion = versionB.CompareTo(versionA);

                    if (byVersion != 0)
                        return byVersion;
                }
                else
                {
                    int byVersionText = String.Compare(b.Version, a.Version, StringComparison.Ordinal);

                    if (byVersionText != 0)
                        return byVersionText;
                }

                // stable, deterministic order for rows that tie on
                // everything else instead of dictionary order
                return String.Compare(a.VersionGuid, b.VersionGuid, StringComparison.Ordinal);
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

                // ResponseHeadersRead: the default buffers the whole
                // body before ReadBoundedAsync can enforce its cap
                using var response = await App.HttpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();

                string json = await ReadBoundedAsync(response, 1024 * 1024, cancellationToken);
                var data = JsonSerializer.Deserialize<WeaoVersionsResponse>(json);
                string? guid = data?.WindowsResponse?.ClientVersionUpload ?? data?.Windows;

                if (InstanceManager.IsUsableVersionGuid(guid))
                {
                    // a timestamp outside a sane range (or in
                    // milliseconds) must not throw the whole entry
                    // away: keep the version, drop only the date
                    long timestamp = data?.WindowsResponse?.Timestamp ?? 0;

                    result.Add(new VersionHistoryEntry
                    {
                        VersionGuid = guid!,
                        Version = SanitizeVersionString(data?.WindowsResponse?.Version),
                        DateUtc = timestamp is > 946684800 and < 4102444800
                            ? DateTimeOffset.FromUnixTimeSeconds(timestamp).UtcDateTime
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

                string text = await ReadBoundedAsync(response, MaxDeployHistoryBytes, cancellationToken);

                // a GUID can be deployed more than once; the last
                // line is the newest sighting, so it (and its date)
                // wins instead of the first
                var byGuid = new Dictionary<string, (int Index, VersionHistoryEntry Entry)>(StringComparer.OrdinalIgnoreCase);
                int index = 0;

                foreach (string rawLine in text.Split('\n'))
                {
                    var match = DeployHistoryRegex.Match(rawLine.Trim());

                    if (!match.Success)
                        continue;

                    string guid = match.Groups[1].Value;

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
                    {
                        // "0, 750, 0, 7502041" (spacing and a
                        // trailing comma vary) -> "0.750.0.7502041",
                        // so Version.TryParse can order by it
                        version = match.Groups[3].Value
                            .Replace(" ", String.Empty)
                            .Replace(",", ".")
                            .Trim('.');
                    }

                    byGuid[guid] = (index++, new VersionHistoryEntry
                    {
                        VersionGuid = guid,
                        Version = version,
                        DateUtc = date,
                        Source = VersionHistorySource.DeployHistory
                    });
                }

                result.AddRange(byGuid.Values
                    .OrderByDescending(x => x.Index)
                    .Take(MaxDeployHistoryEntries)
                    .Select(x => x.Entry));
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
        /// GUIDs from the setup-rbxcdn.github.io inverted index
        /// (version-history-inverted/Windows/WindowsPlayer.json):
        /// a flat "version-&lt;hex&gt;" -> dotted-version map that
        /// resolves the GUIDs DeployHistory now hides, covering
        /// roughly 0.120 to 0.750. No dates are published, so rows
        /// sort by version number. The whole index (about a
        /// thousand entries) is offered: the list UI is
        /// virtualized and searchable, so older versions stay
        /// reachable without manual GUID entry. As with every
        /// source here, only the GUID/version are read - packages
        /// still come from the CDN or the verified archive chain.
        /// </summary>
        private static async Task<List<VersionHistoryEntry>> FetchSetupRbxcdnAsync(CancellationToken cancellationToken)
        {
            var result = new List<VersionHistoryEntry>();

            try
            {
                using var response = await App.HttpClient.GetAsync(
                    "https://setup-rbxcdn.github.io/version-history-inverted/Windows/WindowsPlayer.json",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                response.EnsureSuccessStatusCode();

                string json = await ReadBoundedAsync(response, 4 * 1024 * 1024, cancellationToken);
                var index = JsonSerializer.Deserialize<Dictionary<string, string>>(json);

                if (index is null)
                    return result;

                foreach (var pair in index)
                {
                    if (!InstanceManager.IsUsableVersionGuid(pair.Key))
                        continue;

                    result.Add(new VersionHistoryEntry
                    {
                        VersionGuid = pair.Key,
                        Version = SanitizeVersionString(pair.Value),
                        Source = VersionHistorySource.SetupRbxcdn
                    });
                }

                result.Sort((a, b) =>
                {
                    if (Version.TryParse(a.Version, out var versionA)
                        && Version.TryParse(b.Version, out var versionB))
                        return versionB.CompareTo(versionA);

                    return String.Compare(b.Version, a.Version, StringComparison.Ordinal);
                });

                // the real index is about a thousand rows; a swollen
                // or hostile one must not flood the candidate list
                if (result.Count > 5000)
                    result.RemoveRange(5000, result.Count - 5000);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to fetch the setup-rbxcdn index; continuing without it");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

                public enum CdnProbeOutcome
        {
            /// <summary>Manifest served; Prefix is the winning path prefix.</summary>
            Available,

            /// <summary>Every prefix definitively 404/410: archive chain may unlock.</summary>
            Gone,

            /// <summary>Network failure / 5xx / unexpected body: abort, no archive.</summary>
            Unknown,

            /// <summary>Complete folder already on disk; no download needed.</summary>
            AlreadyInstalled
        }

        public sealed class CdnProbeResult
        {
            public CdnProbeOutcome Outcome { get; set; }
            public string Prefix { get; set; } = "/channel/common";
        }

        // Era prefixes, most likely first. The same GUID is served
        // under exactly the prefix of its era: modern builds under
        // channel/common, older ones at the CDN root or under the
        // channel they were deployed to. Probing only channel/common
        // (the old behaviour) declared still-served old builds gone
        // and sent them to the community archives unnecessarily.
        private static readonly string[] CdnPrefixes =
        {
            "/channel/common", "", "/channel/zliveforbeta",
            "/channel/zbeta", "/channel/zlive", "/channel/zcanary"
        };

        /// <summary>
        /// Probes the official CDN for this version's package
        /// manifest under every era prefix, in order. Tri-state
        /// matters: only "every prefix 404/410" (Gone) unlocks the
        /// community-archive fallback - a transient connectivity
        /// failure must never downgrade a CDN-served version to an
        /// archive copy, so anything else is Unknown and the caller
        /// aborts with an error. On Available the winning prefix is
        /// recorded in Deployment.LocationPrefix so the bootstrapper
        /// downloads the packages from the same prefix (it re-probes
        /// itself, this just makes the result visible to the UI).
        /// </summary>
        public static Task<CdnProbeResult> ProbeCdnAsync(string versionGuid, CancellationToken cancellationToken = default)
            => ProbeCdnAsync(versionGuid, ArchiveVersionService.IsCompletePlayerFolder, cancellationToken);

        /// <summary>
        /// Same tri-state probe for another product (item 16, Studio):
        /// <paramref name="isCompleteFolder"/> decides the
        /// AlreadyInstalled outcome with that product's completeness
        /// criteria. The manifest/prefix rules are identical, so a
        /// Studio version the CDN no longer serves is reported Gone
        /// exactly like a Player one - and, since the archive chain
        /// holds Player builds only, Gone means unavailable for Studio
        /// rather than an archive fallback.
        /// </summary>
        public static async Task<CdnProbeResult> ProbeCdnAsync(
            string versionGuid,
            Func<string, bool> isCompleteFolder,
            CancellationToken cancellationToken = default)
        {
            if (!InstanceManager.IsUsableVersionGuid(versionGuid))
                return new CdnProbeResult { Outcome = CdnProbeOutcome.Unknown };

            // canonical case: the folder lookup would survive any
            // case on NTFS, but the CDN manifest URL may not, and a
            // case-caused 404 would wrongly unlock the archive path
            versionGuid = versionGuid.ToLowerInvariant();

            string dir = Path.Combine(Paths.Versions, versionGuid);

            // only a complete folder needs no manifest; a partial
            // deployment must still prove the CDN can repair it
            if (isCompleteFolder(dir))
                return new CdnProbeResult { Outcome = CdnProbeOutcome.AlreadyInstalled };

            if (String.IsNullOrEmpty(Deployment.BaseUrl))
                await Deployment.InitializeConnectivity();

            string baseUrl = String.IsNullOrEmpty(Deployment.BaseUrl)
                ? "https://setup.rbxcdn.com"
                : Deployment.BaseUrl;

            bool sawUnknown = false;

            foreach (string prefix in CdnPrefixes)
            {
                string url = $"{baseUrl}{prefix}/{versionGuid}-rbxPkgManifest.txt";

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    using var response = await App.HttpClient.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                        continue;

                    if (!response.IsSuccessStatusCode)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Manifest probe {url} returned {(int)response.StatusCode}; availability unknown for this prefix");
                        sawUnknown = true;
                        continue;
                    }

                    // a 200 is not enough: a captive portal / proxy
                    // error page also returns 200. Only a body
                    // starting with the manifest version line proves
                    // the CDN serves it
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    byte[] head = new byte[64];
                    int read = 0;

                    // one ReadAsync may return a short first chunk
                    // ("v" alone); keep reading until the version line
                    // can actually be judged
                    while (read < head.Length)
                    {
                        int chunk = await stream.ReadAsync(
                            head.AsMemory(read, head.Length - read), cancellationToken);

                        if (chunk == 0)
                            break;

                        read += chunk;

                        if (Array.IndexOf(head, (byte)'\n', 0, read) >= 0)
                            break;
                    }

                    string headText = Encoding.UTF8.GetString(head, 0, read);

                    if (headText.StartsWith("v0\r", StringComparison.Ordinal)
                        || headText.StartsWith("v0\n", StringComparison.Ordinal)
                        || headText.Trim() == "v0")
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"CDN serves {versionGuid} under prefix '{prefix}'");
                        Deployment.LocationPrefix = prefix;
                        return new CdnProbeResult { Outcome = CdnProbeOutcome.Available, Prefix = prefix };
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"Manifest probe {url} returned an unexpected body; availability unknown for this prefix");
                    sawUnknown = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Manifest probe {url} failed; availability unknown for this prefix");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    sawUnknown = true;
                }
            }

            // Gone only when every prefix definitively said so; a
            // single network/5xx/unexpected answer anywhere means
            // the version may still be CDN-served
            return new CdnProbeResult
            {
                Outcome = sawUnknown ? CdnProbeOutcome.Unknown : CdnProbeOutcome.Gone
            };
        }

        /// <summary>
        /// Back-compat tri-state wrapper: true = served or
        /// installed, false = definitively gone, null = unknown.
        /// </summary>
        public static async Task<bool?> IsManifestAvailableAsync(string versionGuid, CancellationToken cancellationToken = default)
        {
            var probe = await ProbeCdnAsync(versionGuid, cancellationToken);

            return probe.Outcome switch
            {
                CdnProbeOutcome.Available or CdnProbeOutcome.AlreadyInstalled => true,
                CdnProbeOutcome.Gone => false,
                _ => null
            };
        }
    }
}
