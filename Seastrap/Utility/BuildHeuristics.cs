using System.Runtime.InteropServices;

namespace Seastrap.Utility
{
    /// <summary>
    /// Result of the heuristic layer: <see cref="Failures"/> are
    /// quarantine-worthy strong signals, <see cref="Warnings"/> are
    /// report-only observations. The hard gates remain Authenticode
    /// and hash pinning; heuristics only hard-fail on signals a
    /// genuine Roblox build essentially never produces (exfiltration
    /// endpoints in third-party binaries, filename bidi tricks,
    /// alternate data streams, system-DLL shadowing by unsigned
    /// code, credential/keylogging import combinations outside
    /// Roblox-signed binaries, ...). Everything with a plausible
    /// legitimate explanation in a signed game client (TLS
    /// callbacks, W+X sections, high-entropy code, odd timestamps,
    /// zero/mismatched PE checksum) is a warning, and several
    /// checks are downgraded from failure to warning for
    /// Roblox-signed or Microsoft-signed binaries, because the
    /// genuine client (anti-cheat included) legitimately uses
    /// injection-adjacent APIs.
    /// </summary>
    public sealed record HeuristicResult(
        List<IntegrityFinding> Failures,
        List<IntegrityFinding> Warnings);

    /// <summary>
    /// Advanced static heuristic layers over a staged Roblox build
    /// tree: PE structural anomalies, suspicious import
    /// combinations, embedded string indicators (webhooks, bot
    /// APIs, stealer markers), DLL sideloading surface, filename
    /// tricks (ADS, bidi controls, reserved names, hidden
    /// executables) and size reputation.
    ///
    /// Calibration contract: a genuine, Roblox-signed build must
    /// produce zero failures. Thresholds are documented per check
    /// below and every finding's Detail carries the measured
    /// values (sizes, entropy, offsets) so a verdict is auditable
    /// from the quarantine report alone.
    ///
    /// Defensive by construction: the PE parser bounds-checks every
    /// offset, per-file work is wrapped so no exception escapes
    /// <see cref="Analyze"/> (a crashing file becomes a MalformedPe
    /// warning), and all scans are size-capped.
    /// </summary>
    public static class BuildHeuristics
    {
        private const string LOG_IDENT = "BuildHeuristics";

        // ---- thresholds (see per-check comments) ------------------
        private const long OverlayWarnBytes = 64 * 1024;        // >64 KiB overlay: warning
        private const double OverlayWarnFraction = 0.10;        // or >10% of file: warning
        private const int MaxSaneSections = 16;                 // >16 sections: warning
        private const double HighEntropy = 7.2;                 // bits/byte, packed-looking
        private const long StringScanCapBytes = 64L * 1024 * 1024;  // per binary
        private const long TextScanCapBytes = 2L * 1024 * 1024;     // per text-ish file
        private const int MaxFilesEnumerated = 50_000;
        private const long PlayerExeMinSaneBytes = 5L * 1024 * 1024;    // below: warning
        private const long PlayerExeWarnBytes = 500L * 1024 * 1024;     // above: warning
        private const long PlayerExeFailBytes = 750L * 1024 * 1024;     // above: failure
        private const long AnyBinaryFailBytes = 1024L * 1024 * 1024;    // >1 GiB: failure

        private static readonly string[] BinaryExtensions = { ".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".com" };
        private static readonly string[] TextExtensions =
            { ".txt", ".json", ".xml", ".ini", ".cfg", ".config", ".js", ".lua", ".bat", ".cmd", ".ps1", ".vbs", ".url", ".md", ".csv", ".toml", ".yaml", ".yml" };
        private static readonly string[] ScriptExtensions = { ".bat", ".cmd", ".ps1", ".vbs", ".hta", ".jar", ".wsf", ".jse" };

        // DLL names Windows resolves from the application directory
        // before System32 for many load paths; an unsigned copy
        // beside RobloxPlayerBeta.exe is the classic sideload.
        // Genuine builds do ship some of these (d3dcompiler_47.dll,
        // dxgi-adjacent helpers) but always Microsoft/Roblox-signed,
        // so signer identity -- not mere presence -- decides.
        private static readonly HashSet<string> SystemShadowDllNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "version.dll", "winmm.dll", "winhttp.dll", "wininet.dll", "dinput8.dll", "dinput.dll",
            "dxgi.dll", "d3d11.dll", "d3d10.dll", "d3d9.dll", "d3dcompiler_47.dll", "d3dcompiler_43.dll",
            "dbghelp.dll", "dbgcore.dll", "msvcp140.dll", "msvcr120.dll", "msvcr110.dll", "msvcr100.dll",
            "vcruntime140.dll", "vcruntime140_1.dll", "ucrtbase.dll", "msvcp120.dll", "msvcp110.dll",
            "msvcp100.dll", "api-ms-win-crt-runtime-l1-1-0.dll", "xinput1_3.dll", "xinput1_4.dll",
            "xinput9_1_0.dll", "dwmapi.dll", "uxtheme.dll", "propsys.dll", "cryptbase.dll",
            "secur32.dll", "sspicli.dll", "netapi32.dll", "ws2_32.dll", "wsock32.dll", "iphlpapi.dll",
            "dnsapi.dll", "rasapi32.dll", "setupapi.dll", "cfgmgr32.dll", "powrprof.dll", "profapi.dll",
            "userenv.dll", "d3dx9_43.dll", "d3dx11_43.dll", "xaudio2_7.dll", "xaudio2_9.dll",
            "mfplat.dll", "mf.dll", "mfreadwrite.dll", "windowscodecs.dll", "ole32.dll", "oleaut32.dll",
            "rpcrt4.dll", "combase.dll", "kernel32.dll", "ntdll.dll", "user32.dll", "gdi32.dll",
            "advapi32.dll", "shell32.dll", "shlwapi.dll", "urlmon.dll", "crypt32.dll", "bcrypt.dll",
            "ncrypt.dll", "wintrust.dll", "imagehlp.dll", "psapi.dll", "hid.dll", "winusb.dll",
            "d3d8.dll", "ddraw.dll", "dsound.dll", "opengl32.dll", "glu32.dll", "vulkan-1.dll",
            "nvapi64.dll", "nvapi.dll", "atiadlxx.dll", "amd_ags_x64.dll", "libcurl.dll", "curl.dll",
            "zlib1.dll", "sqlite3.dll", "ffmpeg.dll", "avcodec-58.dll",
        };

        private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
            "COM0", "LPT0", "CONIN$", "CONOUT$",
        };

        /// <summary>
        /// Runs every heuristic over the staged tree at
        /// <paramref name="root"/>.
        /// <paramref name="robloxSignedRelativePaths"/> are the
        /// relative paths layer 1 verified as Roblox-signed; checks
        /// are stricter for everything else. Never throws.
        /// </summary>
        public static HeuristicResult Analyze(string root, IReadOnlySet<string> robloxSignedRelativePaths)
        {
            var failures = new List<IntegrityFinding>();
            var warnings = new List<IntegrityFinding>();
            var result = new HeuristicResult(failures, warnings);

            if (String.IsNullOrEmpty(root) || !Directory.Exists(root))
                return result;

            var robloxSigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (robloxSignedRelativePaths is not null)
            {
                foreach (string p in robloxSignedRelativePaths)
                    robloxSigned.Add(NormalizeRelative(p));
            }

            var ctx = new Context(root, robloxSigned, failures, warnings);

            List<string> files;
            try
            {
                files = EnumerateFiles(root);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Enumeration of '{root}' failed; heuristics skipped");
                App.Logger.WriteException(LOG_IDENT, ex);
                return result;
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Analyzing {files.Count} staged files under '{root}' ({robloxSigned.Count} Roblox-signed)");

            foreach (string fullPath in files)
            {
                string relative = NormalizeRelative(Path.GetRelativePath(root, fullPath));
                try
                {
                    AnalyzeFile(ctx, fullPath, relative);
                }
                catch (Exception ex)
                {
                    // One hostile/corrupt file must not take the
                    // whole layer down; surface it as a warning.
                    App.Logger.WriteLine(LOG_IDENT, $"Heuristic analysis of '{relative}' failed");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    warnings.Add(Finding(relative, "MalformedPe",
                        $"Heuristic analysis could not complete for this file ({ex.GetType().Name}: {ex.Message}); treat as unverified by this layer."));
                }
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Heuristics done: {failures.Count} failure(s), {warnings.Count} warning(s)");
            return result;
        }

        private sealed class Context
        {
            public Context(string root, HashSet<string> robloxSigned,
                List<IntegrityFinding> failures, List<IntegrityFinding> warnings)
            {
                Root = root;
                RobloxSigned = robloxSigned;
                Failures = failures;
                Warnings = warnings;
            }

            public string Root { get; }
            public HashSet<string> RobloxSigned { get; }
            public List<IntegrityFinding> Failures { get; }
            public List<IntegrityFinding> Warnings { get; }

            // Signer subject per full path, resolved lazily and
            // only when a check needs to distinguish "unsigned"
            // from "signed by someone else" (Microsoft-signed
            // helpers are legitimate in a Roblox tree).
            public Dictionary<string, string?> SignerSubjects { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            public bool IsRobloxSigned(string relative) => RobloxSigned.Contains(relative);

            public string? SignerSubject(string fullPath)
            {
                if (SignerSubjects.TryGetValue(fullPath, out string? cached))
                    return cached;

                string? subject = null;
                try
                {
                    using var cert = SignatureVerifier.GetSignerCertificate(fullPath);
                    subject = cert?.Subject;
                }
                catch
                {
                    subject = null;
                }

                SignerSubjects[fullPath] = subject;
                return subject;
            }

            public bool IsMicrosoftSigned(string fullPath)
            {
                string? subject = SignerSubject(fullPath);
                return subject is not null &&
                    (subject.Contains("Microsoft Corporation", StringComparison.OrdinalIgnoreCase) ||
                     subject.Contains("Microsoft Windows", StringComparison.OrdinalIgnoreCase));
            }

            public bool HasAnySigner(string fullPath) => SignerSubject(fullPath) is not null;
        }

        private static IntegrityFinding Finding(string relative, string reasonCode, string detail) =>
            new(IntegrityLayer.PeAnomaly, relative, reasonCode, detail);

        private static string NormalizeRelative(string path) =>
            path.Replace('/', '\\').TrimStart('\\');

        private static List<string> EnumerateFiles(string root)
        {
            var files = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0 && files.Count < MaxFilesEnumerated)
            {
                string dir = pending.Pop();
                try
                {
                    foreach (string sub in Directory.EnumerateDirectories(dir))
                    {
                        // Do not follow reparse points out of the
                        // staged tree.
                        var attrs = File.GetAttributes(sub);
                        if ((attrs & FileAttributes.ReparsePoint) == 0)
                            pending.Push(sub);
                    }
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        files.Add(file);
                        if (files.Count >= MaxFilesEnumerated)
                            break;
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not enumerate '{dir}': {ex.Message}");
                }
            }

            return files;
        }

        private static void AnalyzeFile(Context ctx, string fullPath, string relative)
        {
            var info = new FileInfo(fullPath);
            long size = info.Exists ? info.Length : 0;
            string name = info.Name;
            string ext = info.Extension.ToLowerInvariant();
            bool isBinary = BinaryExtensions.Contains(ext);
            bool isDll = ext == ".dll";
            bool robloxSigned = ctx.IsRobloxSigned(relative);
            bool atRoot = !relative.Contains('\\');

            CheckFilenameTricks(ctx, fullPath, relative, name, isBinary);
            CheckAttributes(ctx, info, relative, isBinary);
            CheckAlternateDataStreams(ctx, fullPath, relative);
            CheckSizeReputation(ctx, relative, name, size, isBinary, robloxSigned);

            if (atRoot && ScriptExtensions.Contains(ext))
            {
                ctx.Warnings.Add(Finding(relative, "FilenameTrick",
                    $"Unexpected script file '{name}' in the build root; genuine Roblox builds ship no root scripts. Report-only unless other layers object."));
            }

            // (d) DLL sideloading surface.
            if (isDll)
            {
                bool inContent = relative.StartsWith("content\\", StringComparison.OrdinalIgnoreCase) ||
                                 relative.Contains("\\content\\", StringComparison.OrdinalIgnoreCase);
                if (inContent)
                {
                    // content\ is game assets; code has no business
                    // there and would only be loaded via a planted
                    // load path.
                    ctx.Failures.Add(Finding(relative, "DllSideloadingRisk",
                        $"DLL '{name}' ({size} bytes) sits inside a content folder; genuine builds keep code at the root. Quarantine-worthy placement."));
                }
                else if (atRoot && SystemShadowDllNames.Contains(name) && !robloxSigned &&
                         !ctx.IsMicrosoftSigned(fullPath))
                {
                    string? subject = ctx.SignerSubject(fullPath);
                    ctx.Failures.Add(Finding(relative, "DllSideloadingRisk",
                        subject is null
                            ? $"Unsigned DLL '{name}' ({size} bytes) shadows the System32 library of the same name beside RobloxPlayerBeta.exe; the application directory wins DLL search order, so this is a sideloading position."
                            : $"DLL '{name}' ({size} bytes) shadows the System32 library of the same name beside RobloxPlayerBeta.exe and is signed by '{subject}', neither Roblox nor Microsoft."));
                }
            }

            if (isBinary)
            {
                if (size == 0)
                {
                    // Zero-byte binary already reported by the size
                    // check as a failure; nothing else to parse.
                    return;
                }
                AnalyzeBinary(ctx, fullPath, relative, size, robloxSigned);
            }
            else if (TextExtensions.Contains(ext) && size > 0 && size <= TextScanCapBytes)
            {
                byte[] bytes = ReadCapped(fullPath, TextScanCapBytes);
                ScanStrings(ctx, fullPath, relative, bytes, robloxSigned, isTextFile: true,
                    injectionImports: false);
            }
        }

        // ---- (e) filename tricks ----------------------------------

        private static void CheckFilenameTricks(Context ctx, string fullPath, string relative,
            string name, bool isBinary)
        {
            // Bidi / zero-width controls: "photo\u202Egpj.exe"
            // renders as "photoexe.jpg"-style spoofing in Explorer.
            // No genuine build file contains these. Failure.
            foreach (char c in name)
            {
                if (c is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or
                         '\u2066' or '\u2067' or '\u2068' or '\u2069' or
                         '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u00AD')
                {
                    ctx.Failures.Add(Finding(relative, "FilenameTrick",
                        $"Filename contains bidi/zero-width control character U+{(int)c:X4}, a classic extension-spoofing trick. Genuine build files never contain these."));
                    break;
                }
            }

            foreach (string component in relative.Split('\\'))
            {
                if (component.EndsWith('.') || component.EndsWith(' '))
                {
                    ctx.Failures.Add(Finding(relative, "FilenameTrick",
                        $"Path component '{component}' ends with a dot or space, which Windows silently strips; staged archives use this to smuggle a second identity for the file."));
                    break;
                }

                string stem = component.Split('.')[0];
                if (ReservedDeviceNames.Contains(stem))
                {
                    ctx.Failures.Add(Finding(relative, "FilenameTrick",
                        $"Path component '{component}' uses reserved Windows device name '{stem}'; such files cannot be created or deleted through normal Win32 paths."));
                    break;
                }
            }

            // Double extension: "screenshot.png.exe" -- warning
            // only, a few legitimate tools do this, but not in a
            // Roblox build root.
            string[] parts = name.Split('.');
            if (isBinary && parts.Length >= 3)
            {
                string middle = "." + parts[^2].ToLowerInvariant();
                string[] decoys = { ".png", ".jpg", ".jpeg", ".gif", ".pdf", ".txt", ".doc", ".docx", ".mp4", ".zip", ".scr" };
                if (decoys.Contains(middle))
                {
                    ctx.Warnings.Add(Finding(relative, "FilenameTrick",
                        $"Executable '{name}' carries decoy extension '{middle}' before its real one."));
                }
            }

            // Very long paths: warning only. Genuine content paths
            // stay well under MAX_PATH; >260 chars also breaks
            // non-long-path-aware tooling, which is itself a
            // hiding technique.
            if (fullPath.Length > 260)
            {
                ctx.Warnings.Add(Finding(relative, "FilenameTrick",
                    $"Full path is {fullPath.Length} characters (>260 MAX_PATH); unusually deep nesting for a Roblox build."));
            }
        }

        private static void CheckAttributes(Context ctx, FileInfo info, string relative, bool isBinary)
        {
            FileAttributes attrs;
            try { attrs = info.Attributes; }
            catch { return; }

            bool hidden = (attrs & FileAttributes.Hidden) != 0;
            bool system = (attrs & FileAttributes.System) != 0;
            if (!hidden && !system)
                return;

            string which = hidden && system ? "hidden+system" : hidden ? "hidden" : "system";
            if (isBinary)
            {
                // A hidden executable in a staged build has no
                // legitimate reason to hide from the user.
                ctx.Failures.Add(Finding(relative, "HiddenExecutable",
                    $"Executable/DLL carries the {which} attribute; genuine Roblox binaries are plain visible files."));
            }
            else
            {
                ctx.Warnings.Add(Finding(relative, "HiddenExecutable",
                    $"File carries the {which} attribute; unusual inside a staged build tree."));
            }
        }

        // ---- (f) size reputation ----------------------------------

        private static void CheckSizeReputation(Context ctx, string relative, string name,
            long size, bool isBinary, bool robloxSigned)
        {
            if (!isBinary)
                return;

            if (size == 0)
            {
                ctx.Failures.Add(Finding(relative, "SizeAnomaly",
                    "Zero-byte executable/DLL; a genuine build never ships an empty binary (truncated download or placeholder plant)."));
                return;
            }

            if (String.Equals(name, "RobloxPlayerBeta.exe", StringComparison.OrdinalIgnoreCase))
            {
                // Genuine player binaries are tens to ~200 MB.
                // Calibrated generously: <5 MiB is only a warning
                // (a stub/dropper would also fail Authenticode),
                // 500-750 MiB warning, >750 MiB failure -- far
                // beyond any plausible near-term growth.
                if (size < PlayerExeMinSaneBytes)
                    ctx.Warnings.Add(Finding(relative, "SizeAnomaly",
                        $"RobloxPlayerBeta.exe is only {size} bytes (<5 MiB); genuine player builds are far larger, this looks like a stub."));
                else if (size > PlayerExeFailBytes)
                    ctx.Failures.Add(Finding(relative, "SizeAnomaly",
                        $"RobloxPlayerBeta.exe is {size} bytes (>750 MiB); far beyond any genuine player build, consistent with an appended payload."));
                else if (size > PlayerExeWarnBytes)
                    ctx.Warnings.Add(Finding(relative, "SizeAnomaly",
                        $"RobloxPlayerBeta.exe is {size} bytes (>500 MiB); larger than any known genuine build."));
                return;
            }

            if (size > AnyBinaryFailBytes)
            {
                ctx.Failures.Add(Finding(relative, "SizeAnomaly",
                    $"Binary is {size} bytes (>1 GiB); no genuine Roblox build component is this large."));
            }
            else if (size < 1024 && !robloxSigned)
            {
                ctx.Warnings.Add(Finding(relative, "SizeAnomaly",
                    $"Binary is only {size} bytes (<1 KiB); too small to be a real library, consistent with a stub or placeholder."));
            }
        }

        private static byte[] ReadCapped(string fullPath, long cap)
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long toRead = Math.Min(fs.Length, cap);
            var buffer = new byte[toRead];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = fs.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0)
                    break;
                offset += read;
            }
            if (offset != buffer.Length)
                Array.Resize(ref buffer, offset);
            return buffer;
        }

        // ---- (a) PE structural analysis + (b) imports + (c) strings

        private sealed class SectionInfo
        {
            public string Name = "";
            public uint VirtualSize;
            public uint VirtualAddress;
            public uint RawSize;
            public uint RawPointer;
            public uint Characteristics;
            public bool Executable => (Characteristics & 0x20000000) != 0; // MEM_EXECUTE
            public bool Writable => (Characteristics & 0x80000000) != 0;   // MEM_WRITE
            public bool Code => (Characteristics & 0x00000020) != 0;       // CNT_CODE
        }

        private sealed class PeInfo
        {
            public bool Is64Bit;
            public bool IsDll;
            public ushort Machine;
            public uint Timestamp;
            public uint EntryPointRva;
            public uint Checksum;
            public long ChecksumFieldOffset;
            public uint SizeOfImage;
            public List<SectionInfo> Sections = new();
            public uint ImportDirRva;
            public uint TlsDirRva;
            public int TlsCallbackCount;
            public ulong ImageBase;
            public long CertTableOffset;   // file offset, not RVA
            public long CertTableSize;
            public List<string> ImportedFunctions = new();
            public int ImportedDllCount;
        }

        private static void AnalyzeBinary(Context ctx, string fullPath, string relative,
            long size, bool robloxSigned)
        {
            PeInfo? pe;
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                pe = TryParsePe(fs, size, out string? parseError);
                if (pe is null)
                {
                    // An .exe/.dll that is not a PE at all. Signed
                    // catalog-only files exist in theory, so a
                    // Roblox-signed one is only a warning; anything
                    // else claiming to be code but not parsing as
                    // code is a failure.
                    var finding = Finding(relative, "MalformedPe",
                        $"File has a binary extension but does not parse as a PE image: {parseError}.");
                    if (robloxSigned) ctx.Warnings.Add(finding); else ctx.Failures.Add(finding);
                    return;
                }

                CheckPeStructure(ctx, fs, fullPath, relative, size, pe, robloxSigned);
            }

            bool injectionImports = HasInjectionImports(pe.ImportedFunctions);
            CheckImports(ctx, fullPath, relative, pe, robloxSigned);

            byte[] scanBytes = ReadCapped(fullPath, StringScanCapBytes);
            ScanStrings(ctx, fullPath, relative, scanBytes, robloxSigned, isTextFile: false,
                injectionImports);
        }

        private static void CheckPeStructure(Context ctx, FileStream fs, string fullPath,
            string relative, long size, PeInfo pe, bool robloxSigned)
        {
            // --- overlay data ---
            // Bytes beyond the last section's raw data, EXCLUDING
            // the Authenticode certificate table (which legitimately
            // lives there on every signed binary -- counting it
            // would flag the entire genuine build).
            long sectionsEnd = 0;
            foreach (var s in pe.Sections)
            {
                if (s.RawSize > 0)
                    sectionsEnd = Math.Max(sectionsEnd, (long)s.RawPointer + s.RawSize);
            }

            long overlayBytes = 0;
            var overlayRegions = new List<(long Offset, long Length)>();
            if (pe.CertTableOffset > sectionsEnd)
            {
                overlayRegions.Add((sectionsEnd, pe.CertTableOffset - sectionsEnd));
                long afterCert = pe.CertTableOffset + pe.CertTableSize;
                if (size > afterCert)
                    overlayRegions.Add((afterCert, size - afterCert));
            }
            else if (size > sectionsEnd)
            {
                long start = Math.Max(sectionsEnd, pe.CertTableOffset + pe.CertTableSize);
                if (size > start)
                    overlayRegions.Add((start, size - start));
            }
            foreach (var r in overlayRegions)
                overlayBytes += r.Length;

            if (overlayBytes > 0)
            {
                string? embedded = SniffOverlay(fs, overlayRegions);
                if (embedded is not null)
                {
                    // A second MZ/PE or a script hiding in overlay
                    // is a dropper pattern. Roblox-signed binaries
                    // do not carry one; still, keep signed = warning
                    // in case of an exotic resource layout, the
                    // Authenticode gate already vouched for bytes.
                    var finding = Finding(relative, "PeOverlayData",
                        $"{overlayBytes} overlay bytes beyond the last section (certificate table excluded) contain {embedded}; embedded payloads in overlay are a dropper pattern.");
                    if (robloxSigned) ctx.Warnings.Add(finding); else ctx.Failures.Add(finding);
                }
                else if (overlayBytes > OverlayWarnBytes || overlayBytes > size * OverlayWarnFraction)
                {
                    ctx.Warnings.Add(Finding(relative, "PeOverlayData",
                        $"{overlayBytes} overlay bytes beyond the last section (certificate table excluded), {100.0 * overlayBytes / Math.Max(1, size):F1}% of the {size}-byte file. Warning threshold: >64 KiB or >10%."));
                }
            }

            // --- entry point ---
            if (pe.EntryPointRva == 0)
            {
                if (!pe.IsDll)
                {
                    var finding = Finding(relative, "EntryPointAnomaly",
                        "Executable has a zero entry point RVA; it cannot start normally and is likely a shell around other data.");
                    if (robloxSigned) ctx.Warnings.Add(finding); else ctx.Failures.Add(finding);
                }
                // DLLs with no entry point are legitimate
                // (resource-only / delay-load targets).
            }
            else
            {
                SectionInfo? host = pe.Sections.FirstOrDefault(s =>
                    pe.EntryPointRva >= s.VirtualAddress &&
                    pe.EntryPointRva < s.VirtualAddress + Math.Max(s.VirtualSize, s.RawSize));
                if (host is null || !host.Executable)
                {
                    var finding = Finding(relative, "EntryPointAnomaly",
                        host is null
                            ? $"Entry point RVA 0x{pe.EntryPointRva:X} lies outside every section (SizeOfImage 0x{pe.SizeOfImage:X})."
                            : $"Entry point RVA 0x{pe.EntryPointRva:X} lies in non-executable section '{host.Name}' (characteristics 0x{host.Characteristics:X8}).");
                    if (robloxSigned) ctx.Warnings.Add(finding); else ctx.Failures.Add(finding);
                }
            }

            // --- sections: count, names, W+X, entropy ---
            if (pe.Sections.Count > MaxSaneSections)
            {
                ctx.Warnings.Add(Finding(relative, "AbnormalSections",
                    $"{pe.Sections.Count} sections (>{MaxSaneSections}); genuine MSVC-built binaries rarely exceed a dozen, packers/protectors add many."));
            }

            var oddNames = pe.Sections.Where(s => !IsPlausibleSectionName(s.Name))
                .Select(s => $"'{PrintableName(s.Name)}'").ToList();
            if (oddNames.Count > 0)
            {
                ctx.Warnings.Add(Finding(relative, "AbnormalSections",
                    $"Unusual section name(s): {String.Join(", ", oddNames)}. Genuine toolchains use names like .text/.rdata/.data; random-looking names suggest packing or hand-crafted headers."));
            }

            double maxCodeEntropy = 0;
            string maxCodeSection = "";
            foreach (var s in pe.Sections)
            {
                if (s.RawSize == 0 || s.RawPointer >= size)
                    continue;
                double entropy = SectionEntropy(fs, s, size);
                if ((s.Code || s.Executable) && entropy > maxCodeEntropy)
                {
                    maxCodeEntropy = entropy;
                    maxCodeSection = s.Name;
                }

                if (s.Writable && s.Executable)
                {
                    // W+X is what self-modifying/packed code needs.
                    // Warning normally; failure only for
                    // non-Roblox binaries with high entropy, since
                    // the genuine client's anti-cheat may legitimately
                    // ship W+X regions.
                    bool strong = entropy > HighEntropy && !robloxSigned &&
                                  !ctx.IsMicrosoftSigned(fullPath);
                    var finding = Finding(relative, "WritableExecutableSection",
                        $"Section '{PrintableName(s.Name)}' is writable+executable (characteristics 0x{s.Characteristics:X8}), entropy {entropy:F2} bits/byte over {Math.Min(s.RawSize, 1024 * 1024)} sampled bytes.");
                    if (strong) ctx.Failures.Add(finding); else ctx.Warnings.Add(finding);
                }
            }

            // --- packed-looking code ---
            // Entropy >7.2 in code with a tiny import table is the
            // classic packed stub. Alone: warning (compressed
            // resources/anti-cheat can look like this). Failure
            // only combined with unsigned + injection imports,
            // which no genuine component presents.
            if (maxCodeEntropy > HighEntropy && pe.ImportedFunctions.Count < 20)
            {
                bool injection = HasInjectionImports(pe.ImportedFunctions);
                bool unsigned = !robloxSigned && !ctx.HasAnySigner(fullPath);
                var finding = Finding(relative, "PackedLookingCode",
                    $"Code section '{PrintableName(maxCodeSection)}' entropy {maxCodeEntropy:F2} bits/byte (>7.2) with only {pe.ImportedFunctions.Count} imported function(s) from {pe.ImportedDllCount} DLL(s); consistent with a packed/encrypted payload.");
                if (unsigned && injection) ctx.Failures.Add(finding); else ctx.Warnings.Add(finding);
            }

            // --- TLS callbacks ---
            // Legitimate in some runtimes, but also a pre-entrypoint
            // execution trick. Warning; failure only when the
            // binary has no signer at all (Microsoft/Roblox-signed
            // TLS users are known-legitimate).
            // A TLS *directory* alone is common (thread-local
            // variables); only a non-empty callback array is the
            // early-execution signal.
            if (pe.TlsCallbackCount > 0)
            {
                bool unsigned = !robloxSigned && !ctx.HasAnySigner(fullPath);
                var finding = Finding(relative, "TlsCallbacksPresent",
                    $"{pe.TlsCallbackCount} TLS callback(s) registered (TLS directory RVA 0x{pe.TlsDirRva:X}); TLS callbacks run before the entry point and are a known early-execution trick.");
                if (unsigned) ctx.Failures.Add(finding); else ctx.Warnings.Add(finding);
            }

            // --- timestamp ---
            // Warning only, always: reproducible builds zero or
            // clamp this field, and old genuine builds predate
            // any sane lower bound we could pick beyond 2000.
            if (pe.Timestamp == 0)
            {
                ctx.Warnings.Add(Finding(relative, "PeTimestampAnomaly",
                    "PE timestamp is zero (reproducible-build style or stripped header)."));
            }
            else
            {
                var stamp = DateTimeOffset.FromUnixTimeSeconds(pe.Timestamp);
                if (stamp > DateTimeOffset.UtcNow.AddDays(2) || stamp.Year < 2000)
                {
                    ctx.Warnings.Add(Finding(relative, "PeTimestampAnomaly",
                        $"PE timestamp {stamp:yyyy-MM-dd} is {(stamp.Year < 2000 ? "before 2000" : "in the future")}; genuine builds carry a plausible link time or a reproducible-build clamp."));
                }
            }

            // --- optional-header checksum ---
            // Warning only: many genuine binaries carry 0 or a
            // stale value. Only checked when non-zero.
            if (pe.Checksum != 0)
            {
                uint computed = ComputePeChecksum(fs, size, pe.ChecksumFieldOffset);
                if (computed != pe.Checksum)
                {
                    ctx.Warnings.Add(Finding(relative, "ChecksumMismatch",
                        $"Optional-header checksum 0x{pe.Checksum:X8} does not match computed 0x{computed:X8}; the file was modified after linking or the field was never maintained."));
                }
            }
        }

        private static bool IsPlausibleSectionName(string name)
        {
            if (name.Length == 0)
                return false;
            // Standard toolchain names, including the less common
            // MSVC/LLVM ones (.00cfg, .gxfg, .retplne, .voltbl,
            // .fptable) and driver-style INIT/PAGE.
            string[] known = { ".text", ".rdata", ".data", ".pdata", ".rsrc", ".reloc", ".idata",
                ".edata", ".tls", ".debug", ".bss", ".CRT", ".00cfg", ".gxfg", ".retplne",
                ".voltbl", ".fptable", ".textbss", ".didat", ".sdata", ".srdata", ".xdata",
                "INIT", "PAGE", ".rodata", ".bss", ".comment", ".note" };
            if (known.Contains(name, StringComparer.OrdinalIgnoreCase))
                return true;
            // Otherwise require printable, identifier-like text.
            // Random packer names (high-entropy 8-char strings,
            // non-printables) fail the vowel/shape sanity below.
            if (name.Any(c => c < 0x20 || c > 0x7E))
                return false;
            if (!name.All(c => Char.IsLetterOrDigit(c) || c is '.' or '_' or '$' or '-'))
                return false;
            string trimmed = name.TrimStart('.');
            if (trimmed.Length >= 6)
            {
                int vowels = trimmed.Count(c => "aeiouAEIOU".Contains(c));
                int digits = trimmed.Count(Char.IsDigit);
                if (vowels == 0 && digits < trimmed.Length / 2)
                    return false;
            }
            return true;
        }

        private static string PrintableName(string name) =>
            new(name.Select(c => c is >= (char)0x20 and <= (char)0x7E ? c : '?').ToArray());

        private static string? SniffOverlay(FileStream fs, List<(long Offset, long Length)> regions)
        {
            foreach (var (offset, length) in regions)
            {
                if (length < 2)
                    continue;
                long sample = Math.Min(length, 256 * 1024);
                byte[] buf = ReadAt(fs, offset, (int)sample);
                // Embedded PE anywhere in the sampled overlay.
                for (int i = 0; i + 1 < buf.Length; i++)
                {
                    if (buf[i] == (byte)'M' && buf[i + 1] == (byte)'Z' &&
                        i + 0x40 <= buf.Length)
                    {
                        uint peOff = BitConverter.ToUInt32(buf, i + 0x3C);
                        if (peOff > 0 && peOff < 4096 && i + peOff + 4 <= buf.Length &&
                            buf[i + peOff] == (byte)'P' && buf[i + peOff + 1] == (byte)'E')
                            return $"an embedded PE image at overlay offset {offset + i}";
                    }
                }
                string head = Encoding.ASCII.GetString(buf, 0, Math.Min(buf.Length, 512));
                string trimmed = head.TrimStart(' ', '\t', '\r', '\n', '\uFEFF');
                if (trimmed.StartsWith("#!") || trimmed.StartsWith("<?php") ||
                    trimmed.StartsWith("<script", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("@echo", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("powershell", StringComparison.OrdinalIgnoreCase))
                    return "script content at the start of the overlay";
            }
            return null;
        }

        private static double SectionEntropy(FileStream fs, SectionInfo s, long fileSize)
        {
            long available = Math.Min(s.RawSize, Math.Max(0, fileSize - s.RawPointer));
            int sample = (int)Math.Min(available, 1024 * 1024);
            if (sample <= 0)
                return 0;
            byte[] buf = ReadAt(fs, s.RawPointer, sample);
            var counts = new long[256];
            foreach (byte b in buf)
                counts[b]++;
            double entropy = 0;
            foreach (long c in counts)
            {
                if (c == 0) continue;
                double p = (double)c / buf.Length;
                entropy -= p * Math.Log2(p);
            }
            return entropy;
        }

        private static uint ComputePeChecksum(FileStream fs, long size, long checksumFieldOffset)
        {
            // Standard PE checksum: sum 32-bit words with carry
            // folding, checksum field treated as zero, plus length.
            ulong sum = 0;
            var buffer = new byte[64 * 1024];
            fs.Position = 0;
            long remaining = size;
            long position = 0;
            while (remaining > 0)
            {
                int want = (int)Math.Min(buffer.Length, remaining);
                int read = fs.Read(buffer, 0, want);
                if (read <= 0)
                    break;
                for (int i = 0; i < read; i += 4)
                {
                    uint word = 0;
                    for (int j = 0; j < 4 && i + j < read; j++)
                    {
                        long abs = position + i + j;
                        byte b = abs >= checksumFieldOffset && abs < checksumFieldOffset + 4
                            ? (byte)0 : buffer[i + j];
                        word |= (uint)b << (8 * j);
                    }
                    sum += word;
                    sum = (sum & 0xFFFFFFFF) + (sum >> 32);
                }
                position += read;
                remaining -= read;
            }
            sum = (sum & 0xFFFF) + (sum >> 16);
            sum += sum >> 16;
            sum &= 0xFFFF;
            return (uint)(sum + (ulong)size);
        }

        // ---- (b) import combinations ------------------------------

        private static bool HasInjectionImports(List<string> imports)
        {
            string[] injection = { "VirtualAllocEx", "WriteProcessMemory", "CreateRemoteThread",
                "NtUnmapViewOfSection", "QueueUserAPC", "SetThreadContext", "NtCreateThreadEx",
                "RtlCreateUserThread" };
            return imports.Any(i => injection.Contains(i, StringComparer.OrdinalIgnoreCase));
        }

        private static void CheckImports(Context ctx, string fullPath, string relative,
            PeInfo pe, bool robloxSigned)
        {
            var imports = new HashSet<string>(pe.ImportedFunctions, StringComparer.OrdinalIgnoreCase);
            bool microsoftSigned = false;
            bool microsoftChecked = false;
            bool MicrosoftSigned()
            {
                if (!microsoftChecked)
                {
                    microsoftSigned = ctx.IsMicrosoftSigned(fullPath);
                    microsoftChecked = true;
                }
                return microsoftSigned;
            }

            // Credential access. CredRead/CredEnumerate have no
            // business in a game build component; CryptUnprotectData
            // alone is used by Chromium-family code to decrypt its
            // own cookies, so alone it is only a warning.
            bool credRead = imports.Contains("CredReadW") || imports.Contains("CredReadA") ||
                            imports.Contains("CredEnumerateW") || imports.Contains("CredEnumerateA");
            bool dpapi = imports.Contains("CryptUnprotectData");
            if (credRead || (dpapi && imports.Contains("CryptProtectData") && HasInjectionImports(pe.ImportedFunctions)))
            {
                var finding = Finding(relative, "CredentialAccessImports",
                    $"Imports credential-store access ({String.Join(", ", pe.ImportedFunctions.Where(f => f.StartsWith("Cred", StringComparison.OrdinalIgnoreCase) || f.Contains("CryptUnprotect", StringComparison.OrdinalIgnoreCase)).Distinct())}); no genuine Roblox build component reads the Windows credential store.");
                if (!robloxSigned && !MicrosoftSigned()) ctx.Failures.Add(finding);
                else ctx.Warnings.Add(finding);
            }
            else if (dpapi && !robloxSigned)
            {
                ctx.Warnings.Add(Finding(relative, "CredentialAccessImports",
                    "Imports CryptUnprotectData (DPAPI decryption) outside a Roblox-signed binary; legitimate for Chromium-family cookie stores, also the browser-stealer primitive. Report-only on its own."));
            }

            // Keylogging: a global hook plus key-state polling is
            // the textbook combination. Either alone is common in
            // legitimate input code, so only the pair flags.
            bool hook = imports.Contains("SetWindowsHookExW") || imports.Contains("SetWindowsHookExA");
            bool keyState = imports.Contains("GetAsyncKeyState") || imports.Contains("GetKeyState") ||
                            imports.Contains("GetKeyboardState");
            if (hook && keyState)
            {
                var finding = Finding(relative, "KeyloggingImports",
                    "Imports SetWindowsHookEx together with GetAsyncKeyState/GetKeyState -- the classic global keylogging combination.");
                if (!robloxSigned && !MicrosoftSigned()) ctx.Failures.Add(finding);
                else ctx.Warnings.Add(finding);
            }

            // Screenshot capture: BitBlt+GetDC is weak on its own
            // (any GDI code), so warning; it only hardens via the
            // exfiltration-endpoint combination in ScanStrings.
            bool bitblt = imports.Contains("BitBlt") || imports.Contains("StretchBlt");
            bool getdc = imports.Contains("GetDC") || imports.Contains("GetWindowDC");
            if (bitblt && getdc && !robloxSigned)
            {
                ctx.Warnings.Add(Finding(relative, "StealerIndicator",
                    "Imports BitBlt together with GetDC/GetWindowDC (screen-capture capable) outside a Roblox-signed binary. Report-only unless paired with an exfiltration endpoint."));
            }
        }

        // ---- (c) string indicators --------------------------------

        private static void ScanStrings(Context ctx, string fullPath, string relative,
            byte[] raw, bool robloxSigned, bool isTextFile, bool injectionImports)
        {
            if (raw.Length == 0)
                return;

            // One ASCII-lowercased copy serves both ASCII and
            // UTF-16LE pattern searches (lowercasing touches only
            // A-Z bytes; UTF-16LE high bytes are 0x00 and pass
            // through unchanged).
            var lowered = new byte[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                byte b = raw[i];
                lowered[i] = b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;
            }

            bool Contains(string pattern)
            {
                byte[] ascii = Encoding.ASCII.GetBytes(pattern);
                if (lowered.AsSpan().IndexOf(ascii) >= 0)
                    return true;
                byte[] utf16 = Encoding.Unicode.GetBytes(pattern);
                return lowered.AsSpan().IndexOf(utf16) >= 0;
            }

            // Hard exfiltration endpoints: a Discord webhook or a
            // Telegram bot endpoint inside a build component is
            // where stolen data goes. Failure outside Roblox-signed
            // files; warning even inside one (it should not be
            // there, but the signature vouched for the bytes).
            string? endpoint = null;
            if (Contains("discord.com/api/webhooks/") || Contains("discordapp.com/api/webhooks/"))
                endpoint = "a Discord webhook URL (discord.com/api/webhooks/)";
            else if (Contains("api.telegram.org/bot"))
                endpoint = "a Telegram bot API endpoint (api.telegram.org/bot)";

            if (endpoint is not null)
            {
                var finding = Finding(relative, "ExfiltrationEndpoint",
                    $"Contains {endpoint}; genuine Roblox build components do not post to chat webhooks/bots, stealers do.");
                if (!robloxSigned && (isTextFile || !ctx.IsMicrosoftSigned(fullPath)))
                    ctx.Failures.Add(finding);
                else
                    ctx.Warnings.Add(finding);
            }

            // Payload-hosting URLs: warning alone (legitimate
            // update/config fetches exist), failure when combined
            // with process-injection imports in a non-Roblox binary
            // (download-and-inject shape).
            string? payloadHost = null;
            if (Contains("pastebin.com/raw"))
                payloadHost = "pastebin.com/raw";
            else if (Contains("raw.githubusercontent.com"))
                payloadHost = "raw.githubusercontent.com";

            if (payloadHost is not null && !robloxSigned)
            {
                var finding = Finding(relative, "ExfiltrationEndpoint",
                    $"Contains a {payloadHost} URL outside a Roblox-signed binary{(injectionImports ? ", combined with process-injection imports (download-and-inject shape)" : "")}.");
                if (injectionImports && !isTextFile) ctx.Failures.Add(finding);
                else ctx.Warnings.Add(finding);
            }

            if (robloxSigned || isTextFile)
                return;

            // Stealer markers, non-Roblox binaries only. The
            // session-cookie name: the genuine client contains it,
            // third-party libraries in the tree have no reason to.
            if (Contains(".roblosecurity"))
            {
                ctx.Failures.Add(Finding(relative, "StealerIndicator",
                    "Contains the .ROBLOSECURITY session-cookie name outside a Roblox-signed binary; that string belongs to the genuine client, and to cookie stealers."));
            }

            // Browser credential-store paths: both halves of the
            // Chromium "Login Data" + "Local State" pair together
            // is the stealer signature; one alone is too noisy.
            bool loginData = Contains("login data");
            bool localState = Contains("local state");
            if (loginData && localState)
            {
                ctx.Failures.Add(Finding(relative, "StealerIndicator",
                    "Contains both Chromium credential-store paths ('Login Data' and 'Local State') outside a Roblox-signed binary; the standard browser-password theft pair."));
            }
            else if (Contains("local storage\\leveldb") && Contains("discord"))
            {
                ctx.Warnings.Add(Finding(relative, "StealerIndicator",
                    "References Discord's Local Storage leveldb outside a Roblox-signed binary; token grabbers read exactly that store."));
            }
        }

        // ---- (e) alternate data streams ---------------------------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Win32FindStreamData
        {
            public long StreamSize;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
            public string StreamName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstStreamW(string fileName, int infoLevel,
            out Win32FindStreamData data, int flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextStreamW(IntPtr handle, out Win32FindStreamData data);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr handle);

        private static void CheckAlternateDataStreams(Context ctx, string fullPath, string relative)
        {
            // NTFS ADS: payloads hide in "file.txt:hidden.exe".
            // Zone.Identifier is the mark-of-the-web every browser
            // download gets -- warning only. Any other named stream
            // on a staged build file is a failure: genuine Roblox
            // distribution does not use ADS.
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = FindFirstStreamW(fullPath, 0, out Win32FindStreamData data, 0);
                if (handle == new IntPtr(-1))
                    return; // no streams / not NTFS / inaccessible

                do
                {
                    string stream = data.StreamName ?? "";
                    // "::$DATA" is the unnamed main stream.
                    if (stream.Length == 0 || stream == "::$DATA")
                        continue;
                    if (stream.Equals(":Zone.Identifier:$DATA", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Warnings.Add(Finding(relative, "AlternateDataStream",
                            "Carries a Zone.Identifier mark-of-the-web stream; expected on browser downloads, noted for provenance."));
                    }
                    else
                    {
                        ctx.Failures.Add(Finding(relative, "AlternateDataStream",
                            $"Carries alternate data stream '{stream}' ({data.StreamSize} bytes); genuine Roblox builds do not use NTFS alternate data streams, payload hiders do."));
                    }
                }
                while (FindNextStreamW(handle, out data));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"ADS enumeration failed for '{relative}': {ex.Message}");
            }
            finally
            {
                if (handle != IntPtr.Zero && handle != new IntPtr(-1))
                    FindClose(handle);
            }
        }

        // ---- defensive PE parser ----------------------------------
        // Every offset is bounds-checked against the real file
        // size; malformed input yields null + a reason, never an
        // exception or an out-of-range read.

        private static byte[] ReadAt(FileStream fs, long offset, int count)
        {
            if (offset < 0 || count <= 0 || offset >= fs.Length)
                return Array.Empty<byte>();
            int toRead = (int)Math.Min(count, fs.Length - offset);
            var buffer = new byte[toRead];
            fs.Position = offset;
            int done = 0;
            while (done < toRead)
            {
                int read = fs.Read(buffer, done, toRead - done);
                if (read <= 0)
                    break;
                done += read;
            }
            if (done != toRead)
                Array.Resize(ref buffer, done);
            return buffer;
        }

        private static PeInfo? TryParsePe(FileStream fs, long size, out string? error)
        {
            error = null;
            byte[] dos = ReadAt(fs, 0, 0x40);
            if (dos.Length < 0x40 || dos[0] != (byte)'M' || dos[1] != (byte)'Z')
            {
                error = "missing MZ signature";
                return null;
            }

            uint peOffset = BitConverter.ToUInt32(dos, 0x3C);
            if (peOffset < 0x40 || peOffset > 16 * 1024 * 1024 || peOffset + 24 > size)
            {
                error = $"implausible PE header offset 0x{peOffset:X}";
                return null;
            }

            byte[] coff = ReadAt(fs, peOffset, 24);
            if (coff.Length < 24 || coff[0] != (byte)'P' || coff[1] != (byte)'E' ||
                coff[2] != 0 || coff[3] != 0)
            {
                error = "missing PE signature";
                return null;
            }

            var pe = new PeInfo
            {
                Machine = BitConverter.ToUInt16(coff, 4),
                Timestamp = BitConverter.ToUInt32(coff, 8),
            };
            ushort sectionCount = BitConverter.ToUInt16(coff, 6);
            ushort optionalSize = BitConverter.ToUInt16(coff, 20);
            ushort characteristics = BitConverter.ToUInt16(coff, 22);
            pe.IsDll = (characteristics & 0x2000) != 0;

            if (sectionCount > 96)
            {
                error = $"implausible section count {sectionCount}";
                return null;
            }

            long optionalOffset = peOffset + 24;
            byte[] optional = ReadAt(fs, optionalOffset, Math.Min((int)optionalSize, 1024));
            if (optional.Length < 96)
            {
                error = "truncated optional header";
                return null;
            }

            ushort magic = BitConverter.ToUInt16(optional, 0);
            pe.Is64Bit = magic == 0x20B;
            if (!pe.Is64Bit && magic != 0x10B)
            {
                error = $"unknown optional-header magic 0x{magic:X}";
                return null;
            }

            pe.EntryPointRva = BitConverter.ToUInt32(optional, 16);
            pe.ImageBase = pe.Is64Bit ? BitConverter.ToUInt64(optional, 24)
                                      : BitConverter.ToUInt32(optional, 28);
            pe.SizeOfImage = BitConverter.ToUInt32(optional, 56);
            pe.Checksum = BitConverter.ToUInt32(optional, 64);
            pe.ChecksumFieldOffset = optionalOffset + 64;

            int dirBase = pe.Is64Bit ? 112 : 96;
            uint DirRva(int index)
            {
                int at = dirBase + index * 8;
                return at + 8 <= optional.Length ? BitConverter.ToUInt32(optional, at) : 0;
            }
            uint DirSize(int index)
            {
                int at = dirBase + index * 8;
                return at + 8 <= optional.Length ? BitConverter.ToUInt32(optional, at + 4) : 0;
            }

            pe.ImportDirRva = DirRva(1);
            pe.TlsDirRva = DirRva(9);
            // Certificate table: the one directory whose "RVA" is
            // actually a file offset.
            pe.CertTableOffset = DirRva(4);
            pe.CertTableSize = DirSize(4);
            if (pe.CertTableOffset > size || pe.CertTableSize > size)
            {
                pe.CertTableOffset = 0;
                pe.CertTableSize = 0;
            }

            long sectionTableOffset = optionalOffset + optionalSize;
            for (int i = 0; i < sectionCount; i++)
            {
                byte[] raw = ReadAt(fs, sectionTableOffset + i * 40, 40);
                if (raw.Length < 40)
                {
                    error = "truncated section table";
                    return null;
                }
                string name = Encoding.ASCII.GetString(raw, 0, 8).TrimEnd('\0');
                pe.Sections.Add(new SectionInfo
                {
                    Name = name,
                    VirtualSize = BitConverter.ToUInt32(raw, 8),
                    VirtualAddress = BitConverter.ToUInt32(raw, 12),
                    RawSize = BitConverter.ToUInt32(raw, 16),
                    RawPointer = BitConverter.ToUInt32(raw, 20),
                    Characteristics = BitConverter.ToUInt32(raw, 36),
                });
            }

            ParseImports(fs, size, pe);
            pe.TlsCallbackCount = CountTlsCallbacks(fs, pe);
            return pe;
        }

        private static long RvaToOffset(PeInfo pe, uint rva)
        {
            foreach (var s in pe.Sections)
            {
                uint span = Math.Max(s.VirtualSize, s.RawSize);
                if (rva >= s.VirtualAddress && rva < s.VirtualAddress + span)
                    return (long)s.RawPointer + (rva - s.VirtualAddress);
            }
            return -1;
        }

        private static string ReadCString(FileStream fs, long offset, int maxLength)
        {
            byte[] buf = ReadAt(fs, offset, maxLength);
            int end = Array.IndexOf(buf, (byte)0);
            if (end < 0)
                end = buf.Length;
            return Encoding.ASCII.GetString(buf, 0, end);
        }

        private static int CountTlsCallbacks(FileStream fs, PeInfo pe)
        {
            if (pe.TlsDirRva == 0)
                return 0;
            long tlsOffset = RvaToOffset(pe, pe.TlsDirRva);
            if (tlsOffset < 0)
                return 0;
            // IMAGE_TLS_DIRECTORY: AddressOfCallBacks is at +24
            // (PE32+, 8-byte VA) or +12 (PE32, 4-byte VA).
            byte[] raw = ReadAt(fs, tlsOffset, pe.Is64Bit ? 40 : 24);
            if (raw.Length < (pe.Is64Bit ? 32 : 16))
                return 0;
            ulong callbacksVa = pe.Is64Bit ? BitConverter.ToUInt64(raw, 24)
                                           : BitConverter.ToUInt32(raw, 12);
            if (callbacksVa <= pe.ImageBase)
                return 0;
            long callbacksOffset = RvaToOffset(pe, (uint)(callbacksVa - pe.ImageBase));
            if (callbacksOffset < 0)
                return 0;
            int ptrSize = pe.Is64Bit ? 8 : 4;
            int count = 0;
            for (int i = 0; i < 64; i++)
            {
                byte[] entry = ReadAt(fs, callbacksOffset + (long)i * ptrSize, ptrSize);
                if (entry.Length < ptrSize)
                    break;
                ulong value = pe.Is64Bit ? BitConverter.ToUInt64(entry, 0)
                                         : BitConverter.ToUInt32(entry, 0);
                if (value == 0)
                    break;
                count++;
            }
            return count;
        }

        private static void ParseImports(FileStream fs, long size, PeInfo pe)
        {
            if (pe.ImportDirRva == 0)
                return;
            long descriptorOffset = RvaToOffset(pe, pe.ImportDirRva);
            if (descriptorOffset < 0)
                return;

            // Caps keep a hostile header from turning the parser
            // into a memory/CPU sink; genuine binaries stay far
            // below all of them.
            for (int dllIndex = 0; dllIndex < 256; dllIndex++)
            {
                byte[] desc = ReadAt(fs, descriptorOffset + dllIndex * 20, 20);
                if (desc.Length < 20)
                    return;
                uint originalFirstThunk = BitConverter.ToUInt32(desc, 0);
                uint nameRva = BitConverter.ToUInt32(desc, 12);
                uint firstThunk = BitConverter.ToUInt32(desc, 16);
                if (originalFirstThunk == 0 && nameRva == 0 && firstThunk == 0)
                    return;

                pe.ImportedDllCount++;
                uint thunkRva = originalFirstThunk != 0 ? originalFirstThunk : firstThunk;
                long thunkOffset = RvaToOffset(pe, thunkRva);
                if (thunkOffset < 0)
                    continue;

                int thunkSize = pe.Is64Bit ? 8 : 4;
                ulong ordinalFlag = pe.Is64Bit ? 0x8000000000000000UL : 0x80000000UL;
                for (int i = 0; i < 4096 && pe.ImportedFunctions.Count < 8192; i++)
                {
                    byte[] raw = ReadAt(fs, thunkOffset + (long)i * thunkSize, thunkSize);
                    if (raw.Length < thunkSize)
                        break;
                    ulong value = pe.Is64Bit ? BitConverter.ToUInt64(raw, 0)
                                             : BitConverter.ToUInt32(raw, 0);
                    if (value == 0)
                        break;
                    if ((value & ordinalFlag) != 0)
                        continue; // import by ordinal: no name to judge
                    long nameOffset = RvaToOffset(pe, (uint)(value & 0x7FFFFFFF));
                    if (nameOffset < 0 || nameOffset + 2 > size)
                        continue;
                    string function = ReadCString(fs, nameOffset + 2, 256);
                    if (function.Length > 0)
                        pe.ImportedFunctions.Add(function);
                }
            }
        }
    }
}
