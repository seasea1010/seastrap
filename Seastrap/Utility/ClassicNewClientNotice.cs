namespace Seastrap.Utility
{
    /// <summary>
    /// Detects classic clients that newly appear in the catalog so the
    /// Manager can show a subtle "new client" badge in the classic section.
    ///
    /// The comparison baseline is a small marker file next to the catalog
    /// cache (Paths.Classic/classic-new-clients.json) holding every client
    /// code the Manager has already presented, plus the pending (not yet
    /// dismissed) new clients. Keeping the baseline in our own marker --
    /// instead of diffing only against catalog-cache.json -- matters
    /// because ClassicClients overwrites that cache during a fetch, and
    /// other paths (install/launch) can refresh it without the Manager
    /// ever seeing the change; the marker lags behind until the Manager
    /// itself observes the catalog, so a new client is still announced.
    ///
    /// Seen semantics: a pending client is shown during the app session
    /// that first presents it (reopening the Manager page in the same
    /// session shows it again), can be dismissed explicitly, and is
    /// dropped silently on the first catalog load of a later session --
    /// announced once, never nagging. First-ever load (no marker and no
    /// previous catalog cache) announces nothing and just records the
    /// baseline.
    ///
    /// Everything here is best-effort: any failure is logged and treated
    /// as "nothing new", never breaking the catalog load.
    /// </summary>
    internal static class ClassicNewClientNotice
    {
        private const string LOG_IDENT = "ClassicNewClientNotice";
        private const string MarkerFileName = "classic-new-clients.json";
        private const string CatalogCacheFileName = "catalog-cache.json";

        // Caps so a corrupt or hostile marker/cache file cannot bloat
        // memory or the badge text; the real catalog is a few dozen
        // clients.
        private const long MaxMarkerBytes = 1024 * 1024;
        private const long MaxCatalogCacheBytes = 32L * 1024 * 1024;
        private const int MaxKnownCodes = 4096;
        private const int MaxPendingClients = 256;
        private const int MaxNameLength = 64;

        private static readonly object Lock = new();
        private static readonly string SessionId = Guid.NewGuid().ToString("N");

        private static string MarkerPath => Path.Combine(Paths.Classic, MarkerFileName);

        private static string CatalogCachePath => Path.Combine(Paths.Classic, CatalogCacheFileName);

        public sealed class NewClient
        {
            public string Code { get; init; } = String.Empty;
            public string Name { get; init; } = String.Empty;
        }

        private sealed class PendingClient
        {
            [JsonPropertyName("code")]
            public string Code { get; set; } = String.Empty;

            [JsonPropertyName("name")]
            public string Name { get; set; } = String.Empty;

            // The app session that first presented this client; null
            // until it has been shown once.
            [JsonPropertyName("shownSession")]
            public string? ShownSession { get; set; }
        }

        private sealed class Marker
        {
            [JsonPropertyName("knownCodes")]
            public List<string> KnownCodes { get; set; } = new();

            [JsonPropertyName("pending")]
            public List<PendingClient> Pending { get; set; } = new();
        }

        /// <summary>
        /// Reads the client codes from the on-disk catalog cache
        /// (catalog-cache.json) without modifying it. Must be called
        /// before a catalog fetch, which overwrites that file. Returns
        /// null when there is no usable previous cache.
        /// </summary>
        public static HashSet<string>? SnapshotCachedCatalogCodes()
        {
            try
            {
                if (!File.Exists(CatalogCachePath))
                    return null;

                if (new FileInfo(CatalogCachePath).Length > MaxCatalogCacheBytes)
                    return null;

                using var document = JsonDocument.Parse(File.ReadAllText(CatalogCachePath));

                if (!document.RootElement.TryGetProperty("manifest", out var manifest)
                    || !manifest.TryGetProperty("clients", out var clients)
                    || clients.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var client in clients.EnumerateArray())
                {
                    if (client.ValueKind == JsonValueKind.Object
                        && client.TryGetProperty("code", out var codeElement)
                        && codeElement.ValueKind == JsonValueKind.String
                        && codeElement.GetString() is string code
                        && ClassicClients.IsSafeClientCode(code))
                    {
                        codes.Add(code);
                    }
                }

                return codes.Count > 0 ? codes : null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The previous classic catalog cache could not be read for new-client detection");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        /// <summary>
        /// Records a successfully loaded catalog and returns the new
        /// clients to announce now (possibly empty). Pass the snapshot
        /// taken before the fetch so an existing install without a
        /// marker yet (upgrade) baselines against the previous catalog
        /// instead of announcing everything.
        /// </summary>
        public static List<NewClient> ObserveCatalog(
            IReadOnlyCollection<OrcClientInfo> catalogClients,
            HashSet<string>? previousCacheCodes)
        {
            lock (Lock)
            {
                try
                {
                    var catalog = new List<OrcClientInfo>();
                    var catalogCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var client in catalogClients)
                    {
                        if (ClassicClients.IsSafeClientCode(client.Code) && catalogCodes.Add(client.Code))
                            catalog.Add(client);
                    }

                    if (catalog.Count == 0)
                        return new List<NewClient>();

                    var marker = LoadMarker();
                    var known = new HashSet<string>(marker.KnownCodes, StringComparer.OrdinalIgnoreCase);

                    if (known.Count == 0 && marker.Pending.Count == 0)
                    {
                        // No baseline yet. With a previous catalog cache
                        // this is an upgrade: only clients beyond that
                        // cache are new. Without one it is the first-ever
                        // load: announce nothing, just record the catalog.
                        known = previousCacheCodes is not null
                            ? new HashSet<string>(previousCacheCodes, StringComparer.OrdinalIgnoreCase)
                            : new HashSet<string>(catalogCodes, StringComparer.OrdinalIgnoreCase);
                    }

                    var pendingByCode = new Dictionary<string, PendingClient>(StringComparer.OrdinalIgnoreCase);

                    foreach (var pending in marker.Pending)
                    {
                        if (ClassicClients.IsSafeClientCode(pending.Code))
                            pendingByCode.TryAdd(pending.Code, pending);
                    }

                    foreach (var client in catalog)
                    {
                        if (!known.Contains(client.Code) && !pendingByCode.ContainsKey(client.Code)
                            && pendingByCode.Count < MaxPendingClients)
                        {
                            pendingByCode[client.Code] = new PendingClient
                            {
                                Code = client.Code,
                                Name = NormalizeName(client.Name, client.Code),
                                ShownSession = null
                            };
                        }
                    }

                    known.UnionWith(catalogCodes);

                    var announce = new List<NewClient>();
                    var keepPending = new List<PendingClient>();

                    foreach (var pending in pendingByCode.Values)
                    {
                        if (pending.ShownSession is not null
                            && !String.Equals(pending.ShownSession, SessionId, StringComparison.Ordinal))
                        {
                            // Already presented in an earlier session and
                            // not dismissed: drop it instead of nagging.
                            continue;
                        }

                        pending.ShownSession = SessionId;
                        keepPending.Add(pending);
                        announce.Add(new NewClient
                        {
                            Code = pending.Code,
                            Name = NormalizeName(pending.Name, pending.Code)
                        });
                    }

                    marker.KnownCodes = known.Take(MaxKnownCodes).ToList();
                    marker.Pending = keepPending;
                    SaveMarker(marker);

                    announce.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Code, b.Code));
                    return announce;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "New classic client detection failed; showing no badge");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return new List<NewClient>();
                }
            }
        }

        /// <summary>
        /// Clears the pending announcement. The codes stay in the known
        /// baseline, so they are not announced again.
        /// </summary>
        public static void Dismiss()
        {
            lock (Lock)
            {
                try
                {
                    var marker = LoadMarker();

                    if (marker.Pending.Count == 0)
                        return;

                    marker.Pending.Clear();
                    SaveMarker(marker);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to dismiss the new classic client badge");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        private static string NormalizeName(string? name, string code)
        {
            string normalized = String.IsNullOrWhiteSpace(name) ? code : name.Trim();

            if (normalized.Length > MaxNameLength)
                normalized = normalized[..MaxNameLength];

            return normalized;
        }

        private static Marker LoadMarker()
        {
            try
            {
                if (!File.Exists(MarkerPath) || new FileInfo(MarkerPath).Length > MaxMarkerBytes)
                    return new Marker();

                var marker = JsonSerializer.Deserialize<Marker>(File.ReadAllText(MarkerPath));

                if (marker is null)
                    return new Marker();

                marker.KnownCodes = (marker.KnownCodes ?? new List<string>())
                    .Where(ClassicClients.IsSafeClientCode)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(MaxKnownCodes)
                    .ToList();
                marker.Pending = (marker.Pending ?? new List<PendingClient>())
                    .Where(p => p is not null && ClassicClients.IsSafeClientCode(p.Code))
                    .Take(MaxPendingClients)
                    .ToList();
                return marker;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The new classic client marker could not be read; starting from the catalog cache baseline");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new Marker();
            }
        }

        private static void SaveMarker(Marker marker)
        {
            string? tempPath = null;

            try
            {
                Directory.CreateDirectory(Paths.Classic);
                tempPath = MarkerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, MarkerPath, overwrite: true);
                tempPath = null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "The new classic client marker could not be saved");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                if (tempPath is not null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }
}
