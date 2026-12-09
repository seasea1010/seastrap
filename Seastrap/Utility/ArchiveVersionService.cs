using System.Security.Cryptography;

using ICSharpCode.SharpZipLib.Zip;

namespace Seastrap.Utility
{
    /// <summary>
    /// Community-archive fallback chain for the downgrader, used
    /// ONLY when the Roblox CDN no longer serves a version's
    /// package manifest under ANY era prefix (channel/common,
    /// root, zliveforbeta, zbeta, zlive, zcanary - see
    /// VersionHistoryService.ProbeCdnAsync; a network failure
    /// there aborts instead of unlocking this chain).
    ///
    /// Sources are tried in order of trust/coverage; a source that
    /// does not hold the version, fails to download, or fails
    /// integrity verification falls through to the next one, and
    /// the current install stays untouched until one source has
    /// fully verified and deployed:
    ///
    ///  1. Internet Archive "Roblox Desktop Archive" item
    ///     (archive.org/details/roblox-desktop-archive): one full
    ///     Player zip per GUID, size + MD5/SHA-1 published in its
    ///     metadata API. Coverage roughly engine 682 (July 2025)
    ///     onward.
    ///  2. Internet Archive GUID-unit items (one item per build:
    ///     rblxplayer_live_version_&lt;hex&gt;, roblox-win64-&lt;hex&gt;), then
    ///     other known IA items holding old clients (roblox-2020,
    ///     roblox-2019-client-versions-alco-rs-11,
    ///     old-roblox-versions), all checked the same way.
    ///  3. Wayback Machine snapshots of the CDN itself (era
    ///     prefixes channel/common, root, zliveforbeta, zbeta):
    ///     the archived rbxPkgManifest plus each archived package,
    ///     every package verified against the manifest's MD5
    ///     signature and packed size, extracted with the normal
    ///     package directory map.
    ///  4. The Androdome mirror, for pre-2022 builds only: the
    ///     one true package-structure CDN archive, verified
    ///     against its rbxManifest MD5s like a CDN deploy.
    ///  5. The CedarCoder1 Roblox-Versions-Archive index
    ///     (github.com/CedarCoder1/Roblox-Versions-Archive), whose
    ///     rows link some builds to Google Drive. No hashes are
    ///     published, so this is last: ZipSafety, size sanity and
    ///     the completeness check are all that can be verified.
    ///
    /// Deployment is staged for every source: download to a
    /// partial file, verify, validate the zip (ZipSafety),
    /// extract into a staging folder, run the same completeness
    /// criteria the bootstrapper uses, and only then move it into
    /// Versions\&lt;guid&gt;.
    ///
    /// Hashes alone never prove a community archive's copy is
    /// genuine: an Internet Archive metadata MD5 only proves the
    /// download matches whatever the uploader put there (and the
    /// uploader can replace files, which recomputes the metadata),
    /// and the Drive source publishes no hashes at all. The one
    /// check that ties a build back to Roblox itself is the
    /// Authenticode signature Roblox puts on its binaries, so
    /// every staged build - Wayback included, as defence in
    /// depth - must pass the full integrity verification
    /// (BuildIntegrityVerifier: Authenticode publisher checks,
    /// PE/file anomaly checks, hash pinning, a Defender scan and,
    /// when a key is configured, VirusTotal hash lookups) before
    /// it is moved into place. A source whose build fails is
    /// quarantined (BuildQuarantine moves the staged folder aside
    /// for inspection) and skipped like any other verification
    /// failure, so the next source is tried.
    /// </summary>
    internal static class ArchiveVersionService
    {
        private const string LOG_IDENT = "ArchiveVersionService";
        private const long MaxMetadataBytes = 16 * 1024 * 1024;
        private const long MaxArchiveBytes = 1536L * 1024 * 1024;
        private const int MaxEntries = 200_000;
        private const long MaxUncompressedBytes = 4L * 1024 * 1024 * 1024;

        // archive.org / Google Drive redirect downloads, and a full
        // client zip is hundreds of MB, so this needs its own
        // client instead of the shared 30-second one. Redirects are
        // followed manually (GetWithAllowedRedirectsAsync) so a
        // compromised or spoofed archive endpoint cannot bounce a
        // download to an unexpected host (SSRF / content swap):
        // every hop must stay HTTPS on the source's host allowlist.
        private static readonly HttpClient Http = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromMinutes(30)
        };

        private static readonly string[] ArchiveOrgHosts = { "archive.org" };
        private static readonly string[] WaybackHosts = { "web.archive.org", "archive.org" };
        private static readonly string[] CedarIndexHosts = { "raw.githubusercontent.com" };
        private static readonly string[] DriveHosts =
            { "drive.usercontent.google.com", "drive.google.com", "googleusercontent.com" };

        // same content the bootstrapper writes after a CDN deploy;
        // an archived folder's own copy is never trusted, since its
        // BaseUrl decides where the client talks to
        private const string CanonicalAppSettings =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n" +
            "<Settings>\r\n" +
            "\t<ContentFolder>content</ContentFolder>\r\n" +
            "\t<BaseUrl>http://www.roblox.com</BaseUrl>\r\n" +
            "</Settings>\r\n";

        private sealed class InsufficientSpaceException : Exception
        {
        }

        /// <summary>
        /// The most recent integrity verification, pass or fail,
        /// whether it ran here (archive chain) or in the
        /// bootstrapper's pinned/-version CDN gate. The downgrader
        /// UI reads it to show the per-layer verdicts after an
        /// install attempt. Cleared when a new verification starts
        /// so a stale report is never shown for a later attempt.
        /// </summary>
        public static IntegrityReport? LastIntegrityReport { get; internal set; }

        /// <summary>
        /// Where the most recently rejected build was quarantined,
        /// or null when the last verification passed (or the
        /// quarantine move itself failed).
        /// </summary>
        public static string? LastQuarantinePath { get; internal set; }

        /// <summary>
        /// Optional sink for per-layer verification progress,
        /// set by the downgrader UI while an archive deploy runs
        /// and cleared afterwards. The bootstrapper reports
        /// progress through its own dialog instead.
        /// </summary>
        public static IProgress<IntegrityLayer>? IntegrityProgressSink { get; set; }

        /// <summary>
        /// Extra confirmation for the lowest-trust source (the
        /// CedarCoder Google Drive index, which publishes no
        /// hashes): set by the downgrader UI while a chain runs.
        /// Called with the version GUID just before that source
        /// is attempted; returning false skips (aborts) that
        /// source. When no sink is set the source is attempted
        /// as before - the UI's archive confirmation has already
        /// named every source by then.
        /// </summary>
        public static Func<string, bool>? LowestTrustConfirmationSink { get; set; }

        // source currently being attempted by DeployChainAsync,
        // for the verification audit trail ("archive:<source>");
        // archive installs never use a cached verdict
        private static string? _currentSourceName;

        /// <summary>Localized "checking ..." line for a layer, shared by the UI and the bootstrapper dialog.</summary>
        internal static string IntegrityProgressText(IntegrityLayer layer) => layer switch
        {
            IntegrityLayer.Authenticode => Strings.Integrity_Progress_Authenticode,
            IntegrityLayer.PeAnomaly => Strings.Integrity_Progress_PeAnomaly,
            IntegrityLayer.HashPin => Strings.Integrity_Progress_HashPin,
            IntegrityLayer.Defender => Strings.Integrity_Progress_Defender,
            IntegrityLayer.VirusTotal => Strings.Integrity_Progress_VirusTotal,
            _ => Strings.Integrity_Progress_Authenticode
        };

        /// <summary>
        /// Archive URLs and folder names are built from the GUID, so
        /// for this chain it must be the plain published shape
        /// (version-&lt;hex&gt;), not merely path-safe: no dots (a
        /// trailing dot is stripped by Windows, renaming the
        /// folder), no underscores, nothing URL-special. Returns
        /// the normalized (lowercase) GUID, or null.
        /// </summary>
        private static string? NormalizeVersionGuid(string? versionGuid)
        {
            if (!InstanceManager.IsUsableVersionGuid(versionGuid))
                return null;

            string normalized = versionGuid!.ToLowerInvariant();
            return Regex.IsMatch(normalized, @"^version-[0-9a-f]+$") ? normalized : null;
        }

        private static bool IsAllowedHost(string host, string[] allowedHosts)
        {
            foreach (string allowed in allowedHosts)
            {
                if (String.Equals(host, allowed, StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// GET that follows at most 10 redirects, each of which must
        /// stay HTTPS on an allowlisted host. The caller disposes
        /// the returned response.
        /// </summary>
        private static async Task<HttpResponseMessage> GetWithAllowedRedirectsAsync(
            string url, string[] allowedHosts, CancellationToken cancellationToken)
        {
            string current = url;

            for (int hop = 0; hop <= 10; hop++)
            {
                if (!Uri.TryCreate(current, UriKind.Absolute, out Uri? uri)
                    || uri.Scheme != Uri.UriSchemeHttps
                    || !IsAllowedHost(uri.Host, allowedHosts))
                {
                    throw new InvalidDataException($"Refusing archive request to unexpected URL '{current}'");
                }

                var response = await Http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect
                        or HttpStatusCode.PermanentRedirect)
                    || response.Headers.Location is null)
                {
                    return response;
                }

                string next = new Uri(uri, response.Headers.Location).ToString();
                response.Dispose();
                current = next;
            }

            throw new InvalidDataException($"Too many redirects fetching '{url}'");
        }

        /// <summary>
        /// Reads a metadata/index/manifest body with the byte cap
        /// enforced while reading; a chunked response has no
        /// Content-Length to pre-check, so ReadAsStringAsync alone
        /// would buffer an unbounded body into memory.
        /// </summary>
        private static async Task<string> ReadBoundedStringAsync(
            HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
        {
            if (response.Content.Headers.ContentLength is long declared && declared > maxBytes)
                throw new InvalidDataException("Archive metadata is unexpectedly large");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (memory.Length + read > maxBytes)
                    throw new InvalidDataException("Archive metadata is unexpectedly large");

                memory.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(memory.ToArray());
        }

        /// <summary>
        /// Metadata/index probes must not hang the UI for the
        /// download client's 30 minutes: each probe gets its own
        /// short deadline on top of the caller's token.
        /// </summary>
        private static CancellationTokenSource ProbeTimeout(CancellationToken cancellationToken, int seconds = 60)
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            source.CancelAfter(TimeSpan.FromSeconds(seconds));
            return source;
        }

        private static void EnsureFreeSpace(long requiredBytes, string what)
        {
            long free = Filesystem.GetFreeDiskSpace(Paths.Base);

            // -1 means the drive could not be identified; do not
            // block on an unknown, extraction will fail on its own
            if (free >= 0 && free < requiredBytes)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Not enough free disk space for {what}: {free} free, {requiredBytes} required");
                throw new InsufficientSpaceException();
            }
        }

        internal enum DeployOutcome
        {
            Failed,
            Deployed,

            // the build downloaded and extracted, but its
            // binaries are not verifiably Roblox's own; kept
            // distinct so the UI can say so instead of reporting
            // a generic failure
            SignatureRejected
        }

        public sealed class ArchiveCandidate
        {
            public string SourceName { get; set; } = String.Empty;
            public long Size { get; set; }

            /// <summary>
            /// The CedarCoder Google Drive source: no published
            /// hashes, so it needs the extra confirmation above
            /// before it is attempted.
            /// </summary>
            public bool IsLowestTrustSource { get; set; }

            internal Func<string, Action<long, long>?, CancellationToken, Task<DeployOutcome>> Deploy { get; set; } = null!;
        }

        public sealed class ArchiveResult
        {
            public bool Success { get; set; }
            public string SourceName { get; set; } = String.Empty;

            /// <summary>Failure was (also) a full disk, so the UI can say so.</summary>
            public bool InsufficientSpace { get; set; }

            /// <summary>
            /// At least one source provided a build that was
            /// refused because its binaries did not verify as
            /// Roblox-signed, so the UI can warn about that
            /// specifically.
            /// </summary>
            public bool SignatureRejected { get; set; }

            /// <summary>
            /// The last integrity report produced during the chain
            /// (the passing one on success, the most recent
            /// rejection on failure), for the UI summary.
            /// </summary>
            public IntegrityReport? IntegrityReport { get; set; }

            /// <summary>Quarantine folder of the most recently rejected build, if any.</summary>
            public string? QuarantinePath { get; set; }
        }

        private interface IArchiveSource
        {
            string Name { get; }
            Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken);
        }

        private static readonly IArchiveSource[] Sources =
        {
            new InternetArchiveItemSource("roblox-desktop-archive", "Internet Archive (Roblox Desktop Archive)"),
            // GUID-unit items: one item per build, named after the
            // GUID itself, so the probe is a direct metadata lookup
            new InternetArchiveItemSource(null, "Internet Archive (rblxplayer_live item)",
                guid => $"rblxplayer_live_version_{guid["version-".Length..]}"),
            new InternetArchiveItemSource(null, "Internet Archive (roblox-win64 item)",
                guid => $"roblox-win64-{guid["version-".Length..]}"),
            new InternetArchiveItemSource("roblox-2020", "Internet Archive (roblox-2020)"),
            new InternetArchiveItemSource("roblox-2019-client-versions-alco-rs-11", "Internet Archive (Roblox 2019 Client Versions)"),
            new InternetArchiveItemSource("old-roblox-versions", "Internet Archive (old-roblox-versions)"),
            new WaybackCdnSource(),
            new AndrodomeMirrorSource(),
            new CedarCoderDriveSource()
        };

        /// <summary>
        /// Probes every source (metadata/index lookups only, no big
        /// downloads) and returns the ones holding this version, in
        /// chain order, so the UI can name them before confirming.
        /// </summary>
        public static async Task<List<ArchiveCandidate>> ProbeChainAsync(
            string versionGuid, CancellationToken cancellationToken = default)
        {
            var candidates = new List<ArchiveCandidate>();

            string? normalized = NormalizeVersionGuid(versionGuid);

            if (normalized is null)
                return candidates;

            versionGuid = normalized;

            foreach (var source in Sources)
            {
                try
                {
                    var candidate = await source.ProbeAsync(versionGuid, cancellationToken);

                    if (candidate is not null)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Source '{source.Name}' holds {versionGuid}");
                        candidates.Add(candidate);
                    }
                    else
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Source '{source.Name}' does not hold {versionGuid}");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // includes this probe's own short deadline
                    // expiring: that source is skipped, the chain
                    // and the UI carry on
                    App.Logger.WriteLine(LOG_IDENT, $"Probing source '{source.Name}' failed; continuing down the chain");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return candidates;
        }

        /// <summary>
        /// Attempts each candidate in order until one fully
        /// verifies and deploys. Progress is
        /// (sourceName, downloadedBytes, totalBytes); extraction and
        /// verification report downloadedBytes as -1.
        /// </summary>
        public static async Task<ArchiveResult> DeployChainAsync(
            string versionGuid,
            List<ArchiveCandidate> candidates,
            Action<string, long, long>? progress = null,
            CancellationToken cancellationToken = default)
        {
            // re-validate here, not only in the probe/UI: this GUID
            // becomes a directory name that is moved into and later
            // deleted recursively
            string? normalized = NormalizeVersionGuid(versionGuid);

            if (normalized is null || candidates.Count == 0)
                return new ArchiveResult { Success = false };

            versionGuid = normalized;
            string targetDirectory = Path.Combine(Paths.Versions, versionGuid);
            bool existingFolderRejected = false;

            // Hold the Player bootstrapper mutex for the whole
            // chain, including the already-on-disk verification
            // below: verifying/quarantining that folder while a
            // bootstrapper concurrently cleans up or launches from
            // it races both. (The deploy itself needs it for the
            // same reason: cleanup deletes folders that are
            // neither current nor pinned yet.)
            await using var mutex = new AsyncMutex(false, "Seastrap-Bootstrapper-Player");

            try
            {
                using var mutexTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                mutexTimeout.CancelAfter(TimeSpan.FromMinutes(10));
                await mutex.AcquireAsync(mutexTimeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                App.Logger.WriteLine(LOG_IDENT, "Timed out waiting for the bootstrapper mutex; not deploying from the archive");
                return new ArchiveResult { Success = false };
            }

            if (IsCompletePlayerFolder(targetDirectory))
            {
                // completeness is not authenticity: a folder that
                // was planted or tampered with must not be pinned
                // and launched just because it looks complete. A
                // matching hash pin from a previous full
                // verification (plus the player signature) is
                // enough; otherwise the full gate runs, and a
                // failure quarantines the folder so the chain
                // below can deploy a genuine copy in its place.
                bool pinMatches = VerifiedBuildPins.HasPin(versionGuid)
                    && VerifiedBuildPins.Check(versionGuid, targetDirectory).Count == 0
                    && SignatureVerifier.VerifyPublisherSignature(
                        Path.Combine(targetDirectory, "RobloxPlayerBeta.exe"),
                        "ROBLOX CORPORATION");

                if (pinMatches)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{versionGuid} is already complete on disk and matches its verified hash pin; no archive download needed");
                    return new ArchiveResult { Success = true, SourceName = candidates[0].SourceName };
                }

                App.Logger.WriteLine(LOG_IDENT, $"{versionGuid} is complete on disk but not pin-verified; running the full integrity gate before trusting it");
                _currentSourceName = "already-on-disk";
                LastIntegrityReport = null;
                LastQuarantinePath = null;

                if (await VerifyStagedBuildAsync(targetDirectory, versionGuid, cancellationToken))
                {
                    return new ArchiveResult
                    {
                        Success = true,
                        SourceName = candidates[0].SourceName,
                        IntegrityReport = LastIntegrityReport
                    };
                }

                if (IsCompletePlayerFolder(targetDirectory))
                {
                    // rejected but could not be quarantined away:
                    // deploying over it would end with
                    // MoveIntoPlace accepting the same folder, so
                    // stop here instead of blessing it
                    App.Logger.WriteLine(LOG_IDENT, $"{versionGuid} on disk failed verification and could not be moved aside; not deploying over it");
                    return new ArchiveResult
                    {
                        Success = false,
                        SignatureRejected = true,
                        IntegrityReport = LastIntegrityReport,
                        QuarantinePath = LastQuarantinePath
                    };
                }

                existingFolderRejected = true;
                App.Logger.WriteLine(LOG_IDENT, $"{versionGuid} on disk failed verification and was quarantined; continuing with the archive chain");
            }

            // keep a rejection report/quarantine produced by the
            // already-on-disk check above; only stale state from
            // an earlier chain is cleared (that check nulls both
            // before it runs)
            bool signatureRejected = existingFolderRejected;
            if (!existingFolderRejected)
            {
                LastIntegrityReport = null;
                LastQuarantinePath = null;
            }

            foreach (var candidate in candidates)
            {
                if (candidate.IsLowestTrustSource
                    && LowestTrustConfirmationSink is not null
                    && !LowestTrustConfirmationSink(versionGuid))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Lowest-trust source '{candidate.SourceName}' declined for {versionGuid}; skipping it");
                    continue;
                }

                App.Logger.WriteLine(LOG_IDENT, $"Trying source '{candidate.SourceName}' for {versionGuid}");
                _currentSourceName = candidate.SourceName;

                try
                {
                    DeployOutcome outcome = await candidate.Deploy(
                        versionGuid,
                        (downloaded, total) => progress?.Invoke(candidate.SourceName, downloaded, total),
                        cancellationToken);

                    if (outcome == DeployOutcome.SignatureRejected)
                        signatureRejected = true;

                    // success requires this candidate to have
                    // deployed (and verified) the folder itself: a
                    // complete folder that merely exists after a
                    // failed/rejected attempt was not verified by
                    // this chain and must not be blessed as its
                    // result
                    if (outcome == DeployOutcome.Deployed && IsCompletePlayerFolder(targetDirectory))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Source '{candidate.SourceName}' provided {versionGuid} (deploy reported {outcome})");
                        return new ArchiveResult
                        {
                            Success = true,
                            SourceName = candidate.SourceName,
                            IntegrityReport = LastIntegrityReport
                        };
                    }

                    if (outcome != DeployOutcome.Deployed && IsCompletePlayerFolder(targetDirectory))
                        App.Logger.WriteLine(LOG_IDENT, $"Source '{candidate.SourceName}' reported {outcome} but a complete folder exists for {versionGuid}; not treating an unverified folder as a successful deploy");

                    App.Logger.WriteLine(LOG_IDENT, $"Source '{candidate.SourceName}' failed for {versionGuid}; trying the next source");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (InsufficientSpaceException)
                {
                    // every later source needs the same disk; stop
                    // instead of re-downloading into a full drive
                    App.Logger.WriteLine(LOG_IDENT, $"Source '{candidate.SourceName}' ran out of disk space for {versionGuid}; stopping the chain");
                    return new ArchiveResult
                    {
                        Success = false,
                        InsufficientSpace = true,
                        IntegrityReport = LastIntegrityReport,
                        QuarantinePath = LastQuarantinePath
                    };
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Source '{candidate.SourceName}' threw for {versionGuid}; trying the next source");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            App.Logger.WriteLine(LOG_IDENT, $"No archive source could provide {versionGuid}");
            return new ArchiveResult
            {
                Success = false,
                SignatureRejected = signatureRejected,
                IntegrityReport = LastIntegrityReport,
                QuarantinePath = LastQuarantinePath
            };
        }

        /// <summary>
        /// Same launchability criteria as
        /// Bootstrapper.IsVersionComplete for the Player.
        /// </summary>
        public static bool IsCompletePlayerFolder(string directory)
        {
            try
            {
                if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                    return false;

                if (!File.Exists(Path.Combine(directory, "RobloxPlayerBeta.exe")))
                    return false;

                if (!File.Exists(Path.Combine(directory, "AppSettings.xml")))
                    return false;

                string platformContent = Path.Combine(directory, "PlatformContent", "pc");

                if (!Directory.Exists(platformContent) || !Directory.EnumerateFileSystemEntries(platformContent).Any())
                    return false;

                string content = Path.Combine(directory, "content");

                if (!Directory.Exists(content) || !Directory.EnumerateFileSystemEntries(content).Any())
                    return false;

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not verify {directory}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// Same launchability criteria as Bootstrapper.IsVersionComplete
        /// for Studio (item 16): Studio exe + AppSettings + content, no
        /// PlatformContent requirement. Used only to tell whether a
        /// Studio folder on disk is complete; the archive chain itself
        /// holds Player builds and is never used for Studio.
        /// </summary>
        public static bool IsCompleteStudioFolder(string directory)
        {
            try
            {
                if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                    return false;

                if (!File.Exists(Path.Combine(directory, "RobloxStudioBeta.exe")))
                    return false;

                if (!File.Exists(Path.Combine(directory, "AppSettings.xml")))
                    return false;

                string content = Path.Combine(directory, "content");

                if (!Directory.Exists(content) || !Directory.EnumerateFileSystemEntries(content).Any())
                    return false;

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not verify {directory}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        // ---- shared download / staging helpers ----

        /// <summary>
        /// Downloads a single full-client zip, verifying size and
        /// whichever hashes are supplied (empty = not published),
        /// then stages and deploys it.
        /// </summary>
        private static async Task<DeployOutcome> DeploySingleZipAsync(
            string versionGuid,
            string url,
            string[] allowedHosts,
            long expectedSize,
            string md5Hex,
            string sha1Hex,
            Action<long, long>? progress,
            CancellationToken cancellationToken)
        {
            string stamp = Guid.NewGuid().ToString("N")[..8];
            string partialPath = Path.Combine(Paths.Downloads, $"archive-{versionGuid}-{stamp}.zip.partial");

            try
            {
                Directory.CreateDirectory(Paths.Downloads);
                Directory.CreateDirectory(Paths.Versions);

                // peak use is the zip plus its extraction; check a
                // conservative estimate now (exact check after the
                // download, before extraction) so a full disk fails
                // before hundreds of MB are fetched
                EnsureFreeSpace(
                    expectedSize > 0 ? expectedSize * 2 + 256L * 1024 * 1024 : 1536L * 1024 * 1024,
                    $"archive download of {versionGuid}");

                if (!await DownloadVerifiedAsync(url, allowedHosts, partialPath, expectedSize, md5Hex, sha1Hex, progress, cancellationToken))
                    return DeployOutcome.Failed;

                progress?.Invoke(-1, expectedSize);
                return await StageAndMoveAsync(versionGuid, partialPath, stamp, cancellationToken);
            }
            finally
            {
                TryDeleteFile(partialPath);
            }
        }

        private static async Task<bool> DownloadVerifiedAsync(
            string url,
            string[] allowedHosts,
            string partialPath,
            long expectedSize,
            string md5Hex,
            string sha1Hex,
            Action<long, long>? progress,
            CancellationToken cancellationToken)
        {
            using var response = await GetWithAllowedRedirectsAsync(url, allowedHosts, cancellationToken);
            response.EnsureSuccessStatusCode();

            // an HTML interstitial (e.g. a Drive confirmation page)
            // is not a zip, whatever the status code says
            string? mediaType = response.Content.Headers.ContentType?.MediaType;

            if (mediaType is not null
                && (mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
                    || mediaType.Contains("application/xhtml", StringComparison.OrdinalIgnoreCase)))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Download from {url} returned an HTML page instead of a zip");
                return false;
            }

            if (response.Content.Headers.ContentLength is long declared
                && ((expectedSize > 0 && declared != expectedSize) || declared > MaxArchiveBytes))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Download from {url} declared {declared} bytes, expected {expectedSize}");
                return false;
            }

            using var md5 = MD5.Create();
            using var sha1 = SHA1.Create();
            long downloaded = 0;
            long cap = expectedSize > 0 ? expectedSize : MaxArchiveBytes;

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var destination = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                int read;

                while (true)
                {
                    // idle deadline per read: the 30-minute client
                    // timeout alone lets a stalled/trickling source
                    // hold the deploy (and the bootstrapper mutex)
                    // for half an hour per candidate
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    idle.CancelAfter(TimeSpan.FromMinutes(2));

                    try
                    {
                        read = await source.ReadAsync(buffer, idle.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Download from {url} stalled; giving up on this source");
                        return false;
                    }

                    if (read <= 0)
                        break;

                    downloaded += read;

                    if (downloaded > cap || downloaded > MaxArchiveBytes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Download from {url} exceeded its expected size");
                        return false;
                    }

                    md5.TransformBlock(buffer, 0, read, null, 0);
                    sha1.TransformBlock(buffer, 0, read, null, 0);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    progress?.Invoke(downloaded, expectedSize);
                }
            }

            if (expectedSize > 0 && downloaded != expectedSize)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Download from {url} ended at {downloaded} of {expectedSize} bytes");
                return false;
            }

            // no published size (Drive source): a full client is
            // hundreds of MB, so anything tiny is an interstitial or
            // error page that slipped past the content-type check
            if (expectedSize <= 0 && downloaded < 1024 * 1024)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Download from {url} is only {downloaded} bytes; not a client archive");
                return false;
            }

            md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            if (!String.IsNullOrEmpty(md5Hex)
                && !String.Equals(Convert.ToHexString(md5.Hash!), md5Hex, StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, $"MD5 mismatch for download from {url}");
                return false;
            }

            if (!String.IsNullOrEmpty(sha1Hex)
                && !String.Equals(Convert.ToHexString(sha1.Hash!), sha1Hex, StringComparison.OrdinalIgnoreCase))
            {
                App.Logger.WriteLine(LOG_IDENT, $"SHA-1 mismatch for download from {url}");
                return false;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Verified download from {url} ({downloaded} bytes)");
            return true;
        }

        /// <summary>
        /// Validates and extracts a full-client zip into staging,
        /// checks completeness, then moves it into place. The zip
        /// may hold the build at its root or inside a single
        /// version-&lt;guid&gt; folder.
        /// </summary>
        private static async Task<DeployOutcome> StageAndMoveAsync(
            string versionGuid, string zipPath, string stamp, CancellationToken cancellationToken)
        {
            string stagingDirectory = Path.Combine(Paths.Versions, $"{versionGuid}.archive-staging-{stamp}");

            try
            {
                // allowLeadingRootSeparator: a full-client zip made
                // from official packages can carry the same leading
                // backslash entries ("\plastic\") the CDN packages
                // do; ZipSafety still rejects UNC/drive/".." names,
                // and FastZip extracts them relative to staging
                // (the same path the bootstrapper relies on)
                if (!ZipSafety.ValidateArchive(zipPath, MaxEntries, MaxUncompressedBytes, LOG_IDENT,
                        allowLeadingRootSeparator: true, out long uncompressedBytes))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Archive zip for {versionGuid} failed safety validation");
                    return DeployOutcome.Failed;
                }

                EnsureFreeSpace(uncompressedBytes + 64L * 1024 * 1024, $"extraction of {versionGuid}");

                Directory.CreateDirectory(stagingDirectory);

                // never restore archived timestamps/attributes: a
                // read-only or system attribute from the zip would
                // make the deployed folder undeletable later
                var fastZip = new FastZip
                {
                    RestoreDateTimeOnExtract = false,
                    RestoreAttributesOnExtract = false
                };
                // no cancellation token on the extraction itself:
                // cancelling the Task.Run would abandon a still-
                // running extraction while the finally below
                // deletes the staging folder underneath it
                await Task.Run(() => fastZip.ExtractZip(zipPath, stagingDirectory, null));
                cancellationToken.ThrowIfCancellationRequested();

                string extractedRoot = stagingDirectory;

                if (!File.Exists(Path.Combine(extractedRoot, "RobloxPlayerBeta.exe")))
                {
                    string nested = Path.Combine(stagingDirectory, versionGuid);

                    if (File.Exists(Path.Combine(nested, "RobloxPlayerBeta.exe")))
                        extractedRoot = nested;
                }

                // canonical AppSettings, exactly as a CDN deploy
                // writes it: package-built archives may not contain
                // one at all (completeness would always fail), and
                // an archived copy's BaseUrl must not be trusted
                await File.WriteAllTextAsync(
                    Path.Combine(extractedRoot, "AppSettings.xml"), CanonicalAppSettings, cancellationToken);

                if (!IsCompletePlayerFolder(extractedRoot))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Archived build {versionGuid} is incomplete after extraction; not deploying");
                    return DeployOutcome.Failed;
                }

                if (!await VerifyStagedBuildAsync(extractedRoot, versionGuid, cancellationToken))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Archived build {versionGuid} failed integrity verification; not deploying");
                    return DeployOutcome.SignatureRejected;
                }

                return MoveIntoPlace(extractedRoot, Path.Combine(Paths.Versions, versionGuid), stamp)
                    ? DeployOutcome.Deployed
                    : DeployOutcome.Failed;
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }
        }

        /// <summary>
        /// Full integrity gate for a staged archive build. Hashes
        /// only ever prove a download matches the uploader's copy;
        /// BuildIntegrityVerifier ties the build back to Roblox
        /// (Authenticode publisher checks) and layers PE/file
        /// anomaly checks, hash pinning, a Defender scan and
        /// VirusTotal hash lookups on top. On failure the staged
        /// folder is quarantined - BuildQuarantine MOVES it aside,
        /// so callers must not touch <paramref name="root"/>
        /// afterwards; their cleanup already tolerates a missing
        /// staging directory (TryDeleteDirectory checks first, and
        /// a nested extracted root leaves only the empty staging
        /// shell behind). The report is kept in
        /// LastIntegrityReport for the UI either way.
        /// </summary>
        private static async Task<bool> VerifyStagedBuildAsync(
            string root, string versionGuid, CancellationToken cancellationToken)
        {
            // LastQuarantinePath is deliberately not cleared here:
            // DeployChainAsync clears it once per chain, so an
            // earlier source's quarantine stays reportable even
            // when a later source then passes or fails without one.
            LastIntegrityReport = null;

            IntegrityReport report;

            try
            {
                report = await BuildIntegrityVerifier.VerifyAsync(
                    root, versionGuid, IntegrityProgressSink, cancellationToken,
                    sourceDescription: $"archive:{_currentSourceName ?? "unknown"}",
                    allowCache: false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // fail closed: a verifier that could not run has
                // verified nothing. No report means nothing to
                // quarantine with, so the staged folder is left
                // for the caller's normal cleanup.
                App.Logger.WriteLine(LOG_IDENT, $"Integrity verification of {versionGuid} could not run; rejecting the build");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }

            LastIntegrityReport = report;

            if (report.Passed)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Archived build {versionGuid} passed integrity verification");
                return true;
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Archived build {versionGuid} failed integrity verification " +
                $"({report.Findings.Count} finding(s)); quarantining it");

            try
            {
                LastQuarantinePath = BuildQuarantine.Quarantine(root, versionGuid, report);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not quarantine the rejected build {versionGuid}");
                App.Logger.WriteException(LOG_IDENT, ex);
                LastQuarantinePath = null;
            }

            if (LastQuarantinePath is not null)
                App.Logger.WriteLine(LOG_IDENT, $"Rejected build {versionGuid} quarantined to {LastQuarantinePath}");

            return false;
        }

        private static bool MoveIntoPlace(string extractedRoot, string targetDirectory, string stamp)
        {
            // a complete folder already sitting at the target was
            // not verified by this deploy (the chain verifies or
            // quarantines such a folder before trying sources, so
            // one appearing here arrived concurrently): never
            // report it as this deploy's success
            if (IsCompletePlayerFolder(targetDirectory))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Refusing to move into {targetDirectory}: a complete folder is already there and was not verified by this deploy");
                return false;
            }

            string? displaced = null;

            try
            {
                if (Directory.Exists(targetDirectory))
                {
                    // an incomplete folder for this GUID: move it aside
                    // first so a failed move can put it back
                    displaced = targetDirectory + ".incomplete-" + stamp;
                    Directory.Move(targetDirectory, displaced);
                }

                Directory.Move(extractedRoot, targetDirectory);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to move archived build into {targetDirectory}");
                App.Logger.WriteException(LOG_IDENT, ex);

                if (displaced is not null && !Directory.Exists(targetDirectory) && Directory.Exists(displaced))
                {
                    try
                    {
                        Directory.Move(displaced, targetDirectory);
                    }
                    catch (Exception rollbackEx)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Failed to restore the displaced folder");
                        App.Logger.WriteException(LOG_IDENT, rollbackEx);
                    }
                }

                return false;
            }

            if (displaced is not null)
                TryDeleteDirectory(displaced);

            return IsCompletePlayerFolder(targetDirectory);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not delete {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    SafeDirectoryDelete.DeleteRecursive(path);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not delete {path}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // ---- source 1/2: Internet Archive items ----

        private sealed class InternetArchiveItemSource : IArchiveSource
        {
            private readonly string? _itemId;
            private readonly Func<string, string>? _itemIdForGuid;

            public string Name { get; }

            public InternetArchiveItemSource(string? itemId, string name, Func<string, string>? itemIdForGuid = null)
            {
                _itemId = itemId;
                _itemIdForGuid = itemIdForGuid;
                Name = name;
            }

            private sealed class MetadataResponse
            {
                [JsonPropertyName("files")]
                public List<MetadataFile>? Files { get; set; }
            }

            private sealed class MetadataFile
            {
                [JsonPropertyName("name")]
                public string? Name { get; set; }

                // archive.org usually reports this as a string, but
                // be tolerant of a bare number
                [JsonPropertyName("size")]
                public JsonElement Size { get; set; }

                [JsonPropertyName("md5")]
                public string? Md5 { get; set; }

                [JsonPropertyName("sha1")]
                public string? Sha1 { get; set; }
            }

            public async Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken)
            {
                string itemId = _itemIdForGuid?.Invoke(versionGuid) ?? _itemId!;

                // the item id is interpolated into URLs; it is built
                // from the already-normalized GUID, but refuse
                // anything that is not a plain identifier anyway
                if (!Regex.IsMatch(itemId, @"^[A-Za-z0-9._-]+$"))
                    return null;

                using var timeout = ProbeTimeout(cancellationToken);
                using var response = await GetWithAllowedRedirectsAsync(
                    $"https://archive.org/metadata/{itemId}", ArchiveOrgHosts, timeout.Token);
                response.EnsureSuccessStatusCode();

                string json = await ReadBoundedStringAsync(response, MaxMetadataBytes, timeout.Token);
                var metadata = JsonSerializer.Deserialize<MetadataResponse>(json);
                string wanted = versionGuid + ".zip";
                string hex = versionGuid["version-".Length..];

                foreach (var file in metadata?.Files ?? new List<MetadataFile>())
                {
                    if (file is null)
                        continue;

                    // fixed items hold one <guid>.zip per build;
                    // GUID-unit items name their zip after the build
                    // in varying ways, so there any zip whose name
                    // carries the GUID/hex counts. A zip that names
                    // neither is never accepted: it could be a
                    // different build entirely, and the metadata hash
                    // would happily verify the wrong build.
                    bool matches = String.Equals(file.Name, wanted, StringComparison.OrdinalIgnoreCase)
                        || (_itemIdForGuid is not null
                            && file.Name is not null
                            && file.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                            && (file.Name.Contains(versionGuid, StringComparison.OrdinalIgnoreCase)
                                || file.Name.Contains(hex, StringComparison.OrdinalIgnoreCase)));

                    if (!matches)
                        continue;

                    long size = file.Size.ValueKind switch
                    {
                        JsonValueKind.Number when file.Size.TryGetInt64(out long number) => number,
                        JsonValueKind.String when Int64.TryParse(file.Size.GetString(), out long parsed) => parsed,
                        _ => 0
                    };

                    if (size <= 0 || size > MaxArchiveBytes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Archive entry {file.Name} in {itemId} has an unusable size");
                        continue;
                    }

                    // integrity is the whole point of this source:
                    // with no well-formed published hash the zip
                    // would be deployed unverified, so such an entry
                    // does not count as holding the version
                    string md5 = file.Md5 is not null && Regex.IsMatch(file.Md5, @"^[0-9a-fA-F]{32}$")
                        ? file.Md5 : String.Empty;
                    string sha1 = file.Sha1 is not null && Regex.IsMatch(file.Sha1, @"^[0-9a-fA-F]{40}$")
                        ? file.Sha1 : String.Empty;

                    if (md5.Length == 0 && sha1.Length == 0)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Archive entry {file.Name} in {itemId} publishes no usable hash; skipping it");
                        continue;
                    }

                    string url = $"https://archive.org/download/{itemId}/{Uri.EscapeDataString(file.Name!)}";

                    return new ArchiveCandidate
                    {
                        SourceName = Name,
                        Size = size,
                        Deploy = (guid, progress, token) =>
                            DeploySingleZipAsync(guid, url, ArchiveOrgHosts, size, md5, sha1, progress, token)
                    };
                }

                return null;
            }
        }

        // ---- source 3: Wayback Machine CDN snapshots ----

        private sealed class WaybackCdnSource : IArchiveSource
        {
            public string Name => "Wayback Machine (CDN snapshot)";

            private sealed class AvailabilityResponse
            {
                [JsonPropertyName("archived_snapshots")]
                public AvailabilitySnapshots? Snapshots { get; set; }
            }

            private sealed class AvailabilitySnapshots
            {
                [JsonPropertyName("closest")]
                public AvailabilitySnapshot? Closest { get; set; }
            }

            private sealed class AvailabilitySnapshot
            {
                [JsonPropertyName("available")]
                public bool Available { get; set; }

                [JsonPropertyName("url")]
                public string? Url { get; set; }

                [JsonPropertyName("timestamp")]
                public string? Timestamp { get; set; }
            }

            private static async Task<AvailabilitySnapshot?> FindSnapshotAsync(string originalUrl, CancellationToken cancellationToken)
            {
                string api = "https://archive.org/wayback/available?url=" + Uri.EscapeDataString(originalUrl);

                using var timeout = ProbeTimeout(cancellationToken);
                using var response = await GetWithAllowedRedirectsAsync(api, ArchiveOrgHosts, timeout.Token);

                // a failed lookup for one era prefix must not abort
                // probing the remaining prefixes
                if (!response.IsSuccessStatusCode)
                    return null;

                string json = await ReadBoundedStringAsync(response, MaxMetadataBytes, timeout.Token);
                var data = JsonSerializer.Deserialize<AvailabilityResponse>(json);
                var closest = data?.Snapshots?.Closest;

                // the timestamp is interpolated into every snapshot
                // URL: anything but the plain 14-digit form could
                // reshape the path ("/web/<ts>id_/<url>") to point at
                // a different archived resource, whose manifest
                // would then define the packages and their hashes
                return closest is { Available: true }
                    && closest.Timestamp is not null
                    && Regex.IsMatch(closest.Timestamp, @"^\d{14}$")
                    ? closest
                    : null;
            }

            private static string SnapshotUrl(string timestamp, string originalUrl)
                => $"https://web.archive.org/web/{timestamp}id_/{originalUrl}";

            // era prefixes whose snapshots are worth checking, in
            // the same order the official CDN is probed; a build
            // was only ever archived under the prefix of its era
            private static readonly string[] SnapshotPrefixes =
            {
                "/channel/common", "", "/channel/zliveforbeta", "/channel/zbeta"
            };

            public async Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken)
            {
                foreach (string prefix in SnapshotPrefixes)
                {
                    string manifestUrl = $"https://setup.rbxcdn.com{prefix}/{versionGuid}-rbxPkgManifest.txt";
                    var snapshot = await FindSnapshotAsync(manifestUrl, cancellationToken);

                    if (snapshot is null)
                        continue;

                    string timestamp = snapshot.Timestamp!;
                    string winningPrefix = prefix;

                    App.Logger.WriteLine(LOG_IDENT, $"Wayback holds {versionGuid} under prefix '{prefix}' ({timestamp})");

                    return new ArchiveCandidate
                    {
                        SourceName = Name,
                        Size = 0,
                        Deploy = (guid, progress, token) => DeployAsync(guid, timestamp, winningPrefix, progress, token)
                    };
                }

                return null;
            }

            private async Task<DeployOutcome> DeployAsync(
                string versionGuid, string timestamp, string prefix, Action<long, long>? progress, CancellationToken cancellationToken)
            {
                string manifestUrl = $"https://setup.rbxcdn.com{prefix}/{versionGuid}-rbxPkgManifest.txt";

                string manifestData;

                using (var timeout = ProbeTimeout(cancellationToken, 120))
                using (var response = await GetWithAllowedRedirectsAsync(
                    SnapshotUrl(timestamp, manifestUrl), WaybackHosts, timeout.Token))
                {
                    response.EnsureSuccessStatusCode();
                    manifestData = await ReadBoundedStringAsync(response, MaxMetadataBytes, timeout.Token);
                }

                return await DeployFromPackageManifestAsync(
                    versionGuid,
                    manifestData,
                    packageName => SnapshotUrl(timestamp, $"https://setup.rbxcdn.com{prefix}/{versionGuid}-{packageName}"),
                    WaybackHosts,
                    "Wayback",
                    progress,
                    cancellationToken);
            }
        }


        /// <summary>
        /// Shared package-manifest deploy for sources that mirror
        /// the CDN package structure (Wayback snapshots, the
        /// Androdome mirror): validate the whole manifest, download
        /// each package verifying its manifest MD5 + packed size,
        /// extract into staging, completeness + integrity gate,
        /// then move into place.
        /// </summary>
        private static async Task<DeployOutcome> DeployFromPackageManifestAsync(
            string versionGuid,
            string manifestData,
            Func<string, string> packageUrlFor,
            string[] allowedHosts,
            string label,
            Action<long, long>? progress,
            CancellationToken cancellationToken)
        {
            var manifest = new PackageManifest(manifestData);

            if (manifest.Count == 0 || manifest.Count > 64 || !manifest.Exists(x => x.Name == "RobloxApp.zip"))
            {
                App.Logger.WriteLine(LOG_IDENT, $"{label} manifest for {versionGuid} is not a Player manifest");
                return DeployOutcome.Failed;
            }

            var packageMap = new Seastrap.AppData.RobloxPlayerData(false).PackageDirectoryMap;

            // validate the whole manifest before downloading
            // anything: per-package checks alone let a crafted
            // manifest repeat packages (later copies overwrite
            // earlier ones in staging) or sum to an unbounded
            // download/extraction across many entries
            var seenPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalPacked = 0;
            long totalUnpacked = 0;

            foreach (var package in manifest)
            {
                if (!Regex.IsMatch(package.Name, @"^[A-Za-z0-9._-]+$")
                    || !Regex.IsMatch(package.Signature, @"^[0-9a-fA-F]{32}$")
                    || package.PackedSize <= 0
                    || package.Size <= 0
                    || !seenPackages.Add(package.Name)
                    || !packageMap.ContainsKey(package.Name))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{label} manifest entry '{package.Name}' is unusable, duplicated or unmapped");
                    return DeployOutcome.Failed;
                }

                totalPacked += package.PackedSize;
                totalUnpacked += package.Size;

                if (totalPacked > MaxArchiveBytes || totalUnpacked > MaxUncompressedBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{label} manifest for {versionGuid} exceeds archive size limits");
                    return DeployOutcome.Failed;
                }
            }

            EnsureFreeSpace(totalPacked + totalUnpacked + 64L * 1024 * 1024,
                $"{label} deploy of {versionGuid}");
            long downloadedTotal = 0;
            string stamp = Guid.NewGuid().ToString("N")[..8];
            string stagingDirectory = Path.Combine(Paths.Versions, $"{versionGuid}.archive-staging-{stamp}");

            try
            {
                Directory.CreateDirectory(Paths.Downloads);
                Directory.CreateDirectory(stagingDirectory);

                long extractedTotal = 0;

                foreach (var package in manifest)
                {
                    // names/signatures/sizes/duplicates/mapping
                    // were all validated above, before any download
                    string packageDir = packageMap[package.Name];

                    string partialPath = Path.Combine(Paths.Downloads, $"archive-{versionGuid}-{package.Name}-{stamp}.partial");

                    try
                    {
                        long baseDownloaded = downloadedTotal;

                        // the signature is the package's MD5, so
                        // this verifies exactly like a CDN deploy
                        if (!await DownloadVerifiedAsync(
                                packageUrlFor(package.Name),
                                allowedHosts,
                                partialPath,
                                package.PackedSize,
                                package.Signature,
                                String.Empty,
                                (downloaded, _) => progress?.Invoke(baseDownloaded + downloaded, totalPacked),
                                cancellationToken))
                        {
                            return DeployOutcome.Failed;
                        }

                        downloadedTotal += package.PackedSize;
                        progress?.Invoke(-1, totalPacked);

                        if (!ZipSafety.ValidateArchive(
                                partialPath, MaxEntries, MaxUncompressedBytes, LOG_IDENT,
                                allowLeadingRootSeparator: true, out long packageUncompressed))
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"{label} package {package.Name} failed safety validation");
                            return DeployOutcome.Failed;
                        }

                        // the 4 GB cap is per package in
                        // ZipSafety; enforce it across the whole
                        // build as well
                        extractedTotal += packageUncompressed;

                        if (extractedTotal > MaxUncompressedBytes)
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"{label} build {versionGuid} exceeds the total uncompressed size limit");
                            return DeployOutcome.Failed;
                        }

                        string destination = Path.Combine(stagingDirectory, packageDir);
                        Directory.CreateDirectory(destination);

                        var fastZip = new FastZip
                        {
                            RestoreDateTimeOnExtract = false,
                            RestoreAttributesOnExtract = false
                        };
                        await Task.Run(() => fastZip.ExtractZip(partialPath, destination, null));
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    finally
                    {
                        TryDeleteFile(partialPath);
                    }
                }

                // packages do not contain AppSettings.xml (the
                // bootstrapper writes it), so without this the
                // completeness check below could never pass
                await File.WriteAllTextAsync(
                    Path.Combine(stagingDirectory, "AppSettings.xml"), CanonicalAppSettings, cancellationToken);

                if (!IsCompletePlayerFolder(stagingDirectory))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{label} build {versionGuid} is incomplete after extraction; not deploying");
                    return DeployOutcome.Failed;
                }

                // the manifest MD5s already tie every package
                // to the captured CDN deploy; the integrity
                // gate is defence in depth on top of that
                if (!await VerifyStagedBuildAsync(stagingDirectory, versionGuid, cancellationToken))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"{label} build {versionGuid} failed integrity verification; not deploying");
                    return DeployOutcome.SignatureRejected;
                }

                return MoveIntoPlace(stagingDirectory, Path.Combine(Paths.Versions, versionGuid), stamp)
                    ? DeployOutcome.Deployed
                    : DeployOutcome.Failed;
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }
        }



        // ---- source 4: Androdome mirror (via its IA copies) ----

        /// <summary>
        /// The Androdome archive is the one true package-structure
        /// CDN archive for very old builds, but its live mirror's
        /// URL layout could not be verified (the toolbox pages are
        /// interactive and every guessed path 404s), so this source
        /// uses the copies preserved on the Internet Archive
        /// ("Grabbed from third party archive androdome.com"),
        /// which keep the original CDN file names:
        /// roblox_client_version-&lt;hex&gt;[_androdome] items holding
        /// version-&lt;guid&gt;-rbxManifest.txt plus one zip per
        /// package. Observed coverage is 2009-2014, i.e. this only
        /// ever fires for pre-2022 builds; a GUID with no such item
        /// simply falls through. Verification is threefold: each
        /// package zip against its IA metadata MD5, extracted files
        /// against the rbxManifest.txt file/MD5 pairs, and the
        /// staged-build integrity gate. The normal completeness
        /// criteria still apply, so builds too old to have
        /// PlatformContent deploy-fail here rather than becoming a
        /// pinned folder the bootstrapper would later delete.
        /// </summary>
        private sealed class AndrodomeMirrorSource : IArchiveSource
        {
            public string Name => "Androdome archive (Internet Archive copy)";

            private sealed class MetadataResponse
            {
                [JsonPropertyName("files")]
                public List<MetadataFile>? Files { get; set; }
            }

            private sealed class MetadataFile
            {
                [JsonPropertyName("name")]
                public string? Name { get; set; }

                [JsonPropertyName("size")]
                public JsonElement Size { get; set; }

                [JsonPropertyName("md5")]
                public string? Md5 { get; set; }

                public long SizeValue => Size.ValueKind switch
                {
                    JsonValueKind.Number when Size.TryGetInt64(out long number) => number,
                    JsonValueKind.String when Int64.TryParse(Size.GetString(), out long parsed) => parsed,
                    _ => 0
                };
            }

            private sealed class ItemContents
            {
                public string ItemId { get; set; } = String.Empty;
                public MetadataFile Manifest { get; set; } = null!;
                public List<MetadataFile> Packages { get; set; } = new();
            }

            private static async Task<ItemContents?> FetchItemAsync(
                string itemId, string versionGuid, CancellationToken cancellationToken)
            {
                using var timeout = ProbeTimeout(cancellationToken);
                using var response = await GetWithAllowedRedirectsAsync(
                    $"https://archive.org/metadata/{itemId}", ArchiveOrgHosts, timeout.Token);

                if (!response.IsSuccessStatusCode)
                    return null;

                string json = await ReadBoundedStringAsync(response, MaxMetadataBytes, timeout.Token);
                var metadata = JsonSerializer.Deserialize<MetadataResponse>(json);
                string manifestName = $"{versionGuid}-rbxManifest.txt";
                string packagePrefix = $"{versionGuid}-";

                var contents = new ItemContents { ItemId = itemId };

                var seenPackageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var file in metadata?.Files ?? new List<MetadataFile>())
                {
                    if (file is null)
                        continue;

                    // per-file cap and duplicate refusal: sizes are
                    // summed for the disk-space check, and an
                    // overflowing sum (or a repeated package
                    // overwriting an earlier one in staging) must
                    // not slip past it
                    if (file.Name is null || file.Md5 is null
                        || !Regex.IsMatch(file.Md5, @"^[0-9a-fA-F]{32}$")
                        || file.SizeValue <= 0
                        || file.SizeValue > MaxArchiveBytes
                        || !seenPackageNames.Add(file.Name))
                        continue;

                    if (String.Equals(file.Name, manifestName, StringComparison.OrdinalIgnoreCase))
                        contents.Manifest = file;
                    else if (file.Name.StartsWith(packagePrefix, StringComparison.OrdinalIgnoreCase)
                        && file.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        contents.Packages.Add(file);
                }

                // without the manifest there is no per-file
                // verification, and without RobloxApp.zip it is not
                // a Player build; either way this item does not count.
                // The manifest is read whole into memory and every
                // package is a separate download, so both are capped.
                return contents.Manifest is not null
                    && contents.Manifest.SizeValue <= 16 * 1024 * 1024
                    && contents.Packages.Count <= 64
                    && contents.Packages.Exists(x =>
                        String.Equals(x.Name, $"{versionGuid}-RobloxApp.zip", StringComparison.OrdinalIgnoreCase))
                    ? contents
                    : null;
            }

            public async Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken)
            {
                string hex = versionGuid["version-".Length..];

                foreach (string itemId in new[]
                {
                    $"roblox_client_version-{hex}_androdome",
                    $"roblox_client_version-{hex}"
                })
                {
                    var contents = await FetchItemAsync(itemId, versionGuid, cancellationToken);

                    if (contents is null)
                        continue;

                    long total = contents.Packages.Sum(x => x.SizeValue);

                    if (total <= 0 || total > MaxArchiveBytes)
                        continue;

                    App.Logger.WriteLine(LOG_IDENT, $"Androdome item {itemId} holds {versionGuid} ({contents.Packages.Count} packages)");

                    return new ArchiveCandidate
                    {
                        SourceName = Name,
                        Size = total,
                        Deploy = (guid, progress, token) => DeployAsync(guid, contents, progress, token)
                    };
                }

                return null;
            }

            private static string FileUrl(ItemContents contents, MetadataFile file)
                => $"https://archive.org/download/{contents.ItemId}/{Uri.EscapeDataString(file.Name!)}";

            private async Task<DeployOutcome> DeployAsync(
                string versionGuid, ItemContents contents, Action<long, long>? progress, CancellationToken cancellationToken)
            {
                // rbxManifest.txt: file name / MD5 pairs separated by
                // blank lines (the pre-rbxPkgManifest format)
                string manifestText;

                string manifestPartial = Path.Combine(Paths.Downloads,
                    $"archive-{versionGuid}-rbxManifest-{Guid.NewGuid().ToString("N")[..8]}.partial");

                try
                {
                    Directory.CreateDirectory(Paths.Downloads);

                    if (!await DownloadVerifiedAsync(FileUrl(contents, contents.Manifest), ArchiveOrgHosts,
                            manifestPartial, contents.Manifest.SizeValue, contents.Manifest.Md5!,
                            String.Empty, null, cancellationToken))
                        return DeployOutcome.Failed;

                    manifestText = await File.ReadAllTextAsync(manifestPartial, cancellationToken);
                }
                finally
                {
                    TryDeleteFile(manifestPartial);
                }

                var manifestHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string[] manifestLines = manifestText.Split('\n')
                    .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();

                for (int i = 0; i + 1 < manifestLines.Length; i += 2)
                {
                    if (Regex.IsMatch(manifestLines[i + 1], @"^[0-9a-fA-F]{32}$"))
                        manifestHashes[manifestLines[i].Replace('\\', '/')] = manifestLines[i + 1];
                }

                if (manifestHashes.Count == 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Androdome rbxManifest for {versionGuid} has no usable entries");
                    return DeployOutcome.Failed;
                }

                var packageMap = new Seastrap.AppData.RobloxPlayerData(false).PackageDirectoryMap;
                long totalPacked = contents.Packages.Sum(x => x.SizeValue);
                EnsureFreeSpace(totalPacked * 3 + 64L * 1024 * 1024, $"Androdome deploy of {versionGuid}");

                string stamp = Guid.NewGuid().ToString("N")[..8];
                string stagingDirectory = Path.Combine(Paths.Versions, $"{versionGuid}.archive-staging-{stamp}");
                long downloadedTotal = 0;
                long extractedTotal = 0;

                try
                {
                    Directory.CreateDirectory(stagingDirectory);

                    foreach (var package in contents.Packages)
                    {
                        string packageName = package.Name![(versionGuid.Length + 1)..];

                        // unmapped packages (era-specific names the
                        // modern map does not know) extract to the
                        // root, where old builds kept them; the name
                        // itself was already constrained to the
                        // version-<guid>-<name>.zip shape
                        if (!Regex.IsMatch(packageName, @"^[A-Za-z0-9._-]+$"))
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Androdome package '{package.Name}' has an unusable name");
                            return DeployOutcome.Failed;
                        }

                        string packageDir = packageMap.TryGetValue(packageName, out string? mapped)
                            ? mapped : String.Empty;
                        string partialPath = Path.Combine(Paths.Downloads,
                            $"archive-{versionGuid}-{packageName}-{stamp}.partial");

                        try
                        {
                            long baseDownloaded = downloadedTotal;

                            if (!await DownloadVerifiedAsync(FileUrl(contents, package), ArchiveOrgHosts,
                                    partialPath, package.SizeValue, package.Md5!, String.Empty,
                                    (downloaded, _) => progress?.Invoke(baseDownloaded + downloaded, totalPacked),
                                    cancellationToken))
                                return DeployOutcome.Failed;

                            downloadedTotal += package.SizeValue;
                            progress?.Invoke(-1, totalPacked);

                            if (!ZipSafety.ValidateArchive(partialPath, MaxEntries, MaxUncompressedBytes,
                                    LOG_IDENT, allowLeadingRootSeparator: true, out long packageUncompressed))
                            {
                                App.Logger.WriteLine(LOG_IDENT, $"Androdome package {packageName} failed safety validation");
                                return DeployOutcome.Failed;
                            }

                            extractedTotal += packageUncompressed;

                            if (extractedTotal > MaxUncompressedBytes)
                                return DeployOutcome.Failed;

                            string destination = Path.Combine(stagingDirectory, packageDir);
                            Directory.CreateDirectory(destination);

                            var fastZip = new FastZip
                            {
                                RestoreDateTimeOnExtract = false,
                                RestoreAttributesOnExtract = false
                            };
                            await Task.Run(() => fastZip.ExtractZip(partialPath, destination, null));
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                        finally
                        {
                            TryDeleteFile(partialPath);
                        }
                    }

                    // per-file verification against rbxManifest:
                    // every listed file that landed in staging must
                    // match its MD5, and at least some must have been
                    // checkable (a manifest naming nothing we
                    // extracted verifies nothing)
                    int verifiedFiles = 0;

                    string stagingFullPath = Path.GetFullPath(stagingDirectory)
                        .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                    foreach (var entry in manifestHashes)
                    {
                        string relative = entry.Key.TrimStart('/');
                        string candidate = Path.GetFullPath(Path.Combine(stagingDirectory,
                            relative.Replace('/', Path.DirectorySeparatorChar)));

                        // manifest entries are archive-controlled:
                        // a "../" entry must not make the verifier
                        // hash (and thereby probe) files outside
                        // the staging folder
                        if (!candidate.StartsWith(stagingFullPath, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!File.Exists(candidate))
                        {
                            // era manifests may name files by bare
                            // name; accept a unique basename match.
                            // The basename is a search pattern here,
                            // so wildcard characters in it must not
                            // widen the match
                            string baseName = Path.GetFileName(relative);

                            if (baseName.IndexOfAny(new[] { '*', '?' }) >= 0)
                                continue;

                            var matches = Directory.EnumerateFiles(
                                stagingDirectory, baseName, SearchOption.AllDirectories).Take(2).ToList();

                            if (matches.Count != 1)
                                continue;

                            candidate = matches[0];
                        }

                        string actual = MD5Hash.FromFile(candidate);

                        if (!String.Equals(actual, entry.Value, StringComparison.OrdinalIgnoreCase))
                        {
                            App.Logger.WriteLine(LOG_IDENT, $"Androdome file '{entry.Key}' MD5 mismatch; rejecting the build");
                            return DeployOutcome.Failed;
                        }

                        verifiedFiles++;
                    }

                    if (verifiedFiles == 0)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Androdome rbxManifest for {versionGuid} matched no extracted files; rejecting the build");
                        return DeployOutcome.Failed;
                    }

                    App.Logger.WriteLine(LOG_IDENT, $"Androdome build {versionGuid}: {verifiedFiles} files verified against rbxManifest");

                    await File.WriteAllTextAsync(
                        Path.Combine(stagingDirectory, "AppSettings.xml"), CanonicalAppSettings, cancellationToken);

                    if (!IsCompletePlayerFolder(stagingDirectory))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Androdome build {versionGuid} is incomplete by modern criteria; not deploying");
                        return DeployOutcome.Failed;
                    }

                    if (!await VerifyStagedBuildAsync(stagingDirectory, versionGuid, cancellationToken))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Androdome build {versionGuid} failed integrity verification; not deploying");
                        return DeployOutcome.SignatureRejected;
                    }

                    return MoveIntoPlace(stagingDirectory, Path.Combine(Paths.Versions, versionGuid), stamp)
                        ? DeployOutcome.Deployed
                        : DeployOutcome.Failed;
                }
                finally
                {
                    TryDeleteDirectory(stagingDirectory);
                }
            }
        }

        // ---- source 5: CedarCoder index -> Google Drive ----

        private sealed class CedarCoderDriveSource : IArchiveSource
        {
            public string Name => "CedarCoder archive (Google Drive)";

            private const string IndexUrl =
                "https://raw.githubusercontent.com/CedarCoder1/Roblox-Versions-Archive/main/csv/WinPlayer.csv";

            public async Task<ArchiveCandidate?> ProbeAsync(string versionGuid, CancellationToken cancellationToken)
            {
                using var timeout = ProbeTimeout(cancellationToken);
                using var response = await GetWithAllowedRedirectsAsync(IndexUrl, CedarIndexHosts, timeout.Token);
                response.EnsureSuccessStatusCode();

                string csv = await ReadBoundedStringAsync(response, MaxMetadataBytes, timeout.Token);

                foreach (string line in csv.Split('\n'))
                {
                    // Version,Version Code,Release Date,Notes,Link
                    // (notes may contain commas, so split from both ends)
                    string[] parts = line.Trim().Split(',');

                    if (parts.Length < 5)
                        continue;

                    string rowGuid = parts[0].Trim().ToLowerInvariant();
                    string link = parts[^1].Trim();

                    // index GUIDs are sometimes truncated (observed:
                    // version-<14 hex> for a 16-hex GUID), so accept
                    // a prefix match - but only at that length. A
                    // shorter floor would let a row match a different
                    // build sharing a few hex digits, and this source
                    // has no hash to catch the substitution.
                    bool matches = Regex.IsMatch(rowGuid, @"^version-[0-9a-f]+$")
                        && (String.Equals(rowGuid, versionGuid, StringComparison.Ordinal)
                            || (rowGuid.Length >= 22 && versionGuid.StartsWith(rowGuid, StringComparison.Ordinal)));

                    if (!matches)
                        continue;

                    // the whole link must be a Drive file link, not
                    // merely contain one as a substring; the download
                    // URL is then rebuilt from the extracted id only
                    var driveMatch = Regex.Match(link, @"^https://drive\.google\.com/file/d/([A-Za-z0-9_-]{10,})(?:[/?#].*)?$");

                    if (!driveMatch.Success)
                        continue;

                    string fileId = driveMatch.Groups[1].Value;
                    string url = $"https://drive.usercontent.google.com/download?id={fileId}&export=download&confirm=t";

                    return new ArchiveCandidate
                    {
                        SourceName = Name,
                        Size = 0,
                        IsLowestTrustSource = true,
                        // no published hashes for this source: size
                        // cap, ZipSafety, completeness and the
                        // staged-build integrity gate verify it
                        Deploy = (guid, progress, token) =>
                            DeploySingleZipAsync(guid, url, DriveHosts, 0, String.Empty, String.Empty, progress, token)
                    };
                }

                return null;
            }
        }
    }
}
