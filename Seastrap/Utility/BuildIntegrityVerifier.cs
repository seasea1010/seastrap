using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>One verification layer of <see cref="BuildIntegrityVerifier"/>.</summary>
    public enum IntegrityLayer
    {
        Authenticode,
        PeAnomaly,
        HashPin,
        Defender,
        VirusTotal
    }

    public enum IntegrityVerdict
    {
        Passed,
        Failed,
        Skipped
    }

    /// <summary>
    /// A single problem (or, for warning-class reason codes such
    /// as CertThumbprintChanged, a single observation) found in
    /// a build. <paramref name="RelativePath"/> is relative to
    /// the build root with backslashes ("." for the root itself).
    /// <paramref name="ReasonCode"/> is the stable machine code
    /// the UI maps to Japanese; <paramref name="Detail"/> is
    /// human-readable English technical detail shown as a
    /// supplement. Never put secrets in either.
    /// </summary>
    public sealed record IntegrityFinding(IntegrityLayer Layer, string RelativePath, string ReasonCode, string Detail);

    public sealed record IntegrityLayerResult(IntegrityLayer Layer, IntegrityVerdict Verdict, string SummaryCode, int FilesChecked, string Detail);

    public sealed class IntegrityReport
    {
        public string VersionGuid { get; set; } = "";
        public DateTimeOffset CheckedAt { get; set; }
        public List<IntegrityLayerResult> Layers { get; set; } = new();
        public List<IntegrityFinding> Findings { get; set; } = new();

        /// <summary>
        /// True only when every layer ran (or was legitimately
        /// skipped as unavailable) and none failed. An empty
        /// layer list never passes: fail closed.
        /// </summary>
        public bool Passed => Layers.Count > 0 && Layers.All(layer => layer.Verdict != IntegrityVerdict.Failed);
    }

    /// <summary>
    /// Full integrity verification of one Roblox version folder,
    /// used before Tide trusts a build that did not come straight
    /// from the Roblox CDN (community archives, downgrades,
    /// re-verification of an installed folder).
    ///
    /// Layers, in order:
    ///  1. Authenticode - every binary in the tree must carry a
    ///     publicly trusted signature; Roblox binaries must be
    ///     ROBLOX CORPORATION, system-named DLLs must be
    ///     Microsoft, everything else any trusted publisher,
    ///     with a small documented exception list for vendor
    ///     redistributables that genuinely ship unsigned.
    ///  2. PeAnomaly - scripts, double extensions, disguised
    ///     executables, binaries in content folders, suspicious
    ///     import combinations, plus the merged heuristic /
    ///     rule / resource / deep-PE / fuzzy-hash / inventory /
    ///     stealer-domain checks.
    ///  3. HashPin - per-file SHA-256 pins from the first
    ///     verified copy of this GUID, certificate thumbprint
    ///     pins (warning-class) and the known-bad hash denylist.
    ///  4. Defender - Microsoft Defender scan, with ClamAV
    ///     alongside when available.
    ///  5. VirusTotal - hash reputation lookups (VirusTotal,
    ///     keyless reputation, extra reputation) for the player
    ///     executable, root executables and anything earlier
    ///     layers flagged.
    ///
    /// Fail closed throughout: an exception inside a layer is a
    /// Failed layer, except Defender/ClamAV/reputation
    /// unavailability, which is Skipped (the other layers still
    /// apply) and logged loudly. Every layer runs even when an
    /// earlier one failed, so a quarantine report carries all
    /// the evidence, unless the root cannot even be enumerated.
    /// Hash pins (and fuzzy hashes) are only learned when the
    /// overall report passed: pinning a bad build would bless it.
    /// </summary>
    public static class BuildIntegrityVerifier
    {
        private const string LOG_IDENT = "BuildIntegrityVerifier";

        private sealed class Context
        {
            public string Root = "";
            public string VersionGuid = "";
            public List<string> AllFiles = new();
            public List<IntegrityFinding> Findings = new();

            // Relative paths verified ROBLOX CORPORATION-signed in
            // layer 1; heuristics use this to exempt genuine
            // Hyperion behaviour (process manipulation, string
            // indicators) that would be damning in anything else.
            public HashSet<string> RobloxSigned = new(StringComparer.OrdinalIgnoreCase);

            // Relative paths earlier layers flagged (unsigned,
            // anomalous, failed): priority candidates for the
            // reputation lookups in layer 5.
            public List<string> Flagged = new();
            public HashSet<string> FlaggedSet = new(StringComparer.OrdinalIgnoreCase);

            public IntegrityFinding? SelfFinding;
            public string SelfWarning = "";

            public void Flag(string relativePath)
            {
                if (FlaggedSet.Add(relativePath))
                    Flagged.Add(relativePath);
            }

            public string Relative(string fullPath)
                => Path.GetRelativePath(Root, fullPath).Replace('/', '\\');
        }

        public static async Task<IntegrityReport> VerifyAsync(
            string root,
            string versionGuid,
            IProgress<IntegrityLayer>? progress,
            CancellationToken ct,
            string sourceDescription = "",
            bool allowCache = false)
        {
            var report = new IntegrityReport
            {
                VersionGuid = versionGuid,
                CheckedAt = DateTimeOffset.Now
            };

            // Normalise a trailing separator away so root-file
            // detection (directory == root) works however the
            // caller spelled the path. A drive root keeps its
            // separator ("C:\\" must not become "C:").
            string normalizedRoot = root.Length > 3
                ? root.TrimEnd('\\', '/')
                : root;

            var ctx = new Context { Root = normalizedRoot, VersionGuid = versionGuid };

            App.Logger.WriteLine(LOG_IDENT, $"Verifying build {versionGuid} at '{root}' (source: {(String.IsNullOrEmpty(sourceDescription) ? "unspecified" : sourceDescription)})");

            // A tampered Tide must not vouch for anything: check
            // ourselves before trusting (or caching) any result.
            CheckSelfIntegrity(ctx);

            if (allowCache && ctx.SelfFinding is null
                && TryGetCachedReport(versionGuid, normalizedRoot, out IntegrityReport? cached)
                && cached is not null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Cache hit for {versionGuid}; returning the stored report without re-running layers");
                IntegrityReport cachedReport = CloneWithCacheNote(cached);
                AppendAuditLog(cachedReport, sourceDescription);
                return cachedReport;
            }

            bool enumerated = TryEnumerate(ctx, out string enumerationError);

            if (!enumerated)
            {
                // Nothing can be verified about a tree we cannot
                // even list. Layers 1-3 fail, 4-5 are skipped as
                // unavailable, and the report as a whole fails.
                App.Logger.WriteLine(LOG_IDENT, $"Cannot enumerate '{root}': {enumerationError}; failing closed");

                report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.Authenticode, IntegrityVerdict.Failed,
                    "RootUnreadable", 0, $"Build folder could not be enumerated: {enumerationError}"));
                report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.PeAnomaly, IntegrityVerdict.Failed,
                    "RootUnreadable", 0, $"Build folder could not be enumerated: {enumerationError}"));
                report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.HashPin, IntegrityVerdict.Failed,
                    "RootUnreadable", 0, $"Build folder could not be enumerated: {enumerationError}"));
                report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.Defender, IntegrityVerdict.Skipped,
                    "RootUnreadable", 0, "Skipped: build folder could not be enumerated."));
                report.Layers.Add(new IntegrityLayerResult(IntegrityLayer.VirusTotal, IntegrityVerdict.Skipped,
                    "RootUnreadable", 0, "Skipped: build folder could not be enumerated."));

                if (ctx.SelfFinding is not null)
                    ctx.Findings.Add(ctx.SelfFinding);

                ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, ".", "LayerCheckFailed",
                    $"Build folder could not be enumerated: {enumerationError}"));

                report.Findings = ctx.Findings;
                LogReport(report);
                AppendAuditLog(report, sourceDescription);
                return report;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Enumerated {ctx.AllFiles.Count} files under '{root}'");

            // CPU/IO-bound layers run off the caller's thread so
            // hashing and signature checks over hundreds of files
            // never hang the UI. Progress is reported before each
            // layer starts.
            report.Layers.Add(await RunLayerAsync(IntegrityLayer.Authenticode, progress, ctx, ct,
                () => Task.Run(() => CheckAuthenticode(ctx, ct), ct)));
            report.Layers.Add(await RunLayerAsync(IntegrityLayer.PeAnomaly, progress, ctx, ct,
                () => Task.Run(() => CheckPeAnomalies(ctx, ct), ct)));
            report.Layers.Add(await RunLayerAsync(IntegrityLayer.HashPin, progress, ctx, ct,
                () => Task.Run(() => CheckHashPins(ctx, ct), ct)));
            report.Layers.Add(await RunLayerAsync(IntegrityLayer.Defender, progress, ctx, ct,
                () => CheckDefenderAsync(ctx, ct)));
            report.Layers.Add(await RunLayerAsync(IntegrityLayer.VirusTotal, progress, ctx, ct,
                () => CheckReputationAsync(ctx, ct)));

            report.Findings = ctx.Findings;

            if (report.Passed)
            {
                // Only a fully passing build earns pins: the next
                // copy of this GUID must match this one file for
                // file. A pinning failure does not retroactively
                // fail this build, but it is logged loudly and
                // noted on the HashPin layer.
                try
                {
                    VerifiedBuildPins.Pin(versionGuid, normalizedRoot);
                    App.Logger.WriteLine(LOG_IDENT, $"Pinned verified build {versionGuid}");
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"WARNING: could not pin verified build {versionGuid}; the next copy will not be pin-checked against this one");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    AppendLayerDetail(report, IntegrityLayer.HashPin,
                        "Pinning this verified build failed; see log.");
                }

                try
                {
                    CertThumbprintPins.PinCurrent(normalizedRoot);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "WARNING: could not pin certificate thumbprints for the verified build");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                try
                {
                    FuzzyHash.Learn(normalizedRoot, versionGuid);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"WARNING: could not learn fuzzy hashes for {versionGuid}");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                StoreCachedReport(report, versionGuid, normalizedRoot);
            }

            LogReport(report);
            AppendAuditLog(report, sourceDescription);
            return report;
        }

        private static async Task<IntegrityLayerResult> RunLayerAsync(
            IntegrityLayer layer,
            IProgress<IntegrityLayer>? progress,
            Context ctx,
            CancellationToken ct,
            Func<Task<IntegrityLayerResult>> run)
        {
            progress?.Report(layer);

            int findingsBefore = ctx.Findings.Count;

            try
            {
                IntegrityLayerResult result = await run();
                LogLayer(result, ctx.Findings.Skip(findingsBefore));
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancellation is the caller's decision, not a
                // verdict on the build: propagate it. (Layers
                // that treat their own internal timeouts as
                // Skipped handle those themselves.)
                throw;
            }
            catch (Exception ex)
            {
                if (layer is IntegrityLayer.Defender or IntegrityLayer.VirusTotal)
                {
                    // Scanner/reputation unavailability is not
                    // evidence against the build: Skipped, logged
                    // loudly, other layers still apply.
                    App.Logger.WriteLine(LOG_IDENT, $"WARNING: layer {layer} threw and is being SKIPPED as unavailable; the remaining layers still apply");
                    App.Logger.WriteException(LOG_IDENT, ex);

                    var skipped = new IntegrityLayerResult(layer, IntegrityVerdict.Skipped,
                        "LayerUnavailable", 0,
                        $"The {layer} check was unavailable ({ex.GetType().Name}: {ex.Message}); skipped, other layers still apply.");
                    LogLayer(skipped, ctx.Findings.Skip(findingsBefore));
                    return skipped;
                }

                // Fail closed: an exception escaping a core
                // layer is a failure, never a pass.
                App.Logger.WriteLine(LOG_IDENT, $"Layer {layer} threw; failing the layer closed");
                App.Logger.WriteException(LOG_IDENT, ex);

                var finding = new IntegrityFinding(layer, ".", "LayerCheckFailed",
                    $"The {layer} check itself failed ({ex.GetType().Name}: {ex.Message}); the build cannot be vouched for.");
                ctx.Findings.Add(finding);

                var result = new IntegrityLayerResult(layer, IntegrityVerdict.Failed,
                    "LayerCheckFailed", 0, finding.Detail);
                LogLayer(result, ctx.Findings.Skip(findingsBefore));
                return result;
            }
        }

        private static void LogLayer(IntegrityLayerResult result, IEnumerable<IntegrityFinding> findings)
        {
            App.Logger.WriteLine(LOG_IDENT,
                $"Layer {result.Layer}: {result.Verdict} ({result.SummaryCode}, {result.FilesChecked} files checked) - {result.Detail}");

            foreach (IntegrityFinding finding in findings)
                App.Logger.WriteLine(LOG_IDENT, $"  [{finding.ReasonCode}] {finding.RelativePath}: {finding.Detail}");
        }

        private static void LogReport(IntegrityReport report)
        {
            App.Logger.WriteLine(LOG_IDENT,
                $"Build {report.VersionGuid} integrity: {(report.Passed ? "PASSED" : "FAILED")} " +
                $"({report.Layers.Count(l => l.Verdict == IntegrityVerdict.Passed)} passed, " +
                $"{report.Layers.Count(l => l.Verdict == IntegrityVerdict.Failed)} failed, " +
                $"{report.Layers.Count(l => l.Verdict == IntegrityVerdict.Skipped)} skipped, " +
                $"{report.Findings.Count} findings)");
        }

        private static void AppendLayerDetail(IntegrityReport report, IntegrityLayer layer, string note)
        {
            for (int i = 0; i < report.Layers.Count; i++)
            {
                if (report.Layers[i].Layer == layer)
                    report.Layers[i] = report.Layers[i] with { Detail = report.Layers[i].Detail + " " + note };
            }
        }

        private static bool TryEnumerate(Context ctx, out string error)
        {
            error = "";

            try
            {
                if (!Directory.Exists(ctx.Root))
                {
                    error = "folder does not exist";
                    return false;
                }

                // Manual walk, never descending through a
                // junction/symlink: a genuine build tree contains
                // no links, and a planted one would let the
                // verifier hash files outside the build (or miss
                // the real payload behind the link) while the
                // launcher later executes through it. Any link
                // fails the enumeration closed. Hidden/system
                // entries are included for the same reason.
                var files = new List<string>();
                var pending = new Stack<string>();
                pending.Push(ctx.Root);

                while (pending.Count > 0)
                {
                    string current = pending.Pop();

                    foreach (string dir in Directory.EnumerateDirectories(current))
                    {
                        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                        {
                            error = $"linked folder in build tree: {dir}";
                            return false;
                        }

                        pending.Push(dir);
                    }

                    foreach (string file in Directory.EnumerateFiles(current))
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        {
                            error = $"linked file in build tree: {file}";
                            return false;
                        }

                        files.Add(file);

                        if (files.Count > 100_000)
                        {
                            error = "build tree contains implausibly many files";
                            return false;
                        }
                    }
                }

                ctx.AllFiles = files
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return true;
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        // -----------------------------------------------------
        // Self-integrity (before layer 1)
        // -----------------------------------------------------

        private static void CheckSelfIntegrity(Context ctx)
        {
            try
            {
                SelfIntegrityResult self = SelfIntegrity.VerifySelf();

                switch (self.Verdict)
                {
                    case SelfIntegrityVerdict.Mismatch:
                        ctx.SelfFinding = new IntegrityFinding(IntegrityLayer.Authenticode, ".",
                            "SelfIntegrityMismatch",
                            $"Tide's own executable does not match its pinned hash ({self.Detail}); a tampered Tide must not vouch for a build.");
                        App.Logger.WriteLine(LOG_IDENT, $"SELF-INTEGRITY MISMATCH: {self.Detail}; every verification will fail");
                        break;

                    case SelfIntegrityVerdict.Ok:
                    case SelfIntegrityVerdict.FirstRunPinned:
                        App.Logger.WriteLine(LOG_IDENT, $"Self-integrity: {self.Verdict}");
                        break;

                    default:
                        // Unsigned/Error: dev builds and other
                        // unpinned states. Warning only - but it
                        // is surfaced on the Authenticode layer.
                        ctx.SelfWarning = $"Tide self-integrity is {self.Verdict} ({self.Detail}); treating as a warning (development build?).";
                        App.Logger.WriteLine(LOG_IDENT, $"WARNING: {ctx.SelfWarning}");
                        break;
                }
            }
            catch (Exception ex)
            {
                ctx.SelfWarning = $"Tide self-integrity check threw ({ex.GetType().Name}: {ex.Message}); treating as a warning.";
                App.Logger.WriteLine(LOG_IDENT, $"WARNING: {ctx.SelfWarning}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // -----------------------------------------------------
        // Cache + audit log (thin wrappers so the call sites
        // above stay readable)
        // -----------------------------------------------------

        private static bool TryGetCachedReport(string versionGuid, string root, out IntegrityReport? report)
        {
            report = null;

            try
            {
                return IntegrityCheckCache.TryGet(versionGuid, root, out report) && report is not null;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Integrity cache lookup failed; running the full check");
                App.Logger.WriteException(LOG_IDENT, ex);
                report = null;
                return false;
            }
        }

        private static void StoreCachedReport(IntegrityReport report, string versionGuid, string root)
        {
            try
            {
                IntegrityCheckCache.Store(versionGuid, root, report);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not store the integrity report in the cache");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static IntegrityReport CloneWithCacheNote(IntegrityReport cached)
        {
            var clone = new IntegrityReport
            {
                VersionGuid = cached.VersionGuid,
                CheckedAt = cached.CheckedAt,
                Layers = cached.Layers.ToList(),
                Findings = cached.Findings.ToList()
            };

            if (clone.Layers.Count > 0)
            {
                clone.Layers[0] = clone.Layers[0] with
                {
                    Detail = "[cached result - layers were not re-run] " + clone.Layers[0].Detail
                };
            }

            return clone;
        }

        private static void AppendAuditLog(IntegrityReport report, string sourceDescription)
        {
            try
            {
                IntegrityAuditLog.Append(report, sourceDescription);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not append to the integrity audit log");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // -----------------------------------------------------
        // Layer 1: Authenticode (full tree)
        // -----------------------------------------------------

        // Extensions that are loadable/executable code. .node and
        // .pyd are native add-on DLLs under another name; a
        // genuine player build ships neither, so if one appears
        // it must at least be properly signed.
        private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".ocx", ".scr", ".com", ".cpl", ".node", ".pyd"
        };

        // DLL names Windows would happily load from the exe's own
        // folder ahead of System32 (sideloading surface), plus
        // redistributables whose genuine copies are always
        // Microsoft-signed. Replicated and expanded from
        // ArchiveVersionService.SystemDllNames: any of these,
        // anywhere in the tree, must be Microsoft-signed - an
        // unsigned or third-party-signed copy is the classic way
        // to ride along with a genuine signed exe. api-ms-win-*
        // and ext-ms-win-* API-set forwarders are matched by
        // prefix in IsSystemDllName.
        private static readonly HashSet<string> SystemDllNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "advapi32.dll", "avrt.dll", "bcrypt.dll", "bcryptprimitives.dll",
            "cfgmgr32.dll", "combase.dll", "comctl32.dll", "comdlg32.dll",
            "crypt32.dll", "cryptbase.dll", "d2d1.dll", "d3d10.dll",
            "d3d10_1.dll", "d3d10core.dll", "d3d11.dll", "d3d12.dll",
            "d3d9.dll", "dbgcore.dll", "dbghelp.dll", "dcomp.dll",
            "dinput8.dll", "dsound.dll", "dwmapi.dll", "dwrite.dll",
            "dxcore.dll", "dxgi.dll", "evr.dll", "gdi32.dll",
            "gdi32full.dll", "imm32.dll", "iphlpapi.dll", "kernel32.dll",
            "kernelbase.dll", "ksuser.dll", "mf.dll", "mfplat.dll",
            "mfreadwrite.dll", "mmdevapi.dll", "mscoree.dll", "msimg32.dll",
            "msvcrt.dll", "ncrypt.dll", "netapi32.dll", "ntdll.dll",
            "ole32.dll", "oleaut32.dll", "opengl32.dll", "powrprof.dll",
            "profapi.dll", "propsys.dll", "psapi.dll", "rpcrt4.dll",
            "samcli.dll", "sechost.dll", "secur32.dll", "setupapi.dll",
            "shcore.dll", "shell32.dll", "shlwapi.dll", "sspicli.dll",
            "ucrtbase.dll", "uiautomationcore.dll", "user32.dll",
            "userenv.dll", "uxtheme.dll", "version.dll", "wer.dll",
            "windowscodecs.dll", "winhttp.dll", "wininet.dll", "winmm.dll",
            "winsta.dll", "ws2_32.dll", "wtsapi32.dll", "x3daudio1_7.dll",
            "xaudio2_8.dll", "xaudio2_9.dll", "xinput1_2.dll",
            "xinput1_3.dll", "xinput1_4.dll", "xinput9_1_0.dll",

            // redistributables: genuine copies are always
            // Microsoft-signed, so an unsigned replacement is
            // equally a rejection
            "concrt140.dll", "d3dcompiler_43.dll", "d3dcompiler_47.dll",
            "dstorage.dll", "dstoragecore.dll", "dxcompiler.dll",
            "dxil.dll", "gameinputredist.dll", "msvcp140.dll",
            "msvcp140_1.dll", "msvcp140_2.dll", "vcruntime140.dll",
            "vcruntime140_1.dll", "vcruntime140_threads.dll",
            "webview2loader.dll", "winpixeventruntime.dll",
            "xaudio2_9redist.dll"
        };

        private static bool IsSystemDllName(string name)
            => SystemDllNames.Contains(name)
               || name.StartsWith("api-ms-win-", StringComparison.OrdinalIgnoreCase)
               || name.StartsWith("ext-ms-win-", StringComparison.OrdinalIgnoreCase);

        // Documented exceptions: vendor redistributables that
        // genuine Roblox builds ship in the version-folder root
        // and that are commonly distributed unsigned (the vendor
        // redist package carries no Authenticode signature, or
        // Roblox redistributes the bare DLL). Scoped by exact
        // file name AND root location: the same name in a
        // subfolder, or any other unsigned binary, is rejected.
        // An exception excuses ONLY a missing signature - a
        // self-signed, untrusted-chain or hash-mismatched copy
        // is still rejected, and excepted files are always
        // flagged for the reputation lookups in layer 5 and
        // still face the PE-anomaly, Defender and hash-pin
        // layers. Keep this list short and justified; every
        // entry is a hole an attacker could aim at, narrowed to
        // one name in one folder.
        private static readonly HashSet<string> UnsignedRootExceptions = new(StringComparer.OrdinalIgnoreCase)
        {
            // ANGLE (OpenGL ES translation): redistributed bare
            // DLLs are unsigned outside Chrome's signed builds.
            "libEGL.dll",
            "libGLESv2.dll",

            // Khronos Vulkan loader: the LunarG redistributable
            // copy games ship is commonly unsigned.
            "vulkan-1.dll",

            // FMOD audio engine: Firelight's redistributable
            // DLLs are commonly shipped unsigned.
            "fmod.dll",
            "fmodstudio.dll",

            // Valve OpenVR API: the redistributable DLL in game
            // folders is commonly unsigned.
            "openvr_api.dll",

            // Khronos OpenXR loader: redistributable builds are
            // commonly unsigned.
            "openxr_loader.dll",

            // KTX-Software texture library: redistributable
            // builds are unsigned.
            "libktx.dll",

            // SDL2 input/gamepad library: the official binary
            // redistributable is unsigned.
            "SDL2.dll"
        };

        private enum PublisherRequirement
        {
            Roblox,
            Microsoft,
            AnyTrusted
        }

        private static IntegrityLayerResult CheckAuthenticode(Context ctx, CancellationToken ct)
        {
            int failures = 0;
            int checkedCount = 0;
            int exceptionsUsed = 0;
            var publishers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (ctx.SelfFinding is not null)
            {
                ctx.Findings.Add(ctx.SelfFinding);
                failures++;
            }

            string playerExe = Path.Combine(ctx.Root, "RobloxPlayerBeta.exe");
            if (!File.Exists(playerExe))
            {
                ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, "RobloxPlayerBeta.exe",
                    "UnsignedBinary",
                    "RobloxPlayerBeta.exe is missing from the build root; this is not a complete player build."));
                failures++;
            }

            foreach (string file in ctx.AllFiles)
            {
                ct.ThrowIfCancellationRequested();

                string name = Path.GetFileName(file);
                string extension = Path.GetExtension(name);

                if (!BinaryExtensions.Contains(extension))
                    continue;

                checkedCount++;
                string relative = ctx.Relative(file);
                bool isRoot = String.Equals(Path.GetDirectoryName(file), ctx.Root, StringComparison.OrdinalIgnoreCase);

                // Who must have signed this?
                //  - root executables and anything Roblox-named,
                //    anywhere: ROBLOX CORPORATION;
                //  - system-named DLLs, anywhere: Microsoft
                //    (sideloading surface);
                //  - everything else (vendor DLLs, the WebView2
                //    runtime installer in its subfolder, ...):
                //    any publicly trusted publisher.
                PublisherRequirement requirement;
                string[] expectedFragments;

                if ((isRoot && String.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase))
                    || name.StartsWith("Roblox", StringComparison.OrdinalIgnoreCase))
                {
                    requirement = PublisherRequirement.Roblox;
                    expectedFragments = new[] { "ROBLOX CORPORATION" };
                }
                else if (IsSystemDllName(name))
                {
                    requirement = PublisherRequirement.Microsoft;
                    expectedFragments = new[] { "MICROSOFT CORPORATION", "MICROSOFT WINDOWS" };
                }
                else
                {
                    requirement = PublisherRequirement.AnyTrusted;
                    expectedFragments = Array.Empty<string>();
                }

                PublisherCheck check = SignatureVerifier.CheckPublisherSignature(
                    file, out string subject, out int hresult, expectedFragments);

                if (check == PublisherCheck.Ok)
                {
                    publishers.Add(subject);

                    if (CertificateSubjectName.SubjectNamesPublisher(subject, "ROBLOX CORPORATION"))
                        ctx.RobloxSigned.Add(relative);

                    continue;
                }

                // The one narrow excuse: a documented vendor
                // redistributable, in the root, with no signature
                // at all. Signed-but-wrong is never excused.
                if (check == PublisherCheck.Unsigned
                    && requirement == PublisherRequirement.AnyTrusted
                    && isRoot
                    && UnsignedRootExceptions.Contains(name))
                {
                    exceptionsUsed++;
                    ctx.Flag(relative);
                    App.Logger.WriteLine(LOG_IDENT,
                        $"'{relative}' is unsigned but on the documented vendor-redistributable exception list; allowing, flagged for reputation lookup");
                    continue;
                }

                failures++;
                ctx.Flag(relative);
                ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.Authenticode, relative,
                    ReasonCodeFor(check),
                    DescribePublisherFailure(check, requirement, subject, hresult)));
            }

            string detail = $"{checkedCount} binaries checked, {publishers.Count} distinct trusted publishers" +
                (exceptionsUsed > 0 ? $", {exceptionsUsed} unsigned vendor redistributable(s) allowed by documented exception" : "") +
                (failures > 0 ? $", {failures} rejection(s)" : "") + ".";

            if (!String.IsNullOrEmpty(ctx.SelfWarning))
                detail += " " + ctx.SelfWarning;

            return new IntegrityLayerResult(
                IntegrityLayer.Authenticode,
                failures > 0 ? IntegrityVerdict.Failed : IntegrityVerdict.Passed,
                failures > 0 ? "AuthenticodeRejected" : "AuthenticodeOk",
                checkedCount,
                detail);
        }

        private static string ReasonCodeFor(PublisherCheck check) => check switch
        {
            PublisherCheck.Unsigned => "UnsignedBinary",
            PublisherCheck.WrongPublisher => "WrongPublisher",
            PublisherCheck.SelfSigned => "SelfSignedPublisher",
            PublisherCheck.UntrustedChain => "UntrustedChain",
            PublisherCheck.Revoked => "RevokedCertificate",
            PublisherCheck.Expired => "ExpiredCertificate",
            PublisherCheck.HashMismatch => "SignatureHashMismatch",
            // Error (including an unreadable signer subject):
            // we cannot establish who published this binary.
            _ => "UnknownPublisher"
        };

        private static string DescribePublisherFailure(
            PublisherCheck check, PublisherRequirement requirement, string subject, int hresult)
        {
            string required = requirement switch
            {
                PublisherRequirement.Roblox => "a publicly trusted ROBLOX CORPORATION signature",
                PublisherRequirement.Microsoft => "a publicly trusted Microsoft signature (system-named DLL: sideloading surface)",
                _ => "a publicly trusted signature from some publisher"
            };

            string signer = String.IsNullOrEmpty(subject) ? "no readable signer" : $"signer '{subject}'";
            string hr = hresult != 0 ? $", WinVerifyTrust 0x{hresult:X8}" : "";

            return check switch
            {
                PublisherCheck.Unsigned =>
                    $"Binary is unsigned; this location requires {required}.",
                PublisherCheck.WrongPublisher =>
                    $"Binary is signed by the wrong publisher ({signer}{hr}); this location requires {required}.",
                PublisherCheck.SelfSigned =>
                    $"Binary carries a self-signed certificate ({signer}); anyone can mint one claiming any name, so this location requires {required}.",
                PublisherCheck.UntrustedChain =>
                    $"Signature chain does not terminate in a trusted root ({signer}{hr}); this location requires {required}.",
                PublisherCheck.Revoked =>
                    $"Signer certificate is revoked ({signer}{hr}).",
                PublisherCheck.Expired =>
                    $"Signer certificate expired with no trusted timestamp proving the signature predates expiry ({signer}{hr}); genuine old builds carry such a timestamp.",
                PublisherCheck.HashMismatch =>
                    $"File contents do not match the hash embedded in the signature ({signer}{hr}); the binary was modified after signing.",
                _ =>
                    $"Signature could not be verified ({signer}{hr}); this location requires {required}."
            };
        }

        // -----------------------------------------------------
        // Layer 2: PE anomaly (full tree) + merged heuristics
        // -----------------------------------------------------

        // File types that have no business anywhere in a Roblox
        // client folder. Scripts/installers/shortcuts are
        // rejected outright; .ocx/.cpl/.scr/.com are binaries
        // (signature-checked in layer 1) whose mere presence in
        // a Roblox build is anomalous, so they are rejected
        // here too; .sys is a kernel driver.
        private static readonly HashSet<string> ForbiddenExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse",
            ".wsf", ".wsh", ".hta", ".scr", ".com", ".pif", ".jar", ".msi",
            ".reg", ".lnk", ".url", ".cpl", ".ocx", ".sys", ".inf", ".scf",
            ".gadget", ".application", ".xbap"
        };

        // Middle segments that make a name a double extension
        // (foo.exe.png, foo.dll.txt): the real type is disguised
        // behind a harmless-looking final extension, or vice
        // versa.
        private static readonly HashSet<string> DoubleExtensionMiddles = new(StringComparer.OrdinalIgnoreCase)
        {
            "exe", "dll", "scr", "com", "bat", "cmd", "ps1", "vbs", "js",
            "jar", "msi", "hta", "lnk", "ocx", "cpl", "sys", "pif"
        };

        // Folder names that hold game content, never code. A
        // binary under any of these path segments is planted,
        // not shipped. (Root-level code folders such as
        // WebView2RuntimeInstaller are deliberately absent.)
        private static readonly HashSet<string> ContentFolderNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "content", "PlatformContent", "ExtraContent", "textures",
            "shaders", "terrain", "fonts", "sounds", "models", "places",
            "LuaPackages", "translations", "avatar", "sky", "configs",
            "scripts", "ssl", "ClientSettings", "shared_compression_dictionaries"
        };

        private static IntegrityLayerResult CheckPeAnomalies(Context ctx, CancellationToken ct)
        {
            int failures = 0;
            int warnings = 0;
            int lesserImportHits = 0;
            var notes = new List<string>();

            foreach (string file in ctx.AllFiles)
            {
                ct.ThrowIfCancellationRequested();

                string name = Path.GetFileName(file);
                string extension = Path.GetExtension(name);
                string relative = ctx.Relative(file);
                bool isBinary = BinaryExtensions.Contains(extension);

                if (ForbiddenExtensions.Contains(extension))
                {
                    failures++;
                    ctx.Flag(relative);
                    ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                        "ScriptFilePresent",
                        $"File type '{extension}' never appears in a genuine Roblox build (script, installer, shortcut or anomalous binary type)."));
                }

                // Double extension: foo.exe.png / foo.dll.txt.
                // foo.png.exe is not caught here on purpose: its
                // final type is executable and layer 1 judges it.
                string[] segments = name.Split('.');
                if (segments.Length >= 3
                    && DoubleExtensionMiddles.Contains(segments[^2])
                    && !String.Equals("." + segments[^2], extension, StringComparison.OrdinalIgnoreCase))
                {
                    failures++;
                    ctx.Flag(relative);
                    ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                        "DoubleExtension",
                        $"File name '{name}' hides a '.{segments[^2]}' type behind a '{extension}' extension."));
                }

                if (isBinary)
                {
                    string[] pathSegments = relative.Split('\\');
                    string? contentSegment = pathSegments.Take(pathSegments.Length - 1)
                        .FirstOrDefault(segment => ContentFolderNames.Contains(segment));

                    if (contentSegment is not null)
                    {
                        failures++;
                        ctx.Flag(relative);
                        ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                            "ExecutableInContentFolder",
                            $"Executable/binary inside the '{contentSegment}' content folder; genuine builds ship code only in the root and runtime-installer folders."));
                    }

                    // Import-table heuristics. A binary whose PE
                    // structure cannot be parsed cannot be vouched
                    // for: fail closed.
                    try
                    {
                        HashSet<string> imports = PeImportParser.ReadImportedFunctionNames(file);
                        bool isRobloxSigned = ctx.RobloxSigned.Contains(relative);

                        bool injectionTrio = HasImport(imports, "VirtualAllocEx")
                            && HasImport(imports, "WriteProcessMemory")
                            && HasImport(imports, "CreateRemoteThread");
                        bool download = HasImport(imports, "URLDownloadToFileA")
                            || HasImport(imports, "URLDownloadToFileW");
                        bool exec = HasImport(imports, "WinExec")
                            || HasImport(imports, "ShellExecuteA")
                            || HasImport(imports, "ShellExecuteW")
                            || HasImport(imports, "ShellExecuteExA")
                            || HasImport(imports, "ShellExecuteExW");

                        if (!isRobloxSigned && injectionTrio)
                        {
                            failures++;
                            ctx.Flag(relative);
                            ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                                "SuspiciousImports",
                                "Non-Roblox-signed binary imports the full process-injection trio VirtualAllocEx + WriteProcessMemory + CreateRemoteThread."));
                        }
                        else if (!isRobloxSigned && download && exec)
                        {
                            failures++;
                            ctx.Flag(relative);
                            ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                                "SuspiciousImports",
                                "Non-Roblox-signed binary imports both URLDownloadToFile and a process-launch API (WinExec/ShellExecute): download-and-execute pattern."));
                        }
                        else if (!isRobloxSigned && (download || CountInjectionImports(imports) >= 2))
                        {
                            // Lesser hit: not proof on its own
                            // (installers and updaters download;
                            // debuggers write process memory), but
                            // worth a reputation lookup.
                            lesserImportHits++;
                            ctx.Flag(relative);
                            App.Logger.WriteLine(LOG_IDENT,
                                $"'{relative}' has partial suspicious imports (download={download}, injection APIs={CountInjectionImports(imports)}); flagged for reputation lookup, not rejected on this alone");
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        failures++;
                        ctx.Flag(relative);
                        ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                            "SuspiciousImports",
                            $"PE structure could not be parsed ({ex.Message}); imports cannot be verified, failing closed."));
                    }
                }
                else if (HasPeSignature(file))
                {
                    // MZ + valid PE signature under a non-executable
                    // name: a disguised executable. (MZ alone is
                    // not enough - two coincidental bytes in a
                    // texture must not reject a build.)
                    failures++;
                    ctx.Flag(relative);
                    ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, relative,
                        "DisguisedExecutable",
                        $"File carries an MZ/PE executable header but is named '{extension}'; disguised executable."));
                }
            }

            // Merged heuristic components. They run even when
            // layer 1 (or the checks above) already failed: more
            // evidence for the quarantine report. Failures fail
            // this layer; warnings join the findings and the
            // layer detail without failing the build.
            IReadOnlySet<string> robloxSigned = ctx.RobloxSigned;

            MergeHeuristic(ctx, "BuildHeuristics",
                () => BuildHeuristics.Analyze(ctx.Root, robloxSigned),
                ref failures, ref warnings, notes);
            MergeHeuristic(ctx, "LocalRuleScanner",
                () => LocalRuleScanner.Scan(ctx.Root, robloxSigned),
                ref failures, ref warnings, notes);
            MergeHeuristic(ctx, "ResourceAnomalyChecker",
                () => ResourceAnomalyChecker.Check(ctx.Root, robloxSigned),
                ref failures, ref warnings, notes);
            MergeHeuristic(ctx, "DeepPeChecks",
                () => DeepPeChecks.Check(ctx.Root, robloxSigned, null),
                ref failures, ref warnings, notes);
            MergeHeuristic(ctx, "FuzzyHash",
                () => FuzzyHash.Check(ctx.Root, ctx.VersionGuid),
                ref failures, ref warnings, notes);
            MergeHeuristic(ctx, "InventoryDiff",
                () => InventoryDiff.Check(ctx.Root, null),
                ref failures, ref warnings, notes);
            MergeHeuristic(ctx, "StealerDomainDenylist",
                () => StealerDomainDenylist.ScanStrings(ctx.Root, robloxSigned),
                ref failures, ref warnings, notes);

            string detail = $"{ctx.AllFiles.Count} files checked" +
                (lesserImportHits > 0 ? $", {lesserImportHits} lesser import hit(s) flagged for reputation lookup" : "") +
                (warnings > 0 ? $", {warnings} warning(s)" : "") +
                (failures > 0 ? $", {failures} rejection(s)" : "") + ".";

            if (notes.Count > 0)
                detail += " " + String.Join(" ", notes);

            return new IntegrityLayerResult(
                IntegrityLayer.PeAnomaly,
                failures > 0 ? IntegrityVerdict.Failed : IntegrityVerdict.Passed,
                failures > 0 ? "PeAnomalyRejected" : "PeAnomalyOk",
                ctx.AllFiles.Count,
                detail);
        }

        private static bool HasImport(HashSet<string> imports, string functionName)
            => imports.Contains(functionName);

        private static int CountInjectionImports(HashSet<string> imports)
            => new[] { "VirtualAllocEx", "WriteProcessMemory", "CreateRemoteThread" }
                .Count(imports.Contains);

        /// <summary>
        /// Merges one heuristic component's result into the
        /// PeAnomaly layer. A component that throws fails the
        /// layer closed (its checks did not run). Duplicate
        /// (path, reason) findings already produced by another
        /// component are not repeated.
        /// </summary>
        private static void MergeHeuristic(
            Context ctx,
            string componentName,
            Func<HeuristicResult> run,
            ref int failures,
            ref int warnings,
            List<string> notes)
        {
            HeuristicResult result;

            try
            {
                result = run();
            }
            catch (Exception ex)
            {
                failures++;
                App.Logger.WriteLine(LOG_IDENT, $"Heuristic component {componentName} threw; failing the PeAnomaly layer closed");
                App.Logger.WriteException(LOG_IDENT, ex);
                ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.PeAnomaly, ".",
                    "HeuristicCheckFailed",
                    $"The {componentName} check itself failed ({ex.GetType().Name}: {ex.Message}); its checks did not run."));
                notes.Add($"{componentName} failed to run.");
                return;
            }

            int addedFailures = 0;
            int addedWarnings = 0;

            foreach (IntegrityFinding finding in result.Failures)
            {
                if (IsDuplicateFinding(ctx, finding))
                    continue;

                ctx.Findings.Add(finding with { Layer = IntegrityLayer.PeAnomaly });
                ctx.Flag(finding.RelativePath);
                addedFailures++;
            }

            foreach (IntegrityFinding finding in result.Warnings)
            {
                if (IsDuplicateFinding(ctx, finding))
                    continue;

                string detail = finding.Detail.StartsWith("[warning]", StringComparison.OrdinalIgnoreCase)
                    ? finding.Detail
                    : "[warning] " + finding.Detail;
                ctx.Findings.Add(finding with { Layer = IntegrityLayer.PeAnomaly, Detail = detail });
                addedWarnings++;
            }

            failures += addedFailures;
            warnings += addedWarnings;

            if (addedFailures > 0 || addedWarnings > 0)
                notes.Add($"{componentName}: {addedFailures} failure(s), {addedWarnings} warning(s).");
        }

        private static bool IsDuplicateFinding(Context ctx, IntegrityFinding candidate)
            => ctx.Findings.Any(existing =>
                String.Equals(existing.RelativePath, candidate.RelativePath, StringComparison.OrdinalIgnoreCase)
                && String.Equals(existing.ReasonCode, candidate.ReasonCode, StringComparison.Ordinal));

        /// <summary>
        /// True when a file starts with MZ and carries a valid
        /// PE signature at the header-declared offset. Unreadable
        /// or truncated files are simply "not a PE" here; layer 1
        /// and the hash pins judge unreadable binaries.
        /// </summary>
        private static bool HasPeSignature(string file)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);

                if (stream.Length < 0x40)
                    return false;

                Span<byte> dos = stackalloc byte[0x40];
                if (stream.Read(dos) < dos.Length)
                    return false;

                if (dos[0] != (byte)'M' || dos[1] != (byte)'Z')
                    return false;

                int peOffset = BitConverter.ToInt32(dos.Slice(0x3C, 4));

                if (peOffset < 0x40 || peOffset > stream.Length - 4 || peOffset > 1024 * 1024)
                    return false;

                stream.Seek(peOffset, SeekOrigin.Begin);
                Span<byte> signature = stackalloc byte[4];
                if (stream.Read(signature) < signature.Length)
                    return false;

                return signature[0] == (byte)'P' && signature[1] == (byte)'E'
                    && signature[2] == 0 && signature[3] == 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        // -----------------------------------------------------
        // Layer 3: hash pins + thumbprint pins + known-bad
        // -----------------------------------------------------

        private static IntegrityLayerResult CheckHashPins(Context ctx, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            int failures = 0;
            int warnings = 0;
            var notes = new List<string>();

            // Per-file SHA-256 pins learned from the first
            // verified copy of this GUID. No pins yet (first
            // verified copy) is not a failure: the other layers
            // judge this copy, and it becomes the pin source if
            // the whole report passes.
            List<IntegrityFinding> pinFindings = VerifiedBuildPins.Check(ctx.VersionGuid, ctx.Root);

            foreach (IntegrityFinding finding in pinFindings)
            {
                ctx.Findings.Add(finding with { Layer = IntegrityLayer.HashPin });
                ctx.Flag(finding.RelativePath);
                failures++;
            }

            if (pinFindings.Count > 0)
                notes.Add($"Hash pins: {pinFindings.Count} mismatch(es) against the first verified copy of this GUID.");

            // Known-bad hash denylist: a hit is a hard failure
            // no matter how clean everything else looks.
            try
            {
                List<IntegrityFinding> badHashes = KnownBadHashes.Check(ctx.Root);

                foreach (IntegrityFinding finding in badHashes)
                {
                    if (IsDuplicateFinding(ctx, finding))
                        continue;

                    ctx.Findings.Add(finding with { Layer = IntegrityLayer.HashPin });
                    ctx.Flag(finding.RelativePath);
                    failures++;
                }

                if (badHashes.Count > 0)
                    notes.Add($"Known-bad hash denylist: {badHashes.Count} hit(s).");
            }
            catch (Exception ex)
            {
                failures++;
                App.Logger.WriteLine(LOG_IDENT, "KnownBadHashes check threw; failing the HashPin layer closed");
                App.Logger.WriteException(LOG_IDENT, ex);
                ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.HashPin, ".",
                    "HeuristicCheckFailed",
                    $"The known-bad hash check itself failed ({ex.GetType().Name}: {ex.Message}); its checks did not run."));
                notes.Add("Known-bad hash check failed to run.");
            }

            // Certificate thumbprint pins, severity-split:
            // a changed thumbprint alone is warning-class
            // (Roblox rotates certificates; the Authenticode
            // layer already proved the new one is genuinely
            // Roblox's), while CheckDetailed failures are real
            // failures.
            try
            {
                HeuristicResult thumbprints = CertThumbprintPins.CheckDetailed(ctx.Root);

                foreach (IntegrityFinding finding in thumbprints.Failures)
                {
                    if (IsDuplicateFinding(ctx, finding))
                        continue;

                    ctx.Findings.Add(finding with { Layer = IntegrityLayer.HashPin });
                    ctx.Flag(finding.RelativePath);
                    failures++;
                }

                foreach (IntegrityFinding finding in thumbprints.Warnings)
                {
                    if (IsDuplicateFinding(ctx, finding))
                        continue;

                    string warningDetail = finding.Detail.StartsWith("[warning]", StringComparison.OrdinalIgnoreCase)
                        ? finding.Detail
                        : "[warning] " + finding.Detail;
                    ctx.Findings.Add(finding with { Layer = IntegrityLayer.HashPin, Detail = warningDetail });
                    warnings++;
                }

                if (thumbprints.Failures.Count > 0 || thumbprints.Warnings.Count > 0)
                    notes.Add($"Certificate thumbprints: {thumbprints.Failures.Count} failure(s), {thumbprints.Warnings.Count} warning(s).");
            }
            catch (Exception ex)
            {
                failures++;
                App.Logger.WriteLine(LOG_IDENT, "CertThumbprintPins check threw; failing the HashPin layer closed");
                App.Logger.WriteException(LOG_IDENT, ex);
                ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.HashPin, ".",
                    "HeuristicCheckFailed",
                    $"The certificate thumbprint check itself failed ({ex.GetType().Name}: {ex.Message}); its checks did not run."));
                notes.Add("Certificate thumbprint check failed to run.");
            }

            string detail = failures > 0
                ? $"Hash-pin layer rejected the build ({failures} failure(s))."
                : "Hash pins, known-bad hashes and certificate thumbprints checked.";

            if (warnings > 0)
                detail += $" {warnings} warning(s) (not failing the build).";

            if (notes.Count > 0)
                detail += " " + String.Join(" ", notes);

            return new IntegrityLayerResult(
                IntegrityLayer.HashPin,
                failures > 0 ? IntegrityVerdict.Failed : IntegrityVerdict.Passed,
                failures > 0 ? "HashPinRejected" : "HashPinOk",
                // The pin store decides which files it hashes;
                // report 0 rather than invent a count.
                0,
                detail);
        }

        // -----------------------------------------------------
        // Layer 4: Defender (+ ClamAV alongside)
        // -----------------------------------------------------

        private static async Task<IntegrityLayerResult> CheckDefenderAsync(Context ctx, CancellationToken ct)
        {
            var notes = new List<string>();
            bool infected = false;
            bool anyScannerRan = false;

            DefenderScanResult defender = await DefenderScanner.ScanAsync(ctx.Root, ct);

            switch (defender.Verdict)
            {
                case DefenderVerdict.Clean:
                    anyScannerRan = true;
                    notes.Add($"Microsoft Defender: clean. {defender.Detail}");
                    break;

                case DefenderVerdict.Infected:
                    anyScannerRan = true;
                    infected = true;
                    ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.Defender, ".",
                        "DefenderInfected",
                        $"Microsoft Defender reported a threat in this build folder: {defender.Detail}" +
                        (defender.ExitCode is int code ? $" (exit code {code})" : "")));
                    notes.Add("Microsoft Defender: INFECTED.");
                    break;

                default:
                    // Unavailable / Timeout / Error: not evidence
                    // against the build. Skipped, logged loudly,
                    // other layers still apply.
                    App.Logger.WriteLine(LOG_IDENT,
                        $"WARNING: Microsoft Defender scan {defender.Verdict} ({defender.Detail}); layer relies on the remaining checks");
                    notes.Add($"Microsoft Defender: {defender.Verdict} - {defender.Detail}");
                    break;
            }

            // ClamAV runs alongside when present; its absence is
            // a note, never a failure.
            try
            {
                ClamAvScanResult clam = await ClamAvScanner.ScanAsync(ctx.Root, ct);

                switch (clam.Verdict)
                {
                    case ClamAvVerdict.Clean:
                        anyScannerRan = true;
                        notes.Add($"ClamAV: clean. {clam.Detail}");
                        break;

                    case ClamAvVerdict.Infected:
                        anyScannerRan = true;
                        infected = true;
                        ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.Defender, ".",
                            "ClamAvInfected",
                            $"ClamAV reported a threat in this build folder: {clam.Detail}" +
                            (clam.ExitCode is int clamCode ? $" (exit code {clamCode})" : "")));
                        notes.Add("ClamAV: INFECTED.");
                        break;

                    default:
                        App.Logger.WriteLine(LOG_IDENT,
                            $"ClamAV scan {clam.Verdict} ({clam.Detail}); noting and continuing");
                        notes.Add($"ClamAV: {clam.Verdict} - {clam.Detail}");
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "ClamAV scan threw; noting as unavailable and continuing");
                App.Logger.WriteException(LOG_IDENT, ex);
                notes.Add($"ClamAV: unavailable ({ex.GetType().Name}: {ex.Message}).");
            }

            if (infected)
            {
                return new IntegrityLayerResult(IntegrityLayer.Defender, IntegrityVerdict.Failed,
                    "AntivirusInfected", ctx.AllFiles.Count, String.Join(" ", notes));
            }

            if (!anyScannerRan)
            {
                return new IntegrityLayerResult(IntegrityLayer.Defender, IntegrityVerdict.Skipped,
                    "AntivirusUnavailable", 0,
                    "No antivirus scanner could run; skipped, other layers still apply. " + String.Join(" ", notes));
            }

            return new IntegrityLayerResult(IntegrityLayer.Defender, IntegrityVerdict.Passed,
                "AntivirusClean", ctx.AllFiles.Count, String.Join(" ", notes));
        }

        // -----------------------------------------------------
        // Layer 5: VirusTotal + reputation lookups
        // -----------------------------------------------------

        private const int MaxReputationFiles = 8;

        /// <summary>
        /// Priority-ordered reputation candidates, capped:
        /// RobloxPlayerBeta.exe first, then the other root
        /// executables, then anything earlier layers flagged
        /// (unsigned exceptions, anomalous or rejected files).
        /// </summary>
        private static List<(string RelativePath, string Sha256)> SelectReputationFiles(Context ctx, CancellationToken ct)
        {
            var selected = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Consider(string relativePath)
            {
                if (selected.Count >= MaxReputationFiles || relativePath == ".")
                    return;

                string fullPath = Path.Combine(ctx.Root, relativePath);

                if (seen.Add(relativePath) && File.Exists(fullPath))
                    selected.Add(relativePath);
            }

            Consider("RobloxPlayerBeta.exe");

            foreach (string file in ctx.AllFiles)
            {
                if (String.Equals(Path.GetDirectoryName(file), ctx.Root, StringComparison.OrdinalIgnoreCase)
                    && String.Equals(Path.GetExtension(file), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    Consider(ctx.Relative(file));
                }
            }

            foreach (string flagged in ctx.Flagged)
                Consider(flagged);

            var hashed = new List<(string RelativePath, string Sha256)>();

            foreach (string relativePath in selected)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    using var stream = new FileStream(
                        Path.Combine(ctx.Root, relativePath),
                        FileMode.Open, FileAccess.Read, FileShare.Read);
                    // SHA256.HashData has no Stream overload on
                    // net6.0; ComputeHash(Stream) is the equivalent.
                    using var sha256 = SHA256.Create();
                    byte[] hash = sha256.ComputeHash(stream);
                    hashed.Add((relativePath, Convert.ToHexString(hash).ToLowerInvariant()));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not hash '{relativePath}' for reputation lookup; skipping it");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return hashed;
        }

        private static async Task<IntegrityLayerResult> CheckReputationAsync(Context ctx, CancellationToken ct)
        {
            List<(string RelativePath, string Sha256)> files =
                await Task.Run(() => SelectReputationFiles(ctx, ct), ct);

            var notes = new List<string>();
            bool malicious = false;
            bool anyServiceAnswered = false;

            if (files.Count == 0)
            {
                return new IntegrityLayerResult(IntegrityLayer.VirusTotal, IntegrityVerdict.Skipped,
                    "NoFilesToCheck", 0,
                    "No executable files were available for reputation lookup; skipped.");
            }

            // --- VirusTotal (needs the owner's API key) ---
            if (!VirusTotalService.HasKey)
            {
                notes.Add("VirusTotal: skipped (no API key configured).");
                App.Logger.WriteLine(LOG_IDENT, "VirusTotal skipped: no API key configured; keyless reputation lookups still run");
            }
            else
            {
                try
                {
                    VirusTotalCheckResult vt = await VirusTotalService.CheckHashesAsync(files, ct);

                    switch (vt.Verdict)
                    {
                        case VirusTotalVerdict.Malicious:
                            anyServiceAnswered = true;
                            malicious = true;
                            foreach (VirusTotalFileResult file in vt.Files.Where(f => f.Detections > 0))
                            {
                                ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.VirusTotal, file.RelativePath,
                                    "VirusTotalMalicious",
                                    $"VirusTotal: {file.Detections}/{file.TotalEngines} engines flag this file (SHA-256 {file.Sha256})" +
                                    (String.IsNullOrEmpty(file.Permalink) ? "." : $": {file.Permalink}")));
                            }
                            notes.Add($"VirusTotal: MALICIOUS. {vt.Detail}");
                            break;

                        case VirusTotalVerdict.Clean:
                            anyServiceAnswered = true;
                            notes.Add($"VirusTotal: clean ({vt.Files.Count(f => f.Known)} known, {vt.Files.Count(f => !f.Known)} unknown). {vt.Detail}");
                            break;

                        case VirusTotalVerdict.Unknown:
                            // Unknown to VirusTotal is not evidence
                            // either way (fresh genuine builds are
                            // unknown too): pass, with the counts
                            // and permalinks in the detail. Only
                            // failures become findings.
                            anyServiceAnswered = true;
                            notes.Add($"VirusTotal: {vt.Files.Count(f => !f.Known)} file(s) unknown to VirusTotal, none flagged. {vt.Detail} " +
                                String.Join(" ", vt.Files
                                    .Where(f => !String.IsNullOrEmpty(f.Permalink))
                                    .Select(f => $"{f.RelativePath}: {f.Permalink}")));
                            break;

                        default:
                            // SkippedNoKey / RateLimited /
                            // Unreachable / Error.
                            App.Logger.WriteLine(LOG_IDENT,
                                $"WARNING: VirusTotal lookup {vt.Verdict} ({vt.Detail}); relying on the remaining checks");
                            notes.Add($"VirusTotal: {vt.Verdict} - {vt.Detail}");
                            break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "WARNING: VirusTotal lookup threw; treating as unavailable");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    notes.Add($"VirusTotal: unavailable ({ex.GetType().Name}: {ex.Message}).");
                }
            }

            // --- Keyless reputation (MalwareBazaar + CIRCL) ---
            try
            {
                ReputationCheckResult reputation = await ReputationLookupService.CheckHashesAsync(files, ct);

                switch (reputation.Verdict)
                {
                    case ReputationVerdict.Malicious:
                        anyServiceAnswered = true;
                        malicious = true;
                        foreach (ReputationFileResult file in reputation.Files.Where(f => f.Malicious))
                        {
                            ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.VirusTotal, file.RelativePath,
                                "ReputationMalicious",
                                $"Reputation lookup ({file.Source}) flags this file as malicious (SHA-256 {file.Sha256}): {file.Detail}"));
                        }
                        notes.Add($"Reputation: MALICIOUS. {reputation.Detail}");
                        break;

                    case ReputationVerdict.Clean:
                    case ReputationVerdict.Unknown:
                        anyServiceAnswered = true;
                        notes.Add($"Reputation: {reputation.Verdict} ({reputation.Files.Count(f => f.Known)} known, {reputation.Files.Count(f => !f.Known)} unknown). {reputation.Detail}");
                        break;

                    default:
                        App.Logger.WriteLine(LOG_IDENT,
                            $"WARNING: reputation lookup {reputation.Verdict} ({reputation.Detail}); relying on the remaining checks");
                        notes.Add($"Reputation: {reputation.Verdict} - {reputation.Detail}");
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "WARNING: reputation lookup threw; treating as unavailable");
                App.Logger.WriteException(LOG_IDENT, ex);
                notes.Add($"Reputation: unavailable ({ex.GetType().Name}: {ex.Message}).");
            }

            // --- Extra reputation sources ---
            try
            {
                ExtraReputationCheckResult extra = await ExtraReputationService.CheckHashesAsync(files, ct);

                switch (extra.Verdict)
                {
                    case ExtraReputationVerdict.Malicious:
                        anyServiceAnswered = true;
                        malicious = true;
                        foreach (ExtraReputationFileResult file in extra.Files.Where(f => f.Malicious))
                        {
                            ctx.Findings.Add(new IntegrityFinding(IntegrityLayer.VirusTotal, file.RelativePath,
                                "ExtraReputationMalicious",
                                $"Extra reputation lookup ({file.Source}) flags this file as malicious (SHA-256 {file.Sha256}): {file.Detail}" +
                                (String.IsNullOrEmpty(file.Permalink) ? "" : $" {file.Permalink}")));
                        }
                        notes.Add($"Extra reputation: MALICIOUS. {extra.Detail}");
                        break;

                    case ExtraReputationVerdict.Clean:
                    case ExtraReputationVerdict.Unknown:
                        anyServiceAnswered = true;
                        notes.Add($"Extra reputation: {extra.Verdict} ({extra.Files.Count(f => f.Known)} known, {extra.Files.Count(f => !f.Known)} unknown). {extra.Detail}");
                        break;

                    default:
                        App.Logger.WriteLine(LOG_IDENT,
                            $"WARNING: extra reputation lookup {extra.Verdict} ({extra.Detail}); relying on the remaining checks");
                        notes.Add($"Extra reputation: {extra.Verdict} - {extra.Detail}");
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "WARNING: extra reputation lookup threw; treating as unavailable");
                App.Logger.WriteException(LOG_IDENT, ex);
                notes.Add($"Extra reputation: unavailable ({ex.GetType().Name}: {ex.Message}).");
            }

            string detail = $"{files.Count} file(s) looked up. " + String.Join(" ", notes);

            if (malicious)
            {
                return new IntegrityLayerResult(IntegrityLayer.VirusTotal, IntegrityVerdict.Failed,
                    "ReputationMalicious", files.Count, detail);
            }

            if (!anyServiceAnswered)
            {
                return new IntegrityLayerResult(IntegrityLayer.VirusTotal, IntegrityVerdict.Skipped,
                    "ReputationUnavailable", files.Count,
                    "No reputation service could answer; skipped, other layers still apply. " + detail);
            }

            return new IntegrityLayerResult(IntegrityLayer.VirusTotal, IntegrityVerdict.Passed,
                "ReputationClean", files.Count, detail);
        }

        // -----------------------------------------------------
        // Minimal defensive PE import-table parser
        // -----------------------------------------------------

        /// <summary>
        /// Reads imported function names (normal and delay-load)
        /// straight from the PE headers without loading the
        /// binary. Every offset is bounds-checked against the
        /// file length and descriptor/thunk counts are capped:
        /// a malformed or hostile PE produces
        /// <see cref="InvalidDataException"/>, never a crash or
        /// an unbounded loop.
        /// </summary>
        private static class PeImportParser
        {
            private const int MaxSections = 96;
            private const int MaxImportDescriptors = 512;
            private const int MaxThunksPerDll = 8192;
            private const int MaxNameLength = 512;

            private readonly record struct Section(uint VirtualAddress, uint RawSize, uint RawPointer);

            public static HashSet<string> ReadImportedFunctionNames(string file)
            {
                var functions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var reader = new BinaryReader(stream);

                if (stream.Length < 0x40)
                    throw new InvalidDataException("file is too small to be a PE binary");

                if (ReadUInt16(reader, 0) != 0x5A4D) // "MZ"
                    throw new InvalidDataException("missing MZ header");

                uint peOffset = ReadUInt32(reader, 0x3C);
                if (peOffset < 0x40 || peOffset > stream.Length - 24 || peOffset > 1024 * 1024)
                    throw new InvalidDataException($"implausible PE header offset 0x{peOffset:X}");

                if (ReadUInt32(reader, peOffset) != 0x00004550) // "PE\0\0"
                    throw new InvalidDataException("missing PE signature");

                // COFF header (20 bytes) follows the signature.
                ushort sectionCount = ReadUInt16(reader, peOffset + 6);
                ushort optionalHeaderSize = ReadUInt16(reader, peOffset + 20);

                if (sectionCount == 0 || sectionCount > MaxSections)
                    throw new InvalidDataException($"implausible section count {sectionCount}");

                long optionalHeader = peOffset + 24;
                if (optionalHeaderSize < 2 || optionalHeader + optionalHeaderSize > stream.Length)
                    throw new InvalidDataException("optional header overruns the file");

                ushort magic = ReadUInt16(reader, optionalHeader);
                bool is64Bit = magic switch
                {
                    0x20B => true,   // PE32+
                    0x10B => false,  // PE32
                    _ => throw new InvalidDataException($"unknown optional-header magic 0x{magic:X}")
                };

                // Data directories: count at +108 (PE32+) / +92
                // (PE32), entries start right after, 8 bytes each.
                // Index 1 = imports, index 13 = delay-load imports.
                long directoryCountOffset = optionalHeader + (is64Bit ? 108 : 92);
                long directoriesOffset = directoryCountOffset + 4;

                if (directoriesOffset > optionalHeader + optionalHeaderSize)
                    throw new InvalidDataException("optional header too small for data directories");

                uint directoryCount = ReadUInt32(reader, directoryCountOffset);

                (uint Rva, uint Size) Directory(int index)
                {
                    if (index >= directoryCount)
                        return (0, 0);

                    long offset = directoriesOffset + index * 8L;
                    if (offset + 8 > optionalHeader + optionalHeaderSize)
                        return (0, 0);

                    return (ReadUInt32(reader, offset), ReadUInt32(reader, offset + 4));
                }

                var sections = new List<Section>();
                long sectionTable = optionalHeader + optionalHeaderSize;

                for (int i = 0; i < sectionCount; i++)
                {
                    long offset = sectionTable + i * 40L;
                    if (offset + 40 > stream.Length)
                        throw new InvalidDataException("section table overruns the file");

                    uint virtualSize = ReadUInt32(reader, offset + 8);
                    uint virtualAddress = ReadUInt32(reader, offset + 12);
                    uint rawSize = ReadUInt32(reader, offset + 16);
                    uint rawPointer = ReadUInt32(reader, offset + 20);

                    // RVA mapping uses the raw extent; a section
                    // with no raw data cannot hold import tables.
                    sections.Add(new Section(virtualAddress, Math.Max(rawSize, virtualSize), rawPointer));
                }

                long RvaToOffset(uint rva)
                {
                    foreach (Section section in sections)
                    {
                        if (rva >= section.VirtualAddress
                            && rva < section.VirtualAddress + section.RawSize)
                        {
                            long offset = section.RawPointer + (rva - section.VirtualAddress);
                            if (offset >= 0 && offset < stream.Length)
                                return offset;
                        }
                    }

                    throw new InvalidDataException($"RVA 0x{rva:X} does not map into the file");
                }

                string ReadAsciiZ(long offset)
                {
                    if (offset < 0 || offset >= stream.Length)
                        throw new InvalidDataException("name string offset out of range");

                    stream.Seek(offset, SeekOrigin.Begin);
                    var bytes = new List<byte>();

                    for (int i = 0; i < MaxNameLength; i++)
                    {
                        int b = stream.ReadByte();
                        if (b <= 0)
                            break;
                        bytes.Add((byte)b);
                    }

                    return Encoding.ASCII.GetString(bytes.ToArray());
                }

                void ReadThunks(uint thunkRva)
                {
                    if (thunkRva == 0)
                        return;

                    long offset = RvaToOffset(thunkRva);
                    int thunkSize = is64Bit ? 8 : 4;
                    ulong ordinalFlag = is64Bit ? 0x8000000000000000UL : 0x80000000UL;

                    for (int i = 0; i < MaxThunksPerDll; i++)
                    {
                        long thunkOffset = offset + i * (long)thunkSize;
                        if (thunkOffset + thunkSize > stream.Length)
                            throw new InvalidDataException("import thunk table overruns the file");

                        ulong value = is64Bit
                            ? ReadUInt64(reader, thunkOffset)
                            : ReadUInt32(reader, thunkOffset);

                        if (value == 0)
                            return;

                        if ((value & ordinalFlag) != 0)
                            continue; // import by ordinal: no name to judge

                        uint hintNameRva = (uint)(value & 0x7FFFFFFFUL);
                        // Hint/Name: 2-byte hint, then the ASCIIZ name.
                        functions.Add(ReadAsciiZ(RvaToOffset(hintNameRva) + 2));
                    }

                    throw new InvalidDataException("import thunk table has no terminator");
                }

                // Normal imports: 20-byte descriptors
                // (OriginalFirstThunk, TimeDateStamp,
                // ForwarderChain, Name, FirstThunk).
                (uint importRva, _) = Directory(1);
                if (importRva != 0)
                {
                    long offset = RvaToOffset(importRva);

                    for (int i = 0; i < MaxImportDescriptors; i++)
                    {
                        long descriptor = offset + i * 20L;
                        if (descriptor + 20 > stream.Length)
                            throw new InvalidDataException("import descriptor table overruns the file");

                        uint originalFirstThunk = ReadUInt32(reader, descriptor);
                        uint nameRva = ReadUInt32(reader, descriptor + 12);
                        uint firstThunk = ReadUInt32(reader, descriptor + 16);

                        if (originalFirstThunk == 0 && nameRva == 0 && firstThunk == 0)
                            break;

                        if (i == MaxImportDescriptors - 1)
                            throw new InvalidDataException("import descriptor table has no terminator");

                        ReadThunks(originalFirstThunk != 0 ? originalFirstThunk : firstThunk);
                    }
                }

                // Delay-load imports: 32-byte descriptors
                // (Attributes, Name, ModuleHandle, IAT, INT,
                // BoundIAT, UnloadIAT, TimeStamp). Attackers hide
                // imports here precisely because naive parsers
                // skip this directory.
                (uint delayRva, _) = Directory(13);
                if (delayRva != 0)
                {
                    long offset = RvaToOffset(delayRva);

                    for (int i = 0; i < MaxImportDescriptors; i++)
                    {
                        long descriptor = offset + i * 32L;
                        if (descriptor + 32 > stream.Length)
                            throw new InvalidDataException("delay-import descriptor table overruns the file");

                        uint nameRva = ReadUInt32(reader, descriptor + 4);
                        uint addressTable = ReadUInt32(reader, descriptor + 12);
                        uint nameTable = ReadUInt32(reader, descriptor + 16);

                        if (nameRva == 0 && addressTable == 0 && nameTable == 0)
                            break;

                        if (i == MaxImportDescriptors - 1)
                            throw new InvalidDataException("delay-import descriptor table has no terminator");

                        ReadThunks(nameTable != 0 ? nameTable : addressTable);
                    }
                }

                return functions;
            }

            private static ushort ReadUInt16(BinaryReader reader, long offset)
            {
                reader.BaseStream.Seek(offset, SeekOrigin.Begin);
                return reader.ReadUInt16();
            }

            private static uint ReadUInt32(BinaryReader reader, long offset)
            {
                reader.BaseStream.Seek(offset, SeekOrigin.Begin);
                return reader.ReadUInt32();
            }

            private static ulong ReadUInt64(BinaryReader reader, long offset)
            {
                reader.BaseStream.Seek(offset, SeekOrigin.Begin);
                return reader.ReadUInt64();
            }
        }
    }
}
