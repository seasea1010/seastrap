using System.Text.Json.Nodes;

namespace Seastrap.Utility
{
    /// <summary>Why a Gist backup/restore/diagnostics operation failed.</summary>
    internal enum GistSyncErrorKind
    {
        NoToken,
        InvalidInput,
        ScopeDenied,
        RateLimited,
        NotFound,
        NoSettingsFile,
        Truncated,
        NetworkError,
        Failed
    }

    /// <summary>
    /// A Gist operation failure the settings page can turn into a clear
    /// message. Carries no gist id, no gist URL and no credential: a
    /// secret gist's link is itself sensitive, so neither it nor the
    /// stored API key may ever reach a log line or a message box.
    /// </summary>
    internal sealed class GistSyncException : Exception
    {
        public GistSyncErrorKind Kind { get; }

        /// <summary>HTTP status code for API failures, when known.</summary>
        public int? StatusCode { get; }

        /// <summary>
        /// Ready-to-show detail for <see cref="GistSyncErrorKind.Failed"/>,
        /// e.g. "HTTP 500". Never contains a URL or a secret.
        /// </summary>
        public string? Detail { get; }

        public GistSyncException(GistSyncErrorKind kind, string message,
            int? statusCode = null, string? detail = null)
            : base(message)
        {
            Kind = kind;
            StatusCode = statusCode;
            Detail = detail;
        }
    }

    /// <summary>
    /// Non-secret record of the settings-backup gist, persisted to
    /// GistBackup.json next to Settings.json. It deliberately lives
    /// outside Settings: the gist id/URL must not travel inside a
    /// settings export/import (anyone holding the link can read the
    /// backup), and the diagnostics export must not collect it either.
    /// </summary>
    public sealed class GistBackupState
    {
        public string? GistId { get; set; }
        public string? GistUrl { get; set; }
        public DateTime? LastBackupUtc { get; set; }
    }

    /// <summary>The outcome of a successful settings backup.</summary>
    internal sealed class GistBackupResult
    {
        public string GistId { get; }
        public string GistUrl { get; }
        public bool CreatedNew { get; }

        public GistBackupResult(string gistId, string gistUrl, bool createdNew)
        {
            GistId = gistId;
            GistUrl = gistUrl;
            CreatedNew = createdNew;
        }
    }

    /// <summary>
    /// Settings backup/restore and diagnostic-log sharing through
    /// private (secret) GitHub Gists, using the stored GitHub API key.
    /// Every request goes through <see cref="GithubApi"/> against
    /// api.github.com, so the key is only ever sent to that host.
    ///
    /// Safety rules, enforced here so no caller can bypass them:
    /// - Uploads happen only when the caller (an explicit user action
    ///   with a confirmation dialog) asks for them; nothing here runs
    ///   on a timer or at startup.
    /// - The backup payload is the wrapper export shape
    ///   ({ "FormatVersion": 1, "Settings": { ... }, "FastFlags": { ... } })
    ///   built from <see cref="SettingsTransfer.BuildExportObject"/>, so
    ///   the auto-update password, the GitHub API key and
    ///   AutoUpdateEnabled never leave the machine. Account cookies are
    ///   not part of Settings and are never touched.
    /// - Diagnostics files are redacted with extra secret-pattern
    ///   scrubbing on top of the sanitized settings, because a gist is
    ///   viewable by anyone who knows the link.
    /// - Gist ids and URLs are never logged.
    /// </summary>
    internal static class GistSync
    {
        private const string LOG_IDENT = "GistSync";

        /// <summary>File name of the settings backup inside its gist.</summary>
        public const string BackupFileName = "tide-settings-backup.json";

        private const string GistsApiUrl = "https://api.github.com/gists";

        // same cap the settings file import enforces
        private const int MaxRestoreContentBytes = 5 * 1024 * 1024;

        // total log content in a diagnostics gist; the gists API
        // inlines at most ~1 MB per file, and support rarely needs more
        private const int MaxDiagnosticsLogBytes = 800 * 1024;
        private const int MaxPastLogFiles = 10;

        private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

        // one gist write at a time: two overlapping backups would
        // both see "no stored gist" and create one each, orphaning
        // the first (its link is never stored anywhere)
        private static readonly SemaphoreSlim WriteGate = new(1, 1);

        // gist ids are alphanumeric (hex in practice); anything else
        // is not an id and must never be interpolated into an API URL
        private static readonly Regex GistIdPattern = new("^[A-Za-z0-9]{5,64}$", RegexOptions.Compiled);

        public static bool IsValidGistId(string? id)
            => id is not null && GistIdPattern.IsMatch(id);

        #region Stored backup state

        private static readonly object StateLock = new();
        private static JsonManager<GistBackupState>? _stateManager;

        private static JsonManager<GistBackupState> StateManager
        {
            get
            {
                lock (StateLock)
                {
                    if (_stateManager is null)
                    {
                        _stateManager = new JsonManager<GistBackupState>("GistBackup")
                        {
                            // the settings page reports failures itself;
                            // a modal dialog from here would be noise
                            SuppressSaveFailureAlert = true
                        };
                        _stateManager.Load(alertFailure: false);
                    }

                    return _stateManager;
                }
            }
        }

        /// <summary>A snapshot of the stored backup record.</summary>
        public static GistBackupState GetBackupState()
        {
            GistBackupState prop = StateManager.Prop;

            // the stored URL is shown in the page and copied to the
            // clipboard on request, so only ever surface one that
            // really points at gist.github.com; anything else in the
            // state file is rebuilt from the validated id
            string? url = null;

            if (IsValidGistId(prop.GistId))
            {
                url = prop.GistUrl is not null
                    && Uri.TryCreate(prop.GistUrl, UriKind.Absolute, out Uri? uri)
                    && uri.Scheme == Uri.UriSchemeHttps
                    && String.Equals(uri.Host, "gist.github.com", StringComparison.OrdinalIgnoreCase)
                    && uri.IsDefaultPort
                    && String.IsNullOrEmpty(uri.UserInfo)
                        ? prop.GistUrl
                        : "https://gist.github.com/" + prop.GistId;
            }

            return new GistBackupState
            {
                GistId = prop.GistId,
                GistUrl = url,
                LastBackupUtc = prop.LastBackupUtc
            };
        }

        public static bool HasStoredBackup => IsValidGistId(GetBackupState().GistId);

        private static void SaveBackupState(string gistId, string gistUrl)
        {
            JsonManager<GistBackupState> manager = StateManager;
            manager.Prop.GistId = gistId;
            manager.Prop.GistUrl = gistUrl;
            manager.Prop.LastBackupUtc = DateTime.UtcNow;
            manager.Save();

            if (!manager.LastSaveSucceeded)
            {
                // the backup itself is safely on GitHub; only the local
                // pointer to it is missing, so the next backup may
                // create a second gist instead of updating this one
                App.Logger.WriteLine(LOG_IDENT, "Backup succeeded but the local backup record could not be saved");
            }
        }

        #endregion

        #region Backup

        /// <summary>
        /// Upload the current settings + FastFlags to the stored backup
        /// gist, creating it on first use. If the stored gist has been
        /// deleted (PATCH answers 404), a fresh one is created and
        /// stored instead of failing, so backups never proliferate
        /// beyond that one replacement.
        /// </summary>
        public static async Task<GistBackupResult> BackupAsync(CancellationToken ct = default)
        {
            await WriteGate.WaitAsync(ct);

            try
            {
                return await BackupCoreAsync(ct);
            }
            finally
            {
                WriteGate.Release();
            }
        }

        private static async Task<GistBackupResult> BackupCoreAsync(CancellationToken ct)
        {
            EnsureToken();

            string content = BuildBackupContent();
            string? storedId = GetBackupState().GistId;

            if (IsValidGistId(storedId))
            {
                try
                {
                    JsonObject updated = await GithubApi.SendJsonAsync<JsonObject>(
                        HttpMethod.Patch,
                        GistsApiUrl + "/" + Uri.EscapeDataString(storedId!),
                        BuildGistPayload("Tide settings backup", includePublicFlag: false,
                            new Dictionary<string, string> { [BackupFileName] = content }),
                        ct);

                    return CompleteBackup(updated, createdNew: false);
                }
                catch (GithubApiRequestException ex) when ((int?)ex.StatusCode == 404 && !ex.IsRateLimited)
                {
                    // the stored gist is gone (deleted, or the stored
                    // key now belongs to another account): fall through
                    // and create a fresh backup gist. If the real cause
                    // is a key without Gist permission, the create below
                    // fails the same way and is reported as such.
                    App.Logger.WriteLine(LOG_IDENT, "Stored backup gist was not found; creating a new one");
                }
                catch (GithubApiRequestException ex)
                {
                    throw MapGithubError(ex, scopeOnNotFound: true);
                }
                catch (Exception ex) when (IsTransportFailure(ex) && !ct.IsCancellationRequested)
                {
                    throw MapTransportError(ex);
                }
            }

            try
            {
                JsonObject created = await GithubApi.SendJsonAsync<JsonObject>(
                    HttpMethod.Post,
                    GistsApiUrl,
                    BuildGistPayload("Tide settings backup", includePublicFlag: true,
                        new Dictionary<string, string> { [BackupFileName] = content }),
                    ct);

                return CompleteBackup(created, createdNew: true);
            }
            catch (GithubApiRequestException ex)
            {
                throw MapGithubError(ex, scopeOnNotFound: true);
            }
            catch (Exception ex) when (IsTransportFailure(ex) && !ct.IsCancellationRequested)
            {
                throw MapTransportError(ex);
            }
        }

        private static GistBackupResult CompleteBackup(JsonObject response, bool createdNew)
        {
            string? id = GetString(response, "id");

            if (!IsValidGistId(id))
                throw UnexpectedResponse();

            string url = GetGistUrl(response, id!);
            SaveBackupState(id!, url);

            // never log the id or URL: the link alone grants read access
            App.Logger.WriteLine(LOG_IDENT, createdNew ? "Settings backup gist created" : "Settings backup gist updated");

            return new GistBackupResult(id!, url, createdNew);
        }

        /// <summary>
        /// The wrapper export JSON stored in the backup gist. The
        /// Settings part comes from
        /// <see cref="SettingsTransfer.BuildExportObject"/>, which
        /// strips every preserved/secret key; the whole object imports
        /// back through the normal settings-import pipeline.
        /// </summary>
        private static string BuildBackupContent()
        {
            var wrapper = new JsonObject
            {
                ["FormatVersion"] = 1,
                ["Settings"] = SettingsTransfer.BuildExportObject(App.Settings.Prop),
                ["FastFlags"] = BuildFastFlagsObject()
            };

            return wrapper.ToJsonString(IndentedJson);
        }

        private static JsonObject BuildFastFlagsObject()
        {
            // round-trip through JSON so values keep the shapes stored
            // on disk (strings normally; bool/number if hand-edited),
            // all of which the import validation accepts
            var node = JsonNode.Parse(JsonSerializer.Serialize(App.FastFlags.Prop)) as JsonObject
                ?? new JsonObject();

            foreach (string key in node.Where(x => x.Value is null).Select(x => x.Key).ToList())
                node.Remove(key);

            return node;
        }

        #endregion

        #region Restore

        /// <summary>
        /// Extract a gist id from user input: a gist.github.com page URL
        /// (with or without the user name), an api.github.com gists URL,
        /// a gist raw URL, or a bare id. Returns null when the input is
        /// none of those. The id is validated strictly alphanumeric
        /// before it is ever placed in an API URL.
        /// </summary>
        public static string? TryParseGistId(string? input)
        {
            string text = (input ?? "").Trim().Trim('<', '>').Trim();

            if (text.Length == 0 || text.Length > 2048)
                return null;

            if (IsValidGistId(text))
                return text;

            if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !uri.IsDefaultPort
                || !String.IsNullOrEmpty(uri.UserInfo))
            {
                return null;
            }

            string[] segments = uri.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.UnescapeDataString)
                .ToArray();

            string? id = uri.Host.ToLowerInvariant() switch
            {
                // /{user}/{id} or /{id}
                "gist.github.com" => segments.Length switch
                {
                    1 => segments[0],
                    2 => segments[1],
                    _ => null
                },
                // /gists/{id}[/...]
                "api.github.com" => segments.Length >= 2
                    && String.Equals(segments[0], "gists", StringComparison.OrdinalIgnoreCase)
                    ? segments[1]
                    : null,
                // /{user}/{id}/raw[/...]
                "gist.githubusercontent.com" => segments.Length >= 3 && segments[2] == "raw"
                    ? segments[1]
                    : null,
                _ => null
            };

            return IsValidGistId(id) ? id : null;
        }

        /// <summary>
        /// Fetch the settings object from a gist: the
        /// tide-settings-backup.json file when present, otherwise the
        /// first .json file. The returned object still has to go
        /// through the normal import pipeline (validation, confirmation,
        /// secret protection); nothing is applied here.
        /// </summary>
        public static async Task<JsonObject> FetchSettingsAsync(string gistId, CancellationToken ct = default)
        {
            EnsureToken();

            if (!IsValidGistId(gistId))
                throw new GistSyncException(GistSyncErrorKind.InvalidInput, "Not a valid gist id");

            JsonObject gist;

            try
            {
                gist = await GithubApi.GetJsonAsync<JsonObject>(
                    GistsApiUrl + "/" + Uri.EscapeDataString(gistId), ct);
            }
            catch (GithubApiRequestException ex)
            {
                throw MapGithubError(ex, scopeOnNotFound: false);
            }
            catch (Exception ex) when (IsTransportFailure(ex) && !ct.IsCancellationRequested)
            {
                throw MapTransportError(ex);
            }

            if (gist["files"] is not JsonObject files || files.Count == 0)
                throw NoSettingsFile();

            JsonObject? file = files[BackupFileName] as JsonObject
                ?? files.FirstOrDefault(x => x.Key.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Value as JsonObject;

            if (file is null)
                throw NoSettingsFile();

            // truncated content would need the raw URL, which is
            // outside the GithubApi path; a settings file that large
            // is over the import cap anyway
            if (file["truncated"] is JsonValue truncatedValue
                && truncatedValue.TryGetValue<bool>(out bool truncated) && truncated)
            {
                throw new GistSyncException(GistSyncErrorKind.Truncated, "Gist file is truncated by the API");
            }

            string? content = GetString(file, "content");

            if (String.IsNullOrWhiteSpace(content))
                throw NoSettingsFile();

            if (Encoding.UTF8.GetByteCount(content) > MaxRestoreContentBytes)
                throw new GistSyncException(GistSyncErrorKind.Truncated, "Gist settings file is too large");

            try
            {
                return JsonNode.Parse(content.TrimStart('\uFEFF')) as JsonObject
                    ?? throw NoSettingsFile();
            }
            catch (JsonException)
            {
                throw NoSettingsFile();
            }
        }

        private static GistSyncException NoSettingsFile()
            => new(GistSyncErrorKind.NoSettingsFile, "The gist does not contain a Tide settings file");

        #endregion

        #region Diagnostics

        /// <summary>
        /// Upload sanitized settings, FastFlags, state and logs to a
        /// new secret gist and return its URL. The URL is returned to
        /// the caller for the page textbox/clipboard only; it is never
        /// logged. Unlike the backup gist, diagnostics gists are
        /// one-off shares and their ids are not stored.
        /// </summary>
        public static async Task<string> UploadDiagnosticsAsync(CancellationToken ct = default)
        {
            await WriteGate.WaitAsync(ct);

            try
            {
                return await UploadDiagnosticsCoreAsync(ct);
            }
            finally
            {
                WriteGate.Release();
            }
        }

        private static async Task<string> UploadDiagnosticsCoreAsync(CancellationToken ct)
        {
            EnsureToken();

            Dictionary<string, string> files = BuildDiagnosticsFiles();

            JsonObject created;

            try
            {
                created = await GithubApi.SendJsonAsync<JsonObject>(
                    HttpMethod.Post,
                    GistsApiUrl,
                    BuildGistPayload("Tide diagnostic logs", includePublicFlag: true, files),
                    ct);
            }
            catch (GithubApiRequestException ex)
            {
                throw MapGithubError(ex, scopeOnNotFound: true);
            }
            catch (Exception ex) when (IsTransportFailure(ex) && !ct.IsCancellationRequested)
            {
                throw MapTransportError(ex);
            }

            string? id = GetString(created, "id");

            if (!IsValidGistId(id))
                throw UnexpectedResponse();

            App.Logger.WriteLine(LOG_IDENT, $"Diagnostics gist created with {files.Count} files");

            return GetGistUrl(created, id!);
        }

        private static Dictionary<string, string> BuildDiagnosticsFiles()
        {
            // the settings part is sanitized by construction (secrets
            // stripped by SettingsTransfer); everything still goes
            // through Redact, because paths and stray secret-shaped
            // strings can hide in any of these files and a gist link
            // is readable by whoever holds it
            var files = new Dictionary<string, string>
            {
                ["tide-settings.json"] = EnsureNonEmpty(Redact(
                    SettingsTransfer.BuildExportObject(App.Settings.Prop).ToJsonString(IndentedJson))),
                ["tide-fastflags.json"] = EnsureNonEmpty(Redact(
                    BuildFastFlagsObject().ToJsonString(IndentedJson))),
                ["tide-state.json"] = EnsureNonEmpty(Redact(
                    JsonSerializer.Serialize(App.State.Prop, IndentedJson)))
            };

            foreach (var log in CollectDiagnosticsLogs())
            {
                string name = log.Name;

                if (files.ContainsKey(name))
                    name = "log-" + name;

                files[name] = EnsureNonEmpty(log.Content);
            }

            return files;
        }

        // the gists API rejects empty file contents
        private static string EnsureNonEmpty(string content)
            => String.IsNullOrWhiteSpace(content) ? "(empty)\n" : content;

        /// <summary>
        /// Current log first, then past logs newest-first, redacted and
        /// capped at <see cref="MaxDiagnosticsLogBytes"/> in total. A
        /// log that does not fit whole is truncated to its tail (the
        /// most recent lines) and a note records the truncation and
        /// any older logs left out.
        /// </summary>
        private static List<(string Name, string Content)> CollectDiagnosticsLogs()
        {
            // cap before redacting, not after: the in-memory log can
            // be far larger than the gist budget, and running fourteen
            // regexes over all of it (on the caller's thread) froze
            // the page for content that was then thrown away.
            // TakeTailBytes drops the first partial line, so a secret
            // split by the cut cannot survive as a fragment.
            string currentLog = App.Logger.AsDocument;
            bool currentTruncated = Encoding.UTF8.GetByteCount(currentLog) > MaxDiagnosticsLogBytes;

            var candidates = new List<(string Name, string Content, bool TruncatedOnRead)>
            {
                ("tide-log-current.log",
                    Redact(currentTruncated ? TakeTailBytes(currentLog, MaxDiagnosticsLogBytes) : currentLog),
                    currentTruncated)
            };

            int omitted = 0;

            try
            {
                if (Directory.Exists(Paths.Logs))
                {
                    // only Tide's own logs, same pattern Logger cleanup
                    // uses: anything else in the Logs folder must not
                    // be uploaded just because it sits next to them
                    var pastLogs = new DirectoryInfo(Paths.Logs).GetFiles($"{App.ProjectName}_*.log")
                        .Where(x => !String.Equals(x.FullName, App.Logger.FileLocation, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(x => x.LastWriteTimeUtc)
                        .ToList();

                    foreach (FileInfo pastLog in pastLogs)
                    {
                        if (candidates.Count - 1 >= MaxPastLogFiles)
                        {
                            omitted++;
                            continue;
                        }

                        (string Text, bool Truncated)? read = TryReadLogTail(pastLog);

                        if (read is null)
                        {
                            omitted++;
                            continue;
                        }

                        candidates.Add((pastLog.Name, Redact(read.Value.Text), read.Value.Truncated));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not enumerate past log files for the diagnostics gist");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            var included = new List<(string Name, string Content)>();
            int remainingBytes = MaxDiagnosticsLogBytes;
            bool truncatedAny = false;

            foreach (var candidate in candidates)
            {
                if (remainingBytes <= 0)
                {
                    omitted++;
                    continue;
                }

                int bytes = Encoding.UTF8.GetByteCount(candidate.Content);

                if (bytes <= remainingBytes)
                {
                    included.Add((candidate.Name, candidate.Content));
                    remainingBytes -= bytes;
                    truncatedAny |= candidate.TruncatedOnRead;
                }
                else
                {
                    included.Add((candidate.Name, TakeTailBytes(candidate.Content, remainingBytes)));
                    remainingBytes = 0;
                    truncatedAny = true;
                }
            }

            if ((truncatedAny || omitted > 0) && included.Count > 0)
            {
                string note = "\n[Tide diagnostics: log output was truncated to fit the size limit"
                    + (omitted > 0 ? $"; {omitted} older log file(s) omitted" : "")
                    + "]\n";

                var last = included[^1];
                included[^1] = (last.Name, last.Content + note);
            }

            return included;
        }

        /// <summary>
        /// Read at most the last <paramref name="maxBytes"/> of a log
        /// file. When the head is cut, the first partial line is
        /// dropped so a secret split by the cut cannot survive as a
        /// fragment the redaction patterns no longer recognise.
        /// </summary>
        private static (string Text, bool Truncated)? TryReadLogTail(FileInfo file, int maxBytes = MaxDiagnosticsLogBytes)
        {
            try
            {
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                bool truncated = stream.Length > maxBytes;

                if (truncated)
                    stream.Seek(stream.Length - maxBytes, SeekOrigin.Begin);

                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                string text = reader.ReadToEnd();

                if (truncated)
                    text = DropFirstPartialLine(text);

                return (text, truncated);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not read a past log file for the diagnostics gist");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static string TakeTailBytes(string text, int maxBytes)
        {
            if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
                return text;

            // start from a char count that fits for ASCII, then trim
            // further while multibyte characters keep it over budget;
            // each step drops at least a quarter, so the repeated
            // byte counts stay linear-ish instead of quadratic
            string tail = text.Substring(Math.Max(0, text.Length - maxBytes));

            while (tail.Length > 0 && Encoding.UTF8.GetByteCount(tail) > maxBytes)
                tail = tail.Substring(Math.Max(1, tail.Length / 4));

            return DropFirstPartialLine(tail);
        }

        private static string DropFirstPartialLine(string text)
        {
            int newline = text.IndexOf('\n');

            return newline >= 0 && newline < text.Length - 1
                ? text.Substring(newline + 1)
                : text;
        }

        #endregion

        #region Redaction (diagnostics gist / exception dialog)

        private static readonly TimeSpan RedactTimeout = TimeSpan.FromSeconds(2);

        private static readonly Regex RobloxSecurityPattern = new(
            @"\.ROBLOSECURITY[""']?\s*[:=]\s*[""']?[^\s;""']+|_\|WARNING:-DO-NOT-SHARE-THIS[^\s""']*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        // webhook URLs carry their credential in the path, where no
        // assignment/query pattern can see it
        private static readonly Regex WebhookUrlPattern = new(
            @"(?<prefix>\b(?:https?://)?(?:discord(?:app)?\.com/api/webhooks/\d+/|hooks\.slack\.com/services/))[A-Za-z0-9_\-./]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        // standalone JWTs (auth tickets and session tokens in this
        // shape appear without any secret-ish key in front of them)
        private static readonly Regex JwtPattern = new(
            @"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\b",
            RegexOptions.Compiled, RedactTimeout);

        private static readonly Regex BearerPattern = new(
            @"\b(?:Bearer|Basic)\s+[A-Za-z0-9._\-+/=]{8,}",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        private static readonly Regex GithubTokenPattern = new(
            @"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b",
            RegexOptions.Compiled, RedactTimeout);

        // CookieVault blobs (Accounts.json / Settings.json values):
        // machine-bound, but still credential material that must not
        // travel in a log, gist or issue. The scheme prefix is kept
        // because which scheme was in use is useful diagnostics.
        private static readonly Regex VaultBlobPattern = new(
            @"(?<prefix>\b(?:TPM1|DPAPI1):)[A-Za-z0-9+/=_\-]{4,}",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        // a secret gist's id is the only thing protecting it, so any
        // URL carrying one (page, raw or API form, with or without
        // the user-name segment) loses the id
        private static readonly Regex GistUrlPattern = new(
            @"(?<prefix>\b(?:https?://)?(?:gist\.github\.com/(?:[A-Za-z0-9_.\-]{1,64}/)?|gist\.githubusercontent\.com/(?:[A-Za-z0-9_.\-]{1,64}/)?|api\.github\.com/gists/))[A-Za-z0-9]{5,}",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        // the roblox-player launch URI ticket form
        // (roblox-player:1+launchmode:play+gameinfo:<ticket>+...):
        // '+' separates the URI fields, so the ticket stops there
        private static readonly Regex GameInfoTicketPattern = new(
            @"(?<prefix>\bgameinfo:)[^\s+&;,""'<>\]\)}]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        // a key/name containing one of the secret-ish words; the
        // bounded runs keep matching linear on pathological input.
        // key/code/gameinfo/launchdata are deliberately broad
        // (apiKey, accessCode/linkCode/shareCode, launchData all
        // match): over-redacting an errorCode is acceptable,
        // leaking a private-server code is not
        private const string SecretKeyFragment =
            @"[A-Za-z0-9_.\-]{0,64}?(?:password|passwd|token|cookie|secret|ticket|auth|key|code|gameinfo|launchdata)[A-Za-z0-9_.\-]{0,64}";

        // URL-encoded forms: "gameinfo%3A<ticket>", "%22token%22%3A%22<value>%22",
        // "accessCode%3D<value>" -- a launch URI or JSON blob that was
        // percent-encoded as a whole hides its keys from the patterns
        // above, so the encoded separators are matched directly
        private static readonly Regex EncodedAssignmentPattern = new(
            @"(?<prefix>(?:%22|%27)?[A-Za-z0-9_.\-]{0,64}?(?:password|passwd|token|cookie|secret|ticket|auth|key|code|gameinfo|launchdata)[A-Za-z0-9_.\-]{0,64}(?:%22|%27)?(?:%3A|%3D)(?:%22|%27)?)(?<value>[^\s&;,<>\[\](){}""']+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        private static readonly Regex QueryParamPattern = new(
            @"(?<prefix>[?&][A-Za-z0-9_.\-]{0,64}?(?:password|passwd|token|cookie|secret|ticket|auth|key|sig|signature|accesscode|linkcode|sharecode|gameinfo|launchdata|code)[A-Za-z0-9_.\-]{0,64}=)(?<value>(?!\[redacted\])[^&\s""'#]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        private static readonly Regex QuotedAssignmentPattern = new(
            @"(?<prefix>[""']?" + SecretKeyFragment + @"[""']?\s*[:=]\s*"")(?<value>[^""]*)""",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        private static readonly Regex UnquotedAssignmentPattern = new(
            @"(?<prefix>[""']?" + SecretKeyFragment + @"[""']?\s*[:=]\s*[""']?)(?<value>(?!\[redacted\])[^\s""',;\]}]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        private static readonly Regex UserProfilePathPattern = new(
            @"[A-Za-z]:[\\/]+Users[\\/]+[^\\/\s""']+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, RedactTimeout);

        /// <summary>
        /// Extra secret scrubbing for content that leaves the machine:
        /// a diagnostics gist, or the log text the exception dialog
        /// puts into a GitHub issue URL / the clipboard. The zip
        /// export keeps raw logs (the user hands that file over
        /// deliberately); a gist or issue link can be forwarded by
        /// anyone, so known secret shapes are removed here even
        /// though Tide never logs credentials on purpose.
        /// Over-redaction is acceptable; under-redaction is not.
        /// Throws <see cref="GistSyncException"/> when scrubbing
        /// times out: callers must then share nothing rather than
        /// fall back to the raw text.
        /// </summary>
        internal static string Redact(string text)
        {
            if (String.IsNullOrEmpty(text))
                return text;

            try
            {
                string result = text;

                // the logger already substitutes the profile path in
                // lines it writes, but settings/state JSON and past
                // logs from other versions may still contain it
                if (!String.IsNullOrEmpty(Paths.UserProfile))
                {
                    result = Regex.Replace(result, Regex.Escape(Paths.UserProfile),
                        "%UserProfile%", RegexOptions.IgnoreCase, RedactTimeout);
                    result = Regex.Replace(result, Regex.Escape(Paths.UserProfile.Replace('\\', '/')),
                        "%UserProfile%", RegexOptions.IgnoreCase, RedactTimeout);
                }

                result = UserProfilePathPattern.Replace(result, "%UserProfile%");
                result = RobloxSecurityPattern.Replace(result, ".ROBLOSECURITY=[redacted]");
                // before the assignment patterns, so "Authorization:
                // Bearer <token>" loses the token, not just "Bearer"
                result = BearerPattern.Replace(result, "Bearer [redacted]");
                result = WebhookUrlPattern.Replace(result, "${prefix}[redacted]");
                result = JwtPattern.Replace(result, "[redacted]");
                result = GithubTokenPattern.Replace(result, "[redacted]");
                // standalone secret shapes the assignment patterns
                // cannot see (no secret-ish key in front of them);
                // gameinfo first so the launch URI keeps its other
                // fields instead of the assignment value swallowing
                // everything up to the next whitespace
                result = VaultBlobPattern.Replace(result, "${prefix}[redacted]");
                result = GistUrlPattern.Replace(result, "${prefix}[redacted]");
                result = GameInfoTicketPattern.Replace(result, "${prefix}[redacted]");
                // before the assignment patterns, so a query value
                // stops at '&' instead of swallowing the rest of the URL
                result = EncodedAssignmentPattern.Replace(result, "${prefix}[redacted]");
                result = QueryParamPattern.Replace(result, "${prefix}[redacted]");
                result = QuotedAssignmentPattern.Replace(result, "${prefix}[redacted]\"");
                result = UnquotedAssignmentPattern.Replace(result, "${prefix}[redacted]");

                return result;
            }
            catch (RegexMatchTimeoutException)
            {
                // never upload content that could not be scrubbed
                throw new GistSyncException(GistSyncErrorKind.Failed,
                    "Log redaction timed out; nothing was uploaded",
                    detail: Strings.Menu_Bloxstrap_DiagnosticsGist_RedactionFailed);
            }
        }

        #endregion

        #region Shared helpers

        private static void EnsureToken()
        {
            if (!GithubApi.HasToken)
                throw new GistSyncException(GistSyncErrorKind.NoToken, "No GitHub API key is stored");
        }

        private static JsonObject BuildGistPayload(string description, bool includePublicFlag,
            Dictionary<string, string> files)
        {
            var filesObject = new JsonObject();

            foreach (var pair in files)
                filesObject[pair.Key] = new JsonObject { ["content"] = pair.Value };

            var payload = new JsonObject
            {
                ["description"] = description,
                ["files"] = filesObject
            };

            // secret gist: only reachable through its link. The flag is
            // only meaningful on create; PATCH does not accept it.
            if (includePublicFlag)
                payload["public"] = false;

            return payload;
        }

        private static string? GetString(JsonObject obj, string key)
            => obj[key] is JsonValue value && value.TryGetValue<string>(out string text) ? text : null;

        /// <summary>
        /// The gist's page URL from the API response, accepted only
        /// when it really points at gist.github.com; anything else is
        /// rebuilt from the validated id so a hostile or broken
        /// response cannot put an arbitrary link in front of the user.
        /// </summary>
        private static string GetGistUrl(JsonObject response, string gistId)
        {
            string? htmlUrl = GetString(response, "html_url");

            if (htmlUrl is not null
                && Uri.TryCreate(htmlUrl, UriKind.Absolute, out Uri? uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && String.Equals(uri.Host, "gist.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return htmlUrl;
            }

            return "https://gist.github.com/" + gistId;
        }

        private static GistSyncException UnexpectedResponse()
            => new(GistSyncErrorKind.Failed, "GitHub returned an unexpected response",
                detail: Strings.Menu_Bloxstrap_GistBackup_UnexpectedResponse);

        private static bool IsTransportFailure(Exception ex)
            => ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException;

        private static GistSyncException MapTransportError(Exception ex)
            => ex is HttpRequestException or TaskCanceledException
                ? new GistSyncException(GistSyncErrorKind.NetworkError, "Could not reach GitHub")
                : UnexpectedResponse();

        /// <summary>
        /// Map a GitHub API failure. A bare 403 is ambiguous, so the
        /// rate-limit distinction comes from
        /// <see cref="GithubApiRequestException.IsRateLimited"/>. On
        /// create/update, 401/403 and 404 all most likely mean the
        /// stored key lacks Gist permission (GitHub hides gists the
        /// key cannot access behind 404); on restore, 404 simply
        /// means the gist is not there.
        /// </summary>
        private static GistSyncException MapGithubError(GithubApiRequestException ex, bool scopeOnNotFound)
        {
            int? status = (int?)ex.StatusCode;

            if (ex.IsRateLimited)
                return new GistSyncException(GistSyncErrorKind.RateLimited,
                    "GitHub API rate limit reached", status);

            if (status is 401 or 403 || (status == 404 && scopeOnNotFound))
                return new GistSyncException(GistSyncErrorKind.ScopeDenied,
                    "GitHub refused the request; the stored API key probably lacks Gist permission", status);

            if (status == 404)
                return new GistSyncException(GistSyncErrorKind.NotFound,
                    "The gist could not be found", status);

            return new GistSyncException(GistSyncErrorKind.Failed,
                "GitHub API request failed", status,
                detail: status is int code ? $"HTTP {code}" : "HTTP error");
        }

        #endregion
    }
}
