namespace Seastrap.Utility.Diagnostics
{
    /// <summary>
    /// Persisted state for the diagnostics page (items 86/89/90),
    /// kept in its own file (Paths.Base\DiagnosticsState.json)
    /// instead of Settings.json: it is bookkeeping, not user
    /// configuration that settings export/import should carry,
    /// and a corrupt file can simply be discarded and rebuilt.
    /// Writes are atomic (temp file + replace) and never throw.
    /// </summary>
    public sealed class DiagnosticsState
    {
        private const string LOG_IDENT = "DiagnosticsState";
        private static readonly object Gate = new();

        // Item 86: periodic integrity recheck.
        public bool IntegrityScheduleEnabled { get; set; } = false;
        public int IntegrityIntervalDays { get; set; } = 7;
        public DateTimeOffset? LastIntegrityCheckUtc { get; set; }
        public bool? LastIntegrityPassed { get; set; }
        public string LastIntegrityGuid { get; set; } = String.Empty;
        public int LastIntegrityFindings { get; set; }

        // Item 89: last PC-spec snapshot (label -> value).
        public Dictionary<string, string> SpecSnapshot { get; set; } = new();
        public DateTimeOffset? SpecSnapshotUtc { get; set; }

        // Item 90: GPU driver the user was last notified about
        // ("name|version"), so the same old driver is not
        // announced on every page open.
        public string DriverNotifiedKey { get; set; } = String.Empty;

        public static string StatePath => Path.Combine(Paths.Base, "DiagnosticsState.json");

        public static DiagnosticsState Load()
        {
            lock (Gate)
            {
                try
                {
                    if (!Paths.Initialized || !File.Exists(StatePath))
                        return new DiagnosticsState();

                    var state = JsonSerializer.Deserialize<DiagnosticsState>(
                        File.ReadAllText(StatePath)) ?? new DiagnosticsState();
                    state.Normalize();
                    return state;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Diagnostics state could not be read; starting fresh");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return new DiagnosticsState();
                }
            }
        }

        public void Save()
        {
            lock (Gate)
            {
                try
                {
                    if (!Paths.Initialized)
                        return;

                    Normalize();
                    Directory.CreateDirectory(Paths.Base);
                    string tempPath = StatePath + ".tmp";
                    File.WriteAllText(tempPath,
                        JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                    File.Move(tempPath, StatePath, overwrite: true);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Diagnostics state could not be saved");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        private void Normalize()
        {
            IntegrityIntervalDays = IntegrityIntervalDays switch
            {
                1 => 1,
                30 => 30,
                _ => 7
            };
            LastIntegrityGuid ??= String.Empty;
            DriverNotifiedKey ??= String.Empty;
            SpecSnapshot ??= new Dictionary<string, string>();

            // Bound the snapshot even if the file was hand-edited.
            if (SpecSnapshot.Count > 200)
                SpecSnapshot = SpecSnapshot.Take(200).ToDictionary(p => p.Key, p => p.Value);
        }
    }
}
