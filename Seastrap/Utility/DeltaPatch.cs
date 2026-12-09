using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Delta update patches (item 92).
    ///
    /// Format "TIDEDLT1": magic, base SHA-256, target SHA-256, target
    /// length, then a sequence of copy-from-base / literal ops. This is a
    /// deliberately simple block-copy patch (4 KiB minimum matches, byte-wise scan), not a
    /// general bsdiff: Tide.exe is a single-file publish, so most of the
    /// payload is unchanged between patch releases and block copies
    /// capture the bulk of the saving without a native dependency.
    ///
    /// Safety contract (unchanged from the 1.5.18 full-download flow):
    /// a patch is only applied when the running exe's SHA-256 exactly
    /// matches the patch's base hash, and the reconstructed file must
    /// still pass every existing gate in UpdateManager — feed SHA-256,
    /// advertised size, product-version check, and the Authenticode
    /// same-signer check — before it is ever started. Any delta failure
    /// falls back to the full download; a delta can therefore only save
    /// bandwidth, never weaken verification.
    /// </summary>
    internal static class DeltaPatch
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TIDEDLT1");
        private const int BlockSize = 4096;
        private const long MaxTargetBytes = 64L * 1024 * 1024;
        private const int MaxOps = 1_000_000;

        public static byte[] Sha256OfFile(string path)
        {
            using var stream = File.OpenRead(path);
            return SHA256.HashData(stream);
        }

        /// <summary>Create a patch from baseBytes to targetBytes.
        /// Base offsets are indexed by their first 8 bytes (every 256
        /// bytes) and the target is scanned byte by byte, so matches
        /// are found even when an insertion shifted everything after
        /// it — the common case between two single-file publishes.
        /// A copy op is only emitted for a verified match of at least
        /// BlockSize bytes, so hash/key collisions cannot corrupt the
        /// result (and TryApply re-verifies the target hash anyway).
        /// </summary>
        public static byte[] Create(byte[] baseBytes, byte[] targetBytes)
        {
            // the same ceiling TryApply enforces on the target: a
            // patch this build would refuse to apply must not be
            // produced, and unbounded inputs must not be scanned
            // byte-by-byte into a memory/CPU sink
            if (baseBytes.Length == 0 || baseBytes.LongLength > MaxTargetBytes)
                throw new ArgumentException("Base file is empty or larger than the delta size limit", nameof(baseBytes));
            if (targetBytes.Length == 0 || targetBytes.LongLength > MaxTargetBytes)
                throw new ArgumentException("Target file is empty or larger than the delta size limit", nameof(targetBytes));

            var index = new Dictionary<long, List<int>>();
            for (int offset = 0; offset + BlockSize <= baseBytes.Length; offset += 256)
            {
                long key = BitConverter.ToInt64(baseBytes, offset);
                if (!index.TryGetValue(key, out var list))
                    index[key] = list = new List<int>();
                if (list.Count < 8)
                    list.Add(offset);
            }

            using var output = new MemoryStream();
            using var writer = new BinaryWriter(output);
            writer.Write(Magic);
            writer.Write(SHA256.HashData(baseBytes));
            writer.Write(SHA256.HashData(targetBytes));
            writer.Write((long)targetBytes.Length);

            int pos = 0;
            int literalStart = 0;

            void FlushLiteral(int end)
            {
                if (end <= literalStart)
                    return;
                writer.Write((byte)1);
                writer.Write((long)(end - literalStart));
                writer.Write(targetBytes, literalStart, end - literalStart);
            }

            while (pos + BlockSize <= targetBytes.Length)
            {
                long key = BitConverter.ToInt64(targetBytes, pos);
                int bestOffset = -1;
                int bestLength = 0;

                if (index.TryGetValue(key, out var candidates))
                {
                    foreach (int candidate in candidates)
                    {
                        int length = 0;
                        int maxLength = Math.Min(targetBytes.Length - pos, baseBytes.Length - candidate);

                        // cannot beat the match already found; skipping
                        // keeps near-match inputs from turning the scan
                        // quadratic
                        if (maxLength <= bestLength)
                            continue;
                        while (length < maxLength && targetBytes[pos + length] == baseBytes[candidate + length])
                            length++;

                        if (length > bestLength)
                        {
                            bestLength = length;
                            bestOffset = candidate;
                        }
                    }
                }

                if (bestOffset >= 0 && bestLength >= BlockSize)
                {
                    FlushLiteral(pos);
                    writer.Write((byte)0);
                    writer.Write((long)bestOffset);
                    writer.Write((long)bestLength);
                    pos += bestLength;
                    literalStart = pos;
                }
                else
                {
                    pos++;
                }
            }

            FlushLiteral(targetBytes.Length);
            writer.Write((byte)255);
            writer.Flush();
            return output.ToArray();
        }

        /// <summary>
        /// Apply a patch to baseBytes. Returns null on any inconsistency
        /// (wrong base, truncated/oversized ops, target hash mismatch);
        /// callers must fall back to a full download, never retry the
        /// same patch.
        /// </summary>
        public static byte[]? TryApply(byte[] baseBytes, byte[] patchBytes)
        {
            try
            {
                using var input = new MemoryStream(patchBytes);
                using var reader = new BinaryReader(input);

                // a patch larger than the largest target it may
                // reconstruct (plus header/op overhead already inside
                // that bound in practice) is not a Tide delta; cap
                // before allocating anything from its claims. The
                // caller additionally caps the download to the
                // advertised delta size.
                if (patchBytes.LongLength > MaxTargetBytes + 1024 * 1024)
                    return null;

                if (patchBytes.Length < Magic.Length + 32 + 32 + 8 + 1)
                    return null;

                if (!reader.ReadBytes(Magic.Length).SequenceEqual(Magic))
                    return null;

                byte[] baseHash = reader.ReadBytes(32);
                byte[] targetHash = reader.ReadBytes(32);
                long targetLength = reader.ReadInt64();

                if (baseHash.Length != 32 || targetHash.Length != 32)
                    return null;

                if (baseBytes.LongLength > MaxTargetBytes)
                    return null;

                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(baseBytes), baseHash))
                    return null;

                if (targetLength <= 0 || targetLength > MaxTargetBytes)
                    return null;

                // Do not pre-allocate the claimed target size: a
                // tiny patch claiming 64 MiB would force that
                // allocation before a single op is validated.
                using var output = new MemoryStream((int)Math.Min(targetLength, 1024 * 1024));

                for (int ops = 0; ; ops++)
                {
                    if (ops > MaxOps)
                        return null;

                    int kind = input.ReadByte();
                    if (kind == 255)
                        break;
                    if (kind < 0)
                        return null;

                    if (kind == 0)
                    {
                        long offset = reader.ReadInt64();
                        long length = reader.ReadInt64();

                        // compare by subtraction, never by adding two
                        // patch-controlled values: offset+length near
                        // long.MaxValue would wrap negative and slip
                        // past an addition-based bounds check
                        if (length <= 0 || length > targetLength
                            || offset < 0 || offset > baseBytes.LongLength - length
                            || length > targetLength - output.Length)
                            return null;

                        output.Write(baseBytes, (int)offset, (int)length);
                    }
                    else if (kind == 1)
                    {
                        long length = reader.ReadInt64();

                        if (length <= 0 || length > targetLength
                            || length > targetLength - output.Length
                            || length > input.Length - input.Position)
                            return null;

                        byte[] literal = reader.ReadBytes((int)length);
                        if (literal.Length != length)
                            return null;

                        output.Write(literal, 0, literal.Length);
                    }
                    else
                    {
                        return null;
                    }
                }

                // nothing may follow the terminator: trailing bytes
                // would be unauthenticated by the target hash check
                // below (the feed delta hash covers the whole file,
                // but the format itself must be exact)
                if (input.Position != input.Length)
                    return null;

                byte[] result = output.ToArray();

                if (result.LongLength != targetLength)
                    return null;

                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(result), targetHash))
                    return null;

                return result;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("DeltaPatch", "Delta patch could not be applied");
                App.Logger.WriteException("DeltaPatch", ex);
                return null;
            }
        }
    }
}
