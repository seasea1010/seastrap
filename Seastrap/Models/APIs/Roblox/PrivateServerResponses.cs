namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// The owner object embedded in a private-server entry, e.g. in the
    /// response of GET https://games.roblox.com/v1/games/{placeId}/private-servers
    /// </summary>
    public class PrivateServerOwner
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        private string _name = string.Empty;

        [JsonPropertyName("name")]
        public string Name
        {
            get => _name;
            set => _name = value ?? string.Empty;
        }

        private string _displayName = string.Empty;

        [JsonPropertyName("displayName")]
        public string DisplayName
        {
            get => _displayName;
            set => _displayName = value ?? string.Empty;
        }

        [JsonPropertyName("hasVerifiedBadge")]
        public bool HasVerifiedBadge { get; set; }
    }

    /// <summary>
    /// One private server, as returned by Roblox's games API.
    ///
    /// Two list shapes feed this model:
    /// - GET https://games.roblox.com/v1/games/{placeId}/private-servers
    ///   (the per-experience list behind the website's Servers tab; entries
    ///   carry id/vipServerId/accessCode/owner/playing/maxPlayers), and
    /// - GET https://games.roblox.com/v1/private-servers/my-private-servers
    ///   (the account-wide list of the signed-in user's own servers).
    ///
    /// The account-wide shape is not publicly documented and has varied
    /// (flat entries, entries grouped under a game/universe object, and
    /// nested server arrays have all been seen in the wild), so parsing is
    /// done by <see cref="PrivateServerEntryConverter"/>, which accepts the
    /// known field-name aliases for both shapes instead of trusting one
    /// exact schema. Unknown fields are ignored.
    ///
    /// AccessCode/LinkCode/ShareCode are credentials for joining the
    /// server: they are internal, must never be logged, shown in the UI, or
    /// serialized back out (the converter refuses to write this type).
    /// </summary>
    [JsonConverter(typeof(PrivateServerEntryConverter))]
    public class PrivateServerEntryResponse
    {
        /// <summary>The running instance's job id (a GUID), when present.</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>The numeric private-server (VIP server) id, when present.</summary>
        public long VipServerId { get; set; }

        /// <summary>
        /// A non-numeric private-server id (GUID form), when the response
        /// uses that instead of the numeric vipServerId.
        /// </summary>
        public string PrivateServerId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public long PlaceId { get; set; }

        public long UniverseId { get; set; }

        public string GameName { get; set; } = string.Empty;

        public int? Playing { get; set; }

        public int? MaxPlayers { get; set; }

        public double? Fps { get; set; }

        public PrivateServerOwner? Owner { get; set; }

        public DateTime? ExpirationDate { get; set; }

        /// <summary>Credential: never log, display, or serialize.</summary>
        internal string AccessCode { get; set; } = string.Empty;

        /// <summary>Credential: never log, display, or serialize.</summary>
        internal string LinkCode { get; set; } = string.Empty;

        /// <summary>Credential: never log, display, or serialize.</summary>
        internal string ShareCode { get; set; } = string.Empty;

        /// <summary>
        /// Nested servers, when the account-wide list groups entries under
        /// a game/universe. The grouping entry itself is not a server.
        /// </summary>
        internal List<PrivateServerEntryResponse> NestedServers { get; set; } = new();
    }

    /// <summary>
    /// A page of private servers. The per-experience endpoint returns
    /// { previousPageCursor, nextPageCursor, data }; the account-wide
    /// endpoint has also been seen returning a bare array or a
    /// { privateServers: [...] } wrapper, both of which
    /// <see cref="PrivateServerListConverter"/> accepts.
    /// </summary>
    [JsonConverter(typeof(PrivateServerListConverter))]
    public class PrivateServerListResponse
    {
        public string? PreviousPageCursor { get; set; }

        public string? NextPageCursor { get; set; }

        private List<PrivateServerEntryResponse> _data = new();
        public List<PrivateServerEntryResponse> Data
        {
            get => _data;
            set => _data = value is null
                ? new List<PrivateServerEntryResponse>()
                : value.Where(x => x is not null).ToList();
        }
    }

    /// <summary>
    /// Tolerant reader for <see cref="PrivateServerEntryResponse"/>. Every
    /// field is optional and type-checked: a malformed entry degrades to
    /// empty fields (and is filtered out by the service) instead of
    /// failing the whole list. Writing is refused so an access/link code
    /// can never be serialized into a log, cache file, or export by
    /// accident.
    /// </summary>
    public class PrivateServerEntryConverter : JsonConverter<PrivateServerEntryResponse>
    {
        public override PrivateServerEntryResponse? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;

            using var document = JsonDocument.ParseValue(ref reader);

            return ParseEntry(document.RootElement, depth: 0);
        }

        public override void Write(Utf8JsonWriter writer, PrivateServerEntryResponse value, JsonSerializerOptions options)
        {
            // entries carry join credentials; there is no legitimate reason
            // to serialize one
            throw new NotSupportedException("Private server entries must not be serialized");
        }

        internal static PrivateServerEntryResponse ParseEntry(JsonElement element, int depth)
        {
            var entry = new PrivateServerEntryResponse();

            if (element.ValueKind != JsonValueKind.Object || depth > 3)
                return entry;

            foreach (var property in element.EnumerateObject())
            {
                var value = property.Value;

                switch (property.Name)
                {
                    case "id":
                        // per-experience entries: job GUID string.
                        // account-wide entries: sometimes the numeric
                        // private-server id instead.
                        if (TryGetLong(value, out long numericId))
                        {
                            if (entry.VipServerId == 0)
                                entry.VipServerId = numericId;
                        }
                        else if (TryGetString(value, out string idText))
                        {
                            if (Guid.TryParse(idText, out _))
                                entry.Id = idText;
                            else if (long.TryParse(idText, out long parsedId) && entry.VipServerId == 0)
                                entry.VipServerId = parsedId;
                        }
                        break;

                    case "vipServerId":
                    case "vip_server_id":
                    case "privateServerId":
                    case "private_server_id":
                        if (TryGetLong(value, out long vipId))
                            entry.VipServerId = vipId;
                        else if (TryGetString(value, out string vipText))
                        {
                            if (long.TryParse(vipText, out long parsedVipId))
                                entry.VipServerId = parsedVipId;
                            else
                                entry.PrivateServerId = vipText;
                        }
                        break;

                    case "name":
                    case "serverName":
                        if (TryGetString(value, out string name))
                            entry.Name = name;
                        break;

                    case "gameName":
                    case "universeName":
                    case "experienceName":
                        if (TryGetString(value, out string gameName))
                            entry.GameName = gameName;
                        break;

                    case "placeId":
                    case "rootPlaceId":
                        if (TryGetLong(value, out long placeId) && placeId > 0)
                            entry.PlaceId = placeId;
                        break;

                    case "universeId":
                    case "gameId":
                        if (TryGetLong(value, out long universeId) && universeId > 0)
                            entry.UniverseId = universeId;
                        break;

                    case "playing":
                    case "playerCount":
                        if (TryGetLong(value, out long playing) && playing >= 0 && playing <= int.MaxValue)
                            entry.Playing = (int)playing;
                        break;

                    case "maxPlayers":
                        if (TryGetLong(value, out long maxPlayers) && maxPlayers > 0 && maxPlayers <= int.MaxValue)
                            entry.MaxPlayers = (int)maxPlayers;
                        break;

                    case "fps":
                        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double fps)
                            && Double.IsFinite(fps) && fps >= 0)
                            entry.Fps = fps;
                        break;

                    case "accessCode":
                        if (TryGetString(value, out string accessCode))
                            entry.AccessCode = accessCode;
                        break;

                    case "linkCode":
                    case "privateServerLinkCode":
                        if (TryGetString(value, out string linkCode))
                            entry.LinkCode = linkCode;
                        break;

                    case "shareCode":
                        if (TryGetString(value, out string shareCode))
                            entry.ShareCode = shareCode;
                        break;

                    case "owner":
                        if (value.ValueKind == JsonValueKind.Object)
                            entry.Owner = ParseOwner(value);
                        break;

                    case "ownerId":
                        if (TryGetLong(value, out long ownerId) && ownerId > 0)
                        {
                            entry.Owner ??= new PrivateServerOwner();
                            entry.Owner.Id = ownerId;
                        }
                        break;

                    case "ownerName":
                        if (TryGetString(value, out string ownerName))
                        {
                            entry.Owner ??= new PrivateServerOwner();
                            entry.Owner.Name = ownerName;
                        }
                        break;

                    case "expirationDate":
                    case "expiresAt":
                    case "expiration":
                        if (value.ValueKind == JsonValueKind.String && value.TryGetDateTime(out var expiration))
                            entry.ExpirationDate = expiration;
                        break;

                    case "privateServers":
                    case "servers":
                    case "vipServers":
                        if (value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var nested in value.EnumerateArray())
                            {
                                if (nested.ValueKind == JsonValueKind.Object)
                                    entry.NestedServers.Add(ParseEntry(nested, depth + 1));
                            }
                        }
                        break;

                    case "game":
                    case "universe":
                    case "place":
                        // grouping object: inherit the ids/name it carries
                        // without letting it overwrite fields the entry
                        // itself already provided
                        if (value.ValueKind == JsonValueKind.Object)
                        {
                            var group = ParseEntry(value, depth + 1);

                            if (entry.PlaceId == 0)
                                entry.PlaceId = group.PlaceId;
                            if (entry.UniverseId == 0)
                                entry.UniverseId = group.UniverseId;
                            if (String.IsNullOrEmpty(entry.GameName))
                                entry.GameName = !String.IsNullOrEmpty(group.GameName) ? group.GameName : group.Name;
                            if (entry.Owner is null)
                                entry.Owner = group.Owner;
                        }
                        break;
                }
            }

            return entry;
        }

        private static PrivateServerOwner ParseOwner(JsonElement element)
        {
            var owner = new PrivateServerOwner();

            foreach (var property in element.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "id":
                    case "userId":
                        if (TryGetLong(property.Value, out long id))
                            owner.Id = id;
                        break;
                    case "name":
                    case "username":
                        if (TryGetString(property.Value, out string name))
                            owner.Name = name;
                        break;
                    case "displayName":
                        if (TryGetString(property.Value, out string displayName))
                            owner.DisplayName = displayName;
                        break;
                    case "hasVerifiedBadge":
                        owner.HasVerifiedBadge = property.Value.ValueKind == JsonValueKind.True;
                        break;
                }
            }

            return owner;
        }

        internal static bool TryGetLong(JsonElement value, out long result)
        {
            result = 0;

            if (value.ValueKind == JsonValueKind.Number)
                return value.TryGetInt64(out result);

            if (value.ValueKind == JsonValueKind.String)
                return long.TryParse(value.GetString(), out result);

            return false;
        }

        internal static bool TryGetString(JsonElement value, out string result)
        {
            result = string.Empty;

            if (value.ValueKind != JsonValueKind.String)
                return false;

            result = value.GetString() ?? string.Empty;
            return result.Length > 0;
        }
    }

    /// <summary>
    /// Tolerant reader for <see cref="PrivateServerListResponse"/>: accepts
    /// the documented paged shape, a bare array, and the
    /// { privateServers: [...] } wrapper. Writing is refused for the same
    /// reason as in <see cref="PrivateServerEntryConverter"/>.
    /// </summary>
    public class PrivateServerListConverter : JsonConverter<PrivateServerListResponse>
    {
        public override PrivateServerListResponse? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;

            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            var response = new PrivateServerListResponse();

            if (root.ValueKind == JsonValueKind.Array)
            {
                AddEntries(response, root);
                return response;
            }

            if (root.ValueKind != JsonValueKind.Object)
                return response;

            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "data":
                    case "privateServers":
                    case "servers":
                        if (property.Value.ValueKind == JsonValueKind.Array)
                            AddEntries(response, property.Value);
                        break;
                    case "nextPageCursor":
                        if (PrivateServerEntryConverter.TryGetString(property.Value, out string nextCursor))
                            response.NextPageCursor = nextCursor;
                        break;
                    case "previousPageCursor":
                        if (PrivateServerEntryConverter.TryGetString(property.Value, out string previousCursor))
                            response.PreviousPageCursor = previousCursor;
                        break;
                }
            }

            return response;
        }

        public override void Write(Utf8JsonWriter writer, PrivateServerListResponse value, JsonSerializerOptions options)
        {
            throw new NotSupportedException("Private server lists must not be serialized");
        }

        private static void AddEntries(PrivateServerListResponse response, JsonElement array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    response.Data.Add(PrivateServerEntryConverter.ParseEntry(item, depth: 0));
            }
        }
    }
}
