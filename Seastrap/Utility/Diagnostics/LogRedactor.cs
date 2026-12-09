namespace Seastrap.Utility.Diagnostics
{
    /// <summary>
    /// Redacts secrets from log text before it is shown or copied
    /// (items 81/82/88). This is a display-side safety net, not a
    /// guarantee: patterns cover the credential shapes Tide and the
    /// Roblox client actually put in logs (the .ROBLOSECURITY
    /// cookie, auth tickets, bearer tokens, API keys, passwords in
    /// key=value / JSON / header form, URL query secrets, and long
    /// opaque hex/base64 blobs). Anything that looks like a secret
    /// is replaced wholesale; surrounding text is kept so the log
    /// stays useful for diagnosis. The user profile path is also
    /// masked, matching Logger's own convention.
    /// </summary>
    public static class LogRedactor
    {
        public const string Mask = "[redacted]";

        private static readonly (Regex Pattern, string Replacement)[] Rules =
        {
            // .ROBLOSECURITY cookie value, with or without the
            // "_|WARNING:-DO-NOT-SHARE-THIS..." prefix Roblox uses.
            (new Regex(@"_\|WARNING:[^""'\s,;]*", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                Mask),
            (new Regex(@"(\.ROBLOSECURITY\s*[:=]\s*)[^""'\s,;]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                "$1" + Mask),
            // CookieVault blobs: machine-bound, but still credential
            // material; keep only the scheme prefix as diagnostics.
            (new Regex(@"(?<prefix>\b(?:TPM1|DPAPI1):)[A-Za-z0-9+/=_\-]{4,}", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                "${prefix}" + Mask),
            // roblox-player launch URI ticket (gameinfo:<ticket>+...)
            (new Regex(@"(?<prefix>\bgameinfo:)[^\s+&;,\""'<>\]\)}]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                "${prefix}" + Mask),
            // Cookie / Authorization / API-key / CSRF / update-password
            // headers (whole value).
            (new Regex(@"((?:Cookie|Set-Cookie|Authorization|X-CSRF-TOKEN|x-apikey|api-key|apikey|X-Tide-Update-Password)\s*:\s*)[^\r\n]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                "$1" + Mask),
            // GitHub tokens in their issued shapes (too short for the
            // generic long-blob rules below).
            (new Regex(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})\b", RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                Mask),
            (new Regex(@"\bBearer\s+[A-Za-z0-9\-_\.=]+", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                "Bearer " + Mask),
            // key=value / key: value / "key":"value" for known secret names.
            (new Regex(@"(?i)\b(password|passwd|pwd|token|auth[_-]?ticket|ticket|api[_-]?key|apikey|secret|access[_-]?key|private[_-]?key|session[_-]?id|cookie|access[_-]?code|link[_-]?code|share[_-]?code|private[_-]?server[_-]?link[_-]?code|csrf[_-]?token|gameinfo|launch[_-]?data)\b(\s*[""']?\s*[:=]\s*[""']?)[^""'\s,;}\]]+",
                RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                "$1$2" + Mask),
            // URL query secrets: ?ticket=...&token=... etc.
            (new Regex(@"(?i)([?&](?:ticket|token|auth|key|api[_-]?key|password|secret|signature|sig|code|access[_-]?code|link[_-]?code|share[_-]?code|private[_-]?server[_-]?link[_-]?code|gameinfo|launch[_-]?data)=)[^&\s""']+",
                RegexOptions.Compiled, TimeSpan.FromSeconds(1)),
                "$1" + Mask),
            // Roblox auth ticket shape (hex with dashes is common in
            // join scripts) and other long opaque blobs. Deliberately
            // conservative lengths so version GUIDs (32 hex chars,
            // e.g. version-0123456789abcdef...) stay readable: only
            // 64+ hex chars or 48+ base64 chars with mixed classes.
            (new Regex(@"\b[0-9a-fA-F]{64,}\b", RegexOptions.Compiled, TimeSpan.FromSeconds(1)), Mask),
            (new Regex(@"\b(?=[A-Za-z0-9+/=_-]{48,}\b)(?=[A-Za-z0-9+/=_-]*[a-z])(?=[A-Za-z0-9+/=_-]*[A-Z])(?=[A-Za-z0-9+/=_-]*[0-9])[A-Za-z0-9+/=_-]{48,}\b",
                RegexOptions.Compiled, TimeSpan.FromSeconds(1)), Mask),
        };

        public static string Redact(string? text)
        {
            if (String.IsNullOrEmpty(text))
                return String.Empty;

            string result = text;

            string profile = Paths.UserProfile;
            if (!String.IsNullOrEmpty(profile))
                result = result.Replace(profile, "%UserProfile%", StringComparison.InvariantCultureIgnoreCase);

            foreach ((Regex pattern, string replacement) in Rules)
            {
                try
                {
                    result = pattern.Replace(result, replacement);
                }
                catch (RegexMatchTimeoutException)
                {
                    // A pathological line must not hang the viewer;
                    // fail closed for that line.
                    return Mask;
                }
            }

            return result;
        }
    }
}
