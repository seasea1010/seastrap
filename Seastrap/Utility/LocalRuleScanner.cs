namespace Seastrap.Utility
{
    /// <summary>
    /// YARA-style local string rules over a staged Roblox build,
    /// centred on the nightmare scenario for a downgrader: an old
    /// or archive-sourced build carrying a .ROBLOSECURITY cookie
    /// stealer (or a browser-password / Discord-token grabber, a
    /// RAT/keylogger, or an exploit loader) in a binary that is
    /// not genuinely Roblox-signed.
    ///
    /// Calibration contract: a genuine, Roblox-signed build must
    /// produce zero failures. The real client legitimately contains
    /// ".ROBLOSECURITY", DPAPI imports and auth endpoints, so every
    /// rule is downgraded to a warning for Roblox-signed files.
    /// For everything else, a STRONG rule is a combination a
    /// legitimate third-party binary in a Roblox tree essentially
    /// never contains (cookie name + exfiltration endpoint, browser
    /// credential-store path + DPAPI decryption, token-grabber
    /// regex literals, ...) and is a failure; a single weak string
    /// is a warning. When a strong rule fires for a file, weak
    /// warnings for that file are suppressed as noise.
    ///
    /// Owner-extendable rules live in Paths.Base\IntegrityRules.txt
    /// (created with a documented template if missing). Format:
    ///
    ///   # comment lines start with '#'; blank lines are ignored
    ///   rule MyRuleName
    ///   severity strong          # strong (failure) | weak (warning); default strong
    ///   condition all            # all = every pattern must match; any = one is enough; default all
    ///   string ascii ".ROBLOSECURITY"
    ///   string wide "discord.com/api/webhooks"
    ///   string text "api.telegram.org/bot"
    ///   hex 4D 5A ?? 90 00
    ///   end
    ///
    /// - "string ascii" matches the literal as ASCII bytes,
    ///   "string wide" as UTF-16LE, "string text" as either.
    ///   Matching is case-insensitive. Inside the quotes, \" \\
    ///   \n \r \t and \xNN escapes are supported.
    /// - "hex" is a byte pattern; ?? is a single-byte wildcard.
    /// - A malformed rule is skipped and logged; it never aborts
    ///   the scan. Caps: 1 MiB rule file, 200 custom rules,
    ///   200 patterns per rule.
    ///
    /// Defensive by construction: per-file work is wrapped so no
    /// exception escapes <see cref="Scan"/> (a crashing file
    /// becomes a MalformedPe warning), scans are size-capped, and
    /// only binary/script/text-ish extensions (plus extensionless
    /// files) are scanned, so content packs and textures cannot
    /// false-positive or stall the layer.
    /// </summary>
    public static class LocalRuleScanner
    {
        private const string LOG_IDENT = "LocalRuleScanner";

        private const long ScanCapBytes = 64L * 1024 * 1024;    // per file
        private const int MaxFilesEnumerated = 50_000;
        private const long MaxRuleFileBytes = 1024 * 1024;
        private const int MaxCustomRules = 200;
        private const int MaxPatternsPerRule = 200;

        private static readonly HashSet<string> ScannedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".sys", ".ocx", ".cpl", ".scr", ".com", ".msi", ".jar",
            ".bat", ".cmd", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".hta", ".py", ".lua",
            ".txt", ".json", ".xml", ".ini", ".cfg", ".config", ".url", ".md", ".toml", ".yaml", ".yml"
        };

        // ---- rule model -------------------------------------------
        // A rule is an AND of groups; each group is an OR of text
        // patterns. Built-in strong rules use 2-3 groups (the
        // combination is the signal); weak rules use one group with
        // one pattern. Custom rules map onto the same model:
        // condition all = one group per pattern, condition any =
        // a single group holding every pattern.

        private sealed class RulePattern
        {
            public string Display = "";
            public byte[]? Ascii;       // lower-cased ASCII bytes
            public byte[]? Wide;        // lower-cased UTF-16LE bytes
            public byte[]? HexBytes;    // with HexMask (0xFF = exact, 0x00 = ??)
            public byte[]? HexMask;
        }

        private sealed class Rule
        {
            public string Name = "";
            public bool Strong;
            public List<List<RulePattern>> Groups = new();
        }

        private static RulePattern Text(string value) => new()
        {
            Display = value,
            Ascii = Encoding.ASCII.GetBytes(value.ToLowerInvariant()),
            Wide = Encoding.Unicode.GetBytes(value.ToLowerInvariant())
        };

        private static Rule StrongRule(string name, params string[][] groups) => new()
        {
            Name = name,
            Strong = true,
            Groups = groups.Select(g => g.Select(Text).ToList()).ToList()
        };

        private static Rule WeakRule(string name, string pattern) => new()
        {
            Name = name,
            Strong = false,
            Groups = new List<List<RulePattern>> { new() { Text(pattern) } }
        };

        // ---- built-in rules ---------------------------------------
        // Ordered strongest-signal first; every strong rule that
        // matches is reported (a stealer often trips several).

        private static readonly string[] CookieNames = { ".ROBLOSECURITY", "ROBLOSECURITY" };

        private static readonly string[] ExfilEndpoints =
        {
            "discord.com/api/webhooks", "discordapp.com/api/webhooks",
            "discord.com/api/v9/users/@me", "discord.com/api/v10/users/@me",
            "api.telegram.org/bot", "webhook.site", "requestbin",
            "pipedream.net", "ngrok.io", "ngrok-free.app", "trycloudflare.com",
            "pastebin.com/api", "hastebin", "transfer.sh", "file.io",
            "anonfiles", "grabify", "iplogger", "2no.co", "webhook"
        };

        private static readonly string[] BrowserCredentialStores =
        {
            "Login Data", "Network\\Cookies", "Network/Cookies",
            "cookies.sqlite", "Local State", "Web Data", "logins.json",
            "key4.db", "Local Storage\\leveldb", "Local Storage/leveldb"
        };

        private static readonly string[] DpapiMarkers =
        {
            "CryptUnprotectData", "DPAPI", "ProtectedData.Unprotect",
            "os_crypt", "encrypted_key", "app_bound_encrypted_key",
            "BCryptDecrypt", "sqlite3_open"
        };

        private static readonly List<Rule> BuiltInRules = new()
        {
            // THE centrepiece: cookie name + somewhere to send it.
            StrongRule("RoblosecurityCookieStealer", CookieNames, ExfilEndpoints),

            // Cookie name + Roblox auth/account endpoints: the
            // validate-and-use half of a stealer (checks the stolen
            // cookie, reads Robux/premium, changes email/password).
            StrongRule("RoblosecurityAuthAbuse", CookieNames, new[]
            {
                "auth.roblox.com", "users.roblox.com", "economy.roblox.com",
                "accountinformation.roblox.com", "accountsettings.roblox.com",
                "auth/ticket", "x-csrf-token", "Cookie:"
            }),

            // Browser credential theft: Chromium/Firefox store
            // paths + the decryption needed to read them.
            StrongRule("BrowserCookieDbTheft", BrowserCredentialStores, DpapiMarkers),

            // Discord token grabber: leveldb store + token +
            // exfiltration endpoint.
            StrongRule("DiscordTokenGrabber",
                new[] { "leveldb", "DiscordCanary", "discordptb", "Discord\\Local Storage", "discord/local storage" },
                new[] { "token", "Authorization" },
                ExfilEndpoints),

            // The literal token-matching regexes grabbers embed.
            // A legitimate binary has no reason to carry these.
            StrongRule("DiscordTokenRegexStealer", new[]
            {
                "[\\w-]{24}\\.[\\w-]{6}", "mfa\\.[\\w-]{84}",
                "[A-Za-z0-9_-]{24}\\.[A-Za-z0-9_-]{6}",
                "[\\w-]{24}\\.[\\w-]{6}\\.[\\w-]{27}",
                "dQw4w9WgXcQ:"
            }),

            // Generic stealer-kit vocabulary + payload/exfil.
            StrongRule("GenericStealerKit",
                new[] { "stealer", "grabber", "passwords.txt", "cookies.txt", "tokens.txt", "creditcards.txt", "autofill", "screenshot.jpg" },
                new[] { "webhook", "telegram", "cookie", "password", "token", ".ROBLOSECURITY" }),

            // Telegram-bot exfiltration of credentials.
            StrongRule("TelegramCredentialExfil",
                new[] { "api.telegram.org" },
                new[] { "cookie", "password", "token", "stealer", "grabber", ".ROBLOSECURITY", "Login Data" }),

            // SMTP/FTP credential exfiltration.
            StrongRule("SmtpFtpCredentialExfil",
                new[] { "smtp.gmail.com", "NetworkCredential", "ftp://", "SmtpClient" },
                new[] { "password", "cookie", "token", ".ROBLOSECURITY", "keylog" }),

            // RAT / keylogger: keyboard-hook APIs + logging/exfil.
            StrongRule("RatKeylogger",
                new[] { "GetAsyncKeyState", "SetWindowsHookEx", "WH_KEYBOARD_LL", "GetKeyboardState" },
                new[] { "keylog", "keystrokes", "webhook", "smtp", "ftp://", "screenshot" }),

            // Roblox exploit loaders/executors.
            StrongRule("RobloxExploitLoader",
                new[] { "krnl", "synapse x", "fluxus", "delta executor", "script-ware", "lua executor", "gethui", "identifyexecutor", "exploit", "injector" },
                new[] { "inject", ".dll", "loadstring", "HttpGet", "webhook", ".ROBLOSECURITY" }),

            // Remote-Lua fetch-and-run, the executor one-liner.
            StrongRule("RemoteLuaLoader", new[]
            {
                "loadstring(game:HttpGet", "loadstring(game:httpget",
                "game:HttpGetAsync", "HttpGet(\"http"
            }),

            // ---- weak single-string warnings ----------------------
            WeakRule("RoblosecurityStringPresent", ".ROBLOSECURITY"),
            WeakRule("DiscordWebhookPresent", "discord.com/api/webhooks"),
            WeakRule("TelegramBotApiPresent", "api.telegram.org/bot"),
            WeakRule("BrowserLoginDataPathPresent", "Login Data"),
            WeakRule("BrowserCookiesPathPresent", "Network\\Cookies"),
            WeakRule("FirefoxCookiesPathPresent", "cookies.sqlite"),
            WeakRule("DpapiDecryptPresent", "CryptUnprotectData"),
            WeakRule("KeyStatePollingPresent", "GetAsyncKeyState"),
            WeakRule("GlobalHookPresent", "SetWindowsHookEx"),
            WeakRule("RemoteThreadInjectionPresent", "CreateRemoteThread"),
            WeakRule("RemoteMemoryWritePresent", "WriteProcessMemory"),
            WeakRule("RemoteAllocPresent", "VirtualAllocEx"),
            WeakRule("ProcessHollowingPresent", "NtUnmapViewOfSection"),
        };

        /// <summary>
        /// Scans the staged tree at <paramref name="root"/> with the
        /// built-in rules plus any owner rules from
        /// Paths.Base\IntegrityRules.txt.
        /// <paramref name="robloxSignedRelativePaths"/> are the
        /// relative paths layer 1 verified as Roblox-signed; for
        /// those, every match is a warning. Never throws.
        /// </summary>
        public static HeuristicResult Scan(string root, IReadOnlySet<string> robloxSignedRelativePaths)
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

                List<Rule> rules = new(BuiltInRules);
                rules.AddRange(LoadCustomRules());

                List<string> files;
                try
                {
                    files = EnumerateFiles(root);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Enumeration of '{root}' failed; rule scan skipped");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return result;
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Scanning {files.Count} staged files under '{root}' with {rules.Count} rules ({robloxSigned.Count} Roblox-signed)");

                foreach (string fullPath in files)
                {
                    string relative = NormalizeRelative(Path.GetRelativePath(root, fullPath));

                    try
                    {
                        ScanFile(fullPath, relative, robloxSigned.Contains(relative), rules, failures, warnings);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Rule scan of '{relative}' failed");
                        App.Logger.WriteException(LOG_IDENT, ex);
                        warnings.Add(Finding(relative, "MalformedPe",
                            $"Local rule scan could not complete for this file ({ex.GetType().Name}: {ex.Message}); treat as unverified by this layer."));
                    }
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Rule scan done: {failures.Count} failure(s), {warnings.Count} warning(s)");
                return result;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Rule scan failed unexpectedly");
                App.Logger.WriteException(LOG_IDENT, ex);
                return result;
            }
        }

        private static void ScanFile(
            string fullPath, string relative, bool robloxSigned,
            List<Rule> rules, List<IntegrityFinding> failures, List<IntegrityFinding> warnings)
        {
            string extension = Path.GetExtension(fullPath);

            if (extension.Length > 0 && !ScannedExtensions.Contains(extension))
                return;

            byte[] data = ReadCapped(fullPath, ScanCapBytes);

            if (data.Length == 0)
                return;

            // One lower-cased copy serves both ASCII and UTF-16LE
            // patterns: A-Z bytes fold to a-z, the zero bytes of
            // wide text are untouched.
            byte[] lowered = LowerAsciiCopy(data);

            var strongMatches = new List<(Rule Rule, List<string> Matched)>();
            var weakMatches = new List<(Rule Rule, List<string> Matched)>();

            foreach (Rule rule in rules)
            {
                List<string>? matched = MatchRule(rule, data, lowered);

                if (matched is null)
                    continue;

                (rule.Strong ? strongMatches : weakMatches).Add((rule, matched));
            }

            foreach (var (rule, matched) in strongMatches)
            {
                string detail = $"{rule.Name}: matched {String.Join(", ", matched.Select(m => $"'{m}'"))}" +
                    (robloxSigned
                        ? " (Roblox-signed binary; downgraded to warning because the genuine client legitimately contains these strings)."
                        : " in a file that is not Roblox-signed.");

                if (robloxSigned)
                    warnings.Add(Finding(relative, "LocalRuleMatch", detail));
                else
                    failures.Add(Finding(relative, "LocalRuleMatch", detail));
            }

            // Weak warnings only add noise once a strong rule has
            // already named the file.
            if (strongMatches.Count == 0)
            {
                foreach (var (rule, matched) in weakMatches)
                {
                    warnings.Add(Finding(relative, "LocalRuleMatch",
                        $"{rule.Name}: matched {String.Join(", ", matched.Select(m => $"'{m}'"))}."));
                }
            }
        }

        // Returns the matched pattern display strings (one per
        // group) when every group has a hit, else null.
        private static List<string>? MatchRule(Rule rule, byte[] data, byte[] lowered)
        {
            var matched = new List<string>(rule.Groups.Count);

            foreach (List<RulePattern> group in rule.Groups)
            {
                string? hit = null;

                foreach (RulePattern pattern in group)
                {
                    if (Matches(pattern, data, lowered))
                    {
                        hit = pattern.Display;
                        break;
                    }
                }

                if (hit is null)
                    return null;

                matched.Add(hit);
            }

            return matched;
        }

        private static bool Matches(RulePattern pattern, byte[] data, byte[] lowered)
        {
            if (pattern.Ascii is { Length: > 0 } ascii
                && lowered.AsSpan().IndexOf(ascii) >= 0)
                return true;

            if (pattern.Wide is { Length: > 0 } wide
                && lowered.AsSpan().IndexOf(wide) >= 0)
                return true;

            if (pattern.HexBytes is { Length: > 0 } hex && pattern.HexMask is not null)
                return MatchesHex(data, hex, pattern.HexMask);

            return false;
        }

        private static bool MatchesHex(byte[] data, byte[] pattern, byte[] mask)
        {
            if (pattern.Length > data.Length)
                return false;

            // Anchor on the first exact byte when there is one.
            int anchor = -1;
            for (int i = 0; i < pattern.Length; i++)
            {
                if (mask[i] == 0xFF)
                {
                    anchor = i;
                    break;
                }
            }

            if (anchor < 0)
                return true; // all wildcards: matches anything non-empty

            int lastStart = data.Length - pattern.Length;
            int searchFrom = anchor;

            while (searchFrom <= lastStart + anchor)
            {
                int found = data.AsSpan(searchFrom, lastStart + anchor - searchFrom + 1)
                    .IndexOf(pattern[anchor]);

                if (found < 0)
                    return false;

                int start = searchFrom + found - anchor;
                bool ok = true;

                for (int i = 0; i < pattern.Length; i++)
                {
                    if (mask[i] == 0xFF && data[start + i] != pattern[i])
                    {
                        ok = false;
                        break;
                    }
                }

                if (ok)
                    return true;

                searchFrom += found + 1;
            }

            return false;
        }

        // ---- custom rule file -------------------------------------

        private static string RuleFilePath =>
            String.IsNullOrEmpty(Paths.Base)
                ? String.Empty
                : Path.Combine(Paths.Base, "IntegrityRules.txt");

        private const string RuleFileTemplate =
            "# Tide integrity rules -- owner-extendable local string rules.\r\n" +
            "# These run in addition to the built-in cookie-stealer /\r\n" +
            "# browser-theft / token-grabber / RAT / exploit-loader rules\r\n" +
            "# over every staged build. A strong match in a file that is\r\n" +
            "# not Roblox-signed blocks the install; matches in genuine\r\n" +
            "# Roblox-signed binaries are warnings only.\r\n" +
            "#\r\n" +
            "# Format (one rule per block):\r\n" +
            "#\r\n" +
            "#   rule MyRuleName\r\n" +
            "#   severity strong        # strong = failure, weak = warning (default strong)\r\n" +
            "#   condition all          # all = every pattern must match,\r\n" +
            "#                          # any = one pattern is enough (default all)\r\n" +
            "#   string ascii \".ROBLOSECURITY\"   # ASCII bytes only\r\n" +
            "#   string wide \"webhook\"           # UTF-16LE only\r\n" +
            "#   string text \"api.telegram.org\"  # ASCII or UTF-16LE\r\n" +
            "#   hex 4D 5A ?? 90                 # byte pattern, ?? = wildcard\r\n" +
            "#   end\r\n" +
            "#\r\n" +
            "# String matching is case-insensitive. Escapes inside the\r\n" +
            "# quotes: \\\" \\\\ \\n \\r \\t \\xNN. Lines starting with '#'\r\n" +
            "# are comments. A malformed rule is skipped and logged.\r\n" +
            "#\r\n" +
            "# Example (uncomment to enable):\r\n" +
            "# rule ExampleCookieExfil\r\n" +
            "# severity strong\r\n" +
            "# condition all\r\n" +
            "# string text \".ROBLOSECURITY\"\r\n" +
            "# string text \"example-exfil.invalid\"\r\n" +
            "# end\r\n";

        private static List<Rule> LoadCustomRules()
        {
            var rules = new List<Rule>();
            string path = RuleFilePath;

            if (String.IsNullOrEmpty(path))
                return rules;

            try
            {
                if (!File.Exists(path))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, RuleFileTemplate);
                    App.Logger.WriteLine(LOG_IDENT, $"Created rule template at '{path}'");
                    return rules;
                }

                var info = new FileInfo(path);

                if (info.Length > MaxRuleFileBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Rule file '{path}' exceeds {MaxRuleFileBytes} bytes; custom rules skipped");
                    return rules;
                }

                string[] lines = File.ReadAllLines(path);
                Rule? current = null;
                bool conditionAny = false;
                var patterns = new List<RulePattern>();

                void FinishRule()
                {
                    if (current is null)
                        return;

                    if (patterns.Count == 0)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Custom rule '{current.Name}' has no patterns; skipped");
                    }
                    else if (rules.Count >= MaxCustomRules)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Custom rule cap ({MaxCustomRules}) reached; '{current.Name}' skipped");
                    }
                    else
                    {
                        current.Groups = conditionAny
                            ? new List<List<RulePattern>> { new(patterns) }
                            : patterns.Select(p => new List<RulePattern> { p }).ToList();
                        rules.Add(current);
                    }

                    current = null;
                    patterns = new List<RulePattern>();
                    conditionAny = false;
                }

                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();

                    if (line.Length == 0 || line.StartsWith("#"))
                        continue;

                    string keyword = line.Split(new[] { ' ', '\t' }, 2)[0].ToLowerInvariant();
                    string rest = line.Length > keyword.Length ? line.Substring(keyword.Length).Trim() : "";

                    switch (keyword)
                    {
                        case "rule":
                            FinishRule();
                            string name = rest.Split(new[] { ' ', '\t' }, 2)[0];
                            current = new Rule
                            {
                                Name = String.IsNullOrEmpty(name) ? "UnnamedCustomRule" : name,
                                Strong = true
                            };
                            break;

                        case "end":
                            FinishRule();
                            break;

                        case "severity":
                            if (current is not null)
                                current.Strong = !String.Equals(rest, "weak", StringComparison.OrdinalIgnoreCase);
                            break;

                        case "condition":
                            conditionAny = String.Equals(rest, "any", StringComparison.OrdinalIgnoreCase);
                            break;

                        case "string":
                            if (current is not null && patterns.Count < MaxPatternsPerRule
                                && TryParseStringPattern(rest, out RulePattern? pattern) && pattern is not null)
                            {
                                patterns.Add(pattern);
                            }
                            else if (current is not null)
                            {
                                App.Logger.WriteLine(LOG_IDENT,
                                    $"Skipped malformed string pattern in custom rule '{current.Name}': {line}");
                            }
                            break;

                        case "hex":
                            if (current is not null && patterns.Count < MaxPatternsPerRule
                                && TryParseHexPattern(rest, out RulePattern? hexPattern) && hexPattern is not null)
                            {
                                patterns.Add(hexPattern);
                            }
                            else if (current is not null)
                            {
                                App.Logger.WriteLine(LOG_IDENT,
                                    $"Skipped malformed hex pattern in custom rule '{current.Name}': {line}");
                            }
                            break;

                        default:
                            App.Logger.WriteLine(LOG_IDENT, $"Ignored unknown rule-file line: {line}");
                            break;
                    }
                }

                FinishRule();

                if (rules.Count > 0)
                    App.Logger.WriteLine(LOG_IDENT, $"Loaded {rules.Count} custom rule(s) from '{path}'");
            }
            catch (Exception ex)
            {
                // Custom rules are an owner extra; a broken file must
                // never take the built-in stealer rules down with it.
                App.Logger.WriteLine(LOG_IDENT, "Custom rules could not be loaded; built-in rules still apply");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return rules;
        }

        private static bool TryParseStringPattern(string rest, out RulePattern? pattern)
        {
            pattern = null;

            // rest: ascii|wide|text "..."
            int split = rest.IndexOfAny(new[] { ' ', '\t' });

            if (split <= 0)
                return false;

            string kind = rest.Substring(0, split).ToLowerInvariant();
            string quoted = rest.Substring(split).Trim();

            if (kind is not ("ascii" or "wide" or "text"))
                return false;

            if (!TryUnquote(quoted, out string value) || value.Length == 0 || value.Length > 512)
                return false;

            pattern = new RulePattern
            {
                Display = value,
                Ascii = kind is "ascii" or "text"
                    ? Encoding.ASCII.GetBytes(value.ToLowerInvariant())
                    : null,
                Wide = kind is "wide" or "text"
                    ? Encoding.Unicode.GetBytes(value.ToLowerInvariant())
                    : null
            };
            return true;
        }

        private static bool TryUnquote(string quoted, out string value)
        {
            value = "";

            if (quoted.Length < 2 || quoted[0] != '"' || quoted[quoted.Length - 1] != '"')
                return false;

            var builder = new StringBuilder(quoted.Length);

            for (int i = 1; i < quoted.Length - 1; i++)
            {
                char c = quoted[i];

                if (c != '\\')
                {
                    builder.Append(c);
                    continue;
                }

                if (++i >= quoted.Length - 1)
                    return false;

                switch (quoted[i])
                {
                    case 'n': builder.Append('\n'); break;
                    case 'r': builder.Append('\r'); break;
                    case 't': builder.Append('\t'); break;
                    case '"': builder.Append('"'); break;
                    case '\\': builder.Append('\\'); break;
                    case 'x':
                        if (i + 2 >= quoted.Length - 1
                            || !Byte.TryParse(quoted.Substring(i + 1, 2),
                                NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                            return false;
                        builder.Append((char)b);
                        i += 2;
                        break;
                    default:
                        return false;
                }
            }

            value = builder.ToString();
            return true;
        }

        private static bool TryParseHexPattern(string rest, out RulePattern? pattern)
        {
            pattern = null;

            string[] tokens = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            if (tokens.Length == 0 || tokens.Length > 1024)
                return false;

            var bytes = new byte[tokens.Length];
            var mask = new byte[tokens.Length];

            for (int i = 0; i < tokens.Length; i++)
            {
                if (tokens[i] == "??")
                {
                    bytes[i] = 0;
                    mask[i] = 0x00;
                }
                else if (tokens[i].Length == 2
                    && Byte.TryParse(tokens[i], NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out byte b))
                {
                    bytes[i] = b;
                    mask[i] = 0xFF;
                }
                else
                {
                    return false;
                }
            }

            pattern = new RulePattern
            {
                Display = "hex " + String.Join(" ", tokens),
                HexBytes = bytes,
                HexMask = mask
            };
            return true;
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

        private static byte[] LowerAsciiCopy(byte[] data)
        {
            byte[] lowered = new byte[data.Length];

            for (int i = 0; i < data.Length; i++)
            {
                byte b = data[i];
                lowered[i] = b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;
            }

            return lowered;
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
                        // Never follow reparse points out of the
                        // staged tree.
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
