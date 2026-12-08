using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Fuzzy (similarity) hashing + import hashing for staged
    /// Roblox builds, pinned per version GUID.
    ///
    /// Why this layer exists: the SHA-256 pin (VerifiedBuildPins)
    /// already proves "these bytes changed", but it cannot say
    /// *how* they changed. A fuzzy hash distinguishes the two
    /// interesting cases for the same GUID:
    ///  - similarity 1..99 (near but not identical): the genuine
    ///    binary with a small patch applied -- the classic
    ///    trojanised-client shape (a few hundred bytes changed in
    ///    a 100 MB player). Warning FuzzyHashNearMatch.
    ///  - similarity 0 at roughly the pinned size: wholesale
    ///    replacement by something unrelated wearing the same
    ///    filename. Warning FuzzyHashNearMatch (detail says so).
    ///  - similarity 100: byte-identical for fuzzy purposes; the
    ///    exact-hash layer remains the authority.
    /// Everything here is warning-only. A genuine signed build
    /// re-downloaded for the same GUID is byte-identical and
    /// scores 100, so this layer cannot hard-fail it; a changed
    /// binary is already a hard failure at the SHA-256 pin /
    /// Authenticode layers, and this layer's job is classification
    /// for the quarantine report, not another gate.
    ///
    /// Algorithm: ssdeep-style context-triggered piecewise hashing
    /// (CTPH), implemented from scratch: a 7-byte rolling hash
    /// decides chunk boundaries, each chunk is FNV-1a hashed, and
    /// one base64 character per chunk is emitted at two block
    /// sizes (bs and 2*bs), giving the familiar
    /// "blocksize:digest1:digest2" shape. Block size is the
    /// smallest 3*2^n with bs*64 &gt;= input length, so digests
    /// stay &lt;= 64 / 32 chars.
    ///
    /// Compatibility note: this is ssdeep-*style*, not a bit-exact
    /// ssdeep clone. The rolling hash, FNV chunk hash, trigger
    /// condition and digest caps follow ssdeep, but the similarity
    /// score omits ssdeep's small-file score cap and uses
    /// Levenshtein distance (substitution cost 2) with ssdeep's
    /// 7-char common-substring requirement. Scores are therefore
    /// self-consistent (pins are only ever compared against hashes
    /// this same code produced) but must not be compared against
    /// hashes from a real ssdeep tool. That is fine for pinning:
    /// nothing here ever leaves the machine. One inherited ssdeep
    /// quirk: highly repetitive input (e.g. zero-filled) drives
    /// the rolling hash to a constant and yields a sparse/empty
    /// digest; identical such files still score 100 by string
    /// equality, and real executables are never that uniform.
    ///
    /// Imphash: MD5 over the normalized import list
    /// ("dll.function" lower-cased, .dll/.ocx/.sys extension
    /// stripped from the DLL name, comma-joined, in import-table
    /// order -- the Mandiant/pefile convention, except ordinals
    /// are always "ord&lt;n&gt;" because we carry no ordinal-name
    /// table). A changed imphash for the same GUID means the
    /// binary's import surface changed even if its size did not:
    /// Warning ImphashChanged.
    ///
    /// Pin store: Paths.Base\FuzzyHashPins.json,
    ///   { "&lt;guid&gt;": { "&lt;relativePath&gt;": "&lt;fuzzy&gt;", ... }, ... }
    /// Imphash and size ride in the same per-GUID object under
    /// "&lt;relativePath&gt;|imphash" and "&lt;relativePath&gt;|size"
    /// keys ('|' cannot occur in a Windows filename, so these can
    /// never collide with a real path). Only root *.exe/*.dll are
    /// pinned -- the same key-binary set as VerifiedBuildPins;
    /// content assets are covered by the manifest hashes and
    /// fuzzing hundreds of MB of textures would buy nothing.
    ///
    /// Cost note / diminishing returns: Check + Learn each stream
    /// every root binary once (the player alone is ~100-200 MB).
    /// That is seconds of sequential IO, acceptable next to a
    /// Defender scan, but it is also why this layer stops at the
    /// root: recursive fuzzing of the whole tree would multiply
    /// the cost for assets whose tampering is already caught
    /// exactly by manifest hashes.
    /// </summary>
    public static class FuzzyHash
    {
        private const string LOG_IDENT = "FuzzyHash";

        // ---- thresholds -------------------------------------------
        // Similarity bands (see class summary): 100 = identical,
        // 1..99 = near-match warning, 0 = unrelated (warning only
        // when the size is also pinned-size-like, below). The
        // task calibration named 1..90; 91..99 is included because
        // it is the *strongest* tamper signal (a handful of chunks
        // differ), and excluding it would blind the layer to
        // exactly the small-patch case it exists for. Genuine
        // identical bytes score 100, so widening the band upward
        // cannot false-positive a genuine build.
        private const int NearMatchMinSimilarity = 1;
        private const int NearMatchMaxSimilarity = 99;

        // "Size-ish" for the similarity-0 case: within +/-10% of
        // the pinned size or +/-64 KiB, whichever is larger. A
        // same-name replacement at a wildly different size is
        // already caught by size reputation + SHA pin, so this
        // layer stays quiet there instead of double-reporting.
        private const double SizeIshFraction = 0.10;
        private const long SizeIshSlackBytes = 64 * 1024;

        private const int MaxRootBinaries = 512;

        private static readonly object StoreLock = new();

        private static string PinsFile => Path.Combine(Paths.Base, "FuzzyHashPins.json");

        // ============================================================
        // Fuzzy hash core
        // ============================================================

        private const int BlockSizeMin = 3;
        private const int RollingWindow = 7;
        private const uint HashPrime = 0x01000193;
        private const uint HashInit = 0x28021967;
        private const string Base64Alphabet =
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

        /// <summary>ssdeep-style rolling hash over a 7-byte window.</summary>
        private sealed class RollingHash
        {
            private readonly byte[] _window = new byte[RollingWindow];
            private uint _h1;
            private uint _h2;
            private uint _h3;
            private int _index;

            public uint Update(byte b)
            {
                _h2 = unchecked(_h2 - _h1 + (uint)RollingWindow * b);
                _h1 = unchecked(_h1 + b - _window[_index]);
                _window[_index] = b;
                _index = (_index + 1) % RollingWindow;
                _h3 = unchecked((_h3 << 5) ^ b);
                return unchecked(_h1 + _h2 + _h3);
            }
        }

        /// <summary>
        /// Incremental CTPH hasher. The block size depends on the
        /// total length, so the caller must know it up front
        /// (array length / file length) -- exactly like ssdeep.
        /// </summary>
        private sealed class FuzzyHasher
        {
            private readonly int _blockSize;
            private readonly RollingHash _rolling = new();
            private uint _chunkHash1 = HashInit;
            private uint _chunkHash2 = HashInit;
            private uint _lastRoll;
            private readonly StringBuilder _digest1 = new();
            private readonly StringBuilder _digest2 = new();

            public FuzzyHasher(long totalLength)
            {
                int bs = BlockSizeMin;
                while ((long)bs * 64 < totalLength)
                    bs *= 2;
                _blockSize = bs;
            }

            public void Update(ReadOnlySpan<byte> data)
            {
                int bs = _blockSize;
                int bs2 = bs * 2;

                foreach (byte b in data)
                {
                    _lastRoll = _rolling.Update(b);
                    _chunkHash1 = unchecked(_chunkHash1 * HashPrime ^ b);
                    _chunkHash2 = unchecked(_chunkHash2 * HashPrime ^ b);

                    if (_lastRoll % (uint)bs == (uint)(bs - 1))
                    {
                        if (_digest1.Length < 63)
                            _digest1.Append(Base64Alphabet[(int)(_chunkHash1 % 64)]);
                        _chunkHash1 = HashInit;
                    }

                    if (_lastRoll % (uint)bs2 == (uint)(bs2 - 1))
                    {
                        if (_digest2.Length < 31)
                            _digest2.Append(Base64Alphabet[(int)(_chunkHash2 % 64)]);
                        _chunkHash2 = HashInit;
                    }
                }
            }

            public string Finish()
            {
                // Final partial chunk, unless the input was empty
                // (rolling hash never moved) -- ssdeep behaviour.
                if (_lastRoll != 0)
                {
                    if (_digest1.Length < 64)
                        _digest1.Append(Base64Alphabet[(int)(_chunkHash1 % 64)]);
                    if (_digest2.Length < 32)
                        _digest2.Append(Base64Alphabet[(int)(_chunkHash2 % 64)]);
                }

                return $"{_blockSize}:{_digest1}:{_digest2}";
            }
        }

        /// <summary>Fuzzy hash of an in-memory buffer.</summary>
        public static string Compute(byte[] data)
        {
            if (data is null)
                return $"{BlockSizeMin}::";

            var hasher = new FuzzyHasher(data.LongLength);
            hasher.Update(data);
            return hasher.Finish();
        }

        /// <summary>
        /// Fuzzy hash of a file, streamed (root binaries are far
        /// too large to slurp for a warning-only layer). Throws on
        /// IO errors like any file read; callers in this class
        /// catch per file.
        /// </summary>
        public static string ComputeFile(string path)
        {
            var info = new FileInfo(path);
            var hasher = new FuzzyHasher(info.Length);

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 81920, options: FileOptions.SequentialScan);
            byte[] buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                hasher.Update(buffer.AsSpan(0, read));

            return hasher.Finish();
        }

        /// <summary>
        /// Similarity 0..100 between two fuzzy hashes from
        /// <see cref="Compute"/>/<see cref="ComputeFile"/>.
        /// 100 = identical hash string, 0 = unrelated (different
        /// block-size family, no shared 7-char substring, or
        /// unparseable input).
        /// </summary>
        public static int Similarity(string a, string b)
        {
            if (String.IsNullOrEmpty(a) || String.IsNullOrEmpty(b))
                return 0;

            if (String.Equals(a, b, StringComparison.Ordinal))
                return 100;

            if (!TryParse(a, out int bsA, out string d1A, out string d2A) ||
                !TryParse(b, out int bsB, out string d1B, out string d2B))
                return 0;

            if (bsA == bsB)
                return Math.Max(ScoreStrings(d1A, d1B), ScoreStrings(d2A, d2B));

            // Adjacent block sizes: the coarser digest of the
            // smaller-block hash is comparable to the finer digest
            // of the larger-block one (ssdeep rule). Anything
            // further apart is a different size family: 0.
            if (bsA == bsB * 2)
                return ScoreStrings(d2B, d1A);
            if (bsB == bsA * 2)
                return ScoreStrings(d2A, d1B);

            return 0;
        }

        private static bool TryParse(string hash, out int blockSize, out string digest1, out string digest2)
        {
            blockSize = 0;
            digest1 = "";
            digest2 = "";

            string[] parts = hash.Split(':');
            if (parts.Length != 3)
                return false;
            if (!Int32.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out blockSize) ||
                blockSize < BlockSizeMin)
                return false;

            digest1 = parts[1];
            digest2 = parts[2];
            return true;
        }

        private static int ScoreStrings(string s1, string s2)
        {
            s1 = EliminateSequences(s1);
            s2 = EliminateSequences(s2);

            if (s1.Length == 0 || s2.Length == 0)
                return 0;
            if (String.Equals(s1, s2, StringComparison.Ordinal))
                return 100;

            // ssdeep requires a shared 7-char substring before any
            // score is awarded; without it, edit distance between
            // unrelated digests still produces misleading mid-range
            // scores. Short digests (tiny files) skip the rule --
            // they cannot contain a 7-char substring at all.
            if (s1.Length >= 7 && s2.Length >= 7 && !HasCommonSubstring(s1, s2, 7))
                return 0;

            int edit = EditDistance(s1, s2);

            // ssdeep scoring shape: normalize edit distance by
            // combined length, scale to percent, invert.
            int score = edit * 64 / (s1.Length + s2.Length);
            score = 100 * score / 64;
            score = 100 - score;

            return Math.Clamp(score, 0, 100);
        }

        /// <summary>
        /// Collapses runs of &gt;3 identical chars to 3 (ssdeep:
        /// long runs are usually zero-padding and would otherwise
        /// inflate similarity between unrelated files).
        /// </summary>
        private static string EliminateSequences(string s)
        {
            if (s.Length <= 3)
                return s;

            var sb = new StringBuilder(s.Length);
            int run = 0;
            foreach (char c in s)
            {
                if (sb.Length > 0 && sb[sb.Length - 1] == c)
                    run++;
                else
                    run = 1;

                if (run <= 3)
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private static bool HasCommonSubstring(string s1, string s2, int length)
        {
            var grams = new HashSet<string>();
            for (int i = 0; i + length <= s1.Length; i++)
                grams.Add(s1.Substring(i, length));

            for (int i = 0; i + length <= s2.Length; i++)
            {
                if (grams.Contains(s2.Substring(i, length)))
                    return true;
            }
            return false;
        }

        /// <summary>Levenshtein distance, substitution cost 2.</summary>
        private static int EditDistance(string s1, string s2)
        {
            int[] previous = new int[s2.Length + 1];
            int[] current = new int[s2.Length + 1];

            for (int j = 0; j <= s2.Length; j++)
                previous[j] = j;

            for (int i = 1; i <= s1.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= s2.Length; j++)
                {
                    int substitute = previous[j - 1] + (s1[i - 1] == s2[j - 1] ? 0 : 2);
                    int delete = previous[j] + 1;
                    int insert = current[j - 1] + 1;
                    current[j] = Math.Min(substitute, Math.Min(delete, insert));
                }
                (previous, current) = (current, previous);
            }

            return previous[s2.Length];
        }

        // ============================================================
        // Imphash
        // ============================================================

        /// <summary>
        /// Import hash of a PE file (see class summary), or ""
        /// when the file is not a parseable PE or imports nothing.
        /// Never throws: a hostile/truncated PE is a "" here and a
        /// MalformedPe finding in BuildHeuristics.
        /// </summary>
        public static string ComputeImphash(string path)
        {
            try
            {
                List<string> entries = ReadImportEntries(path);
                if (entries.Count == 0)
                    return "";

                byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(String.Join(",", entries)));
                return Convert.ToHexString(hash).ToLowerInvariant();
            }
            catch
            {
                return "";
            }
        }

        // Defensive PE import-table walk. Every offset is bounds
        // checked against the file length; descriptor/thunk/name
        // counts are capped so a crafted header cannot make this
        // loop (or allocate) without bound. Throws
        // InvalidDataException on structural nonsense; the caller
        // turns that into "".
        private static List<string> ReadImportEntries(string path)
        {
            const int MaxDescriptors = 512;
            const int MaxThunksPerDll = 8192;
            const int MaxEntries = 65536;
            const int MaxSections = 96;

            using var pe = new PeReader(path);

            if (pe.U16(0) != 0x5A4D) // "MZ"
                throw new InvalidDataException("No MZ signature");

            long peOffset = pe.I32(0x3C);
            if (peOffset < 0 || peOffset > pe.Length - 24)
                throw new InvalidDataException("e_lfanew out of range");
            if (pe.U32(peOffset) != 0x00004550) // "PE\0\0"
                throw new InvalidDataException("No PE signature");

            long coff = peOffset + 4;
            int sectionCount = pe.U16(coff + 2);
            int optionalSize = pe.U16(coff + 16);
            if (sectionCount > MaxSections)
                throw new InvalidDataException("Too many sections");

            long optional = coff + 20;
            ushort magic = pe.U16(optional);
            bool is64 = magic switch
            {
                0x20B => true,   // PE32+
                0x10B => false,  // PE32
                _ => throw new InvalidDataException("Unknown optional-header magic")
            };

            long directories = optional + (is64 ? 112 : 96);
            uint directoryCount = pe.U32(optional + (is64 ? 108 : 92));
            if (directoryCount < 2 || optionalSize < (is64 ? 112 : 96) + 16)
                return new List<string>(); // no import directory declared

            uint importRva = pe.U32(directories + 8); // directory 1
            if (importRva == 0)
                return new List<string>();

            var sections = new List<(uint VirtualAddress, uint VirtualSize, uint RawPointer, uint RawSize)>();
            long sectionTable = optional + optionalSize;
            for (int i = 0; i < sectionCount; i++)
            {
                long s = sectionTable + (long)i * 40;
                sections.Add((pe.U32(s + 12), pe.U32(s + 8), pe.U32(s + 20), pe.U32(s + 16)));
            }

            long RvaToOffset(uint rva)
            {
                foreach (var section in sections)
                {
                    uint span = Math.Max(section.VirtualSize, section.RawSize);
                    if (rva >= section.VirtualAddress && rva < section.VirtualAddress + span)
                    {
                        long offset = (long)section.RawPointer + (rva - section.VirtualAddress);
                        if (offset < 0 || offset >= pe.Length)
                            throw new InvalidDataException("RVA maps outside file");
                        return offset;
                    }
                }
                // Header-resident data (RVA == file offset below the
                // first section) is legal and does occur.
                if (rva < pe.Length)
                    return rva;
                throw new InvalidDataException("RVA not in any section");
            }

            var entries = new List<string>();
            long descriptor = RvaToOffset(importRva);

            for (int d = 0; d < MaxDescriptors; d++, descriptor += 20)
            {
                uint originalFirstThunk = pe.U32(descriptor);
                uint nameRva = pe.U32(descriptor + 12);
                uint firstThunk = pe.U32(descriptor + 16);

                if (originalFirstThunk == 0 && nameRva == 0 && firstThunk == 0)
                    break; // terminator

                string dll = NormalizeDllName(pe.CString(RvaToOffset(nameRva), 256));
                uint thunkRva = originalFirstThunk != 0 ? originalFirstThunk : firstThunk;
                if (thunkRva == 0 || dll.Length == 0)
                    continue;

                long thunk = RvaToOffset(thunkRva);
                int thunkSize = is64 ? 8 : 4;
                ulong ordinalFlag = is64 ? 0x8000000000000000UL : 0x80000000UL;

                for (int t = 0; t < MaxThunksPerDll; t++, thunk += thunkSize)
                {
                    ulong value = is64 ? pe.U64(thunk) : pe.U32(thunk);
                    if (value == 0)
                        break;

                    string function;
                    if ((value & ordinalFlag) != 0)
                    {
                        function = "ord" + (value & 0xFFFF).ToString(CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        uint hintNameRva = (uint)(value & 0x7FFFFFFF);
                        // hint (u16) precedes the name
                        function = pe.CString(RvaToOffset(hintNameRva) + 2, 512)
                            .ToLowerInvariant();
                    }

                    if (function.Length > 0)
                        entries.Add(dll + "." + function);

                    if (entries.Count >= MaxEntries)
                        return entries;
                }
            }

            return entries;
        }

        private static string NormalizeDllName(string name)
        {
            string dll = name.Trim().ToLowerInvariant();
            foreach (string ext in new[] { ".dll", ".ocx", ".sys" })
            {
                if (dll.EndsWith(ext, StringComparison.Ordinal))
                {
                    dll = dll.Substring(0, dll.Length - ext.Length);
                    break;
                }
            }
            return dll;
        }

        /// <summary>
        /// Random-access PE reader: root binaries are ~100-200 MB,
        /// so header/import parsing reads only the ranges it needs
        /// instead of slurping the file. All reads bounds-check and
        /// throw InvalidDataException past EOF.
        /// </summary>
        private sealed class PeReader : IDisposable
        {
            private readonly FileStream _stream;

            public PeReader(string path)
            {
                _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Length = _stream.Length;
            }

            public long Length { get; }

            public void Dispose() => _stream.Dispose();

            public byte[] ReadAt(long offset, int count)
            {
                if (offset < 0 || count < 0 || offset > Length - count)
                    throw new InvalidDataException("Read past end of file");

                byte[] buffer = new byte[count];
                _stream.Seek(offset, SeekOrigin.Begin);
                int done = 0;
                while (done < count)
                {
                    int read = _stream.Read(buffer, done, count - done);
                    if (read <= 0)
                        throw new InvalidDataException("Short read");
                    done += read;
                }
                return buffer;
            }

            public ushort U16(long offset)
            {
                byte[] b = ReadAt(offset, 2);
                return (ushort)(b[0] | (b[1] << 8));
            }

            public uint U32(long offset)
            {
                byte[] b = ReadAt(offset, 4);
                return (uint)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24));
            }

            public int I32(long offset) => unchecked((int)U32(offset));

            public ulong U64(long offset)
            {
                byte[] b = ReadAt(offset, 8);
                ulong value = 0;
                for (int i = 7; i >= 0; i--)
                    value = (value << 8) | b[i];
                return value;
            }

            public string CString(long offset, int maxLength)
            {
                if (offset < 0 || offset >= Length)
                    throw new InvalidDataException("String offset outside file");

                int count = (int)Math.Min(maxLength, Length - offset);
                byte[] bytes = ReadAt(offset, count);
                int end = Array.IndexOf(bytes, (byte)0);
                if (end < 0)
                    end = bytes.Length;
                return Encoding.ASCII.GetString(bytes, 0, end);
            }
        }

        // ============================================================
        // Pin store: Check / Learn
        // ============================================================

        /// <summary>
        /// Compares root binaries under <paramref name="root"/>
        /// against the fuzzy/imphash pin for
        /// <paramref name="versionGuid"/>. No pin yet (first sight
        /// of this GUID) or everything identical: empty result.
        /// Missing pinned files are not reported here --
        /// VerifiedBuildPins already hard-fails those, and
        /// double-reporting would bury the classification this
        /// layer adds. Never throws.
        /// </summary>
        public static HeuristicResult Check(string root, string versionGuid)
        {
            var failures = new List<IntegrityFinding>();
            var warnings = new List<IntegrityFinding>();
            var result = new HeuristicResult(failures, warnings);

            if (String.IsNullOrEmpty(root) || String.IsNullOrEmpty(versionGuid) ||
                !Paths.Initialized || !Directory.Exists(root))
                return result;

            Dictionary<string, string>? pin;
            lock (StoreLock)
            {
                LoadStore().TryGetValue(versionGuid, out pin);
            }

            if (pin is null || pin.Count == 0)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"No fuzzy-hash pin recorded for {versionGuid} yet; skipping fuzzy check");
                return result;
            }

            string rootFull = Path.GetFullPath(root);

            foreach (var (key, pinnedFuzzy) in pin)
            {
                if (key.Contains('|'))
                    continue; // imphash/size side entries, handled below

                string relative = key;
                try
                {
                    string fullPath = Path.GetFullPath(Path.Combine(rootFull, relative));

                    // The pin file is local state, but a tampered
                    // store must not turn this into a read-anywhere
                    // primitive.
                    if (!fullPath.StartsWith(rootFull.TrimEnd('\\') + "\\",
                            StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!File.Exists(fullPath))
                        continue; // VerifiedBuildPins owns missing-file failures

                    long size = new FileInfo(fullPath).Length;
                    string currentFuzzy = ComputeFile(fullPath);
                    int similarity = Similarity(pinnedFuzzy, currentFuzzy);

                    pin.TryGetValue(relative + "|size", out string? pinnedSizeText);
                    long pinnedSize = Int64.TryParse(pinnedSizeText, NumberStyles.None,
                        CultureInfo.InvariantCulture, out long parsed) ? parsed : -1;

                    if (similarity >= NearMatchMinSimilarity && similarity <= NearMatchMaxSimilarity)
                    {
                        warnings.Add(Finding(relative, "FuzzyHashNearMatch",
                            $"Fuzzy similarity to the pinned genuine binary for this version is {similarity}/100 " +
                            $"(pinned {pinnedFuzzy}, current {currentFuzzy}, size {size} bytes" +
                            (pinnedSize >= 0 ? $", pinned size {pinnedSize} bytes" : "") +
                            "). Near-but-not-identical is the shape of a genuine binary with a small patch " +
                            "applied; the exact-hash pin is the hard gate, this classifies the change."));
                    }
                    else if (similarity == 0 && pinnedSize >= 0 && IsSizeIsh(size, pinnedSize))
                    {
                        warnings.Add(Finding(relative, "FuzzyHashNearMatch",
                            $"Fuzzy similarity to the pinned genuine binary for this version is 0/100 at a " +
                            $"pinned-like size ({size} bytes vs pinned {pinnedSize} bytes; pinned {pinnedFuzzy}, " +
                            $"current {currentFuzzy}). Same name and size, unrelated content: wholesale " +
                            "replacement rather than a patch."));
                    }

                    pin.TryGetValue(relative + "|imphash", out string? pinnedImphash);
                    if (!String.IsNullOrEmpty(pinnedImphash))
                    {
                        string currentImphash = ComputeImphash(fullPath);
                        if (currentImphash.Length > 0 &&
                            !String.Equals(pinnedImphash, currentImphash, StringComparison.OrdinalIgnoreCase))
                        {
                            warnings.Add(Finding(relative, "ImphashChanged",
                                $"Import hash changed for this version (pinned {pinnedImphash}, current " +
                                $"{currentImphash}): the binary's import surface differs from the pinned " +
                                "genuine build even where its size/content may look close."));
                        }
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Fuzzy check of '{relative}' failed; skipping file");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Fuzzy check for {versionGuid}: {warnings.Count} warning(s)");
            return result;
        }

        /// <summary>
        /// Records fuzzy hash + imphash + size for the root
        /// binaries of a build that has *passed* full verification.
        /// Callers must only call this after a pass, so a pin always
        /// describes a verified build (same contract as
        /// VerifiedBuildPins.Pin). Failures are logged, not thrown:
        /// losing a pin must not break a verified deploy.
        /// </summary>
        public static void Learn(string root, string versionGuid)
        {
            if (String.IsNullOrEmpty(root) || String.IsNullOrEmpty(versionGuid) ||
                !Paths.Initialized || !Directory.Exists(root))
                return;

            try
            {
                var pin = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (string relative in EnumerateRootBinaries(root))
                {
                    try
                    {
                        string fullPath = Path.Combine(root, relative);
                        pin[relative] = ComputeFile(fullPath);
                        pin[relative + "|size"] =
                            new FileInfo(fullPath).Length.ToString(CultureInfo.InvariantCulture);

                        string imphash = ComputeImphash(fullPath);
                        if (imphash.Length > 0)
                            pin[relative + "|imphash"] = imphash;
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Could not fuzzy-pin '{relative}'; skipping file");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }

                if (pin.Count == 0)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"No root binaries under {root}; not fuzzy-pinning {versionGuid}");
                    return;
                }

                lock (StoreLock)
                {
                    var store = LoadStore();
                    store[versionGuid] = pin;
                    SaveStore(store);
                }

                App.Logger.WriteLine(LOG_IDENT, $"Fuzzy-pinned {versionGuid} ({pin.Count} store entries)");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not fuzzy-pin {versionGuid}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private static bool IsSizeIsh(long size, long pinnedSize)
        {
            long slack = Math.Max(SizeIshSlackBytes, (long)(pinnedSize * SizeIshFraction));
            return Math.Abs(size - pinnedSize) <= slack;
        }

        private static IntegrityFinding Finding(string relative, string reasonCode, string detail) =>
            new(IntegrityLayer.HashPin, relative, reasonCode, detail);

        private static List<string> EnumerateRootBinaries(string root)
        {
            var result = new List<string>();

            try
            {
                foreach (string pattern in new[] { "*.exe", "*.dll" })
                {
                    foreach (string file in Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly))
                    {
                        result.Add(Path.GetFileName(file));
                        if (result.Count >= MaxRootBinaries)
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not enumerate root binaries under {root}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        // Caller must hold StoreLock. Tolerant load: missing or
        // corrupt store means "no pins", never a crash -- the next
        // verified build re-learns from scratch.
        private static Dictionary<string, Dictionary<string, string>> LoadStore()
        {
            var store = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (!Paths.Initialized || !File.Exists(PinsFile))
                    return store;

                string json = File.ReadAllText(PinsFile);
                if (String.IsNullOrWhiteSpace(json))
                    return store;

                var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json);
                if (parsed is null)
                    return store;

                foreach (var (guid, files) in parsed)
                {
                    if (files is null)
                        continue;
                    store[guid] = new Dictionary<string, string>(files, StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Fuzzy-hash pin store is unreadable/corrupt; treating as no pins");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            }

            return store;
        }

        // Caller must hold StoreLock. Atomic write (temp + move),
        // same as VerifiedBuildPins, so a crash mid-write cannot
        // corrupt the store.
        private static void SaveStore(Dictionary<string, Dictionary<string, string>> store)
        {
            string? directory = Path.GetDirectoryName(PinsFile);
            if (!String.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string json = JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = true });
            string tempFile = PinsFile + ".tmp";
            File.WriteAllText(tempFile, json);
            File.Move(tempFile, PinsFile, overwrite: true);
        }
    }
}
