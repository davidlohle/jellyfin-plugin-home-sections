using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>
    /// homelab: libraries' items by premiere date, newest first, for the rows that look back a month at a time. Such a row
    /// used to query every month back to the first film ever made when it had too little to show; this reads a library's
    /// newest items once, and more only when a month reaches past them. For one row's build, on one thread.
    /// </summary>
    internal sealed class NewestFirst
    {
        private const int c_growth = 4;

        private readonly int m_firstRead;
        private readonly Dictionary<string, Items> m_libraries = new Dictionary<string, Items>(StringComparer.Ordinal);

        /// <param name="firstRead">How many items to read at first; a good guess of what the row needs.</param>
        public NewestFirst(int firstRead)
        {
            m_firstRead = firstRead;
        }

        private readonly record struct Items(IReadOnlyList<BaseItem> Newest, bool IsAll);

        /// <summary>
        /// A library's newest items from <paramref name="oldest"/> to <paramref name="newest"/>, both included: what a query
        /// with these dates and this limit gives.
        /// </summary>
        /// <param name="library">The library's id.</param>
        /// <param name="oldest">The oldest premiere date.</param>
        /// <param name="newest">The newest premiere date.</param>
        /// <param name="limit">The most items to return.</param>
        /// <param name="read">Reads that many of the library's items with a premiere date up to now, newest first.</param>
        public IReadOnlyList<BaseItem> Between(string library, DateTime oldest, DateTime newest, int limit, Func<int, IReadOnlyList<BaseItem>> read)
        {
            // As Jellyfin converts a query's dates (its SQLite provider's DateTimeKindValueConverter); the items' are UTC.
            DateTime from = oldest.ToUniversalTime();
            DateTime to = newest.ToUniversalTime();
            if (!m_libraries.TryGetValue(library, out Items items))
            {
                items = Read(m_firstRead, read);
            }

            while (true)
            {
                List<BaseItem> found = items.Newest.Where(x => x.PremiereDate >= from && x.PremiereDate <= to).Take(limit).ToList();
                if (items.IsAll || found.Count == limit || items.Newest[^1].PremiereDate < from)
                {
                    m_libraries[library] = items;
                    return found;
                }

                items = Read(items.Newest.Count * c_growth, read);
            }
        }

        private static Items Read(int count, Func<int, IReadOnlyList<BaseItem>> read)
        {
            IReadOnlyList<BaseItem> newest = read(count);
            return new Items(newest, newest.Count < count);
        }
    }
}
