namespace Seastrap.Models.APIs.Roblox
{
    /// <summary>
    /// Response of
    /// GET https://economy.roblox.com/v1/users/{userId}/currency
    /// (authenticated as that user; the balance is private data).
    /// </summary>
    public class AccountCurrencyResponse
    {
        // nullable so a response without the field is distinguishable
        // from a genuine zero balance
        [JsonPropertyName("robux")]
        public long? Robux { get; set; }
    }

    /// <summary>
    /// Response of
    /// GET https://inventory.roblox.com/v2/users/{userId}/inventory
    ///     ?assetTypes={comma-separated AssetType names}
    ///     &amp;limit={10|25|50|100}&amp;sortOrder=Desc&amp;cursor={cursor}
    ///
    /// This multi-type form is used instead of the single-type
    /// /inventory/{assetTypeId} form because each entry carries both
    /// the asset name and its asset type, which is what the inventory
    /// grid displays. Note it carries no userAssetId or serial number,
    /// so multiple owned copies of one asset are indistinguishable.
    /// </summary>
    public class AccountInventoryResponse
    {
        [JsonPropertyName("previousPageCursor")]
        public string? PreviousPageCursor { get; set; }

        [JsonPropertyName("nextPageCursor")]
        public string? NextPageCursor { get; set; }

        private List<AccountInventoryAssetResponse> _data = new();

        // a response with a missing/null data field must read as empty,
        // not as a null that crashes every consumer
        [JsonPropertyName("data")]
        public List<AccountInventoryAssetResponse> Data
        {
            get => _data;
            set => _data = value is null ? new List<AccountInventoryAssetResponse>() : value.Where(x => x is not null).ToList();
        }
    }

    /// <summary>
    /// One owned asset in an <see cref="AccountInventoryResponse"/>.
    /// </summary>
    public class AccountInventoryAssetResponse
    {
        [JsonPropertyName("assetId")]
        public long AssetId { get; set; }

        private string _name = string.Empty;

        [JsonPropertyName("name")]
        public string Name
        {
            get => _name;
            set => _name = value ?? string.Empty;
        }

        private string _assetType = string.Empty;

        /// <summary>
        /// Roblox AssetType name, e.g. "Hat" or "HairAccessory".
        /// </summary>
        [JsonPropertyName("assetType")]
        public string AssetType
        {
            get => _assetType;
            set => _assetType = value ?? string.Empty;
        }

        [JsonPropertyName("created")]
        public DateTimeOffset? Created { get; set; }
    }

    /// <summary>
    /// Response of
    /// GET https://inventory.roblox.com/v1/users/{userId}/can-view-inventory
    /// Used only to tell a privacy restriction apart from other
    /// failures after the inventory request itself was refused.
    /// </summary>
    public class AccountCanViewInventoryResponse
    {
        // nullable so a response without the field is not read as a
        // definite "cannot view"
        [JsonPropertyName("canView")]
        public bool? CanView { get; set; }
    }
}
