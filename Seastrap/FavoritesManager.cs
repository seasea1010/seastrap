namespace Seastrap
{
    /// <summary>
    /// Persistent store for the user's favorite games (Favorites.json in the
    /// Tide data folder). Powers the games settings page and the launch
    /// menu's favorites section.
    /// </summary>
    public class FavoritesManager : JsonManager<FavoritesStore>
    {
        public override string ClassName => "Favorites";

        public override string LOG_IDENT_CLASS => ClassName;

        private void EnsureLoaded()
        {
            if (!Loaded)
                Load();
        }

        public IReadOnlyList<FavoriteGame> Favorites
        {
            get
            {
                EnsureLoaded();
                return Prop.Favorites;
            }
        }

        public bool Contains(long placeId)
        {
            EnsureLoaded();
            return Prop.Favorites.Any(x => x.PlaceId == placeId);
        }

        public FavoriteGame Add(long placeId, string name)
        {
            EnsureLoaded();

            var existing = Prop.Favorites.FirstOrDefault(x => x.PlaceId == placeId);

            if (existing is not null)
            {
                existing.Name = name;
                Save();

                return existing;
            }

            var favorite = new FavoriteGame
            {
                PlaceId = placeId,
                Name = name,
                DateAdded = DateTime.Now
            };

            Prop.Favorites.Add(favorite);
            Save();

            return favorite;
        }

        public void Remove(long placeId)
        {
            EnsureLoaded();

            Prop.Favorites.RemoveAll(x => x.PlaceId == placeId);
            Save();
        }
    }
}
