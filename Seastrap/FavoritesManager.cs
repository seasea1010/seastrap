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
            else if (LoadFailed)
                Load(false);

            var seen = new HashSet<long>();
            int removed = Prop.Favorites.RemoveAll(x => x is null || x.PlaceId <= 0 || !seen.Add(x.PlaceId));

            if (removed > 0)
                App.Logger.WriteLine("FavoritesManager::EnsureLoaded", $"Dropped {removed} invalid or duplicate favorite entries");
        }

        private void ThrowIfStoreUnreadable()
        {
            if (LoadFailed)
                throw new InvalidOperationException("The saved favorites could not be loaded, so the favorites store was not modified");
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
            if (placeId <= 0)
                throw new ArgumentOutOfRangeException(nameof(placeId));

            EnsureLoaded();
            ThrowIfStoreUnreadable();

            var existing = Prop.Favorites.FirstOrDefault(x => x.PlaceId == placeId);

            if (existing is not null)
            {
                string previousName = existing.Name;
                existing.Name = name ?? string.Empty;
                Save();

                if (!LastSaveSucceeded)
                {
                    existing.Name = previousName;
                    throw new IOException("The favorite could not be saved");
                }

                return existing;
            }

            var favorite = new FavoriteGame
            {
                PlaceId = placeId,
                Name = name ?? string.Empty,
                DateAdded = DateTime.Now
            };

            Prop.Favorites.Add(favorite);
            Save();

            if (!LastSaveSucceeded)
            {
                Prop.Favorites.Remove(favorite);
                throw new IOException("The favorite could not be saved");
            }

            return favorite;
        }

        public void Remove(long placeId)
        {
            EnsureLoaded();
            ThrowIfStoreUnreadable();

            var snapshot = Prop.Favorites.ToList();

            if (Prop.Favorites.RemoveAll(x => x.PlaceId == placeId) == 0)
                return;

            Save();

            if (!LastSaveSucceeded)
            {
                Prop.Favorites = snapshot;
                throw new IOException("The favorite removal could not be saved");
            }
        }
    }
}
