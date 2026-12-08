namespace Seastrap.Utility.Diagnostics
{
    public sealed class AuditLogEntry
    {
        public DateTimeOffset? TimestampUtc { get; init; }
        public string VersionGuid { get; init; } = String.Empty;
        public string Source { get; init; } = String.Empty;
        public bool Passed { get; init; }
        public int FindingsCount { get; init; }
        public string LayersSummary { get; init; } = String.Empty;
        public string ReasonCodesSummary { get; init; } = String.Empty;

        public string DisplayLine =>
            $"{(TimestampUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "—")}  " +
            $"{(Passed ? "PASS" : "FAIL")}  {VersionGuid}  ({FindingsCount})  {Source}";
    }

    /// <summary>
    /// Item 88: viewer for IntegrityAuditLog.jsonl (plus its .1
    /// rotation). Parses the JSON lines IntegrityAuditLog writes,
    /// newest first, bounded to the last
    /// <see cref="MaxEntries"/> entries. Malformed lines are
    /// skipped and counted, never fatal. Source strings are
    /// redacted on display like other log text.
    /// </summary>
    public static class AuditLogService
    {
        private const string LOG_IDENT = "AuditLogService";
        public const int MaxEntries = 500;

        public sealed class AuditLogReadResult
        {
            public IReadOnlyList<AuditLogEntry> Entries { get; init; } = Array.Empty<AuditLogEntry>();
            public int MalformedLines { get; init; }
            public bool FileExists { get; init; }
        }

        public static AuditLogReadResult Read()
        {
            var entries = new List<AuditLogEntry>();
            int malformed = 0;
            bool exists = false;

            if (!Paths.Initialized)
                return new AuditLogReadResult();

            // .1 is the older rotation, so read it first and let
            // the current file's entries end up newest.
            foreach (string path in new[] { IntegrityAuditLog.LogPath + ".1", IntegrityAuditLog.LogPath })
            {
                try
                {
                    if (!File.Exists(path))
                        continue;

                    exists = true;
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8);

                    string? line;
                    while ((line = reader.ReadLine()) is not null)
                    {
                        if (String.IsNullOrWhiteSpace(line))
                            continue;

                        AuditLogEntry? entry = ParseLine(line);
                        if (entry is null)
                            malformed++;
                        else
                            entries.Add(entry);
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not read audit log {Path.GetFileName(path)}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            entries.Reverse();
            if (entries.Count > MaxEntries)
                entries = entries.Take(MaxEntries).ToList();

            return new AuditLogReadResult
            {
                Entries = entries,
                MalformedLines = malformed,
                FileExists = exists
            };
        }

        private static AuditLogEntry? ParseLine(string line)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;

                DateTimeOffset? timestamp = null;
                if (root.TryGetProperty("timestampUtc", out JsonElement ts)
                    && ts.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
                    timestamp = parsed;

                string layers = "";
                if (root.TryGetProperty("layers", out JsonElement layersElement)
                    && layersElement.ValueKind == JsonValueKind.Array)
                {
                    layers = String.Join(", ", layersElement.EnumerateArray().Select(layer =>
                        $"{GetString(layer, "layer")}: {GetString(layer, "verdict")}"));
                }

                string reasons = "";
                if (root.TryGetProperty("reasonCodes", out JsonElement reasonsElement)
                    && reasonsElement.ValueKind == JsonValueKind.Array)
                {
                    reasons = String.Join(", ", reasonsElement.EnumerateArray().Select(reason =>
                        $"{GetString(reason, "reasonCode")} x{GetInt(reason, "count")}"));
                }

                return new AuditLogEntry
                {
                    TimestampUtc = timestamp,
                    VersionGuid = GetString(root, "versionGuid"),
                    Source = LogRedactor.Redact(GetString(root, "source")),
                    Passed = root.TryGetProperty("passed", out JsonElement passed)
                             && passed.ValueKind == JsonValueKind.True,
                    FindingsCount = GetInt(root, "findingsCount"),
                    LayersSummary = layers,
                    ReasonCodesSummary = reasons
                };
            }
            catch
            {
                return null;
            }
        }

        private static string GetString(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? String.Empty
                : String.Empty;

        private static int GetInt(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int number)
                ? number
                : 0;
    }
}
