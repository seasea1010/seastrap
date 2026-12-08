using System.IO.Compression;
using System.Security.Cryptography;

namespace Seastrap.Utility
{
    /// <summary>
    /// Item 42: shareable FastFlag preset codes.
    /// Format: TIDE-FF1.&lt;base64url(deflate(json))&gt;.&lt;checksum&gt;
    /// where the checksum is the first 8 hex chars of the SHA-256 of the
    /// uncompressed JSON, so a truncated or mistyped code is rejected
    /// before anything is imported. Decoding only returns the JSON; the
    /// caller feeds it through the existing validated JSON import path,
    /// so a share code can never apply anything a pasted JSON could not.
    /// </summary>
    internal static class FastFlagShareCode
    {
        public const string Prefix = "TIDE-FF1.";

        // a preset is a handful of flags; anything bigger is not a code
        // somebody pasted from a chat message
        private const int MaxCodeLength = 64 * 1024;
        private const int MaxJsonBytes = 256 * 1024;

        public static string Encode(IReadOnlyDictionary<string, object> flags)
        {
            var clean = flags
                .Where(pair => pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value!.ToString() ?? String.Empty);

            byte[] json = JsonSerializer.SerializeToUtf8Bytes(clean);

            using var output = new MemoryStream();

            using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                deflate.Write(json, 0, json.Length);

            string payload = ToBase64Url(output.ToArray());
            string checksum = Checksum(json);

            return $"{Prefix}{payload}.{checksum}";
        }

        /// <summary>
        /// Validates and decodes a share code back to FastFlag JSON.
        /// Returns null for anything malformed; never throws.
        /// </summary>
        public static string? TryDecode(string? code)
        {
            if (String.IsNullOrWhiteSpace(code))
                return null;

            code = code.Trim();

            if (code.Length > MaxCodeLength || !code.StartsWith(Prefix, StringComparison.Ordinal))
                return null;

            string rest = code[Prefix.Length..];
            int dot = rest.LastIndexOf('.');

            if (dot <= 0 || dot == rest.Length - 1)
                return null;

            string payload = rest[..dot];
            string checksum = rest[(dot + 1)..];

            if (checksum.Length != 8 || checksum.Any(c => !Uri.IsHexDigit(c)))
                return null;

            byte[] compressed;

            try
            {
                compressed = FromBase64Url(payload);
            }
            catch (FormatException)
            {
                return null;
            }

            try
            {
                using var input = new MemoryStream(compressed);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();

                // bounded inflate: a tiny code must not expand without limit
                var buffer = new byte[81920];
                int read;

                while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > MaxJsonBytes)
                        return null;

                    output.Write(buffer, 0, read);
                }

                byte[] json = output.ToArray();

                if (!String.Equals(Checksum(json), checksum, StringComparison.OrdinalIgnoreCase))
                    return null;

                string text = Encoding.UTF8.GetString(json);

                // shape check only; full per-entry validation happens in
                // the existing JSON import path the caller uses
                using var document = JsonDocument.Parse(text);

                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return null;

                return text;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
            {
                App.Logger.WriteLine("FastFlagShareCode::TryDecode", "Rejected a malformed share code");
                return null;
            }
        }

        private static string Checksum(byte[] json)
            => Convert.ToHexString(SHA256.HashData(json))[..8].ToLowerInvariant();

        private static string ToBase64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] FromBase64Url(string value)
        {
            string base64 = value.Replace('-', '+').Replace('_', '/');

            switch (base64.Length % 4)
            {
                case 2: base64 += "=="; break;
                case 3: base64 += "="; break;
                case 1: throw new FormatException("Invalid base64url length");
            }

            return Convert.FromBase64String(base64);
        }
    }
}
