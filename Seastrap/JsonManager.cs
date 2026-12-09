namespace Seastrap
{
    public class JsonManager<T> where T : class, new()
    {
        protected T _prop = new();

        public virtual T Prop
        {
            get => _prop;
            // a null assignment must not turn every later reader
            // into a NullReferenceException; defaults are the only
            // safe meaning of "no value"
            set => _prop = value ?? new T();
        }

        /// <summary>
        /// The file hash when last retrieved from disk
        /// </summary>
        public string? LastFileHash { get; private set; }

        public bool Loaded { get; protected set; } = false;

        /// <summary>
        /// True when the last Load() found a file on disk but could not read
        /// it, so the in-memory values are defaults rather than the user's
        /// data. Save() takes extra care in that case (see below).
        /// </summary>
        public bool LoadFailed { get; private set; } = false;

        /// <summary>
        /// True when Load() could not read the main file but recovered
        /// usable values from the .bak copy. LoadFailed stays true (the
        /// main file is still unreadable and a save must preserve it
        /// first), but the in-memory values are the user's data rather
        /// than defaults, so load-modify-save callers may proceed.
        /// </summary>
        public bool RecoveredFromBackup { get; private set; } = false;

        // every persistable file Tide writes is far below this; a
        // larger file is corruption (or something else entirely in
        // its place) and must not be buffered whole into memory
        private const long MaxFileBytes = 64L * 1024 * 1024;

        // hand-edited files are a supported input (Settings.json
        // especially): accept differently-cased property names,
        // trailing commas and comments instead of falling back to
        // defaults and overwriting the user's edits on next save
        private static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        // strict UTF-8: invalid bytes are corruption to report and
        // back up, not mojibake to silently rewrite on the next save
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static string DecodeContents(byte[] bytes)
            => StrictUtf8.GetString(bytes).TrimStart('\uFEFF');

        /// <summary>
        /// Whether the most recent Save() actually reached disk. Save()
        /// reports IO failures with a message box instead of throwing (for
        /// the settings-style callers), so callers that must not pretend a
        /// mutation persisted check this immediately after Save().
        /// </summary>
        public bool LastSaveSucceeded { get; private set; } = true;

        /// <summary>
        /// Suppress the message box Save() shows on IO failure. For
        /// background writers (activity history) where a modal dialog in a
        /// watcher process would block recording; those callers log
        /// LastSaveSucceeded themselves.
        /// </summary>
        public bool SuppressSaveFailureAlert { get; set; } = false;

        /// <summary>
        /// Opt out of .bak backup rotation on Save(): the previous
        /// contents are not rotated into FileLocation + ".bak", and
        /// any .bak left by an earlier save is removed after a
        /// successful save, so values deleted from the main file
        /// (a removed account, a cleared API key) cannot resurrect
        /// from the backup copy. A property rather than a Save()
        /// parameter, so virtual Save() overrides keep dispatching
        /// normally. The one exception is a save after a failed
        /// load: the .bak then holds the preserved unreadable
        /// original and is kept (see SaveCore).
        /// </summary>
        public bool SuppressBackupRotation { get; set; } = false;

        // files whose contents are credentials (vault-protected
        // account cookies in Accounts.json; the auto-update
        // password and GitHub/IpGeolocation/VirusTotal API keys in
        // Settings.json) never rotate into a .bak, whether or not
        // the caller remembered to opt out: a deleted account or
        // cleared key must stay deleted. Detection is by file name
        // because that is what determines the .bak on disk.
        private bool IsSecretBearingFile
            => String.Equals(FileName, "Accounts.json", StringComparison.OrdinalIgnoreCase)
            || String.Equals(FileName, "Settings.json", StringComparison.OrdinalIgnoreCase)
            // secret gist link / private-server access codes are
            // credential material too; a rotated .bak must not
            // resurrect them after the user clears them
            || String.Equals(FileName, "GistBackup.json", StringComparison.OrdinalIgnoreCase)
            || String.Equals(FileName, "ActivityHistory.json", StringComparison.OrdinalIgnoreCase);

        private bool BackupRotationSuppressed
            => SuppressBackupRotation || IsSecretBearingFile;

        // serialises Load/Save/Delete on this instance so two threads of
        // the same process cannot interleave a read with a replace
        private readonly object _ioLock = new();

        public virtual string ClassName { get; }

        public virtual string FileName => $"{ClassName}.json";

        public virtual string FileLocation => Path.Combine(Paths.Base, FileName);

        public bool IsSaved => File.Exists(FileLocation);

        public virtual string LOG_IDENT_CLASS => $"JsonManager<{ClassName}>";

        public JsonManager(string? className = null)
        {
            ClassName = string.IsNullOrEmpty(className) ? typeof(T).Name : className;
        }

        public virtual bool Load(bool alertFailure = true)
        {
            lock (_ioLock)
            {
                return LoadCore(alertFailure);
            }
        }

        private bool LoadCore(bool alertFailure)
        {
            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Load";

            App.Logger.WriteLine(LOG_IDENT, $"Loading from {FileLocation}...");

            try
            {
                if (File.Exists(FileLocation))
                {
                    // a secret-bearing file reached through a symlink/
                    // junction could be redirecting credential blobs
                    // into a synced or shared folder; refuse to follow
                    // it (the failure path below alerts the user and
                    // leaves the link untouched) instead of silently
                    // reading/writing wherever it points
                    if (IsSecretBearingFile && SecretFileGuard.IsReparsePoint(FileLocation))
                        throw new InvalidDataException("The file is a link (reparse point) and will not be followed for a secret-bearing store");

                    byte[] bytes = ReadFileBoundedWithRetry(FileLocation);

                    // tolerate a BOM from a hand-edited file; hash the raw
                    // bytes so HasFileOnDiskChanged compares like with like
                    string contents = DecodeContents(bytes);

                    if (String.IsNullOrWhiteSpace(contents))
                        throw new InvalidDataException("File is empty");

                    T? settings = JsonSerializer.Deserialize<T>(contents, ReadOptions);

                    if (settings is null)
                        throw new ArgumentNullException("Deserialization returned null");

                    _prop = settings;
                    Loaded = true;
                    LoadFailed = false;
                    RecoveredFromBackup = false;
                    LastFileHash = MD5Hash.FromBytes(bytes);

                    // tighten a pre-existing permissive ACL now, not
                    // only on the next save
                    if (IsSecretBearingFile)
                        SecretFileGuard.TryRestrictToCurrentUser(FileLocation, LOG_IDENT);

                    App.Logger.WriteLine(LOG_IDENT, "Loaded successfully!");

                    return true;
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not find {FileLocation}.");
                    // a missing file means defaults, not whatever a previous
                    // load (or a Delete) left in memory
                    _prop = new T();
                    Loaded = true;
                    LoadFailed = false;
                    RecoveredFromBackup = false;
                    LastFileHash = null;

                    return false;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load!");
                App.Logger.WriteException(LOG_IDENT, ex);

                if (alertFailure)
                {
                    string message = "";

                    if (ClassName == nameof(Settings))
                        message = Strings.JsonManager_SettingsLoadFailed;
                    else if (ClassName == nameof(FastFlagManager))
                        message = Strings.JsonManager_FastFlagsLoadFailed;
                    else if (ClassName == "Accounts")
                        message = Strings.JsonManager_AccountsLoadFailed;

                    if (!String.IsNullOrEmpty(message))
                        Frontend.ShowMessageBox($"{message}\n\n{ex.Message}", System.Windows.MessageBoxImage.Warning);
                }

                // in-memory values are defaults (or the recovered
                // backup below), never whatever a previous load left
                // behind: stale values would look like the user's
                // current data while LoadFailed says otherwise
                _prop = new T();
                LoadFailed = true;
                RecoveredFromBackup = TryRecoverFromBackup(LOG_IDENT);

                // Always preserve the file that failed to load as a backup,
                // regardless of alertFailure. The original file is left
                // untouched and defaults are used in memory only: never
                // overwrite the original with an empty object here, as the
                // failure may just be a transient partial read while another
                // process was writing, and the on-disk data may still be
                // recoverable.
                BackupUnreadableFile(LOG_IDENT);

                Loaded = true;

                return false;
            }
        }

        private static byte[] ReadFileBoundedWithRetry(string path)
        {
            // another Tide process replacing the file (or an older
            // build writing it non-atomically) can make a read fail
            // or observe a truncated file for a moment; a short
            // retry distinguishes that from real corruption before
            // the caller falls back to defaults/backup
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var info = new FileInfo(path);

                    if (info.Length > MaxFileBytes)
                        throw new InvalidDataException($"File is unexpectedly large ({info.Length} bytes)");

                    // capped stream, not ReadAllBytes: the length
                    // check and the read are not atomic, and a file
                    // swapped/grown between them must not be buffered
                    // unbounded into memory
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var buffer = new MemoryStream();
                    var chunk = new byte[81920];
                    int read;

                    while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (buffer.Length + read > MaxFileBytes)
                            throw new InvalidDataException("File is unexpectedly large");

                        buffer.Write(chunk, 0, read);
                    }

                    return buffer.ToArray();
                }
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
        }

        /// <summary>
        /// Last resort when the main file is unreadable: the .bak
        /// copy Save() rotates on every successful write (and the
        /// load-failure path preserves). Using it beats silently
        /// running on defaults, which for Settings/DistributionState
        /// would drop the selected instance / version pin. For
        /// secret-bearing files no new .bak is rotated and a clean
        /// save deletes any stale one, so in practice only a
        /// preserved unreadable original (or a pre-upgrade .bak the
        /// first clean save has not removed yet) can be recovered.
        /// </summary>
        private bool TryRecoverFromBackup(string logIdent)
        {
            try
            {
                string backupLocation = FileLocation + ".bak";

                if (!File.Exists(backupLocation))
                    return false;

                if (IsSecretBearingFile && SecretFileGuard.IsReparsePoint(backupLocation))
                {
                    App.Logger.WriteLine(logIdent, "Refusing to recover a secret-bearing store through a linked .bak file");
                    return false;
                }

                byte[] bytes = ReadFileBoundedWithRetry(backupLocation);
                string contents = DecodeContents(bytes);

                if (String.IsNullOrWhiteSpace(contents))
                    return false;

                T? recovered = JsonSerializer.Deserialize<T>(contents, ReadOptions);

                if (recovered is null)
                    return false;

                _prop = recovered;
                App.Logger.WriteLine(logIdent, "Recovered values from the .bak backup; the main file is still unreadable");
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(logIdent, "Could not recover from the .bak backup either");
                App.Logger.WriteException(logIdent, ex);
                return false;
            }
        }

        public virtual void Save()
        {
            lock (_ioLock)
            {
                SaveCore();
            }
        }

        private void SaveCore()
        {
            LastSaveSucceeded = false;

            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Save";
            
            App.Logger.WriteLine(LOG_IDENT, $"Saving to {FileLocation}...");

            string directory = Path.GetDirectoryName(FileLocation)!;

            // captured before a successful save clears LoadFailed:
            // after a failed load the .bak is the preserved unreadable
            // original (see below) and must survive this save even
            // when backup rotation is suppressed
            bool preserveExistingBackup = LoadFailed;

            // When the on-disk file could not be loaded this session, the
            // in-memory values are defaults, so saving would silently
            // replace data we never managed to read. Refresh the backup of
            // whatever is on disk right now before overwriting it, so the
            // original stays recoverable from the .bak file. This is
            // kept even for secret-bearing files: the alternative is
            // destroying the only copy of accounts/settings we failed
            // to read. The next clean save removes it again.
            if (LoadFailed && File.Exists(FileLocation))
            {
                App.Logger.WriteLine(LOG_IDENT, "The file on disk could not be loaded this session; backing it up before overwriting");
                BackupUnreadableFile(LOG_IDENT);
            }

            // write to a temp file in the same directory first, then replace
            // the target, so a reader in another process never observes a
            // partially written file and a failed save never truncates the
            // existing one
            string tempFileLocation = Path.Combine(directory, $".{FileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                // never write credential blobs through a link: the
                // replace below would either follow it into whatever
                // folder it points at (possibly synced/shared) or
                // destroy the link target. Fail the save loudly
                // (message box via the IOException handler) instead.
                if (IsSecretBearingFile && SecretFileGuard.IsReparsePoint(FileLocation))
                    throw new IOException("The secret-bearing store file is a link (reparse point) and will not be written through");

                Directory.CreateDirectory(directory);

                if (_prop is null)
                    _prop = new T();

                string contents = JsonSerializer.Serialize(Prop, new JsonSerializerOptions { WriteIndented = true });

                // flush to disk before the replace: without it a power
                // loss can leave the replaced file present but empty
                // (metadata committed, data not), which is exactly
                // the corruption the .bak recovery then has to cover
                byte[] bytes = Encoding.UTF8.GetBytes(contents);

                using (var stream = new FileStream(tempFileLocation, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    // restrict the temp file BEFORE the credential
                    // blobs land in it, so there is no window where
                    // they sit in a folder-inherited, possibly
                    // other-user-readable file
                    if (IsSecretBearingFile)
                        SecretFileGuard.TryRestrictToCurrentUser(tempFileLocation, LOG_IDENT);

                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                ReplaceTempFile(tempFileLocation);

                // File.Replace can preserve the replaced file's ACL,
                // so re-apply the restriction to the final path
                if (IsSecretBearingFile)
                    SecretFileGuard.TryRestrictToCurrentUser(FileLocation, LOG_IDENT);

                LastFileHash = MD5Hash.FromBytes(bytes);
                LastSaveSucceeded = true;

                // suppressing rotation alone would leave a .bak from
                // an older build/save on disk forever, still holding
                // the deleted secret and still recoverable into
                // memory by TryRecoverFromBackup; remove it now that
                // the new contents are safely in place
                if (BackupRotationSuppressed && !preserveExistingBackup)
                    DeleteStaleBackupFile(LOG_IDENT);

                // the in-memory values are now what is on disk, so later
                // saves must not keep refreshing the .bak backup over the
                // preserved original
                LoadFailed = false;
                RecoveredFromBackup = false;

                CleanupStaleTempFiles(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    if (File.Exists(tempFileLocation))
                        File.Delete(tempFileLocation);
                }
                catch
                {
                    // best effort cleanup only
                }

                if (!SuppressSaveFailureAlert)
                {
                    string errorMessage = string.Format(Resources.Strings.Bootstrapper_JsonManagerSaveFailed, ClassName, ex.Message);
                    Frontend.ShowMessageBox(errorMessage, System.Windows.MessageBoxImage.Warning);
                }

                return;
            }
            catch (Exception ex)
            {
                // Non-IO failures (serialization, File.Replace edge cases):
                // the existing file is still intact thanks to the temp-file
                // dance, but the temp file must not be left behind. Log and
                // clean up, then let the caller see the failure.
                App.Logger.WriteLine(LOG_IDENT, "Failed to save");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    if (File.Exists(tempFileLocation))
                        File.Delete(tempFileLocation);
                }
                catch
                {
                    // best effort cleanup only
                }

                throw;
            }

            App.Logger.WriteLine(LOG_IDENT, "Save complete!");
        }

        /// <summary>
        /// Moves the fully written temp file over the target. When
        /// the target exists and this session loaded it successfully,
        /// the previous contents rotate into .bak so a later
        /// corruption always has a readable copy to recover from.
        /// After a failed load the existing .bak is the preserved
        /// original and must not be rotated over with the unreadable
        /// main file, so no backup is taken then. Secret-bearing
        /// files (and explicit opt-outs) never rotate either; see
        /// <see cref="SuppressBackupRotation"/>.
        /// </summary>
        private void ReplaceTempFile(string tempFileLocation)
        {
            if (!File.Exists(FileLocation))
            {
                try
                {
                    File.Move(tempFileLocation, FileLocation);
                    return;
                }
                catch (IOException) when (File.Exists(FileLocation) && File.Exists(tempFileLocation))
                {
                    // another process created the file between the
                    // check and the move; fall through to replace
                }
            }

            string? backupLocation = LoadFailed || BackupRotationSuppressed ? null : FileLocation + ".bak";

            try
            {
                File.Replace(tempFileLocation, FileLocation, backupLocation);
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                && backupLocation is not null
                && File.Exists(tempFileLocation) && File.Exists(FileLocation))
            {
                // a read-only/locked .bak must not fail the save
                // itself; retry without rotating the backup
                App.Logger.WriteLine($"{LOG_IDENT_CLASS}::Save", "Could not rotate the .bak backup; saving without it");
                File.Replace(tempFileLocation, FileLocation, null);
            }
            catch (FileNotFoundException) when (File.Exists(tempFileLocation) && !File.Exists(FileLocation))
            {
                // target deleted between the check and the replace
                File.Move(tempFileLocation, FileLocation);
            }
        }

        /// <summary>
        /// Remove a .bak left behind by an older build or an earlier
        /// unsuppressed save. Best effort: a locked .bak must not
        /// fail a save that already reached disk, but it is logged
        /// because the stale copy may still hold a deleted secret.
        /// </summary>
        private void DeleteStaleBackupFile(string logIdent)
        {
            try
            {
                string backupLocation = FileLocation + ".bak";

                if (File.Exists(backupLocation))
                    File.Delete(backupLocation);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Logger.WriteLine(logIdent, "Could not remove the stale .bak backup");
                App.Logger.WriteException(logIdent, ex);
            }
        }

        /// <summary>
        /// A crash or power loss mid-save leaves the temp file
        /// behind. Remove ones old enough that no live save can
        /// still own them, so they do not accumulate (or keep
        /// copies of settings/accounts around) forever.
        /// </summary>
        private void CleanupStaleTempFiles(string directory)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-1);

                foreach (string stale in Directory.GetFiles(directory, $".{FileName}.*.tmp"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(stale) < cutoff)
                            File.Delete(stale);
                    }
                    catch
                    {
                        // best effort only
                    }
                }
            }
            catch
            {
                // best effort only
            }
        }

        /// <summary>
        /// Preserve the current on-disk file as FileLocation + ".bak",
        /// unless that backup already holds a readable copy: overwriting a
        /// good backup with the unreadable file would destroy the very
        /// recovery path the backup exists for (e.g. repeated failed loads
        /// of a corrupt file).
        /// </summary>
        private void BackupUnreadableFile(string logIdent)
        {
            try
            {
                if (!File.Exists(FileLocation))
                    return;

                // do not copy through a link either: the .bak would
                // pull credential blobs out of wherever it points
                if (IsSecretBearingFile && SecretFileGuard.IsReparsePoint(FileLocation))
                {
                    App.Logger.WriteLine(logIdent, "Skipping .bak backup of a linked secret-bearing file");
                    return;
                }

                // duplicating an absurdly large unreadable file only
                // makes a disk-full situation worse
                if (new FileInfo(FileLocation).Length > MaxFileBytes)
                {
                    App.Logger.WriteLine(logIdent, "Skipping .bak backup of an unexpectedly large unreadable file");
                    return;
                }

                string backupLocation = FileLocation + ".bak";

                if (File.Exists(backupLocation))
                {
                    try
                    {
                        string backupContents = DecodeContents(ReadFileBoundedWithRetry(backupLocation));

                        if (JsonSerializer.Deserialize<T>(backupContents, ReadOptions) is not null)
                        {
                            App.Logger.WriteLine(logIdent, "Keeping the existing readable .bak backup instead of overwriting it with the unreadable file");
                            return;
                        }
                    }
                    catch
                    {
                        // the existing backup is unreadable too; replacing
                        // it with the current file loses nothing
                    }
                }

                // bounded read + write instead of File.Copy, for
                // the same swap/grow reason as the load path; the
                // ACL is tightened before any credential bytes land
                byte[] bytes = ReadFileBoundedWithRetry(FileLocation);

                using (var stream = new FileStream(backupLocation, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (IsSecretBearingFile)
                        SecretFileGuard.TryRestrictToCurrentUser(backupLocation, logIdent);

                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }
            }
            catch (Exception copyEx)
            {
                App.Logger.WriteLine(logIdent, $"Failed to create backup file: {FileLocation}.bak");
                App.Logger.WriteException(logIdent, copyEx);
            }
        }

        public virtual void Delete()
        {
            lock (_ioLock)
            {
                DeleteCore();
            }
        }

        private void DeleteCore()
        {
            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Delete";

            try
            {
                bool existed = File.Exists(FileLocation);

                if (existed)
                    File.Delete(FileLocation);

                // the .bak copy goes too: leaving it would let a
                // later corruption "recover" values that were
                // deliberately deleted (e.g. a legacy state file
                // removed after migration)
                string backupLocation = FileLocation + ".bak";

                if (File.Exists(backupLocation))
                    File.Delete(backupLocation);

                Loaded = false;
                LoadFailed = false;
                RecoveredFromBackup = false;
                LastFileHash = null;
                _prop = new T();
                App.Logger.WriteLine(LOG_IDENT, existed ? "Delete complete!" : "File does not exist on disk");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to delete");
                App.Logger.WriteException(LOG_IDENT, ex);

                // should we notify?
            }
        }

        /// <summary>
        /// Is the file on disk different to the one deserialised during this session?
        /// </summary>
        public bool HasFileOnDiskChanged()
        {
            if (!File.Exists(FileLocation))
                return !string.IsNullOrEmpty(LastFileHash);

            // check if a file has been created since launch
            if (string.IsNullOrEmpty(LastFileHash))
                return true;

            try
            {
                if (new FileInfo(FileLocation).Length > MaxFileBytes)
                    return true;

                return LastFileHash != MD5Hash.FromFile(FileLocation);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // deleted or locked between the check and the read; treat
                // as changed rather than crashing the caller
                return true;
            }
        }
    }

    /// <summary>
    /// <see cref="JsonManager{T}"/> that will automatically load in the JSON if it has not been already
    /// </summary>
    /// <typeparam name="T">Class</typeparam>
    public class LazyJsonManager<T> : JsonManager<T> where T : class, new()
    {
        public override T Prop
        {
            get
            {
                if (!Loaded)
                    Load();

                return _prop;
            }
            set
            {
                _prop = value ?? new T();
                Loaded = true;
            }
        }

        public LazyJsonManager(string? className)
            : base(className)
        {
        }
    }
}
