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

        // dedicated client with a long timeout: the shared App.HttpClient has
        // a 30 second total timeout, which is far too short for exe downloads
        // AllowAutoRedirect stays off: the password header must only ever
        // go to the update server itself, and a redirect target is never
        // re-validated, so redirects are treated as failures instead
        private static readonly HttpClient _http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(15) };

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

                using var response = await _http.SendAsync(request, cts.Token);

                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    return PasswordVerificationResult.WrongPassword;

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Password verification failed with status {(int)response.StatusCode}");
                    return PasswordVerificationResult.Unreachable;
                }

                string json = await response.Content.ReadAsStringAsync(cts.Token);
                var feed = JsonSerializer.Deserialize<UpdateFeedInfo>(json);

                if (feed is null || String.IsNullOrEmpty(feed.Version))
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

        public static void Initialize()
        {
            if (App.LaunchSettings.BypassUpdateCheck || App.LaunchSettings.UpgradeFlag.Active)
                return;

            if (!IsActive)
            {
                App.Logger.WriteLine(LOG_IDENT, "Automatic updates are not active, skipping update checks");
                return;
            }

            if (_initialized)
                return;

            _initialized = true;

            _timer = new Timer(async _ => await CheckForUpdatesAsync(), null, TimeSpan.FromSeconds(20), TimeSpan.FromHours(6));
        }

        public static async Task CheckForUpdatesAsync()
        {
            string? downloadLocation = null;
            ManualUpdateProgressDialog? progress = null;

            // checklist indices, in CreateAutomatic's order: downloading,
            // SHA-256, signature, replacing, restarting (the last two are
            // reported by the downloaded process after the hand-off)
            int currentPhase = 0;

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

                if (Interlocked.CompareExchange(ref _checkInProgress, 1, 0) != 0)
                    return;

                try
                {
                    using var ipl = new InterProcessLock("TideUpdateCheck", TimeSpan.Zero);

                    if (!ipl.IsAcquired)
                        return;

                    UpdateFeedInfo? feed;

                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

                        using var request = new HttpRequestMessage(HttpMethod.Get, $"{FeedBaseUrl}/latest.json");
                        request.Headers.Add(PasswordHeaderName, password);

                        using var response = await _http.SendAsync(request, cts.Token);

                        if (response.StatusCode != HttpStatusCode.OK)
                        {
                            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                                App.Logger.WriteLine(LOG_IDENT, "The stored update password was rejected by the update server");
                            else
                                App.Logger.WriteLine(LOG_IDENT, $"Update check failed with status {(int)response.StatusCode}");

                            RegisterFailure();
                            return;
                        }

                        string json = await response.Content.ReadAsStringAsync(cts.Token);
                        feed = JsonSerializer.Deserialize<UpdateFeedInfo>(json);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Update check failed with an exception");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        RegisterFailure();
                        return;
                    }

                    if (feed is null || String.IsNullOrEmpty(feed.Version))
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
                        App.Logger.WriteLine(LOG_IDENT, $"Could not parse version information (current={App.Version}, latest={feed.Version}), skipping update check");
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

                    if (feed.Size <= 0 || !digestUsable)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Update feed contained an unusable size or SHA-256 digest, aborting update");
                        RegisterFailure();
                        return;
                    }

                    if (!Uri.TryCreate(feed.Url, UriKind.Absolute, out var downloadUri)
                        || downloadUri.Scheme != Uri.UriSchemeHttps
                        || !String.Equals(downloadUri.Host, new Uri(FeedBaseUrl).Host, StringComparison.OrdinalIgnoreCase))
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Update feed contained an invalid download URL, aborting update");
                        RegisterFailure();
                        return;
                    }

                    string message = String.IsNullOrEmpty(feed.Notes)
                        ? String.Format(Strings.Dialog_UpdateAvailable_MessageNoNotes, feed.Version)
                        : String.Format(Strings.Dialog_UpdateAvailable_Message, feed.Version, feed.Notes);

                    // do not re-prompt for the same version on every
                    // periodic check after the user already declined it
                    if (String.Equals(feed.Version, _declinedVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Version {feed.Version} was already declined in this session, skipping");
                        return;
                    }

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

                        using var downloadCts = new CancellationTokenSource(TimeSpan.FromMinutes(15));

                        using var downloadRequest = new HttpRequestMessage(HttpMethod.Get, feed.Url);
                        downloadRequest.Headers.Add(PasswordHeaderName, password);

                        using var downloadResponse = await _http.SendAsync(downloadRequest, HttpCompletionOption.ResponseHeadersRead, downloadCts.Token);

                        downloadResponse.EnsureSuccessStatusCode();

                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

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
                                if (feed.Size > 0 && totalRead > feed.Size)
                                    throw new InvalidDataException("Downloaded update is larger than the size advertised by the feed");

                                hash.AppendData(buffer, 0, read);
                                await fileStream.WriteAsync(buffer.AsMemory(0, read), downloadCts.Token);

                                ReportDownloadProgress(force: false);
                            }

                            ReportDownloadProgress(force: true);
                        }

                        // the digest was accumulated while downloading;
                        // this phase is the comparison against the feed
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

                        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedHash))
                            throw new InvalidDataException("Downloaded update hash does not match the feed");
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

                    if (!SignatureVerifier.IsSignedBySameSignerAs(downloadLocation, Paths.Process))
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
                        if (arg != "-upgrade")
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
                finally
                {
                    Interlocked.Exchange(ref _checkInProgress, 0);
                }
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
        }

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
