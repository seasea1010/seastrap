namespace Seastrap.Models.Persistable
{
    /// <summary>
    /// A Roblox game the user has bookmarked for quick launching.
    /// </summary>
    public class FavoriteGame
    {
        public long PlaceId { get; set; }

        private string _name = string.Empty;

        public string Name
        {
            get => _name;
            set => _name = value ?? string.Empty;
        }

        public DateTime DateAdded { get; set; }
    }

    public class FavoritesStore
    {
        private List<FavoriteGame> _favorites = new();

        public List<FavoriteGame> Favorites
        {
            get => _favorites;
            set => _favorites = value is null
                ? new List<FavoriteGame>()
                : value.Where(x => x is not null).ToList();
        }
    }
}
