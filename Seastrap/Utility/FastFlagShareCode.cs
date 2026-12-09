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
    /// caller feeds it through the JSON import path. That import path
    /// applies whatever it is given, so the validation that keeps a
    /// pasted share code (untrusted text from a chat message) from
    /// planting arbitrary or dangerous flags lives here: every entry
    /// must be a well-formed FastFlag of a known prefix with a value
    /// shape matching its type, and flags that point the client at
    /// other endpoints, weaken its security checks, or look like they
    /// carry a credential are refused outright. A code with even one
    /// such entry is rejected as a whole, so nothing is ever applied
    /// partially or silently. Encoding applies the same filter, so a
    /// credential-looking flag in the user's own set never leaves the
    /// machine inside a code they share.
    /// </summary>
    internal static class FastFlagShareCode
    {
        public const string Prefix = "TIDE-FF1.";

        // a preset is a handful of flags; anything bigger is not a code
        // somebody pasted from a chat message
        private const int MaxCodeLength = 64 * 1024;
        private const int MaxJsonBytes = 256 * 1024;
        private const int MaxFlags = 256;
        private const int MaxValueLength = 512;

        // same name prefixes the FastFlag editor / settings import accept
        private static readonly string[] ValidPrefixes =
        {
            "FFlag", "DFFlag", "SFFlag", "FInt", "DFInt", "SFInt",
            "FString", "DFString", "SFString", "FLog", "DFLog"
        };

        /// <summary>
        /// Name fragments that make a flag unsafe to accept from (or
        /// send to) another person: endpoint redirection, credential
        /// material, and switches for the client's own security /
        /// integrity checks. Matched case-insensitively anywhere in
        /// the name; a false positive only means that one flag has to
        /// be set by hand in the editor instead of via a share code.
        /// </summary>
        private static readonly string[] DangerousNameFragments =
        {
            "cookie", "password", "passwd", "secret", "token",
            "credential", "auth", "apikey", "api_key",
            "url", "uri", "endpoint", "host", "proxy", "redirect",
            "certificate", "ssl", "tls", "http",
            "upload", "telemetry", "analytics", "crashreport",
            "security", "signature", "verify", "verification",
            "integrity", "anticheat", "byfron", "hyperion",
            "bypass", "disablecheck", "skipcheck"
        };

        internal static bool IsShareableFlag(string name, string value)
        {
            if (String.IsNullOrEmpty(name) || name.Length > 128
                || value is null || value.Length > MaxValueLength)
                return false;

            if (!ValidPrefixes.Any(name.StartsWith))
                return false;

            if (!name.All(x => Char.IsLetterOrDigit(x) || x == '_'))
                return false;

            string lower = name.ToLowerInvariant();

            if (DangerousNameFragments.Any(lower.Contains))
                return false;

            // a value must never smuggle an endpoint, a UNC/device
            // path or control characters into the client config
            if (value.Contains("://", StringComparison.Ordinal)
                || value.StartsWith("\\\\", StringComparison.Ordinal)
                || value.Any(Char.IsControl))
                return false;

            bool isBool = name.StartsWith("FFlag", StringComparison.Ordinal)
                || name.StartsWith("DFFlag", StringComparison.Ordinal)
                || name.StartsWith("SFFlag", StringComparison.Ordinal);
            bool isInt = name.StartsWith("FInt", StringComparison.Ordinal)
                || name.StartsWith("DFInt", StringComparison.Ordinal)
                || name.StartsWith("SFInt", StringComparison.Ordinal);

            // place/datacenter filter variants carry "value;id;id"
            if (name.EndsWith("_PlaceFilter", StringComparison.Ordinal)
                || name.EndsWith("_DataCenterFilter", StringComparison.Ordinal))
            {
                string head = value.Split(';')[0];
                return value.Contains(';')
                    && value.Split(';').Skip(1).All(part =>
                        part.Length > 0 && part.All(Char.IsDigit))
                    && (!isBool || IsBoolText(head))
                    && (!isInt || Int32.TryParse(head, out _));
            }

            if (isBool && !IsBoolText(value))
                return false;

            if (isInt && !Int32.TryParse(value, out _))
                return false;

            return true;
        }

        private static bool IsBoolText(string value) =>
            String.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || String.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

        public static string Encode(IReadOnlyDictionary<string, object> flags)
        {
            var clean = new Dictionary<string, string>();
            int withheld = 0;

            foreach (var pair in flags)
            {
                string value = pair.Value?.ToString() ?? String.Empty;

                if (pair.Value is null || clean.Count >= MaxFlags
                    || !IsShareableFlag(pair.Key, value))
                {
                    withheld++;
                    continue;
                }

                clean[pair.Key] = value;
            }

            if (withheld > 0)
                App.Logger.WriteLine("FastFlagShareCode::Encode",
                    $"Withheld {withheld} flag(s) from the share code (not shareable or over the limit)");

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

                using var document = JsonDocument.Parse(text);

                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return null;

                // per-entry validation: the caller's import path
                // applies entries as-is, so anything that is not a
                // shareable flag rejects the whole code here
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int count = 0;

                foreach (var property in document.RootElement.EnumerateObject())
                {
                    count++;

                    string? value = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.True => "True",
                        JsonValueKind.False => "False",
                        JsonValueKind.Number => property.Value.GetRawText(),
                        _ => null
                    };

                    if (count > MaxFlags || value is null
                        || !seen.Add(property.Name)
                        || !IsShareableFlag(property.Name, value))
                    {
                        App.Logger.WriteLine("FastFlagShareCode::TryDecode",
                            "Rejected a share code containing a flag that is not shareable");
                        return null;
                    }
                }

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
