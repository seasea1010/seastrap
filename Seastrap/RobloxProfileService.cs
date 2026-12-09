namespace Seastrap
{
    public enum RobloxProfileLoadStatus
    {
        Success,
        NoAccount,
        Error
    }

    public class RobloxProfileGroup
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public long MemberCount { get; set; }
        public string RoleName { get; set; } = string.Empty;
        public int RoleRank { get; set; }
        public string OwnerName { get; set; } = string.Empty;
        public bool HasVerifiedBadge { get; set; }
        public bool IsPrimary { get; set; }
    }

    public class RobloxProfileBadge
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public DateTimeOffset? AwardedDate { get; set; }
        public DateTimeOffset? CreatedDate { get; set; }
        public long AwardedCount { get; set; }
        public string UniverseName { get; set; } = string.Empty;
    }

    public class RobloxProfileOfficialBadge
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ImageUrl { get; set; } = string.Empty;
    }

    public class RobloxProfileWornItem
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string AssetTypeName { get; set; } = string.Empty;
    }

    public class RobloxProfileOutfit
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsEditable { get; set; }
    }

    public class RobloxProfileEmote
    {
        public long AssetId { get; set; }
        public string Name { get; set; } = string.Empty;
        public int Position { get; set; }
    }

    public class RobloxProfileGame
    {
        public long UniverseId { get; set; }
        public long RootPlaceId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public long PlaceVisits { get; set; }
        public DateTimeOffset? CreatedDate { get; set; }
        public DateTimeOffset? UpdatedDate { get; set; }
    }

    public class RobloxProfileData
    {
        public long UserId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public DateTimeOffset? CreatedDate { get; set; }
        public bool IsBanned { get; set; }
        public bool HasVerifiedBadge { get; set; }

        public long? FriendsCount { get; set; }
        public long? FollowersCount { get; set; }
        public long? FollowingCount { get; set; }

        // UserPresenceType: 0 offline, 1 online, 2 in game, 3 in Studio, 4 invisible
        public int? PresenceType { get; set; }
        public string PresenceLocation { get; set; } = string.Empty;
        public DateTimeOffset? LastOnline { get; set; }
        public bool? IsPremium { get; set; }

        public string AvatarType { get; set; } = string.Empty;
        public double? AvatarHeightScale { get; set; }
        public double? AvatarWidthScale { get; set; }
        public double? AvatarHeadScale { get; set; }
        public double? AvatarDepthScale { get; set; }
        public double? AvatarProportionScale { get; set; }
        public double? AvatarBodyTypeScale { get; set; }
        public bool DefaultShirtApplied { get; set; }
        public bool DefaultPantsApplied { get; set; }
        public Dictionary<string, long> BodyColorIds { get; } = new();

        public List<RobloxProfileGroup> Groups { get; } = new();
        public List<RobloxProfileBadge> Badges { get; } = new();
        public bool BadgesTruncated { get; set; }
        public List<RobloxProfileOfficialBadge> OfficialBadges { get; } = new();
        public List<RobloxProfileWornItem> WornItems { get; } = new();
        public List<RobloxProfileOutfit> Outfits { get; } = new();
        public long? OutfitsTotal { get; set; }
        public List<RobloxProfileEmote> Emotes { get; } = new();
        public List<string> UsernameHistory { get; } = new();
        public List<RobloxProfileGame> CreatedGames { get; } = new();
        public List<RobloxProfileGame> FavoriteGames { get; } = new();

        public int FailedSectionCount { get; set; }
        public bool HasPartialFailures => FailedSectionCount > 0;
    }

    /// <summary>
    /// Loads a rich profile for the active Tide account from Roblox's
    /// public APIs. The stored cookie is only used for the endpoints that
    /// need authentication (presence and Premium membership), is held in
    /// memory only, and is never logged. Optional sections fail
    /// independently: one broken endpoint must not blank the whole page.
    /// </summary>
    public static class RobloxProfileService
    {
        private const string LOG_IDENT = "RobloxProfileService";
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
        private const int MaxResponseBytes = 10 * 1024 * 1024;
        private const int MaxBadges = 500;
        private const int MaxUsernameHistory = 500;

        public static async Task<(RobloxProfileLoadStatus Status, RobloxProfileData? Profile)> GetProfileAsync()
        {
            StoredAccount? account;

            try
            {
                account = App.Accounts.ActiveAccount;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to read the active account");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (RobloxProfileLoadStatus.Error, null);
            }

            if (account is null || account.UserId <= 0)
                return (RobloxProfileLoadStatus.NoAccount, null);

            long userId = account.UserId;
            string? cookie = null;
            int failedSections = 0;

            try
            {
                cookie = CookieVault.Unprotect(account.EncryptedCookie);
            }
            catch (Exception ex)
            {
                // the public profile still loads; only presence and
                // Premium need the cookie
                failedSections++;
                App.Logger.WriteLine(LOG_IDENT, "Failed to decrypt the active account's cookie; loading the public profile only");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            JsonElement? core;

            try
            {
                core = await SendJsonAsync(HttpMethod.Get, $"https://users.roblox.com/v1/users/{userId}", null, null);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load the core Roblox profile");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (RobloxProfileLoadStatus.Error, null);
            }

            if (core is null || core.Value.ValueKind != JsonValueKind.Object)
                return (RobloxProfileLoadStatus.Error, null);

            var profile = new RobloxProfileData
            {
                UserId = GetLong(core.Value, "id") ?? userId,
                Username = GetString(core.Value, "name") ?? account.Username,
                DisplayName = GetString(core.Value, "displayName") ?? account.DisplayName,
                Description = GetString(core.Value, "description") ?? string.Empty,
                CreatedDate = GetDate(core.Value, "created"),
                IsBanned = GetBool(core.Value, "isBanned") ?? false,
                HasVerifiedBadge = GetBool(core.Value, "hasVerifiedBadge") ?? false
            };

            if (String.IsNullOrEmpty(profile.DisplayName))
                profile.DisplayName = profile.Username;

            // start every optional section, then parse as they land
            var friendsCountTask = TryGetJsonAsync("friends count", $"https://friends.roblox.com/v1/users/{userId}/friends/count");
            var followersCountTask = TryGetJsonAsync("followers count", $"https://friends.roblox.com/v1/users/{userId}/followers/count");
            var followingCountTask = TryGetJsonAsync("following count", $"https://friends.roblox.com/v1/users/{userId}/followings/count");
            var groupsTask = TryGetJsonAsync("groups", $"https://groups.roblox.com/v1/users/{userId}/groups/roles");
            var primaryGroupTask = TryGetJsonAsync("primary group", $"https://groups.roblox.com/v1/users/{userId}/groups/primary/role");
            var badgesTask = TryGetBadgesAsync(userId);
            var officialBadgesTask = TryGetJsonAsync("official badges", $"https://accountinformation.roblox.com/v1/users/{userId}/roblox-badges");
            var avatarTask = TryGetJsonAsync("avatar", $"https://avatar.roblox.com/v1/users/{userId}/avatar");
            var outfitsTask = TryGetJsonAsync("outfits", $"https://avatar.roblox.com/v1/users/{userId}/outfits?page=1&itemsPerPage=50");
            var usernameHistoryTask = TryGetUsernameHistoryAsync(userId);
            var createdGamesTask = TryGetJsonAsync("created games", $"https://games.roblox.com/v2/users/{userId}/games?accessFilter=Public&limit=50&sortOrder=Desc");
            var favoriteGamesTask = TryGetJsonAsync("favorite games", $"https://games.roblox.com/v2/users/{userId}/favorite/games?limit=50&sortOrder=Desc");
            var presenceTask = cookie is null
                ? Task.FromResult<JsonElement?>(null)
                : TrySendJsonAsync("presence", HttpMethod.Post, "https://presence.roblox.com/v1/presence/users",
                    new PresenceUsersRequest { UserIds = new List<long> { userId } }, cookie);
            var premiumTask = cookie is null
                ? Task.FromResult<JsonElement?>(null)
                : TrySendJsonAsync("premium", HttpMethod.Get, $"https://premiumfeatures.roblox.com/v1/users/{userId}/validate-membership", null, cookie);

            profile.FriendsCount = ParseCount(await friendsCountTask, ref failedSections);
            profile.FollowersCount = ParseCount(await followersCountTask, ref failedSections);
            profile.FollowingCount = ParseCount(await followingCountTask, ref failedSections);

            ParsePresence(profile, await presenceTask, cookie is not null, ref failedSections);
            ParsePremium(profile, await premiumTask, cookie is not null, ref failedSections);
            ParseGroups(profile, await groupsTask, await primaryGroupTask, ref failedSections);

            var (badges, badgesTruncated, badgesFailed) = await badgesTask;
            profile.Badges.AddRange(badges);
            profile.BadgesTruncated = badgesTruncated;

            if (badgesFailed)
                failedSections++;

            ParseOfficialBadges(profile, await officialBadgesTask, ref failedSections);
            ParseAvatar(profile, await avatarTask, ref failedSections);
            ParseOutfits(profile, await outfitsTask, ref failedSections);

            var (history, historyFailed) = await usernameHistoryTask;
            profile.UsernameHistory.AddRange(history);

            if (historyFailed)
                failedSections++;

            ParseGames(profile.CreatedGames, await createdGamesTask, ref failedSections);
            ParseGames(profile.FavoriteGames, await favoriteGamesTask, ref failedSections);

            profile.FailedSectionCount = failedSections;

            return (RobloxProfileLoadStatus.Success, profile);
        }

        #region Section parsing

        private static long? ParseCount(JsonElement? root, ref int failedSections)
        {
            if (root is null)
            {
                failedSections++;
                return null;
            }

            return GetLong(root.Value, "count");
        }

        private static void ParsePresence(RobloxProfileData profile, JsonElement? root, bool attempted, ref int failedSections)
        {
            if (!attempted)
                return;

            if (root is null)
            {
                failedSections++;
                return;
            }

            JsonElement? presence = GetArray(root.Value, "userPresences")?.FirstOrDefault();

            if (presence is null)
                return;

            profile.PresenceType = GetInt(presence.Value, "userPresenceType");
            profile.PresenceLocation = GetString(presence.Value, "lastLocation") ?? string.Empty;
            profile.LastOnline = GetDate(presence.Value, "lastOnline");
        }

        private static void ParsePremium(RobloxProfileData profile, JsonElement? root, bool attempted, ref int failedSections)
        {
            if (!attempted)
                return;

            if (root is null)
            {
                failedSections++;
                return;
            }

            // the endpoint answers a bare boolean; tolerate an object
            // wrapper in case Roblox changes the shape
            if (root.Value.ValueKind == JsonValueKind.True)
                profile.IsPremium = true;
            else if (root.Value.ValueKind == JsonValueKind.False)
                profile.IsPremium = false;
            else if (root.Value.ValueKind == JsonValueKind.Object)
                profile.IsPremium = GetBool(root.Value, "isPremium") ?? GetBool(root.Value, "hasPremium");
        }

        private static void ParseGroups(RobloxProfileData profile, JsonElement? root, JsonElement? primaryRoot, ref int failedSections)
        {
            if (root is null)
            {
                failedSections++;
                return;
            }

            long? primaryGroupId = null;

            if (primaryRoot is not null && primaryRoot.Value.ValueKind == JsonValueKind.Object
                && primaryRoot.Value.TryGetProperty("group", out JsonElement primaryGroup))
                primaryGroupId = GetLong(primaryGroup, "id");

            foreach (JsonElement entry in GetArray(root.Value, "data") ?? Enumerable.Empty<JsonElement>())
            {
                if (!entry.TryGetProperty("group", out JsonElement group))
                    continue;

                long id = GetLong(group, "id") ?? 0;

                if (id <= 0)
                    continue;

                string ownerName = string.Empty;

                if (group.TryGetProperty("owner", out JsonElement owner) && owner.ValueKind == JsonValueKind.Object)
                    ownerName = GetString(owner, "displayName") ?? GetString(owner, "username") ?? string.Empty;

                string roleName = string.Empty;
                int roleRank = 0;

                if (entry.TryGetProperty("role", out JsonElement role) && role.ValueKind == JsonValueKind.Object)
                {
                    roleName = GetString(role, "name") ?? string.Empty;
                    roleRank = GetInt(role, "rank") ?? 0;
                }

                profile.Groups.Add(new RobloxProfileGroup
                {
                    Id = id,
                    Name = GetString(group, "name") ?? string.Empty,
                    Description = GetString(group, "description") ?? string.Empty,
                    MemberCount = GetLong(group, "memberCount") ?? 0,
                    RoleName = roleName,
                    RoleRank = roleRank,
                    OwnerName = ownerName,
                    HasVerifiedBadge = GetBool(group, "hasVerifiedBadge") ?? false,
                    IsPrimary = primaryGroupId == id
                });
            }

            var ordered = profile.Groups
                .OrderByDescending(x => x.IsPrimary)
                .ThenByDescending(x => x.MemberCount)
                .ToList();

            profile.Groups.Clear();
            profile.Groups.AddRange(ordered);
        }

        private static async Task<(List<RobloxProfileBadge> Badges, bool Truncated, bool Failed)> TryGetBadgesAsync(long userId)
        {
            var badges = new List<RobloxProfileBadge>();
            string? cursor = null;
            bool truncated = false;

            try
            {
                while (badges.Count < MaxBadges)
                {
                    string url = $"https://badges.roblox.com/v1/users/{userId}/badges?limit=100&sortOrder=Desc";

                    if (!String.IsNullOrEmpty(cursor))
                        url += "&cursor=" + Uri.EscapeDataString(cursor);

                    JsonElement? root = await SendJsonAsync(HttpMethod.Get, url, null, null);

                    if (root is null)
                        break;

                    foreach (JsonElement entry in GetArray(root.Value, "data") ?? Enumerable.Empty<JsonElement>())
                    {
                        long id = GetLong(entry, "id") ?? 0;

                        if (id <= 0)
                            continue;

                        long awardedCount = 0;
                        string universeName = string.Empty;

                        if (entry.TryGetProperty("statistics", out JsonElement statistics) && statistics.ValueKind == JsonValueKind.Object)
                            awardedCount = GetLong(statistics, "awardedCount") ?? 0;

                        if (entry.TryGetProperty("awardingUniverse", out JsonElement universe) && universe.ValueKind == JsonValueKind.Object)
                            universeName = GetString(universe, "name") ?? string.Empty;

                        badges.Add(new RobloxProfileBadge
                        {
                            Id = id,
                            Name = GetString(entry, "displayName") ?? GetString(entry, "name") ?? string.Empty,
                            Description = GetString(entry, "displayDescription") ?? GetString(entry, "description") ?? string.Empty,
                            CreatedDate = GetDate(entry, "created"),
                            AwardedCount = awardedCount,
                            UniverseName = universeName
                        });

                        if (badges.Count >= MaxBadges)
                            break;
                    }

                    cursor = GetString(root.Value, "nextPageCursor");

                    if (String.IsNullOrEmpty(cursor))
                        break;

                    if (badges.Count >= MaxBadges)
                        truncated = true;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load profile badges");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (badges, truncated, badges.Count == 0);
            }

            // awarded dates, in batches, so the list can show the most
            // recently earned badges first; best effort
            try
            {
                foreach (var batch in badges.Chunk(100))
                {
                    string ids = String.Join(",", batch.Select(x => x.Id));
                    JsonElement? root = await SendJsonAsync(
                        HttpMethod.Get,
                        $"https://badges.roblox.com/v1/users/{userId}/badges/awarded-dates?badgeIds={ids}",
                        null,
                        null);

                    if (root is null)
                        continue;

                    foreach (JsonElement entry in GetArray(root.Value, "data") ?? Enumerable.Empty<JsonElement>())
                    {
                        long badgeId = GetLong(entry, "badgeId") ?? 0;
                        var target = batch.FirstOrDefault(x => x.Id == badgeId);

                        if (target is not null)
                            target.AwardedDate = GetDate(entry, "awardedDate");
                    }
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load badge awarded dates");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            var ordered = badges
                .OrderByDescending(x => x.AwardedDate ?? DateTimeOffset.MinValue)
                .ThenByDescending(x => x.CreatedDate ?? DateTimeOffset.MinValue)
                .ToList();

            return (ordered, truncated, false);
        }

        private static void ParseOfficialBadges(RobloxProfileData profile, JsonElement? root, ref int failedSections)
        {
            if (root is null)
            {
                failedSections++;
                return;
            }

            IEnumerable<JsonElement> entries = root.Value.ValueKind == JsonValueKind.Array
                ? root.Value.EnumerateArray()
                : GetArray(root.Value, "data") ?? Enumerable.Empty<JsonElement>();

            foreach (JsonElement entry in entries)
            {
                string name = GetString(entry, "name") ?? string.Empty;

                if (String.IsNullOrEmpty(name))
                    continue;

                profile.OfficialBadges.Add(new RobloxProfileOfficialBadge
                {
                    Id = GetLong(entry, "id") ?? 0,
                    Name = name,
                    Description = GetString(entry, "description") ?? string.Empty,
                    ImageUrl = GetString(entry, "imageUrl") ?? string.Empty
                });
            }
        }

        private static void ParseAvatar(RobloxProfileData profile, JsonElement? root, ref int failedSections)
        {
            if (root is null)
            {
                failedSections++;
                return;
            }

            profile.AvatarType = GetString(root.Value, "playerAvatarType") ?? string.Empty;
            profile.DefaultShirtApplied = GetBool(root.Value, "defaultShirtApplied") ?? false;
            profile.DefaultPantsApplied = GetBool(root.Value, "defaultPantsApplied") ?? false;

            if (root.Value.TryGetProperty("scales", out JsonElement scales) && scales.ValueKind == JsonValueKind.Object)
            {
                profile.AvatarHeightScale = GetDouble(scales, "height");
                profile.AvatarWidthScale = GetDouble(scales, "width");
                profile.AvatarHeadScale = GetDouble(scales, "head");
                profile.AvatarDepthScale = GetDouble(scales, "depth");
                profile.AvatarProportionScale = GetDouble(scales, "proportion");
                profile.AvatarBodyTypeScale = GetDouble(scales, "bodyType");
            }

            if (root.Value.TryGetProperty("bodyColors", out JsonElement bodyColors) && bodyColors.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty color in bodyColors.EnumerateObject())
                {
                    if (color.Value.ValueKind == JsonValueKind.Number && color.Value.TryGetInt64(out long colorId))
                        profile.BodyColorIds[color.Name] = colorId;
                }
            }

            foreach (JsonElement asset in GetArray(root.Value, "assets") ?? Enumerable.Empty<JsonElement>())
            {
                long id = GetLong(asset, "id") ?? 0;

                if (id <= 0)
                    continue;

                string typeName = string.Empty;

                if (asset.TryGetProperty("assetType", out JsonElement assetType) && assetType.ValueKind == JsonValueKind.Object)
                    typeName = GetString(assetType, "name") ?? string.Empty;

                profile.WornItems.Add(new RobloxProfileWornItem
                {
                    Id = id,
                    Name = GetString(asset, "name") ?? string.Empty,
                    AssetTypeName = typeName
                });
            }

            foreach (JsonElement emote in GetArray(root.Value, "emotes") ?? Enumerable.Empty<JsonElement>())
            {
                long assetId = GetLong(emote, "assetId") ?? 0;

                if (assetId <= 0)
                    continue;

                profile.Emotes.Add(new RobloxProfileEmote
                {
                    AssetId = assetId,
                    Name = GetString(emote, "assetName") ?? string.Empty,
                    Position = GetInt(emote, "position") ?? 0
                });
            }

            var orderedEmotes = profile.Emotes.OrderBy(x => x.Position).ToList();
            profile.Emotes.Clear();
            profile.Emotes.AddRange(orderedEmotes);
        }

        private static void ParseOutfits(RobloxProfileData profile, JsonElement? root, ref int failedSections)
        {
            if (root is null)
            {
                failedSections++;
                return;
            }

            profile.OutfitsTotal = GetLong(root.Value, "total") ?? GetLong(root.Value, "filteredCount");

            foreach (JsonElement entry in GetArray(root.Value, "data") ?? Enumerable.Empty<JsonElement>())
            {
                long id = GetLong(entry, "id") ?? 0;

                if (id <= 0)
                    continue;

                profile.Outfits.Add(new RobloxProfileOutfit
                {
                    Id = id,
                    Name = GetString(entry, "name") ?? string.Empty,
                    IsEditable = GetBool(entry, "isEditable") ?? false
                });
            }
        }

        private static async Task<(List<string> History, bool Failed)> TryGetUsernameHistoryAsync(long userId)
        {
            var history = new List<string>();
            string? cursor = null;

            try
            {
                while (history.Count < MaxUsernameHistory)
                {
                    string url = $"https://users.roblox.com/v1/users/{userId}/username-history?limit=100&sortOrder=Asc";

                    if (!String.IsNullOrEmpty(cursor))
                        url += "&cursor=" + Uri.EscapeDataString(cursor);

                    JsonElement? root = await SendJsonAsync(HttpMethod.Get, url, null, null);

                    if (root is null)
                        break;

                    foreach (JsonElement entry in GetArray(root.Value, "data") ?? Enumerable.Empty<JsonElement>())
                    {
                        string? name = GetString(entry, "name");

                        if (!String.IsNullOrEmpty(name))
                            history.Add(name);
                    }

                    cursor = GetString(root.Value, "nextPageCursor");

                    if (String.IsNullOrEmpty(cursor))
                        break;
                }

                return (history, false);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load username history");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (history, history.Count == 0);
            }
        }

        private static void ParseGames(List<RobloxProfileGame> target, JsonElement? root, ref int failedSections)
        {
            if (root is null)
            {
                failedSections++;
                return;
            }

            foreach (JsonElement entry in GetArray(root.Value, "data") ?? Enumerable.Empty<JsonElement>())
            {
                long universeId = GetLong(entry, "id") ?? 0;

                if (universeId <= 0)
                    continue;

                long rootPlaceId = 0;

                if (entry.TryGetProperty("rootPlace", out JsonElement rootPlace) && rootPlace.ValueKind == JsonValueKind.Object)
                    rootPlaceId = GetLong(rootPlace, "id") ?? 0;

                target.Add(new RobloxProfileGame
                {
                    UniverseId = universeId,
                    RootPlaceId = rootPlaceId,
                    Name = GetString(entry, "name") ?? string.Empty,
                    Description = GetString(entry, "description") ?? string.Empty,
                    PlaceVisits = GetLong(entry, "placeVisits") ?? 0,
                    CreatedDate = GetDate(entry, "created"),
                    UpdatedDate = GetDate(entry, "updated")
                });
            }
        }

        #endregion

        #region HTTP and JSON helpers

        private static Task<JsonElement?> TryGetJsonAsync(string section, string url)
            => TrySendJsonAsync(section, HttpMethod.Get, url, null, null);

        private static async Task<JsonElement?> TrySendJsonAsync(string section, HttpMethod method, string url, object? body, string? cookie)
        {
            try
            {
                return await SendJsonAsync(method, url, body, cookie);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to load profile section: {section}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static async Task<JsonElement?> SendJsonAsync(HttpMethod method, string url, object? body, string? cookie)
        {
            using var timeout = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(method, url);

            request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");

            if (cookie is not null)
            {
                // the cookie must only ever go to Roblox's own endpoints
                // over https, in a header (never in a URL, where it
                // would end up in logs)
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                    || uri.Scheme != Uri.UriSchemeHttps
                    || !(uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)
                        || uri.Host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Refusing to send the account cookie to a non-Roblox host");

                if (!CookieVault.IsSendableCookie(cookie))
                    throw new InvalidOperationException("Refusing to send a malformed account cookie");

                request.Headers.TryAddWithoutValidation("Cookie", $".ROBLOSECURITY={cookie}");
            }

            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

            // cookie-bearing requests go through the no-redirect
            // client so the cookie can never be forwarded to a
            // redirect target; a 3xx fails EnsureSuccessStatusCode
            // and the section is reported as failed by the caller.
            // unauthenticated requests keep the shared client.
            HttpClient client = cookie is not null ? App.AuthenticatedHttpClient : App.HttpClient;

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
                throw new InvalidHTTPResponseException("Roblox API response was larger than expected");

            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (memory.Length + read > MaxResponseBytes)
                    throw new InvalidHTTPResponseException("Roblox API response was larger than expected");

                memory.Write(buffer, 0, read);
            }

            if (memory.Length == 0)
                return null;

            using var document = JsonDocument.Parse(memory.ToArray());
            return document.RootElement.Clone();
        }

        private static IEnumerable<JsonElement>? GetArray(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.Array)
                return value.EnumerateArray().Select(x => x.Clone()).ToList();

            return null;
        }

        private static string? GetString(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.String)
                return value.GetString();

            return null;
        }

        private static long? GetLong(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out long result))
                return result;

            return null;
        }

        private static int? GetInt(JsonElement root, string property)
        {
            long? value = GetLong(root, property);
            return value is null ? null : (int)Math.Clamp(value.Value, int.MinValue, int.MaxValue);
        }

        private static double? GetDouble(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetDouble(out double result))
                return result;

            return null;
        }

        private static bool? GetBool(JsonElement root, string property)
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out JsonElement value))
            {
                if (value.ValueKind == JsonValueKind.True)
                    return true;

                if (value.ValueKind == JsonValueKind.False)
                    return false;
            }

            return null;
        }

        private static DateTimeOffset? GetDate(JsonElement root, string property)
        {
            string? text = GetString(root, property);

            if (!String.IsNullOrEmpty(text)
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset result))
                return result;

            return null;
        }

        #endregion
    }
}
