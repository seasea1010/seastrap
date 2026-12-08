namespace Seastrap.Utility
{
    /// <summary>
    /// Resource/embedding anomalies over a staged Roblox build:
    /// the places a cookie stealer hides when it is not a plain
    /// extra binary -- a second PE embedded in a resource section
    /// or overlay (dropped and run at launch), a huge
    /// encrypted-looking resource blob (the encrypted payload),
    /// version-info claiming to be Roblox on a file Roblox did
    /// not sign (spoofing), and .NET managed assemblies, which a
    /// genuine Player build does not ship and which are the usual
    /// stealer implementation language.
    ///
    /// Calibration contract: a genuine, Roblox-signed build must
    /// produce zero failures. Embedded-PE and resource findings
    /// are downgraded to warnings for Roblox-signed files (the
    /// signed client may legitimately carry compressed/embedded
    /// data); version-info spoofing is by definition about files
    /// that are NOT Roblox-signed, so it stays a failure.
    /// Managed assemblies are warnings here -- an unsigned managed
    /// assembly carrying stealer strings is failed by
    /// LocalRuleScanner, not by mere managed-ness.
    ///
    /// Defensive by construction: the PE parser bounds-checks
    /// every offset, embedded-PE candidates must pass structural
    /// validation (signature, machine, section table) so random
    /// "MZ" bytes in compressed data do not false-positive,
    /// per-file work is wrapped so no exception escapes
    /// <see cref="Check"/> (a crashing file becomes a MalformedPe
    /// warning), and all reads are size-capped.
    /// </summary>
    public static class ResourceAnomalyChecker
    {
        private const string LOG_IDENT = "ResourceAnomalyChecker";

        // ---- thresholds -------------------------------------------
        private const double ResourceFractionWarn = 0.50;       // .rsrc > 50% of file
        private const double HighEntropy = 7.5;                 // bits/byte
        private const long LargeResourceBytes = 256 * 1024;     // entropy check applies above this
        private const long PeScanCapBytes = 256L * 1024 * 1024; // per PE file
        private const long NonPeScanCapBytes = 64L * 1024 * 1024; // per non-PE file
        private const int MaxFilesEnumerated = 50_000;
        private const int MaxEmbeddedReported = 4;              // per file; more is summarised

        private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".com"
        };

        // Known PE machine types; an embedded candidate claiming
        // anything else is treated as coincidental bytes.
        private static readonly HashSet<ushort> KnownMachines = new()
        {
            0x014c, // I386
            0x8664, // AMD64
            0x01c0, // ARM
            0x01c4, // ARMNT
            0xaa64, // ARM64
            0x0200, // IA64
            0x0166, // MIPS
            0x01a2, // SH3
            0x01a6, // SH4
            0x01d3, // AM33
            0x01f0, // POWERPC
            0x01f1, // POWERPCFP
            0x6232, // LOONGARCH32
            0x6264, // LOONGARCH64
            0x5032, // RISCV32
            0x5064, // RISCV64
            0x5128, // RISCV128
            0x0ebc  // EBC
        };

        /// <summary>
        /// Runs the resource/embedding checks over the staged tree
        /// at <paramref name="root"/>.
        /// <paramref name="robloxSignedRelativePaths"/> are the
        /// relative paths layer 1 verified as Roblox-signed; checks
        /// are stricter for everything else. Never throws.
        /// </summary>
        public static HeuristicResult Check(string root, IReadOnlySet<string> robloxSignedRelativePaths)
        {
            var failures = new List<IntegrityFinding>();
            var warnings = new List<IntegrityFinding>();
            var result = new HeuristicResult(failures, warnings);

            try
            {
                if (String.IsNullOrEmpty(root) || !Directory.Exists(root))
                    return result;

                var robloxSigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (robloxSignedRelativePaths is not null)
                {
                    foreach (string p in robloxSignedRelativePaths)
                        robloxSigned.Add(NormalizeRelative(p));
                }

                List<string> files;
                try
                {
                    files = EnumerateFiles(root);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Enumeration of '{root}' failed; resource checks skipped");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return result;
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Checking {files.Count} staged files under '{root}' ({robloxSigned.Count} Roblox-signed)");

                foreach (string fullPath in files)
                {
                    string relative = NormalizeRelative(Path.GetRelativePath(root, fullPath));

                    try
                    {
                        CheckFile(fullPath, relative, robloxSigned.Contains(relative), failures, warnings);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Resource check of '{relative}' failed");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        warnings.Add(Finding(relative, "MalformedPe",
                            $"Resource anomaly check could not complete for this file ({ex.GetType().Name}: {ex.Message}); treat as unverified by this layer."));
                    }
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Resource checks done: {failures.Count} failure(s), {warnings.Count} warning(s)");
                return result;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Resource checks failed unexpectedly");
                App.Logger.WriteException(LOG_IDENT, ex);
                return result;
            }
        }

        // ---- per-file ---------------------------------------------

        private sealed class SectionInfo
        {
            public string Name = "";
            public uint VirtualSize;
            public uint VirtualAddress;
            public uint RawSize;
            public uint RawPointer;
        }

        private sealed class PeInfo
        {
            public bool IsPe;
            public bool Malformed;
            public string MalformedReason = "";
            public List<SectionInfo> Sections = new();
            public uint ResourceRva;
            public uint ResourceSize;
            public uint CliRva;
            public uint CliSize;
            public uint CertificateOffset;  // file offset, not RVA
            public uint CertificateSize;
            public long OverlayStart = -1;  // first byte past sections+cert
        }

        private static void CheckFile(
            string fullPath, string relative, bool robloxSigned,
            List<IntegrityFinding> failures, List<IntegrityFinding> warnings)
        {
            long fileLength;

            try
            {
                fileLength = new FileInfo(fullPath).Length;
            }
            catch
            {
                return;
            }

            if (fileLength == 0)
                return;

            bool binaryExtension = BinaryExtensions.Contains(Path.GetExtension(fullPath));
            long cap = binaryExtension ? PeScanCapBytes : NonPeScanCapBytes;
            byte[] data = ReadCapped(fullPath, cap);
            bool truncated = fileLength > data.Length;

            PeInfo pe = ParsePe(data, 0);

            if (!pe.IsPe)
            {
                if (binaryExtension)
                {
                    // An .exe/.dll that is not a parseable PE is
                    // itself an anomaly (truncated, header-stripped
                    // or not code at all).
                    warnings.Add(Finding(relative, "MalformedPe",
                        $"File has a binary extension but is not a parseable PE image ({pe.MalformedReason}); treat as unverified by this layer."));
                }

                // PE payload hiding inside a non-PE file (content
                // pack, image, data file, script, ...).
                ReportEmbeddedPes(data, relative, robloxSigned, pe: null,
                    containerDescription: "a non-PE file", failures, warnings);
                return;
            }

            // A whole PE under a non-binary name (.dat, .tmp,
            // extensionless, ...) is an embedded payload that
            // simply skipped the container.
            if (!binaryExtension)
            {
                string detail = $"File is a PE executable image despite its non-binary name '{Path.GetFileName(fullPath)}'; renamed executables in a build tree are a dropper/stealer pattern." +
                    (robloxSigned ? " File is Roblox-signed, so this is report-only." : " File is not Roblox-signed.");

                if (robloxSigned)
                    warnings.Add(Finding(relative, "EmbeddedPeResource", detail));
                else
                    failures.Add(Finding(relative, "EmbeddedPeResource", detail));
            }

            // ---- version-info spoofing -----------------------------
            if (!robloxSigned)
                CheckVersionInfoSpoofing(fullPath, relative, failures);

            // ---- .NET managed assembly -----------------------------
            if (pe.CliRva != 0 && pe.CliSize != 0)
            {
                warnings.Add(Finding(relative, "ManagedAssemblyPresent",
                    $".NET CLI header present (RVA 0x{pe.CliRva:X}, {pe.CliSize} bytes); a genuine Roblox Player build ships native binaries, and managed assemblies are the usual stealer implementation. " +
                    (robloxSigned
                        ? "File is Roblox-signed, so this is report-only."
                        : "File is not Roblox-signed; stealer strings in it are failed by the local rule scan.")));
            }

            // ---- resource section size / entropy -------------------
            SectionInfo? rsrc = pe.Sections.FirstOrDefault(
                s => String.Equals(s.Name, ".rsrc", StringComparison.OrdinalIgnoreCase));

            long resourceBytes = 0;
            long resourceOffset = -1;

            if (rsrc is not null && rsrc.RawSize > 0 && rsrc.RawPointer > 0)
            {
                resourceOffset = rsrc.RawPointer;
                resourceBytes = Math.Min(rsrc.RawSize, Math.Max(0, data.Length - resourceOffset));
            }
            else if (pe.ResourceRva != 0 && pe.ResourceSize > 0)
            {
                long? offset = RvaToOffset(pe, pe.ResourceRva);

                if (offset is not null)
                {
                    resourceOffset = offset.Value;
                    resourceBytes = Math.Min(pe.ResourceSize, Math.Max(0, data.Length - resourceOffset));
                }
            }

            if (resourceBytes > 0 && fileLength > 0)
            {
                double fraction = (double)resourceBytes / fileLength;

                if (fraction > ResourceFractionWarn)
                {
                    warnings.Add(Finding(relative, "ResourceAnomaly",
                        $"Resource section is {resourceBytes:N0} bytes, {fraction:P0} of the {fileLength:N0}-byte file (threshold {ResourceFractionWarn:P0}); oversized resources are a common encrypted-payload hiding place."));
                }
                else if (resourceBytes >= LargeResourceBytes && resourceOffset >= 0)
                {
                    double entropy = ShannonEntropy(data, resourceOffset, resourceBytes);

                    if (entropy > HighEntropy)
                    {
                        warnings.Add(Finding(relative, "ResourceAnomaly",
                            $"Resource section is {resourceBytes:N0} bytes with entropy {entropy:F2} bits/byte (threshold {HighEntropy:F1}); encrypted or compressed payload-sized resources are unusual in a Player build."));
                    }
                }
            }

            // ---- embedded PE inside this PE ------------------------
            ReportEmbeddedPes(data, relative, robloxSigned, pe,
                containerDescription: "a PE file", failures, warnings);

            if (truncated)
            {
                warnings.Add(Finding(relative, "ResourceAnomaly",
                    $"File is {fileLength:N0} bytes; only the first {data.Length:N0} bytes were scanned for embedded payloads."));
            }
        }

        private static void CheckVersionInfoSpoofing(
            string fullPath, string relative, List<IntegrityFinding> failures)
        {
            string? company = null;
            string? product = null;

            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(fullPath);
                company = info.CompanyName;
                product = info.ProductName;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"Version info of '{relative}' could not be read ({ex.GetType().Name})");
                return;
            }

            bool claimsRoblox =
                (company?.Contains("Roblox", StringComparison.OrdinalIgnoreCase) ?? false) ||
                (product?.Contains("Roblox", StringComparison.OrdinalIgnoreCase) ?? false);

            if (claimsRoblox)
            {
                failures.Add(Finding(relative, "VersionInfoSpoofing",
                    $"Version info claims CompanyName='{company ?? ""}' ProductName='{product ?? ""}' but the file is not Roblox-signed; genuine Roblox binaries are signed by Roblox."));
            }
        }

        // ---- embedded PE search -----------------------------------

        private static void ReportEmbeddedPes(
            byte[] data, string relative, bool robloxSigned, PeInfo? pe,
            string containerDescription,
            List<IntegrityFinding> failures, List<IntegrityFinding> warnings)
        {
            List<long> embedded = FindEmbeddedPes(data, pe);

            if (embedded.Count == 0)
                return;

            foreach (long offset in embedded.Take(MaxEmbeddedReported))
            {
                string where = pe is null
                    ? $"offset 0x{offset:X} in {containerDescription}"
                    : $"offset 0x{offset:X} ({DescribeLocation(pe, offset)}) in {containerDescription}";

                string detail = $"Embedded PE image at {where}; a second executable hidden inside another file is a dropper/stealer pattern." +
                    (robloxSigned
                        ? " File is Roblox-signed, so this is report-only."
                        : " File is not Roblox-signed.");

                if (robloxSigned)
                    warnings.Add(Finding(relative, "EmbeddedPeResource", detail));
                else
                    failures.Add(Finding(relative, "EmbeddedPeResource", detail));
            }

            if (embedded.Count > MaxEmbeddedReported)
            {
                string detail = $"{embedded.Count - MaxEmbeddedReported} further embedded PE image(s) in {containerDescription} (first at 0x{embedded[MaxEmbeddedReported]:X}).";

                if (robloxSigned)
                    warnings.Add(Finding(relative, "EmbeddedPeResource", detail));
                else
                    failures.Add(Finding(relative, "EmbeddedPeResource", detail));
            }
        }

        private static string DescribeLocation(PeInfo pe, long offset)
        {
            foreach (SectionInfo section in pe.Sections)
            {
                if (section.RawSize > 0
                    && offset >= section.RawPointer
                    && offset < (long)section.RawPointer + section.RawSize)
                {
                    return String.Equals(section.Name, ".rsrc", StringComparison.OrdinalIgnoreCase)
                        ? "inside the .rsrc resource section"
                        : $"inside section '{section.Name}'";
                }
            }

            if (pe.OverlayStart >= 0 && offset >= pe.OverlayStart)
                return "in the overlay past the last section";

            return "outside any section";
        }

        private static List<long> FindEmbeddedPes(byte[] data, PeInfo? container)
        {
            var found = new List<long>();

            // The container's own header at 0 is not "embedded";
            // in a non-PE file even offset 0 counts if it parses
            // (a PE renamed to .dat), which ParsePe above already
            // ruled out for the container itself, so start at 1
            // uniformly and let validation decide.
            int searchFrom = 1;

            while (searchFrom < data.Length - 1)
            {
                int hit = data.AsSpan(searchFrom).IndexOf((byte)'M');

                if (hit < 0)
                    break;

                int offset = searchFrom + hit;

                if (offset + 1 < data.Length && data[offset + 1] == (byte)'Z')
                {
                    bool inCertificate = container is not null
                        && container.CertificateSize > 0
                        && offset >= container.CertificateOffset
                        && offset < (long)container.CertificateOffset + container.CertificateSize;

                    // The Authenticode certificate blob is PKCS#7;
                    // coincidental MZ bytes inside it are not a
                    // payload.
                    if (!inCertificate && IsValidEmbeddedPe(data, offset))
                        found.Add(offset);

                    searchFrom = offset + 2;
                }
                else
                {
                    searchFrom = offset + 1;
                }
            }

            return found;
        }

        // Structural validation strong enough that random MZ bytes
        // in compressed/encrypted data essentially never pass:
        // DOS stub pointer, PE signature, known machine, sane
        // section count and optional-header magic, and a section
        // table that fits in the remaining bytes.
        private static bool IsValidEmbeddedPe(byte[] data, int offset)
        {
            PeInfo pe = ParsePe(data, offset);
            return pe.IsPe;
        }

        // ---- PE parsing (defensive; never throws) -----------------

        private static PeInfo ParsePe(byte[] data, int baseOffset)
        {
            var pe = new PeInfo();

            try
            {
                if (baseOffset < 0 || data.Length - baseOffset < 0x40)
                {
                    pe.Malformed = true;
                    pe.MalformedReason = "file too small for a DOS header";
                    return pe;
                }

                if (data[baseOffset] != (byte)'M' || data[baseOffset + 1] != (byte)'Z')
                {
                    pe.Malformed = true;
                    pe.MalformedReason = "missing MZ signature";
                    return pe;
                }

                uint peOffset = ReadU32(data, baseOffset + 0x3C);

                // e_lfanew must point inside the file with room for
                // signature + COFF header; real linkers keep it
                // small, and a huge value is a crafted header.
                if (peOffset < 0x40 || peOffset > 1024 * 1024
                    || baseOffset + peOffset + 24 > data.Length)
                {
                    pe.Malformed = true;
                    pe.MalformedReason = $"implausible e_lfanew 0x{peOffset:X}";
                    return pe;
                }

                long peHeader = baseOffset + peOffset;

                if (data[peHeader] != (byte)'P' || data[peHeader + 1] != (byte)'E'
                    || data[peHeader + 2] != 0 || data[peHeader + 3] != 0)
                {
                    pe.Malformed = true;
                    pe.MalformedReason = "missing PE signature";
                    return pe;
                }

                ushort machine = ReadU16(data, peHeader + 4);
                ushort sectionCount = ReadU16(data, peHeader + 6);
                ushort optionalHeaderSize = ReadU16(data, peHeader + 20);

                if (!KnownMachines.Contains(machine))
                {
                    pe.Malformed = true;
                    pe.MalformedReason = $"unknown machine type 0x{machine:X4}";
                    return pe;
                }

                if (sectionCount == 0 || sectionCount > 32)
                {
                    pe.Malformed = true;
                    pe.MalformedReason = $"implausible section count {sectionCount}";
                    return pe;
                }

                long optionalHeader = peHeader + 24;

                if (optionalHeaderSize < 96
                    || optionalHeader + optionalHeaderSize > data.Length)
                {
                    pe.Malformed = true;
                    pe.MalformedReason = "optional header truncated or implausible";
                    return pe;
                }

                ushort magic = ReadU16(data, optionalHeader);
                bool pe32Plus;

                if (magic == 0x20B)
                    pe32Plus = true;
                else if (magic == 0x10B)
                    pe32Plus = false;
                else
                {
                    pe.Malformed = true;
                    pe.MalformedReason = $"unknown optional-header magic 0x{magic:X4}";
                    return pe;
                }

                // Data directories: count at +108 (PE32+) / +92
                // (PE32), entries start 4 bytes later, 8 bytes each.
                long directoryCountOffset = optionalHeader + (pe32Plus ? 108 : 92);
                long directoriesOffset = directoryCountOffset + 4;

                if (directoriesOffset > optionalHeader + optionalHeaderSize)
                {
                    pe.Malformed = true;
                    pe.MalformedReason = "optional header too small for data directories";
                    return pe;
                }

                uint directoryCount = ReadU32(data, directoryCountOffset);

                (uint Rva, uint Size) Directory(int index)
                {
                    if (index >= directoryCount)
                        return (0, 0);

                    long entry = directoriesOffset + index * 8L;

                    if (entry + 8 > optionalHeader + optionalHeaderSize)
                        return (0, 0);

                    return (ReadU32(data, entry), ReadU32(data, entry + 4));
                }

                (pe.ResourceRva, pe.ResourceSize) = Directory(2);   // resource table
                (pe.CertificateOffset, pe.CertificateSize) = Directory(4); // security (file offset)
                (pe.CliRva, pe.CliSize) = Directory(14);            // CLI header (.NET)

                // The certificate offset is relative to the PE's own
                // start; make it absolute for the embedded search.
                if (pe.CertificateSize > 0)
                    pe.CertificateOffset += (uint)baseOffset;

                long sectionTable = optionalHeader + optionalHeaderSize;

                if (sectionTable + sectionCount * 40L > data.Length)
                {
                    pe.Malformed = true;
                    pe.MalformedReason = "section table truncated";
                    return pe;
                }

                long lastSectionEnd = 0;

                for (int i = 0; i < sectionCount; i++)
                {
                    long entry = sectionTable + i * 40L;
                    var section = new SectionInfo
                    {
                        Name = ReadSectionName(data, entry),
                        VirtualSize = ReadU32(data, entry + 8),
                        VirtualAddress = ReadU32(data, entry + 12),
                        RawSize = ReadU32(data, entry + 16),
                        RawPointer = ReadU32(data, entry + 20)
                    };

                    // Section raw data must lie (at least mostly)
                    // inside the file; a wild pointer means this
                    // is not a real PE header.
                    if (section.RawSize > 0
                        && (long)baseOffset + section.RawPointer > data.Length)
                    {
                        pe.Malformed = true;
                        pe.MalformedReason = $"section '{section.Name}' raw data outside file";
                        return pe;
                    }

                    pe.Sections.Add(section);
                    lastSectionEnd = Math.Max(lastSectionEnd,
                        (long)section.RawPointer + section.RawSize);
                }

                long overlay = lastSectionEnd;

                if (pe.CertificateSize > 0)
                {
                    long certEnd = (long)pe.CertificateOffset - baseOffset + pe.CertificateSize;
                    overlay = Math.Max(overlay, certEnd);
                }

                pe.OverlayStart = baseOffset + overlay;
                pe.IsPe = true;
                return pe;
            }
            catch (Exception ex)
            {
                pe.IsPe = false;
                pe.Malformed = true;
                pe.MalformedReason = $"parser error ({ex.GetType().Name})";
                return pe;
            }
        }

        private static long? RvaToOffset(PeInfo pe, uint rva)
        {
            foreach (SectionInfo section in pe.Sections)
            {
                uint span = Math.Max(section.VirtualSize, section.RawSize);

                if (span > 0 && rva >= section.VirtualAddress
                    && rva < section.VirtualAddress + span)
                {
                    return (long)section.RawPointer + (rva - section.VirtualAddress);
                }
            }

            return null;
        }

        private static string ReadSectionName(byte[] data, long offset)
        {
            var chars = new char[8];
            int length = 0;

            for (int i = 0; i < 8; i++)
            {
                byte b = data[offset + i];

                if (b == 0)
                    break;

                chars[length++] = b is >= 0x20 and < 0x7F ? (char)b : '?';
            }

            return new string(chars, 0, length);
        }

        private static ushort ReadU16(byte[] data, long offset) =>
            (ushort)(data[offset] | (data[offset + 1] << 8));

        private static uint ReadU32(byte[] data, long offset) =>
            (uint)(data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24));

        private static double ShannonEntropy(byte[] data, long offset, long length)
        {
            // Sample with a stride on very large resources so the
            // check stays cheap; entropy of a payload blob does
            // not need every byte.
            const long maxSamples = 4L * 1024 * 1024;
            long stride = length > maxSamples ? length / maxSamples : 1;
            var counts = new long[256];
            long total = 0;

            for (long i = 0; i < length; i += stride)
            {
                long pos = offset + i;

                if (pos < 0 || pos >= data.Length)
                    break;

                counts[data[pos]]++;
                total++;
            }

            if (total == 0)
                return 0;

            double entropy = 0;

            foreach (long count in counts)
            {
                if (count == 0)
                    continue;

                double p = (double)count / total;
                entropy -= p * Math.Log(p, 2);
            }

            return entropy;
        }

        // ---- helpers ----------------------------------------------

        private static IntegrityFinding Finding(string relative, string reasonCode, string detail) =>
            new(IntegrityLayer.PeAnomaly, relative, reasonCode, detail);

        private static string NormalizeRelative(string path) =>
            path.Replace('/', '\\').TrimStart('\\');

        private static byte[] ReadCapped(string fullPath, long cap)
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            long length = Math.Min(stream.Length, cap);
            byte[] data = new byte[length];
            int offset = 0;

            while (offset < data.Length)
            {
                int read = stream.Read(data, offset, data.Length - offset);
                if (read <= 0)
                    break;
                offset += read;
            }

            if (offset != data.Length)
                Array.Resize(ref data, offset);

            return data;
        }

        private static List<string> EnumerateFiles(string root)
        {
            var files = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0 && files.Count < MaxFilesEnumerated)
            {
                string directory = pending.Pop();

                try
                {
                    foreach (string sub in Directory.EnumerateDirectories(directory))
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(sub);
                    }

                    foreach (string file in Directory.EnumerateFiles(directory))
                    {
                        files.Add(file);
                        if (files.Count >= MaxFilesEnumerated)
                            break;
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Enumeration of '{directory}' failed; continuing");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            return files;
        }
    }
}
