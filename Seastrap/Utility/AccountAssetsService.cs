namespace Seastrap.Utility
{
    /// <summary>
    /// Outcome of a balance or inventory request. Balance and inventory
    /// are reported separately (see <see cref="AccountAssetsSnapshot"/>)
    /// because they fail independently: a private inventory must not
    /// hide the balance, and an expired cookie can still leave a
    /// public inventory readable.
    /// </summary>
    public enum AccountAssetsStatus
    {
        Success,
        NoAccount,
        InvalidCookie,
        PrivacyRestricted,
        RateLimited,
        AccountChanged,
        Error
    }

    /// <summary>
    /// Inventory categories offered by the UI. Each maps to a fixed set
    /// of Roblox AssetType names for the multi-type inventory endpoint;
    /// see <see cref="AccountAssetsService"/> for the mapping and for
    /// the asset kinds deliberately left out.
    /// </summary>
    public enum AccountAssetFilter
    {
        All,
        Accessories,
        Clothing,
        Body,
        Gear,
        Animations,
        Emotes,
        Creations
    }

    /// <summary>
    /// One owned asset, reduced to what the inventory grid shows.
    /// </summary>
    public sealed class AccountInventoryItem
    {
        public long AssetId { get; init; }

        public string Name { get; init; } = string.Empty;

        /// <summary>Roblox AssetType name, e.g. "HairAccessory".</summary>
        public string AssetType { get; init; } = string.Empty;
    }

    /// <summary>
    /// Balance plus the first inventory page for the active account.
    /// </summary>
    public sealed class AccountAssetsSnapshot
    {
        /// <summary>
        /// The account this snapshot belongs to, or 0 when no account
        /// is registered. The UI compares it with the previously shown
        /// account so one account's balance/items are never left on
        /// screen under another account.
        /// </summary>
        public long UserId { get; init; }

        public AccountAssetsStatus BalanceStatus { get; init; }

        /// <summary>Only set when <see cref="BalanceStatus"/> is Success.</summary>
        public long? Robux { get; init; }

        public AccountAssetsStatus InventoryStatus { get; init; }

        public IReadOnlyList<AccountInventoryItem> Items { get; init; } = Array.Empty<AccountInventoryItem>();

        public string? NextCursor { get; init; }

        /// <summary>
        /// Server-provided Retry-After, when either request was rate
        /// limited and Roblox sent one.
        /// </summary>
        public int? RetryAfterSeconds { get; init; }
    }

    /// <summary>
    /// One inventory page (first page after a filter change, or a
    /// load-more page).
    /// </summary>
    public sealed class AccountInventoryPage
    {
        public long UserId { get; init; }

        public AccountAssetsStatus Status { get; init; }

        public IReadOnlyList<AccountInventoryItem> Items { get; init; } = Array.Empty<AccountInventoryItem>();

        public string? NextCursor { get; init; }

        public int? RetryAfterSeconds { get; init; }
    }

    /// <summary>
    /// Loads the active Tide account's Robux balance and inventory
    /// from Roblox:
    ///
    /// - Balance:   GET https://economy.roblox.com/v1/users/{userId}/currency
    /// - Inventory: GET https://inventory.roblox.com/v2/users/{userId}/inventory
    ///              ?assetTypes={names}&amp;limit=50&amp;sortOrder=Desc&amp;cursor={cursor}
    /// - Privacy:   GET https://inventory.roblox.com/v1/users/{userId}/can-view-inventory
    ///              (only to confirm a privacy restriction after the
    ///              inventory request itself was refused)
    /// - Thumbnails: POST https://thumbnails.roblox.com/v1/batch
    ///              (public catalog thumbnails; no cookie is sent)
    ///
    /// Security/privacy rules, mirroring FriendsService and
    /// AccountManager:
    /// - The stored cookie is decrypted via CookieVault, held in
    ///   memory only for the duration of one call, and sent only in a
    ///   header to the two authenticated Roblox hosts above (never in
    ///   a URL, never to the thumbnail endpoint, never following a
    ///   redirect with it).
    /// - Nothing about the account is logged beyond request status
    ///   and item counts: no cookie, no balance, no item names/ids,
    ///   no cursors, no user id. A dedicated HttpClient without the
    ///   shared logging handler is used so request URLs (which carry
    ///   the user id, asset types and pagination cursor) stay out of
    ///   the log as well.
    /// - Rate limits are surfaced, never retried automatically.
    ///
    /// Deliberately not shown: badges and game passes (the inventory
    /// endpoint rejects those asset types), bundles (not assets; they
    /// have their own endpoint) and places (likewise). The asset type
    /// sets below also avoid types the inventory does not contain
    /// (Image, Mesh, Lua, FontFamily, Ear/EyeAccessory), because one
    /// invalid name would fail the whole multi-type query.
    /// </summary>
    public static class AccountAssetsService
    {
        private const string LOG_IDENT = "AccountAssetsService";

        /// <summary>
        /// Items per inventory page. The endpoint accepts
        /// 10/25/50/100; 50 keeps the first load (and its thumbnail
        /// batch) bounded while still filling the grid.
        /// </summary>
        public const int InventoryPageSize = 50;

        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        // an inventory page of 50 and a thumbnail batch of 100 are
        // both far below this; the cap only stops a broken/hostile
        // response from being buffered whole
        private const int MaxResponseBytes = 2 * 1024 * 1024;

        private const int ThumbnailBatchSize = 100;

        // dedicated client: no logging handler (see class remarks) and
        // no redirects, so the cookie header can never be forwarded to
        // a redirect target that was not re-validated
        private static readonly HttpClient Client = new(new RobloxCookieGuardHandler(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            // no cookie container: a Set-Cookie from any endpoint
            // must not be stored and silently resent alongside (or
            // instead of) the explicitly-set account cookie header
            UseCookies = false
        }))
        {
            Timeout = Timeout.InfiniteTimeSpan // per-request CTS below
        };

        private static readonly string[] AccessoryTypes =
        {
            "Hat", "HairAccessory", "FaceAccessory", "NeckAccessory",
            "ShoulderAccessory", "FrontAccessory", "BackAccessory",
            "WaistAccessory", "EyebrowAccessory", "EyelashAccessory"
        };

        private static readonly string[] ClothingTypes =
        {
            "TShirt", "Shirt", "Pants",
            "TShirtAccessory", "ShirtAccessory", "PantsAccessory",
            "JacketAccessory", "SweaterAccessory", "ShortsAccessory",
            "LeftShoeAccessory", "RightShoeAccessory", "DressSkirtAccessory"
        };

        private static readonly string[] BodyTypes =
        {
            "Head", "Face", "Torso", "RightArm", "LeftArm",
            "LeftLeg", "RightLeg", "Package", "DynamicHead"
        };

        private static readonly string[] GearTypes = { "Gear" };

        private static readonly string[] AnimationTypes =
        {
            "Animation", "ClimbAnimation", "DeathAnimation",
            "FallAnimation", "IdleAnimation", "JumpAnimation",
            "RunAnimation", "SwimAnimation", "WalkAnimation",
            "PoseAnimation", "MoodAnimation"
        };

        private static readonly string[] EmoteTypes = { "EmoteAnimation" };

        private static readonly string[] CreationTypes =
        {
            "Audio", "Model", "Decal", "Plugin", "MeshPart", "Video"
        };

        private static string[] AssetTypesFor(AccountAssetFilter filter) => filter switch
        {
            AccountAssetFilter.Accessories => AccessoryTypes,
            AccountAssetFilter.Clothing => ClothingTypes,
            AccountAssetFilter.Body => BodyTypes,
            AccountAssetFilter.Gear => GearTypes,
            AccountAssetFilter.Animations => AnimationTypes,
            AccountAssetFilter.Emotes => EmoteTypes,
            AccountAssetFilter.Creations => CreationTypes,
            _ => AccessoryTypes
                .Concat(ClothingTypes)
                .Concat(BodyTypes)
                .Concat(GearTypes)
                .Concat(AnimationTypes)
                .Concat(EmoteTypes)
                .Concat(CreationTypes)
                .Distinct(StringComparer.Ordinal)
                .ToArray()
        };

        /// <summary>
        /// Balance and first inventory page for the active account,
        /// fetched in parallel with one decryption of the cookie.
        /// </summary>
        public static async Task<AccountAssetsSnapshot> LoadAsync(
            AccountAssetFilter filter,
            CancellationToken cancellationToken = default)
        {
            var (status, account, cookie) = TryGetActiveAccount();

            if (status != AccountAssetsStatus.Success || account is null || cookie is null)
            {
                return new AccountAssetsSnapshot
                {
                    UserId = account?.UserId ?? 0,
                    BalanceStatus = status,
                    InventoryStatus = status
                };
            }

            var balanceTask = FetchBalanceAsync(account.UserId, cookie, cancellationToken);
            var inventoryTask = FetchInventoryPageAsync(account.UserId, cookie, filter, null, cancellationToken);

            await Task.WhenAll(balanceTask, inventoryTask);

            var balance = await balanceTask;
            var inventory = await inventoryTask;

            App.Logger.WriteLine(LOG_IDENT,
                $"Load finished: balance {balance.Status}, inventory {inventory.Status} ({inventory.Items.Count} items)");

            return new AccountAssetsSnapshot
            {
                UserId = account.UserId,
                BalanceStatus = balance.Status,
                Robux = balance.Robux,
                InventoryStatus = inventory.Status,
                Items = inventory.Items,
                NextCursor = inventory.NextCursor,
                RetryAfterSeconds = balance.RetryAfterSeconds ?? inventory.RetryAfterSeconds
            };
        }

        /// <summary>
        /// One inventory page for the active account. A null cursor
        /// loads the first page (used after a filter change, so the
        /// balance is not refetched). When
        /// <paramref name="expectedUserId"/> is non-zero and the
        /// active account has changed since, returns
        /// <see cref="AccountAssetsStatus.AccountChanged"/> instead of
        /// mixing one account's cursor with another account.
        /// </summary>
        public static async Task<AccountInventoryPage> LoadInventoryPageAsync(
            AccountAssetFilter filter,
            string? cursor,
            long expectedUserId,
            CancellationToken cancellationToken = default)
        {
            var (status, account, cookie) = TryGetActiveAccount();

            if (status != AccountAssetsStatus.Success || account is null || cookie is null)
            {
                return new AccountInventoryPage
                {
                    UserId = account?.UserId ?? 0,
                    Status = status
                };
            }

            if (expectedUserId != 0 && account.UserId != expectedUserId)
            {
                return new AccountInventoryPage
                {
                    UserId = account.UserId,
                    Status = AccountAssetsStatus.AccountChanged
                };
            }

            var page = await FetchInventoryPageAsync(account.UserId, cookie, filter, cursor, cancellationToken);

            App.Logger.WriteLine(LOG_IDENT,
                $"Inventory page finished: {page.Status} ({page.Items.Count} items)");

            return page;
        }

        /// <summary>
        /// Resolve catalog thumbnail URLs for asset ids in batches of
        /// 100. No cookie is sent: asset thumbnails are public, and
        /// the credential must not travel where it is not needed.
        /// Assets whose thumbnail is blocked, pending for too long or
        /// otherwise unavailable are simply absent from the result;
        /// the UI keeps its placeholder for them.
        /// </summary>
        public static async Task<IReadOnlyDictionary<long, string>> GetAssetThumbnailUrlsAsync(
            IReadOnlyCollection<long> assetIds,
            CancellationToken cancellationToken = default)
        {
            var urls = new Dictionary<long, string>();

            var distinctIds = (assetIds ?? Array.Empty<long>()).Where(x => x > 0).Distinct().Take(1000).ToList();

            foreach (var batch in distinctIds.Chunk(ThumbnailBatchSize))
            {
                var requests = batch
                    .Select((id, index) => new ThumbnailRequest
                    {
                        RequestId = index.ToString(CultureInfo.InvariantCulture),
                        TargetId = (ulong)id,
                        Type = "Asset",
                        Size = "150x150",
                        Format = "Png",
                        IsCircular = false
                    })
                    .ToList();

                // a thumbnail that is still rendering comes back as
                // "Pending"; poll a few times, then give up on it
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    var result = await SendJsonAsync<ThumbnailBatchResponse>(
                        "https://thumbnails.roblox.com/v1/batch",
                        cookie: null,
                        body: requests,
                        cancellationToken);

                    if (result.Value?.Data is null)
                        break;

                    bool anyPending = false;

                    foreach (var item in result.Value.Data)
                    {
                        if (item is null)
                            continue;

                        if (item.State == "Pending")
                        {
                            anyPending = true;
                            continue;
                        }

                        // RequestId comes back from the server: never
                        // trust it as an array index without checking
                        if (item.State == "Completed"
                            && !String.IsNullOrEmpty(item.ImageUrl)
                            && IsAllowedThumbnailUrl(item.ImageUrl)
                            && Int32.TryParse(item.RequestId, out int index)
                            && index >= 0 && index < batch.Length)
                        {
                            urls[batch[index]] = item.ImageUrl;
                        }
                    }

                    if (!anyPending)
                        break;

                    if (attempt < 2)
                        await Task.Delay(500 * (attempt + 1), cancellationToken);
                }
            }

            App.Logger.WriteLine(LOG_IDENT,
                $"Resolved {urls.Count} of {distinctIds.Count} asset thumbnails");

            return urls;
        }

        #region Account / cookie

        private static (AccountAssetsStatus Status, StoredAccount? Account, string? Cookie) TryGetActiveAccount()
        {
            StoredAccount? account;

            try
            {
                account = App.Accounts.ActiveAccount;
            }
            catch (Exception ex)
            {
                // exception type only: messages must never carry
                // account details into the log
                App.Logger.WriteLine(LOG_IDENT, $"Failed to read the active account ({ex.GetType().Name})");
                return (AccountAssetsStatus.Error, null, null);
            }

            if (account is null)
                return (AccountAssetsStatus.NoAccount, null, null);

            try
            {
                string cookie = CookieVault.Unprotect(account.EncryptedCookie);

                // same header-injection guard as the other
                // authenticated services: the cookie goes into a
                // header verbatim via TryAddWithoutValidation
                if (!CookieVault.IsSendableCookie(cookie))
                    return (AccountAssetsStatus.InvalidCookie, account, null);

                return (AccountAssetsStatus.Success, account, cookie);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to decrypt the active account's cookie ({ex.GetType().Name})");
                return (AccountAssetsStatus.InvalidCookie, account, null);
            }
        }

        #endregion

        #region Balance / inventory

        private sealed class BalanceResult
        {
            public AccountAssetsStatus Status { get; init; }
            public long? Robux { get; init; }
            public int? RetryAfterSeconds { get; init; }
        }

        private static async Task<BalanceResult> FetchBalanceAsync(
            long userId, string cookie, CancellationToken cancellationToken)
        {
            var result = await SendJsonAsync<AccountCurrencyResponse>(
                $"https://economy.roblox.com/v1/users/{userId}/currency",
                cookie, body: null, cancellationToken);

            if (result.Value is not null)
            {
                if (result.Value.Robux is long robux && robux >= 0)
                    return new BalanceResult { Status = AccountAssetsStatus.Success, Robux = robux };

                // a 200 without a usable balance is a broken response,
                // not a zero balance
                return new BalanceResult { Status = AccountAssetsStatus.Error };
            }

            return new BalanceResult
            {
                // the currency endpoint only answers the account that
                // owns the cookie, so a refusal here means the stored
                // login no longer matches this account
                Status = MapFailureStatus(result, forbiddenMeansInvalidCookie: true),
                RetryAfterSeconds = result.RetryAfterSeconds
            };
        }

        private static async Task<AccountInventoryPage> FetchInventoryPageAsync(
            long userId,
            string cookie,
            AccountAssetFilter filter,
            string? cursor,
            CancellationToken cancellationToken)
        {
            // literal commas between the (escaped) type names, as
            // other clients of this endpoint send them
            string assetTypes = String.Join(",",
                AssetTypesFor(filter).Select(Uri.EscapeDataString));

            string url = $"https://inventory.roblox.com/v2/users/{userId}/inventory"
                + $"?assetTypes={assetTypes}"
                + $"&limit={InventoryPageSize}&sortOrder=Desc";

            if (!String.IsNullOrEmpty(cursor))
                url += $"&cursor={Uri.EscapeDataString(cursor)}";

            var result = await SendJsonAsync<AccountInventoryResponse>(
                url, cookie, body: null, cancellationToken);

            if (result.Value is not null)
            {
                var items = result.Value.Data
                    .Where(x => x is not null && x.AssetId > 0)
                    .Take(InventoryPageSize * 2)
                    .Select(x => new AccountInventoryItem
                    {
                        AssetId = x.AssetId,
                        Name = NotificationText.Truncate(x.Name, 200),
                        AssetType = NotificationText.Truncate(x.AssetType, 100)
                    })
                    .ToList();

                // a cursor that repeats the one just used (or is
                // absurdly long) would loop load-more forever
                string? nextCursor = String.IsNullOrWhiteSpace(result.Value.NextPageCursor)
                    || result.Value.NextPageCursor.Length > 4096
                    || String.Equals(result.Value.NextPageCursor, cursor, StringComparison.Ordinal)
                    ? null
                    : result.Value.NextPageCursor;

                return new AccountInventoryPage
                {
                    UserId = userId,
                    Status = AccountAssetsStatus.Success,
                    Items = items,
                    NextCursor = nextCursor
                };
            }

            AccountAssetsStatus status;

            if (result.StatusCode == (int)HttpStatusCode.Forbidden)
            {
                // the documented refusal for this endpoint is "not
                // authorized to view this user's inventory"; confirm
                // with can-view-inventory so a different 403 is not
                // misreported as a privacy setting
                status = await ConfirmPrivacyRestrictionAsync(userId, cookie, cancellationToken);
            }
            else
            {
                status = MapFailureStatus(result, forbiddenMeansInvalidCookie: false);
            }

            return new AccountInventoryPage
            {
                UserId = userId,
                Status = status,
                RetryAfterSeconds = result.RetryAfterSeconds
            };
        }

        private static async Task<AccountAssetsStatus> ConfirmPrivacyRestrictionAsync(
            long userId, string cookie, CancellationToken cancellationToken)
        {
            var result = await SendJsonAsync<AccountCanViewInventoryResponse>(
                $"https://inventory.roblox.com/v1/users/{userId}/can-view-inventory",
                cookie, body: null, cancellationToken);

            if (result.Value?.CanView == false)
                return AccountAssetsStatus.PrivacyRestricted;

            if (result.Value?.CanView == true)
                return AccountAssetsStatus.Error;

            if (result.StatusCode == (int)HttpStatusCode.Unauthorized)
                return AccountAssetsStatus.InvalidCookie;

            if (result.StatusCode == (int)HttpStatusCode.TooManyRequests)
                return AccountAssetsStatus.RateLimited;

            // inconclusive (network error, unexpected payload): the
            // inventory refusal itself is still best explained by the
            // account's inventory visibility setting
            return AccountAssetsStatus.PrivacyRestricted;
        }

        private static AccountAssetsStatus MapFailureStatus<T>(
            ApiResult<T> result, bool forbiddenMeansInvalidCookie) where T : class
        {
            return result.StatusCode switch
            {
                (int)HttpStatusCode.Unauthorized => AccountAssetsStatus.InvalidCookie,
                (int)HttpStatusCode.Forbidden when forbiddenMeansInvalidCookie
                    => AccountAssetsStatus.InvalidCookie,
                (int)HttpStatusCode.Forbidden => AccountAssetsStatus.PrivacyRestricted,
                (int)HttpStatusCode.TooManyRequests => AccountAssetsStatus.RateLimited,
                _ => AccountAssetsStatus.Error
            };
        }

        #endregion

        #region HTTP

        private sealed class ApiResult<T> where T : class
        {
            public int? StatusCode { get; init; }
            public T? Value { get; init; }
            public int? RetryAfterSeconds { get; init; }
        }

        /// <summary>
        /// One JSON request. HTTP failures, timeouts and malformed
        /// payloads come back as a result with a null value instead of
        /// throwing; only caller cancellation throws. The cookie is
        /// attached only for the two authenticated Roblox hosts, after
        /// checking the URL really points at one of them.
        /// </summary>
        private static async Task<ApiResult<T>> SendJsonAsync<T>(
            string url,
            string? cookie,
            object? body,
            CancellationToken cancellationToken) where T : class
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !IsAllowedApiHost(uri.Host))
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing a request to an unexpected host");
                return new ApiResult<T>();
            }

            bool authenticatedHost =
                uri.Host.Equals("economy.roblox.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("inventory.roblox.com", StringComparison.OrdinalIgnoreCase);

            using var request = new HttpRequestMessage(
                body is null ? HttpMethod.Get : HttpMethod.Post, uri);

            request.Headers.TryAddWithoutValidation("Referer", "https://www.roblox.com/");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            if (cookie is not null)
            {
                if (!authenticatedHost)
                {
                    // never let a future call site leak the cookie to
                    // a host that does not need it
                    App.Logger.WriteLine(LOG_IDENT, "Refusing to send the cookie to a non-authenticated host");
                    return new ApiResult<T>();
                }

                request.Headers.TryAddWithoutValidation("Cookie", $".ROBLOSECURITY={cookie}");
            }

            if (body is not null)
            {
                request.Content = new StringContent(
                    JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);

            try
            {
                using var response = await Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

                int? retryAfterSeconds = ParseRetryAfter(response);

                if (!response.IsSuccessStatusCode)
                {
                    // the error body is not read: it is not needed for
                    // the status mapping and must not reach the log
                    return new ApiResult<T>
                    {
                        StatusCode = (int)response.StatusCode,
                        RetryAfterSeconds = retryAfterSeconds
                    };
                }

                string? json = await ReadCappedStringAsync(response.Content, timeout.Token);

                if (json is null)
                    return new ApiResult<T> { StatusCode = (int)response.StatusCode };

                T? value = JsonSerializer.Deserialize<T>(json);

                return new ApiResult<T>
                {
                    StatusCode = (int)response.StatusCode,
                    Value = value,
                    RetryAfterSeconds = retryAfterSeconds
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // timeout, network failure or malformed JSON; the
                // exception type is enough for the log
                App.Logger.WriteLine(LOG_IDENT, $"Request failed ({ex.GetType().Name})");
                return new ApiResult<T>();
            }
        }

        private static bool IsAllowedApiHost(string host)
            => host.Equals("economy.roblox.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("inventory.roblox.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("thumbnails.roblox.com", StringComparison.OrdinalIgnoreCase);

        private static bool IsAllowedThumbnailUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttps)
            {
                return false;
            }

            return uri.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("rbxcdn.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase);
        }

        private static int? ParseRetryAfter(HttpResponseMessage response)
        {
            var retryAfter = response.Headers.RetryAfter;

            if (retryAfter is null)
                return null;

            double? seconds = retryAfter.Delta?.TotalSeconds;

            if (seconds is null && retryAfter.Date is DateTimeOffset date)
                seconds = (date - DateTimeOffset.UtcNow).TotalSeconds;

            if (seconds is null || seconds <= 0)
                return null;

            // clamp: a bogus far-future date must not produce an
            // absurd "wait N seconds" message
            return (int)Math.Min(Math.Ceiling(seconds.Value), 3600);
        }

        private static async Task<string?> ReadCappedStringAsync(
            HttpContent content, CancellationToken cancellationToken)
        {
            if (content.Headers.ContentLength is long length && length > MaxResponseBytes)
                return null;

            using var stream = await content.ReadAsStreamAsync(cancellationToken);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;

            while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (memory.Length + read > MaxResponseBytes)
                    return null;

                memory.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(memory.ToArray());
        }

        #endregion
    }
}
