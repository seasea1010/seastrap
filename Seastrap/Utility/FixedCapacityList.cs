namespace Seastrap.Utility
{
    internal class FixedSizeList<T> : List<T>
    {
        public int MaxSize { get; }

        public FixedSizeList(int size)
        {
            MaxSize = size;
        }

        public new void Add(T item)
        {
            if (MaxSize <= 0)
                return;

            // evict the oldest entry; the previous code removed the
            // newest one (Count - 1), so the first MaxSize - 1 entries
            // were pinned forever and the cache never refreshed
            while (Count >= MaxSize)
                RemoveAt(0);

            base.Add(item);
        }
    }
}
