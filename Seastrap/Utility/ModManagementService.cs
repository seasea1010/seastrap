namespace Seastrap.Utility
{
    public sealed class ModConflict
    {
        public string RelativePath { get; init; } = String.Empty;
        public IReadOnlyList<string> Owners { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Items 44/45: Mod conflict detection and Mod enable/disable.
    ///
    /// Conflicts are computed from target paths: every built-in preset
    /// (cursor, old sounds, old avatar background, emoji font, custom
    /// font, custom cursor/sound files) and every enabled GitHub mod
    /// package declares the Modifications-relative files it owns; a
    /// path claimed by two or more owners is a conflict, because only
    /// one of them can actually be in effect.
    ///
    /// Disabling a GitHub mod moves its installed files aside under
    /// Paths.Base/DisabledMods/&lt;id&gt;/ (outside the overlay, so Roblox
    /// stops seeing them) and records what was moved; enabling moves
    /// them back. Nothing is deleted by toggling.
    /// </summary>
    internal static class ModManagementService
    {
        private const string LOG_IDENT = "ModManagementService";

        /// <summary>Built-in preset target paths (Modifications-relative).</summary>
        public static IReadOnlyDictionary<string, IReadOnlyList<string>> BuiltInTargets
            => new Dictionary<string, IReadOnlyList<string>>
            {
                [Strings.Menu_Mods_Presets_MouseCursor_Title] = CursorSoundModService.CursorTargets.Values.ToList(),
                [Strings.Menu_Mods_Presets_OldCharacterSounds_Title] = CursorSoundModService.SoundTargets.Values.ToList(),
                [Strings.Menu_Mods_Presets_OldAvatarEditor_Title] = new[] { @"ExtraContent\places\Mobile.rbxl" },
                [Strings.Menu_Mods_Presets_EmojiType_Title] = new[] { @"content\fonts\TwemojiMozilla.ttf" },
                [Strings.Menu_Mods_Misc_CustomFont_Title] = new[]
                {
                    @"content\fonts\CustomFont.ttf",
                    @"content\fonts\CustomFont.otf",
                    @"content\fonts\CustomFontBold.ttf",
                    @"content\fonts\CustomFontBold.otf"
                },
            };

        private static string Normalize(string relativePath)
            => relativePath.Replace('/', '\\').TrimStart('\\');

        public static List<ModConflict> DetectConflicts()
        {
            var claims = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            void Claim(string owner, string relativePath)
            {
                string key = Normalize(relativePath);

                if (!claims.TryGetValue(key, out var owners))
                    claims[key] = owners = new List<string>();

                if (!owners.Contains(owner, StringComparer.OrdinalIgnoreCase))
                    owners.Add(owner);
            }

            foreach (var preset in BuiltInTargets)
            {
                // a preset only conflicts while its files are actually
                // in the overlay; an unapplied preset owns nothing yet
                foreach (string relative in preset.Value)
                {
                    if (File.Exists(Path.Combine(Paths.Modifications, relative)))
                        Claim(preset.Key, relative);
                }
            }

            foreach (var entry in GithubPackageService.LoadEntries()
                         .Where(e => e.Kind == GithubPackageKind.Mod))
            {
                if (IsDisabled(entry.Id))
                    continue;

                foreach (string relative in entry.Files ?? Enumerable.Empty<string>())
                    Claim(entry.Name, relative);
            }

            return claims
                .Where(pair => pair.Value.Count > 1)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new ModConflict { RelativePath = pair.Key, Owners = pair.Value })
                .ToList();
        }

        #region Enable / disable (item 45)

        private sealed class DisabledEntry
        {
            public string Id { get; set; } = String.Empty;
            public string Name { get; set; } = String.Empty;
            public List<string> Files { get; set; } = new();
        }

        private sealed class DisabledFile
        {
            public int Version { get; set; } = 1;
            public List<DisabledEntry> Entries { get; set; } = new();
        }

        private static readonly object _lock = new();

        private static string ManifestPath => Path.Combine(Paths.Base, "DisabledMods.json");
        private static string AsideRoot => Path.Combine(Paths.Base, "DisabledMods");

        // registry ids are Guid "N" strings; anything else must never
        // become a folder name
        private static bool IsUsableId(string? id)
            => !String.IsNullOrEmpty(id)
               && id.Length <= 64
               && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F' or '-');

        private static List<DisabledEntry> LoadManifestLocked()
        {
            if (String.IsNullOrEmpty(Paths.Base) || !File.Exists(ManifestPath))
                return new List<DisabledEntry>();

            try
            {
                var file = JsonSerializer.Deserialize<DisabledFile>(File.ReadAllText(ManifestPath));
                return (file?.Entries ?? new List<DisabledEntry>())
                    .Where(e => e is not null && IsUsableId(e.Id))
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Disabled-mods manifest could not be read; moving it aside");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    File.Move(ManifestPath,
                        ManifestPath + ".bak-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture));
                }
                catch { }

                return new List<DisabledEntry>();
            }
        }

        private static void SaveManifestLocked(List<DisabledEntry> entries)
        {
            Directory.CreateDirectory(Paths.Base);

            string tempPath = ManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(
                    new DisabledFile { Version = 1, Entries = entries },
                    new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, ManifestPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        public static bool IsDisabled(string entryId)
        {
            if (!IsUsableId(entryId))
                return false;

            lock (_lock)
            {
                return LoadManifestLocked().Any(e => e.Id == entryId);
            }
        }

        /// <summary>Moves a mod package's files out of the overlay. Throws on failure (rolled back).</summary>
        public static void Disable(GithubPackageEntry entry)
        {
            if (!IsUsableId(entry.Id))
                throw new InvalidOperationException("Unusable package id.");

            lock (_lock)
            {
                var manifest = LoadManifestLocked();

                if (manifest.Any(e => e.Id == entry.Id))
                    return;

                string asideDir = Path.Combine(AsideRoot, entry.Id);

                if (!PathValidator.IsContainedUnder(AsideRoot, asideDir))
                    throw new InvalidOperationException("Disabled-mod folder resolves outside its root.");

                var moved = new List<string>();

                try
                {
                    foreach (string relative in (entry.Files ?? new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        string source = Path.Combine(Paths.Modifications, Normalize(relative));
                        string destination = Path.Combine(asideDir, Normalize(relative));

                        if (!PathValidator.IsContainedUnder(Paths.Modifications, source)
                            || !PathValidator.IsContainedUnder(asideDir, destination))
                            throw new InvalidOperationException($"Mod file '{relative}' resolves outside its folder.");

                        if (!File.Exists(source))
                            continue;

                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        Filesystem.AssertReadOnly(source);
                        File.Move(source, destination, overwrite: true);
                        moved.Add(Normalize(relative));
                    }
                }
                catch
                {
                    // roll back whatever already moved
                    foreach (string relative in moved)
                    {
                        try
                        {
                            string aside = Path.Combine(asideDir, relative);
                            string back = Path.Combine(Paths.Modifications, relative);
                            Directory.CreateDirectory(Path.GetDirectoryName(back)!);
                            File.Move(aside, back, overwrite: true);
                        }
                        catch (Exception rollbackEx)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Disable rollback failed for one file");
                            App.Logger.WriteException(LOG_IDENT, rollbackEx);
                        }
                    }

                    throw;
                }

                manifest.Add(new DisabledEntry { Id = entry.Id, Name = entry.Name, Files = moved });
                SaveManifestLocked(manifest);

                App.Logger.WriteLine(LOG_IDENT, $"Disabled mod '{entry.Name}' ({moved.Count} file(s) moved aside)");
            }
        }

        /// <summary>
        /// Moves a disabled mod's files back into the overlay. Refuses
        /// (changing nothing) when a destination file already exists,
        /// so re-enabling never silently overwrites another mod.
        /// </summary>
        public static void Enable(GithubPackageEntry entry)
        {
            if (!IsUsableId(entry.Id))
                throw new InvalidOperationException("Unusable package id.");

            lock (_lock)
            {
                var manifest = LoadManifestLocked();
                var disabled = manifest.FirstOrDefault(e => e.Id == entry.Id);

                if (disabled is null)
                    return;

                string asideDir = Path.Combine(AsideRoot, entry.Id);

                if (!PathValidator.IsContainedUnder(AsideRoot, asideDir))
                    throw new InvalidOperationException("Disabled-mod folder resolves outside its root.");

                var collisions = disabled.Files
                    .Where(relative => File.Exists(Path.Combine(Paths.Modifications, Normalize(relative))))
                    .ToList();

                if (collisions.Count > 0)
                {
                    throw new InvalidOperationException(String.Format(
                        Strings.Menu_Mods_Toggle_Collision, String.Join(", ", collisions.Take(5))));
                }

                var movedBack = new List<string>();

                try
                {
                    foreach (string relative in disabled.Files)
                    {
                        string source = Path.Combine(asideDir, Normalize(relative));
                        string destination = Path.Combine(Paths.Modifications, Normalize(relative));

                        if (!PathValidator.IsContainedUnder(asideDir, source)
                            || !PathValidator.IsContainedUnder(Paths.Modifications, destination))
                            throw new InvalidOperationException($"Mod file '{relative}' resolves outside its folder.");

                        if (!File.Exists(source))
                            continue;

                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        File.Move(source, destination);
                        movedBack.Add(relative);
                    }
                }
                catch
                {
                    foreach (string relative in movedBack)
                    {
                        try
                        {
                            string back = Path.Combine(Paths.Modifications, Normalize(relative));
                            string aside = Path.Combine(asideDir, Normalize(relative));
                            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
                            File.Move(back, aside, overwrite: true);
                        }
                        catch (Exception rollbackEx)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Enable rollback failed for one file");
                            App.Logger.WriteException(LOG_IDENT, rollbackEx);
                        }
                    }

                    throw;
                }

                manifest.Remove(disabled);
                SaveManifestLocked(manifest);

                App.Logger.WriteLine(LOG_IDENT, $"Enabled mod '{entry.Name}' ({movedBack.Count} file(s) restored)");
            }
        }

        #endregion
    }
}
