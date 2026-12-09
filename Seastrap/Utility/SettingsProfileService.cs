using System.Text.Json.Nodes;

namespace Seastrap.Utility
{
    /// <summary>One named settings profile (secret-free export shape).</summary>
    public sealed class SettingsProfile
    {
        public string Name { get; set; } = "";
        public DateTime CreatedUtc { get; set; }

        /// <summary>
        /// The profile's settings as a JSON string in the
        /// SettingsTransfer export shape (allowlisted, secret-free).
        /// Stored as text so a profile written by a newer build keeps
        /// its unknown keys until it is applied, at which point the
        /// normal import validation decides what this build accepts.
        /// </summary>
        public string SettingsJson { get; set; } = "{}";
    }

    /// <summary>
    /// "From this time on these days, use this profile." Switching is
    /// evaluated when the settings window opens and once a minute
    /// while it stays open; Tide has no background service, so a
    /// schedule does not fire while Tide is closed (the next settings
    /// open catches up to the most recent scheduled start).
    /// </summary>
    public sealed class SettingsProfileSchedule
    {
        public string ProfileName { get; set; } = "";

        /// <summary>Day mask: Monday=1, Tuesday=2, ... Sunday=64.</summary>
        public int DaysMask { get; set; }

        /// <summary>Start time as minutes after local midnight.</summary>
        public int StartMinutes { get; set; }

        public bool Enabled { get; set; } = true;

        public string Display
        {
            get
            {
                var format = CultureInfo.CurrentCulture.DateTimeFormat;
                var days = new[]
                {
                    DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                    DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday,
                    DayOfWeek.Sunday
                };
                string dayText = String.Join(" ", days
                    .Where(day => (DaysMask & SettingsProfileService.DayBit(day)) != 0)
                    .Select(day => format.GetShortestDayName(day)));

                return $"{ProfileName}  {dayText}  {StartMinutes / 60:00}:{StartMinutes % 60:00}";
            }
        }
    }

    public sealed class SettingsProfileStore
    {
        public List<SettingsProfile> Profiles { get; set; } = new();
        public List<SettingsProfileSchedule> Schedules { get; set; } = new();
        public string ActiveProfileName { get; set; } = "";

        /// <summary>
        /// Key of the last schedule start that was applied
        /// ("yyyy-MM-dd|profile|startMinutes"), so a schedule applies
        /// once per start instead of re-applying every minute and
        /// stomping manual changes made afterwards.
        /// </summary>
        public string LastAppliedScheduleKey { get; set; } = "";
    }

    /// <summary>
    /// Named settings profiles and schedule-based switching
    /// (item 73). Profiles are captured and applied exclusively
    /// through SettingsTransfer's export/import path, so secrets are
    /// neither stored in a profile nor overwritten by applying one,
    /// and every switch first takes a generational backup.
    /// </summary>
    internal static class SettingsProfileService
    {
        private const string LOG_IDENT = "SettingsProfileService";

        public const int MaxProfiles = 20;
        public const int MaxSchedules = 20;
        public const int MaxNameLength = 40;

        // a profile is a settings export (a few KB); anything far
        // larger in the store is corruption or a hand-edited plant
        private const int MaxSettingsJsonLength = 1024 * 1024;

        private static readonly object IoLock = new();
        private static JsonManager<SettingsProfileStore>? _manager;

        private static JsonManager<SettingsProfileStore> Manager
        {
            get
            {
                if (_manager is null)
                {
                    _manager = new JsonManager<SettingsProfileStore>("SettingsProfiles")
                    {
                        // profiles hold no secrets, but a deleted
                        // profile must stay deleted: no .bak rotation
                        SuppressBackupRotation = true,
                        SuppressSaveFailureAlert = true
                    };
                    _manager.Load(alertFailure: false);
                    Normalize(_manager.Prop);
                }

                return _manager;
            }
        }

        private static void Normalize(SettingsProfileStore store)
        {
            store.Profiles ??= new();
            store.Schedules ??= new();
            store.ActiveProfileName ??= "";
            store.LastAppliedScheduleKey ??= "";

            store.Profiles.RemoveAll(p => p is null || !IsValidName(p.Name));
            store.Schedules.RemoveAll(s => s is null
                || !IsValidName(s.ProfileName)
                || s.DaysMask is < 1 or > 127
                || s.StartMinutes is < 0 or > 1439);

            foreach (var profile in store.Profiles)
            {
                profile.SettingsJson ??= "{}";
                // stored names are trimmed at creation; a hand-edited
                // untrimmed name would never match a lookup again
                profile.Name = profile.Name.Trim();
            }

            foreach (var schedule in store.Schedules)
                schedule.ProfileName = schedule.ProfileName.Trim();

            store.ActiveProfileName = store.ActiveProfileName.Trim();

            // caps and de-duplication on load too, not just on
            // creation: a hand-edited or synced store must not be
            // able to bloat memory or shadow a profile with a
            // second entry of the same name
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            store.Profiles = store.Profiles
                .Where(p => p.SettingsJson.Length <= MaxSettingsJsonLength
                    && seenNames.Add(p.Name.Trim()))
                .Take(MaxProfiles)
                .ToList();
            store.Schedules = store.Schedules.Take(MaxSchedules).ToList();

            if (store.ActiveProfileName.Length > MaxNameLength)
                store.ActiveProfileName = String.Empty;

            if (store.LastAppliedScheduleKey.Length > 128)
                store.LastAppliedScheduleKey = String.Empty;
        }

        public static bool IsValidName(string? name) =>
            !String.IsNullOrWhiteSpace(name)
            && name.Trim().Length <= MaxNameLength
            && !name.Any(c => Char.IsControl(c)
                || c is '\u200B' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF'
                || c is >= '\u202A' and <= '\u202E'
                || c is >= '\u2066' and <= '\u2069');

        private static bool Save()
        {
            Manager.Save();
            return Manager.LastSaveSucceeded;
        }

        public static IReadOnlyList<SettingsProfile> Profiles
        {
            get { lock (IoLock) { return Manager.Prop.Profiles.ToList(); } }
        }

        public static IReadOnlyList<SettingsProfileSchedule> Schedules
        {
            get { lock (IoLock) { return Manager.Prop.Schedules.ToList(); } }
        }

        public static string ActiveProfileName
        {
            get { lock (IoLock) { return Manager.Prop.ActiveProfileName; } }
        }

        /// <summary>
        /// Capture the current settings as a named profile. An
        /// existing profile with the same name (case-insensitive) is
        /// overwritten, which is how a profile is updated.
        /// </summary>
        public static bool CreateProfileFromCurrent(string name)
        {
            lock (IoLock)
            {
                name = (name ?? "").Trim();

                if (!IsValidName(name))
                    return false;

                var store = Manager.Prop;
                var existing = store.Profiles.FirstOrDefault(p =>
                    String.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

                if (existing is null && store.Profiles.Count >= MaxProfiles)
                    return false;

                string json = SettingsTransfer.BuildExportObject(App.Settings.Prop)
                    .ToJsonString(new JsonSerializerOptions { WriteIndented = true });

                if (existing is null)
                {
                    store.Profiles.Add(new SettingsProfile
                    {
                        Name = name,
                        CreatedUtc = DateTime.UtcNow,
                        SettingsJson = json
                    });
                }
                else
                {
                    existing.SettingsJson = json;
                    existing.CreatedUtc = DateTime.UtcNow;
                }

                store.ActiveProfileName = name;
                bool saved = Save();
                App.Logger.WriteLine(LOG_IDENT, saved
                    ? $"Saved settings profile '{name}'"
                    : $"Failed to save settings profile '{name}'");
                return saved;
            }
        }

        public static bool DeleteProfile(string name)
        {
            lock (IoLock)
            {
                var store = Manager.Prop;
                int removed = store.Profiles.RemoveAll(p =>
                    String.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

                if (removed == 0)
                    return false;

                // schedules pointing at a deleted profile can never
                // apply; drop them with it instead of failing silently
                store.Schedules.RemoveAll(s =>
                    String.Equals(s.ProfileName, name, StringComparison.OrdinalIgnoreCase));

                if (String.Equals(store.ActiveProfileName, name, StringComparison.OrdinalIgnoreCase))
                    store.ActiveProfileName = "";

                return Save();
            }
        }

        public static bool TryGetProfileObject(string name, out JsonObject? node)
        {
            node = null;

            lock (IoLock)
            {
                var profile = Manager.Prop.Profiles.FirstOrDefault(p =>
                    String.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

                if (profile is null)
                    return false;

                if (profile.SettingsJson.Length > MaxSettingsJsonLength)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Settings profile '{name}' is oversized and will not be applied");
                    return false;
                }

                try
                {
                    node = JsonNode.Parse(profile.SettingsJson) as JsonObject;
                    return node is not null;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Settings profile '{name}' does not parse");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return false;
                }
            }
        }

        /// <summary>
        /// Apply a profile through the import path (pre-switch
        /// generational backup included). Secrets on this machine
        /// are preserved by SettingsTransfer.
        /// </summary>
        public static bool ApplyProfile(string name, out int importedCount, out int skippedCount)
        {
            importedCount = 0;
            skippedCount = 0;

            if (!TryGetProfileObject(name, out var node))
                return false;

            if (!SettingsBackupService.ApplySettingsObject(node!, "profile",
                    out importedCount, out skippedCount))
                return false;

            lock (IoLock)
            {
                Manager.Prop.ActiveProfileName = name;

                // the profile itself is applied; failing to record
                // which one is active must at least be visible in
                // the log instead of silently diverging
                if (!Save())
                    App.Logger.WriteLine(LOG_IDENT,
                        "Profile applied, but recording the active profile failed");
            }

            App.Logger.WriteLine(LOG_IDENT, $"Applied settings profile '{name}'");
            return true;
        }

        public static bool AddSchedule(string profileName, int daysMask, int startMinutes)
        {
            lock (IoLock)
            {
                var store = Manager.Prop;

                if (!store.Profiles.Any(p =>
                        String.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase))
                    || daysMask is < 1 or > 127
                    || startMinutes is < 0 or > 1439
                    || store.Schedules.Count >= MaxSchedules)
                    return false;

                // an identical rule is a duplicate, not a second switch
                if (store.Schedules.Any(s =>
                        String.Equals(s.ProfileName, profileName, StringComparison.OrdinalIgnoreCase)
                        && s.DaysMask == daysMask
                        && s.StartMinutes == startMinutes))
                    return false;

                store.Schedules.Add(new SettingsProfileSchedule
                {
                    ProfileName = profileName,
                    DaysMask = daysMask,
                    StartMinutes = startMinutes,
                    Enabled = true
                });

                return Save();
            }
        }

        public static bool RemoveSchedule(SettingsProfileSchedule schedule)
        {
            if (schedule is null)
                return false;

            lock (IoLock)
            {
                var store = Manager.Prop;
                var match = store.Schedules.FirstOrDefault(s =>
                    String.Equals(s.ProfileName, schedule.ProfileName, StringComparison.OrdinalIgnoreCase)
                    && s.DaysMask == schedule.DaysMask
                    && s.StartMinutes == schedule.StartMinutes);

                if (match is null)
                    return false;

                store.Schedules.Remove(match);
                return Save();
            }
        }

        public static int DayBit(DayOfWeek day) => day switch
        {
            DayOfWeek.Monday => 1,
            DayOfWeek.Tuesday => 2,
            DayOfWeek.Wednesday => 4,
            DayOfWeek.Thursday => 8,
            DayOfWeek.Friday => 16,
            DayOfWeek.Saturday => 32,
            _ => 64 // Sunday
        };

        /// <summary>
        /// The schedule whose most recent start (within the last
        /// 24 hours) is the latest, if it has not been applied yet.
        /// Pure calculation over the given schedules so the rule is
        /// easy to reason about: catch-up on open, once per start.
        /// </summary>
        public static (SettingsProfileSchedule Schedule, string Key)? DueSchedule(
            IReadOnlyList<SettingsProfileSchedule> schedules, string lastAppliedKey, DateTime nowLocal)
        {
            SettingsProfileSchedule? best = null;
            DateTime bestStart = DateTime.MinValue;
            string bestKey = "";

            foreach (var schedule in schedules)
            {
                if (!schedule.Enabled)
                    continue;

                // the most recent start of this rule at or before now:
                // today if its time has passed, else an earlier day
                for (int daysAgo = 0; daysAgo <= 7; daysAgo++)
                {
                    DateTime day = nowLocal.Date.AddDays(-daysAgo);

                    if ((schedule.DaysMask & DayBit(day.DayOfWeek)) == 0)
                        continue;

                    DateTime start = day.AddMinutes(schedule.StartMinutes);

                    if (start > nowLocal)
                        continue;

                    if (nowLocal - start > TimeSpan.FromHours(24))
                        break;

                    if (start > bestStart)
                    {
                        best = schedule;
                        bestStart = start;
                        bestKey = $"{start:yyyy-MM-dd}|{schedule.ProfileName}|{schedule.StartMinutes}";
                    }

                    break;
                }
            }

            if (best is null || bestKey == lastAppliedKey)
                return null;

            return (best, bestKey);
        }

        /// <summary>
        /// Apply the due schedule, if any. Returns the applied
        /// profile name, or null when nothing was due / applying
        /// failed (the key is still recorded on failure so a broken
        /// profile is not retried every minute).
        /// </summary>
        public static string? ApplyDueSchedule()
        {
            SettingsProfileSchedule schedule;
            string key;

            lock (IoLock)
            {
                var due = DueSchedule(Manager.Prop.Schedules,
                    Manager.Prop.LastAppliedScheduleKey, DateTime.Now);

                if (due is null)
                    return null;

                (schedule, key) = due.Value;
                Manager.Prop.LastAppliedScheduleKey = key;
                Save();
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Schedule switching to settings profile '{schedule.ProfileName}'");

            return ApplyProfile(schedule.ProfileName, out _, out _)
                ? schedule.ProfileName
                : null;
        }
    }
}
