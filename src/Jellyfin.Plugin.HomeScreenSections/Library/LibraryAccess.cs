using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>
    /// homelab: the libraries a viewer may open. Jellyfin limits a query to the viewer's libraries only when the query
    /// names no parent and no ids (Emby.Server.Implementations/Library/LibraryManager.cs, AddUserToQuery), so a library
    /// or item id must have passed one of these before it goes into a query.
    /// </summary>
    internal static class LibraryAccess
    {
        /// <summary>The library with this id, or null when there is none or the viewer may not open it.</summary>
        public static Folder? OpenLibrary(this ILibraryManager libraryManager, User user, Guid libraryId)
        {
            // The overload with a user checks visibility (LibraryManager.ItemIsVisible); the one without doesn't.
            // A library, not a film or folder that happens to have its id passed in.
            return libraryManager.GetItemById<Folder>(libraryId, user) is { } folder and ICollectionFolder ? folder : null;
        }

        /// <summary>The library of this name (case ignored), or null when there is none or the viewer may not open it.</summary>
        public static Folder? OpenLibrary(this ILibraryManager libraryManager, User user, string name)
        {
            string? id = libraryManager.GetVirtualFolders()
                .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))?.ItemId;
            return Guid.TryParse(id, out Guid libraryId) ? libraryManager.OpenLibrary(user, libraryId) : null;
        }
    }
}
