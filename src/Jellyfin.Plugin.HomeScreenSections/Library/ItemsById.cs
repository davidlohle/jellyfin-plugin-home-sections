using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>homelab: loads the items a row picked, whole.</summary>
    internal static class ItemsById
    {
        /// <summary>
        /// The items with these ids, in their order; those that are gone are left out. The ids must come from the viewer's
        /// own libraries: Jellyfin applies the viewer's ratings and tags here, not their libraries.
        /// </summary>
        public static IReadOnlyList<BaseItem> GetItemsInOrder(this ILibraryManager libraryManager, User? user, IReadOnlyList<Guid> ids, DtoOptions dtoOptions)
        {
            // An empty list isn't a filter to Jellyfin (Jellyfin.Server.Implementations/Item/BaseItemRepository.TranslateQuery.cs,
            // ItemIds.Length > 0): it would load everything the viewer has.
            if (ids.Count == 0)
            {
                return Array.Empty<BaseItem>();
            }

            Dictionary<Guid, BaseItem> byId = new Dictionary<Guid, BaseItem>();
            foreach (BaseItem item in libraryManager.GetItemList(new InternalItemsQuery(user) { ItemIds = ids.ToArray(), DtoOptions = dtoOptions }))
            {
                byId.TryAdd(item.Id, item);
            }

            return ids.Select(id => byId.GetValueOrDefault(id)).OfType<BaseItem>().ToArray();
        }
    }
}
