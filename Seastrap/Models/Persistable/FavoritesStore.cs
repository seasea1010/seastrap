namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// A Roblox game the user has bookmarked for quick launching.
    /// </summary>
    public class FavoriteGame
    {
        public long PlaceId { get; set; }

        public string Name { get; set; } = string.Empty;

        public DateTime DateAdded { get; set; }
    }

    public class FavoritesStore
    {
        public List<FavoriteGame> Favorites { get; set; } = new();
    }
}
