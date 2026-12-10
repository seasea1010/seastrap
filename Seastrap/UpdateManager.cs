using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;

using Seastrap.UI.Elements.Dialogs;

namespace Seastrap
{
    /// <summary>
    /// Password-gated self-update client.
    ///
    /// Design summary:
    /// - The update feed is only ever contacted when automatic updates are
    ///   enabled and a stored password exists (see <see cref="IsActive"/>).
    /// - The password is sent only in a request header, only over HTTPS, to
    ///   the update server. It is never logged, never put in a URL, and at
    ///   rest it only exists as a CookieVault-protected blob in settings.
    /// - A downloaded update must pass two gates before it is applied:
    ///   its SHA-256 must match the digest published in the feed, and its
    ///   Authenticode signature must be from the same signer as the
    ///   currently running executable (self-pinning). The signature check
    ///   is the final gate; the upgrade swap re-verifies it as well.
    /// </summary>
    public static class UpdateManager
    {
        private const string LOG_IDENT = "UpdateManager";

        // PLACEHOLDER: this must be replaced with the deployed Cloudflare
        // Worker URL (e.g. https://tide-update.<account>.workers.dev) before
        // release builds. Until then every request fails closed, because this
        // host does not serve the Tide update feed.
        private const string FeedBaseUrl = "https://tide-update.l-quiet-relay3813.workers.dev";

        private const string PasswordHeaderName = "X-Tide-Update-Password";

        // Absolute ceiling on an update download, independent of whatever
        // size the feed advertises: a compromised or buggy feed must not
        // be able to make the client fetch an arbitrarily large file.
        // Tide.exe is roughly 11 MB, so 64 MiB leaves ample headroom.
        private const long MaxUpdateSizeBytes = 64L * 1024 * 1024;

        // Release notes are feed-controlled text shown in a dialog; cap
        // them so a hostile feed cannot flood the UI.
        private const int MaxNotesLength = 2000;

        // the feed document itself is tiny; cap it so a hostile or
        // broken feed cannot stream an unbounded body into memory
        private const int MaxFeedBytes = 64 * 1024;

        // a version string is a few dotted numbers; anything longer
        // is not a version and must not reach dialogs or logs raw
        private const int MaxVersionLength = 32;

        // dedicated client with a long timeout: the shared App.HttpClient has
        // a 30 second total timeout, which is far too short for exe downloads
        // AllowAutoRedirect stays off: the password header must only ever
        // go to the update server itself, and a redirect target is never
        // re-validated, so redirects are treated as failures instead
        private static readonly HttpClient _http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(15) };

        private static Timer? _timer;
        private static bool _initialized = false;
        private static int _checkInProgress = 0;
        private static int _consecutiveFailures = 0;
        private static string? _declinedVersion;

        private class UpdateFeedInfo
        {
            [JsonPropertyName("version")]
            public string? Version { get; set; }

            [JsonPropertyName("url")]
            public string? Url { get; set; }

            [JsonPropertyName("sha256")]
            public string? Sha256 { get; set; }

            [JsonPropertyName("size")]
            public long Size { get; set; }

            [JsonPropertyName("notes")]
            public string? Notes { get; set; }

            // optional delta patch (item 92): when present and the
            // running exe matches deltaBaseSha256, only the patch is
            // downloaded and the full exe is reconstructed locally.
            // The reconstructed file passes the exact same size /
            // SHA-256 / version / signature gates as a full download,
            // and any delta failure falls back to the full download.
            [JsonPropertyName("deltaUrl")]
            public string? DeltaUrl { get; set; }

            [JsonPropertyName("deltaSha256")]
            public string? DeltaSha256 { get; set; }

            [JsonPropertyName("deltaSize")]
            public long DeltaSize { get; set; }

            [JsonPropertyName("deltaBaseVersion")]
            public string? DeltaBaseVersion { get; set; }

            [JsonPropertyName("deltaBaseSha256")]
            public string? DeltaBaseSha256 { get; set; }
        }

        public enum PasswordVerificationResult { Verified, WrongPassword, Unreachable }

        public static bool HasStoredPassword => !String.IsNullOrEmpty(App.Settings.Prop.AutoUpdatePassword);

        public static bool IsActive => App.Settings.Prop.AutoUpdateEnabled && HasStoredPassword;

        public static void StorePassword(string password)
        {
            App.Settings.Prop.AutoUpdatePassword = CookieVault.Protect(password);
            App.Settings.Save();
        }

        public static void ClearStoredPassword()
        {
            App.Settings.Prop.AutoUpdatePassword = "";
            App.Settings.Save();
        }

        private static bool TryGetStoredPassword(out string password)
        {
            password = "";

            try
            {
                password = CookieVault.Unprotect(App.Settings.Prop.AutoUpdatePassword);
                return !String.IsNullOrEmpty(password);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to unprotect the stored update password");
                App.Logger.WriteException(LOG_IDENT, ex);
                password = "";
                return false;
            }
        }

        public static async Task<PasswordVerificationResult> VerifyPasswordAsync(string password)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

                using var request = new HttpRequestMessage(HttpMethod.Get, $"{FeedBaseUrl}/latest.json");
                request.Headers.Add(PasswordHeaderName, password);

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    return PasswordVerificationResult.WrongPassword;

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Password verification failed with status {(int)response.StatusCode}");
                    return PasswordVerificationResult.Unreachable;
                }

                string? json = await ReadFeedJsonAsync(response, cts.Token);
                var feed = json is null ? null : JsonSerializer.Deserialize<UpdateFeedInfo>(json);

                if (feed is null || !IsPlausibleVersion(feed.Version))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Password verification got an invalid feed response");
                    return PasswordVerificationResult.Unreachable;
                }

                return PasswordVerificationResult.Verified;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Password verification failed with an exception");
                App.Logger.WriteException(LOG_IDENT, ex);
                return PasswordVerificationResult.Unreachable;
            }
        }

        private static readonly object _initializeLock = new();

        public static void Initialize()
        {
            lock (_initializeLock)
            {
                if (App.LaunchSettings.BypassUpdateCheck || App.LaunchSettings.UpgradeFlag.Active)
                    return;

                if (!IsActive)
                {
                    // Also stop a timer started earlier in this
                    // process: disabling automatic updates (or
                    // clearing the password) and re-initialising
                    // must not leave a 6-hourly wake-up behind.
                    _timer?.Dispose();
                    _timer = null;
                    _initialized = false;
                    App.Logger.WriteLine(LOG_IDENT, "Automatic updates are not active, skipping update checks");
                    return;
                }

                if (_initialized)
                    return;

                _initialized = true;

                _timer = new Timer(async _ =>
                {
                    try
                    {
                        await CheckForUpdatesAsync();
                    }
                    catch (Exception ex)
                    {
                        // CheckForUpdatesAsync handles its own
                        // failures; this guards the async-void timer
                        // callback itself (e.g. a failure while
                        // reporting a failure during shutdown).
                        App.Logger.WriteLine(LOG_IDENT, "Periodic update check failed unexpectedly");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }, null, TimeSpan.FromSeconds(20), TimeSpan.FromHours(6));
            }
        }

        public static async Task CheckForUpdatesAsync()
        {
            string? downloadLocation = null;
            ManualUpdateProgressDialog? progress = null;

            // checklist indices, in CreateAutomatic's order: downloading,
            // SHA-256, signature, replacing, restarting (the last two are
            // reported by the downloaded process after the hand-off)
            int currentPhase = 0;

            // Take the single-check guard before anything that can
            // prompt or count a failure: the timer and a manual
            // -check-update racing used to both register failures
            // (and could both reach the prompt path's bookkeeping).
            if (Interlocked.CompareExchange(ref _checkInProgress, 1, 0) != 0)
                return;

            try
            {
                if (!IsActive)
                    return;

                if (!TryGetStoredPassword(out string password))
                {
                    App.Logger.WriteLine(LOG_IDENT, "No usable stored update password, skipping update check");
                    RegisterFailure();
                    return;
                }

                    using var ipl = new InterProcessLock("TideUpdateCheck", TimeSpan.Zero);

                    if (!ipl.IsAcquired)
                        return;

                    UpdateFeedInfo? feed;

                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

                        using var request = new HttpRequestMessage(HttpMethod.Get, $"{FeedBaseUrl}/latest.json");
                        request.Headers.Add(PasswordHeaderName, password);

                        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                        if (response.StatusCode != HttpStatusCode.OK)
                        {
                            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                                App.Logger.WriteLine(LOG_IDENT, "The stored update password was rejected by the update server");
                            else
                                App.Logger.WriteLine(LOG_IDENT, $"Update check failed with status {(int)response.StatusCode}");

                            RegisterFailure();
                            return;
                        }

                        string? json = await ReadFeedJsonAsync(response, cts.Token);
                        feed = json is null ? null : JsonSerializer.Deserialize<UpdateFeedInfo>(json);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Update check failed with an exception");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        RegisterFailure();
                        return;
                    }

                    if (feed is null || !IsPlausibleVersion(feed.Version))
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Update check got an invalid feed response");
                        RegisterFailure();
                        return;
                    }

                    Interlocked.Exchange(ref _consecutiveFailures, 0);

                    // a version the user already installed by hand must
                    // not be offered again as an automatic update
                    if (!String.IsNullOrEmpty(App.State.Prop.LastManualUpdateVersion) && String.Equals(feed.Version, App.State.Prop.LastManualUpdateVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Version {feed.Version} was installed manually, skipping");
                        return;
                    }

                    if (!Utilities.TryCompareVersions(App.Version, feed.Version, out var versionComparison))
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Could not parse version information from the feed, skipping update check");
                        return;
                    }

                    if (versionComparison != VersionComparison.LessThan)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Tide is up to date");
                        return;
                    }

                    bool digestUsable = false;

                    try
                    {
                        digestUsable = Convert.FromHexString(feed.Sha256 ?? "").Length == 32;
                    }
                    catch (Exception)
                    {
                        digestUsable = false;
                    }

                    if (feed.Size <= 0 || feed.Size > MaxUpdateSizeBytes || !digestUsable)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Update feed contained an unusable size or SHA-256 digest, aborting update");
                        RegisterFailure();
                        return;
                    }

                    if (!IsFeedDownloadUrl(feed.Url))
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Update feed contained an invalid download URL, aborting update");
                        RegisterFailure();
                        return;
                    }

                    string? notes = feed.Notes is { Length: > MaxNotesLength }
                        ? feed.Notes[..MaxNotesLength] + "…"
                        : feed.Notes;

                    // feed text is shown in a Markdown-rendering
                    // dialog and recorded in the notification
                    // center: strip control/bidi characters and
                    // escape Markdown so release notes cannot smuggle
                    // a clickable link (or credential-shaped text)
                    // past the update prompt
                    notes = notes is null ? null : NotificationCenter.Sanitize(notes);

                    string plainMessage = String.IsNullOrEmpty(notes)
                        ? String.Format(Strings.Dialog_UpdateAvailable_MessageNoNotes, feed.Version)
                        : String.Format(Strings.Dialog_UpdateAvailable_Message, feed.Version, notes);

                    string message = String.IsNullOrEmpty(notes)
                        ? String.Format(Strings.Dialog_UpdateAvailable_MessageNoNotes, PluginApi.EscapeMarkdown(feed.Version!))
                        : String.Format(Strings.Dialog_UpdateAvailable_Message, PluginApi.EscapeMarkdown(feed.Version!), PluginApi.EscapeMarkdown(notes));

                    // do not re-prompt for the same version on every
                    // periodic check after the user already declined it
                    if (String.Equals(feed.Version, _declinedVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Version {feed.Version} was already declined in this session, skipping");
                        return;
                    }

                    NotificationCenter.Add("update", Strings.Platform_Notifications_Title, plainMessage);

                    var result = Frontend.ShowMessageBox(message, MessageBoxImage.Question, MessageBoxButton.YesNo);

                    if (result != MessageBoxResult.Yes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "User declined the available update");
                        _declinedVersion = feed.Version;
                        return;
                    }

                    // the phase checklist shared with the downloaded
                    // process, which continues it from the signature
                    // phase after the hand-off
                    progress = Application.Current.Dispatcher.Invoke(() =>
                    {
                        var dialog = ManualUpdateProgressDialog.CreateAutomatic(App.Version, feed.Version!);
                        dialog.SetPhase(0);
                        dialog.Show();
                        return dialog;
                    });

                    // download the update, verifying its size and SHA-256
                    try
                    {
                        Directory.CreateDirectory(Paths.TempUpdates);

                        downloadLocation = Path.Combine(Paths.TempUpdates, $"{Guid.NewGuid():N}.exe");

                        // delta first (item 92): on success the file at
                        // downloadLocation is the reconstructed update
                        // and the full download below is skipped; on any
                        // failure it is deleted and the full download
                        // runs exactly as before
                        bool deltaApplied = await TryDownloadDeltaAsync(feed, password, downloadLocation);

                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                        if (!deltaApplied)
                        {
                        using var downloadCts = new CancellationTokenSource(TimeSpan.FromMinutes(15));

                        using var downloadRequest = new HttpRequestMessage(HttpMethod.Get, feed.Url);
                        downloadRequest.Headers.Add(PasswordHeaderName, password);

                        using var downloadResponse = await _http.SendAsync(downloadRequest, HttpCompletionOption.ResponseHeadersRead, downloadCts.Token);

                        downloadResponse.EnsureSuccessStatusCode();

                        await using (var fileStream = new FileStream(downloadLocation, FileMode.CreateNew, FileAccess.Write))
                        {
                            await using var contentStream = await downloadResponse.Content.ReadAsStreamAsync(downloadCts.Token);

                            byte[] buffer = new byte[81920];
                            int read;
                            long totalRead = 0;

                            long downloadTotal = feed.Size > 0
                                ? feed.Size
                                : downloadResponse.Content.Headers.ContentLength ?? 0;

                            var downloadStarted = Stopwatch.StartNew();
                            var lastReport = Stopwatch.StartNew();
                            long lastReportedBytes = 0;
                            double speedBytesPerSecond = 0;

                            void ReportDownloadProgress(bool force)
                            {
                                if (!force && lastReport.ElapsedMilliseconds < 100)
                                    return;

                                double elapsedSeconds = lastReport.Elapsed.TotalSeconds;

                                if (elapsedSeconds > 0 && totalRead > lastReportedBytes)
                                {
                                    double instantSpeed = (totalRead - lastReportedBytes) / elapsedSeconds;
                                    speedBytesPerSecond = speedBytesPerSecond <= 0
                                        ? instantSpeed
                                        : speedBytesPerSecond * 0.7 + instantSpeed * 0.3;
                                }
                                else if (speedBytesPerSecond <= 0 && downloadStarted.Elapsed.TotalSeconds > 0)
                                {
                                    speedBytesPerSecond = totalRead / downloadStarted.Elapsed.TotalSeconds;
                                }

                                lastReportedBytes = totalRead;
                                lastReport.Restart();

                                const double megabyte = 1024 * 1024;

                                string detail = downloadTotal > 0
                                    ? String.Format(
                                        CultureInfo.CurrentCulture,
                                        Strings.UpdateProgress_DownloadDetail,
                                        totalRead / megabyte,
                                        downloadTotal / megabyte,
                                        speedBytesPerSecond / megabyte)
                                    : String.Format(
                                        CultureInfo.CurrentCulture,
                                        Strings.UpdateProgress_DownloadDetailUnknownTotal,
                                        totalRead / megabyte,
                                        speedBytesPerSecond / megabyte);

                                progress?.SetPhaseProgress(
                                    0,
                                    downloadTotal > 0 ? (double)totalRead / downloadTotal : 0,
                                    detail);
                            }

                            ReportDownloadProgress(force: true);

                            while ((read = await contentStream.ReadAsync(buffer, downloadCts.Token)) > 0)
                            {
                                totalRead += read;

                                // enforce the advertised size while streaming,
                                // not just after the fact, so a buggy or hostile
                                // feed cannot fill the disk with an endless body
                                if (totalRead > MaxUpdateSizeBytes || (feed.Size > 0 && totalRead > feed.Size))
                                    throw new InvalidDataException("Downloaded update is larger than the size advertised by the feed");

                                hash.AppendData(buffer, 0, read);
                                await fileStream.WriteAsync(buffer.AsMemory(0, read), downloadCts.Token);

                                ReportDownloadProgress(force: false);
                            }

                            ReportDownloadProgress(force: true);
                        }

                        } // end full download (skipped when a delta applied)

                        // the digest was accumulated while downloading
                        // (or is taken from the reconstructed delta
                        // result); this phase is the comparison
                        // against the feed
                        currentPhase = 1;
                        progress?.CompletePhase(0);
                        progress?.SetPhase(1);

                        if (feed.Size > 0 && new FileInfo(downloadLocation).Length != feed.Size)
                            throw new InvalidDataException("Downloaded update size does not match the feed");

                        byte[] expectedHash;

                        try
                        {
                            expectedHash = Convert.FromHexString(feed.Sha256 ?? "");
                        }
                        catch (Exception)
                        {
                            throw new InvalidDataException("Update feed contained an invalid SHA-256 digest");
                        }

                        if (!CryptographicOperations.FixedTimeEquals(deltaApplied ? DeltaPatch.Sha256OfFile(downloadLocation) : hash.GetHashAndReset(), expectedHash))
                            throw new InvalidDataException("Downloaded update hash does not match the feed");

                        // The downloaded executable must actually be the
                        // version the feed advertised, and newer than the
                        // running build. Without this, a feed (or a
                        // swapped artifact behind it) could hand back an
                        // older, known-vulnerable signed build and the
                        // hash/signature gates would still pass, because
                        // both only prove the file is the one the feed
                        // pointed at. Fail closed on unparseable versions.
                        string? productVersion = FileVersionInfo.GetVersionInfo(downloadLocation).ProductVersion;

                        if (!TryNormalizeVersion(productVersion, out var downloadedVersion)
                            || !TryNormalizeVersion(feed.Version, out var feedVersion)
                            || !TryNormalizeVersion(App.Version, out var currentVersion)
                            || downloadedVersion != feedVersion
                            || downloadedVersion <= currentVersion)
                        {
                            throw new InvalidDataException(
                                $"Downloaded update version mismatch (product={productVersion ?? "<none>"}, feed={feed.Version}, current={App.Version})");
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Failed to download the update");
                        App.Logger.WriteException(LOG_IDENT, ex);

                        if (downloadLocation is not null)
                        {
                            try { File.Delete(downloadLocation); }
                            catch (Exception deleteEx) { App.Logger.WriteLine(LOG_IDENT, $"Could not delete the failed update download {downloadLocation}: {deleteEx.Message}"); }
                            downloadLocation = null;
                        }

                        progress?.FailPhase(currentPhase);

                        Frontend.ShowMessageBox(String.Format(Strings.Bootstrapper_AutoUpdateFailed, feed.Version), MessageBoxImage.Error);

                        progress?.CloseFromAnyThread();
                        progress = null;

                        RegisterFailure();
                        return;
                    }

                    progress?.CompletePhase(1);

                    // the signature is the final gate: the downloaded executable
                    // must be signed by the same signer as the running one
                    currentPhase = 2;
                    progress?.SetPhase(2);

                    if (!SignatureVerifier.IsSignedBySameSignerAs(downloadLocation, Paths.DistributablePath))
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Downloaded update failed signature verification, deleting it and aborting the update");

                        try { File.Delete(downloadLocation); }
                        catch (Exception deleteEx) { App.Logger.WriteLine(LOG_IDENT, $"Could not delete the rejected update download {downloadLocation}: {deleteEx.Message}"); }
                        downloadLocation = null;

                        progress?.FailPhase(currentPhase);

                        Frontend.ShowMessageBox(String.Format(Strings.Bootstrapper_AutoUpdateFailed, feed.Version), MessageBoxImage.Error);

                        progress?.CloseFromAnyThread();
                        progress = null;

                        RegisterFailure();
                        return;
                    }

                    // security check on top of the signature gate:
                    // signature integrity, revocation, PE sanity,
                    // version identity, Defender/ClamAV scans
                    var securityCheck = await Seastrap.Utility.UpdateSecurityChecker.CheckAsync(
                        downloadLocation, feed.Version);
                    if (!securityCheck.Passed)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Downloaded update failed the security check ({securityCheck.Detail}), deleting it and aborting the update");

                        try { File.Delete(downloadLocation); }
                        catch (Exception deleteEx) { App.Logger.WriteLine(LOG_IDENT, $"Could not delete the rejected update download {downloadLocation}: {deleteEx.Message}"); }
                        downloadLocation = null;

                        progress?.FailPhase(currentPhase);

                        Frontend.ShowMessageBox(String.Format(Strings.Bootstrapper_AutoUpdateFailed, feed.Version), MessageBoxImage.Error);

                        progress?.CloseFromAnyThread();
                        progress = null;

                        RegisterFailure();
                        return;
                    }

                    progress?.CompletePhase(2);

                    App.Logger.WriteLine(LOG_IDENT, $"Starting update to {feed.Version}...");

                    // the replacement itself happens in the downloaded
                    // process, which reopens this same checklist on the
                    // signature phase; this window closes at the hand-off
                    currentPhase = 3;
                    progress?.SetPhase(3, detail: Strings.UpdateProgress_HandoffDetail);

                    App.Settings.Save();

                    ProcessStartInfo startInfo = new() { FileName = downloadLocation };
                    startInfo.ArgumentList.Add("-upgrade");

                    foreach (string arg in App.LaunchSettings.Args)
                    {
                        // Never forward destructive or privileged flags,
                        // or a Roblox launch URI (which carries an auth
                        // ticket), to the downloaded executable: the
                        // arguments that happened to start this process
                        // must not be replayed into the replacement.
                        if (!IsDangerousForwardedArg(arg))
                            startInfo.ArgumentList.Add(arg);
                    }

                    // start the replacement first: closing every window
                    // before this point would leave the user with no UI
                    // at all if the start then failed
                    using (Process.Start(startInfo)) { }

                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        foreach (var window in Application.Current.Windows.Cast<Window>().ToList())
                            window.Close();
                    });

                    progress?.CloseFromAnyThread();
                    progress = null;

                    App.Terminate();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "An unexpected exception occurred during the update check");
                App.Logger.WriteException(LOG_IDENT, ex);

                if (downloadLocation is not null)
                {
                    try { File.Delete(downloadLocation); }
                    catch (Exception deleteEx) { App.Logger.WriteLine(LOG_IDENT, $"Could not delete the update download {downloadLocation}: {deleteEx.Message}"); }
                }

                if (progress is not null)
                {
                    progress.FailPhase(currentPhase);
                    progress.CloseFromAnyThread();
                    progress = null;
                }

                RegisterFailure();
            }
            finally
            {
                // Single release point for the guard taken above:
                // every return/exception path passes through here,
                // and it cannot release a later check's guard.
                Interlocked.Exchange(ref _checkInProgress, 0);
            }
        }

        /// <summary>
        /// Try to fetch and apply the feed's delta patch (item 92).
        /// Returns true only when downloadLocation now holds a file
        /// whose size and SHA-256 already match the feed; the caller
        /// still runs the version and signature gates on it. Every
        /// failure path returns false so the caller falls back to the
        /// full download — a bad delta can waste a little bandwidth,
        /// never install anything.
        /// </summary>
        private static async Task<bool> TryDownloadDeltaAsync(UpdateFeedInfo feed, string password, string downloadLocation)
        {
            try
            {
                if (String.IsNullOrEmpty(feed.DeltaUrl)
                    || String.IsNullOrEmpty(feed.DeltaSha256)
                    || String.IsNullOrEmpty(feed.DeltaBaseSha256)
                    || feed.DeltaSize <= 0
                    || feed.DeltaSize >= feed.Size
                    || feed.DeltaSize > MaxUpdateSizeBytes)
                    return false;

                if (!TryNormalizeVersion(feed.DeltaBaseVersion, out var baseVersion)
                    || !TryNormalizeVersion(App.Version, out var currentVersion)
                    || baseVersion != currentVersion)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Delta patch is for a different base version, using full download");
                    return false;
                }

                if (!IsFeedDownloadUrl(feed.DeltaUrl))
                    return false;

                byte[] expectedDeltaHash = Convert.FromHexString(feed.DeltaSha256);
                byte[] expectedBaseHash = Convert.FromHexString(feed.DeltaBaseSha256);
                byte[] expectedTargetHash = Convert.FromHexString(feed.Sha256 ?? "");

                if (expectedDeltaHash.Length != 32 || expectedBaseHash.Length != 32 || expectedTargetHash.Length != 32)
                    return false;

                byte[] baseBytes = await File.ReadAllBytesAsync(Paths.DistributablePath);

                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(baseBytes), expectedBaseHash))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Running exe does not match the delta base hash, using full download");
                    return false;
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                using var request = new HttpRequestMessage(HttpMethod.Get, feed.DeltaUrl);
                request.Headers.Add(PasswordHeaderName, password);

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                response.EnsureSuccessStatusCode();

                using var patchStream = new MemoryStream();
                await using (var contentStream = await response.Content.ReadAsStreamAsync(cts.Token))
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = await contentStream.ReadAsync(buffer, cts.Token)) > 0)
                    {
                        if (patchStream.Length + read > feed.DeltaSize)
                            throw new InvalidDataException("Delta patch is larger than advertised");
                        patchStream.Write(buffer, 0, read);
                    }
                }

                byte[] patchBytes = patchStream.ToArray();

                if (patchBytes.LongLength != feed.DeltaSize
                    || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(patchBytes), expectedDeltaHash))
                    throw new InvalidDataException("Delta patch size/hash mismatch");

                byte[]? reconstructed = DeltaPatch.TryApply(baseBytes, patchBytes);

                if (reconstructed is null
                    || reconstructed.LongLength != feed.Size
                    || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(reconstructed), expectedTargetHash))
                    throw new InvalidDataException("Delta reconstruction does not match the feed");

                // CreateNew, like the full download: never truncate
                // through a pre-existing file/link at this path
                await using (var fileStream = new FileStream(downloadLocation, FileMode.CreateNew, FileAccess.Write))
                    await fileStream.WriteAsync(reconstructed, cts.Token);
                App.Logger.WriteLine(LOG_IDENT, $"Delta update applied ({feed.DeltaSize} bytes instead of {feed.Size})");
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Delta update failed, falling back to full download");
                App.Logger.WriteException(LOG_IDENT, ex);

                try { if (File.Exists(downloadLocation)) File.Delete(downloadLocation); }
                catch { /* full download uses CreateNew; a leftover file would fail it, so log */ App.Logger.WriteLine(LOG_IDENT, "Could not delete partial delta result"); }

                return false;
            }
        }

        /// <summary>
        /// Parses a version string into a comparable form, tolerating a
        /// leading "v", build/prerelease suffixes, and a trailing ".0"
        /// revision (ProductVersion may be four-part while the feed and
        /// App.Version are three-part). Returns false on anything else.
        /// </summary>
        private static bool TryNormalizeVersion(string? value, out Version version)
        {
            version = new Version(0, 0);

            if (String.IsNullOrWhiteSpace(value))
                return false;

            string text = value.Trim();

            if (text.StartsWith('v') || text.StartsWith('V'))
                text = text[1..];

            int suffixIdx = text.IndexOfAny(new[] { '-', '+' });
            if (suffixIdx != -1)
                text = text[..suffixIdx];

            string[] parts = text.Split('.');

            if (parts.Length is < 2 or > 4)
                return false;

            int[] numbers = new int[parts.Length];

            for (int i = 0; i < parts.Length; i++)
            {
                if (!Int32.TryParse(parts[i], out numbers[i]) || numbers[i] < 0)
                    return false;
            }

            // a zero revision carries no information beyond the
            // three-part form; a non-zero one must still distinguish
            version = numbers.Length == 4 && numbers[3] != 0
                ? new Version(numbers[0], numbers[1], numbers[2], numbers[3])
                : new Version(numbers[0], numbers[1], numbers.Length >= 3 ? numbers[2] : 0);

            return true;
        }

        private static bool IsDangerousForwardedArg(string arg)
        {
            if (String.IsNullOrWhiteSpace(arg))
                return true;

            string trimmed = arg.Trim();

            // roblox:, roblox-player:, roblox-studio:, roblox-studio-auth:
            // launch URIs embed an authentication ticket
            if (trimmed.StartsWith("roblox", StringComparison.OrdinalIgnoreCase)
                && trimmed.Contains(':'))
                return true;

            if (trimmed.Contains("authTicket", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("ticket=", StringComparison.OrdinalIgnoreCase))
                return true;

            // flag name up to any "=value" / ":value" suffix
            string flag = trimmed.TrimStart('-');
            int sepIdx = flag.IndexOfAny(new[] { '=', ':' });
            if (sepIdx != -1)
                flag = flag[..sepIdx];

            return flag.Equals("player", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("studio", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("menu", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("settings", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("preferences", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("pergamefastflagwatcher", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("launchmonitor", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("tray", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("help", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("help-page", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("notifications", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("diagnostics", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("check-update", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("make-delta", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("upgrade", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("uninstall", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("quiet", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("classic-setup", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("classic-clear", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("watcher", StringComparison.OrdinalIgnoreCase)
                || flag.Equals("backgroundupdater", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Read the feed body with a hard size cap.</summary>
        private static async Task<string?> ReadFeedJsonAsync(HttpResponseMessage response, CancellationToken token)
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int read;

            while ((read = await stream.ReadAsync(chunk, token)) > 0)
            {
                if (buffer.Length + read > MaxFeedBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Update feed response is oversized, ignoring it");
                    return null;
                }
                buffer.Write(chunk, 0, read);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        /// <summary>
        /// A feed version must look like a version before it is
        /// logged, shown, or compared: bounded length, digits and
        /// dots with an optional leading v / suffix. Anything else
        /// (newlines for log forging, Markdown, dialog-flooding
        /// length) is rejected as an invalid feed.
        /// </summary>
        private static bool IsPlausibleVersion(string? version)
            => !String.IsNullOrEmpty(version)
                && version.Length <= MaxVersionLength
                && Regex.IsMatch(version, "^v?[0-9]+(\\.[0-9]+){1,3}([\\-+][A-Za-z0-9.]+)?$");

        /// <summary>
        /// Download URLs from the feed must stay on the update
        /// server itself: https, same host, default port, no
        /// userinfo. The password header rides on these requests,
        /// so a feed pointing elsewhere (or at another port/service
        /// on the same host) must never receive it.
        /// </summary>
        private static bool IsFeedDownloadUrl(string? url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && uri.IsDefaultPort
                && String.IsNullOrEmpty(uri.UserInfo)
                && String.Equals(uri.Host, new Uri(FeedBaseUrl).Host, StringComparison.OrdinalIgnoreCase);

        private static void RegisterFailure()
        {
            int failures = Interlocked.Increment(ref _consecutiveFailures);

            if (failures >= 3)
            {
                Interlocked.Exchange(ref _consecutiveFailures, 0);
                Frontend.ShowMessageBox(Strings.Dialog_UpdateCheck_FailedNotice, MessageBoxImage.Warning);
            }
        }
    }
}
