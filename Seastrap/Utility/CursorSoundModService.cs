using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Items 48/49: custom cursor and custom character-sound mods,
    /// building on the same overlay targets the built-in CursorTypeTask
    /// and OldCharacterSoundsTask presets write to. Imported files are
    /// magic-byte validated and hash-recorded, so "remove" only ever
    /// deletes a file this service put there (never a preset's or
    /// another mod's file that happens to share the path).
    /// </summary>
    internal static class CursorSoundModService
    {
        private const string LOG_IDENT = "CursorSoundModService";
        private const long MaxCursorBytes = 8L * 1024 * 1024;
        private const long MaxSoundBytes = 32L * 1024 * 1024;

        /// <summary>Cursor slot name -> Modifications-relative target.</summary>
        public static IReadOnlyDictionary<string, string> CursorTargets { get; }
            = new Dictionary<string, string>
            {
                ["ArrowCursor"] = @"content\textures\Cursors\KeyboardMouse\ArrowCursor.png",
                ["ArrowFarCursor"] = @"content\textures\Cursors\KeyboardMouse\ArrowFarCursor.png",
            };

        /// <summary>Sound slot name -> Modifications-relative target (same set as OldCharacterSoundsTask).</summary>
        public static IReadOnlyDictionary<string, string> SoundTargets { get; }
            = new Dictionary<string, string>
            {
                ["action_footsteps_plastic"] = @"content\sounds\action_footsteps_plastic.mp3",
                ["action_jump"] = @"content\sounds\action_jump.mp3",
                ["action_get_up"] = @"content\sounds\action_get_up.mp3",
                ["action_falling"] = @"content\sounds\action_falling.mp3",
                ["action_jump_land"] = @"content\sounds\action_jump_land.mp3",
                ["action_swim"] = @"content\sounds\action_swim.mp3",
                ["impact_water"] = @"content\sounds\impact_water.mp3",
            };

        private sealed class ManifestFile
        {
            public int Version { get; set; } = 1;

            /// <summary>Modifications-relative target -> SHA-256 hex of the imported file.</summary>
            public Dictionary<string, string> Hashes { get; set; } = new();
        }

        private static readonly object _lock = new();
        private static string ManifestPath => Path.Combine(Paths.Base, "CursorSoundMods.json");

        private static Dictionary<string, string> LoadHashesLocked()
        {
            if (String.IsNullOrEmpty(Paths.Base) || !File.Exists(ManifestPath))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (new FileInfo(ManifestPath).Length > 1024 * 1024)
                    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                var file = JsonSerializer.Deserialize<ManifestFile>(File.ReadAllText(ManifestPath));
                return new Dictionary<string, string>(
                    (file?.Hashes ?? new Dictionary<string, string>())
                        .Where(x => x.Key is not null && x.Value is not null)
                        .Take(64),
                    StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Cursor/sound mod manifest could not be read; treating as empty");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static void SaveHashesLocked(Dictionary<string, string> hashes)
        {
            Directory.CreateDirectory(Paths.Base);

            string tempPath = ManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.WriteAllText(tempPath, JsonSerializer.Serialize(
                    new ManifestFile { Version = 1, Hashes = hashes },
                    new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tempPath, ManifestPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        private static string ResolveTarget(string relativePath)
        {
            string full = Path.Combine(Paths.Modifications, relativePath);

            if (!PathValidator.IsContainedUnder(Paths.Modifications, full))
                throw new InvalidOperationException($"Target '{relativePath}' resolves outside the Modifications folder.");

            return full;
        }

        private static string HashFile(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha256 = SHA256.Create();
            return Convert.ToHexString(sha256.ComputeHash(stream)).ToLowerInvariant();
        }

        /// <summary>True when the file at the target is the one this service imported.</summary>
        public static bool IsCustom(string relativePath)
        {
            try
            {
                string full = ResolveTarget(relativePath);

                if (!File.Exists(full))
                    return false;

                lock (_lock)
                {
                    var hashes = LoadHashesLocked();
                    return hashes.TryGetValue(relativePath, out string? expected)
                           && String.Equals(HashFile(full), expected, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        public static string? CustomFilePath(string relativePath)
            => IsCustom(relativePath) ? ResolveTarget(relativePath) : null;

        private static void Import(string relativePath, string sourcePath, long maxBytes, Func<byte[], bool> magicCheck)
        {
            var info = new FileInfo(sourcePath);

            if (!info.Exists || info.Length == 0 || info.Length > maxBytes)
                throw new InvalidDataException("File is missing, empty, or too large.");

            byte[] header = new byte[Math.Min(16, info.Length)];

            using (var stream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                // Read may return short counts; the magic check needs
                // the whole header
                try
                {
                    stream.ReadExactly(header, 0, header.Length);
                }
                catch (EndOfStreamException)
                {
                    throw new InvalidDataException("File content does not match the expected format.");
                }

                if (!magicCheck(header))
                    throw new InvalidDataException("File content does not match the expected format.");
            }

            string destination = ResolveTarget(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            // copy via a temp file in the same folder so a failed copy
            // never leaves a truncated cursor/sound in the overlay
            string tempPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                File.Copy(sourcePath, tempPath);

                // the source may have grown between the size check
                // and the copy
                if (new FileInfo(tempPath).Length > maxBytes)
                    throw new InvalidDataException("File is missing, empty, or too large.");

                Filesystem.AssertReadOnly(destination);
                File.Move(tempPath, destination, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }

            lock (_lock)
            {
                var hashes = LoadHashesLocked();
                hashes[relativePath] = HashFile(destination);
                SaveHashesLocked(hashes);
            }

            App.Logger.WriteLine(LOG_IDENT, $"Imported custom file for '{relativePath}'");
        }

        /// <summary>Imports a PNG as the given cursor slot. Throws InvalidDataException on a bad file.</summary>
        public static void ImportCursor(string slot, string sourcePath)
        {
            if (!CursorTargets.TryGetValue(slot, out string? relative))
                throw new ArgumentOutOfRangeException(nameof(slot));

            Import(relative, sourcePath, MaxCursorBytes, header =>
                header.Length >= 8
                && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47
                && header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A);
        }

        /// <summary>Imports an MP3 as the given sound slot. Throws InvalidDataException on a bad file.</summary>
        public static void ImportSound(string slot, string sourcePath)
        {
            if (!SoundTargets.TryGetValue(slot, out string? relative))
                throw new ArgumentOutOfRangeException(nameof(slot));

            Import(relative, sourcePath, MaxSoundBytes, header =>
                header.Length >= 3
                && ((header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3')
                    || (header[0] == 0xFF && (header[1] & 0xE0) == 0xE0)));
        }

        /// <summary>
        /// Removes an imported cursor/sound. Returns false (deleting
        /// nothing) when the file at the target is not the imported one.
        /// </summary>
        public static bool Remove(string relativePath)
        {
            if (!IsCustom(relativePath))
                return false;

            string full = ResolveTarget(relativePath);
            Filesystem.AssertReadOnly(full);
            File.Delete(full);

            lock (_lock)
            {
                var hashes = LoadHashesLocked();
                hashes.Remove(relativePath);
                SaveHashesLocked(hashes);
            }

            App.Logger.WriteLine(LOG_IDENT, $"Removed custom file for '{relativePath}'");
            return true;
        }
    }
}
