namespace Seastrap.Utility
{
    internal sealed class ReleaseNotesResult
    {
        public string VersionGuid { get; init; } = String.Empty;

        /// <summary>Human version ("0.750.0.7502041") when any source knows it.</summary>
        public string Version { get; init; } = String.Empty;

        /// <summary>Deploy/seen date when a source publishes one.</summary>
        public DateTime? DateUtc { get; init; }

        /// <summary>Which sources actually answered, for honest wording.</summary>
        public List<string> SourcesFound { get; init; } = new();

        /// <summary>
        /// Always false today: Roblox publishes no per-version release
        /// notes for the Windows client (no API, and DeployHistory has
        /// hidden GUIDs since March 2026). Kept as a field so the UI
        /// wording is driven by the result, not hard-coded optimism.
        /// </summary>
        public bool HasOfficialNotes { get; init; }
    }

    /// <summary>
    /// Item 12: everything obtainable about one version's release.
    /// There is no official per-version changelog to fetch, so this
    /// gathers the verifiable facts instead - human version number,
    /// deploy date, whether it is installed/current - from Tide's local
    /// history, the installed exe's file version, and DeployHistory.txt
    /// (which still lists older GUIDs). The UI states plainly that no
    /// official release notes exist rather than inventing a summary.
    /// </summary>
    internal static class VersionReleaseNotesService
    {
        private const string LOG_IDENT = "VersionReleaseNotesService";
        private const long MaxDeployHistoryBytes = 16 * 1024 * 1024;

        public static async Task<ReleaseNotesResult> GetAsync(
            string versionGuid, CancellationToken cancellationToken = default)
        {
            if (!InstanceManager.IsUsableVersionGuid(versionGuid))
                throw new ArgumentException("Not a usable version GUID", nameof(versionGuid));

            versionGuid = versionGuid.ToLowerInvariant();
            string version = String.Empty;
            DateTime? date = null;
            var sources = new List<string>();

            // Tide's own history: every GUID the client-version API or
            // a deployment showed it, with the date it was seen
            try
            {
                var local = VersionHistoryService.LoadLocal()
                    .FirstOrDefault(x => String.Equals(x.VersionGuid, versionGuid, StringComparison.OrdinalIgnoreCase));

                if (local is not null)
                {
                    version = local.Version;
                    date = local.DateUtc;
                    sources.Add("local");
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the local version history");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            // the installed exe carries its own file version
            try
            {
                foreach (string exeName in new[] { "RobloxPlayerBeta.exe", "RobloxStudioBeta.exe" })
                {
                    string exe = Path.Combine(Paths.Versions, versionGuid, exeName);

                    if (!File.Exists(exe))
                        continue;

                    var info = FileVersionInfo.GetVersionInfo(exe);
                    string fileVersion = (info.FileVersion ?? String.Empty).Trim();

                    if (String.IsNullOrEmpty(version) && fileVersion.Length > 0)
                        version = fileVersion;

                    date ??= File.GetLastWriteTimeUtc(exe);
                    sources.Add("installed");
                    break;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the installed exe version");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            // DeployHistory: real deploy dates for the GUIDs it still
            // publishes (pre-March-2026 builds)
            try
            {
                using var response = await App.HttpClient.GetAsync(
                    "https://setup.rbxcdn.com/DeployHistory.txt",
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);

                if (response.IsSuccessStatusCode)
                {
                    string text = await ReadBoundedAsync(response, cancellationToken);
                    var regex = new Regex(
                        @"^New Windows(?:Player|Studio64) " + Regex.Escape(versionGuid)
                        + @" at ([0-9/]+ [0-9:]+ [AP]M)(?:, file ver(?:s)?ion: ([0-9, ]+))?",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

                    // a GUID can be deployed more than once; the last
                    // matching line is the newest sighting
                    Match? last = null;

                    foreach (string line in text.Split('\n'))
                    {
                        var match = regex.Match(line.Trim());

                        if (match.Success)
                            last = match;
                    }

                    if (last is not null)
                    {
                        if (DateTime.TryParseExact(
                                last.Groups[1].Value,
                                "M/d/yyyy h:mm:ss tt",
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.None,
                                out DateTime parsed))
                            date = parsed;

                        if (String.IsNullOrEmpty(version) && last.Groups[2].Success)
                        {
                            version = last.Groups[2].Value
                                .Replace(" ", String.Empty)
                                .Replace(",", ".")
                                .Trim('.');
                        }

                        sources.Add("deployhistory");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to fetch DeployHistory for release info");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return new ReleaseNotesResult
            {
                VersionGuid = versionGuid,
                Version = version,
                DateUtc = date,
                SourcesFound = sources,
                HasOfficialNotes = false
            };
        }

        private static async Task<string> ReadBoundedAsync(
            HttpResponseMessage response, CancellationToken cancellationToken)
        {
            if (response.Content.Headers.ContentLength is long length && length > MaxDeployHistoryBytes)
                throw new InvalidDataException("Response is unexpectedly large");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > MaxDeployHistoryBytes)
                    throw new InvalidDataException("Response is unexpectedly large");

                buffer.Write(chunk, 0, read);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }
}
