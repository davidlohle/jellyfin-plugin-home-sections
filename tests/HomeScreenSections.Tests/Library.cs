using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>A server with a few libraries and a viewer who may open some of them.</summary>
internal sealed class Server
{
    private readonly Dictionary<Guid, BaseItem> _items = [];
    private readonly HashSet<Guid> _denied = [];

    public Server()
    {
        Alice = new User("alice", "auth", "reset") { Id = Guid.NewGuid() };
        Users.On("GetUserById", args => (Guid)args[0]! == Alice.Id ? Alice : null);
        Libraries.On("GetVirtualFolders", _ => _items.Values.OfType<CollectionFolder>()
            .Select(f => new VirtualFolderInfo { Name = f.Name, ItemId = f.Id.ToString("N", CultureInfo.InvariantCulture) }).ToList());
        // As LibraryManager: with a user, an item that user may not open is null; without one it isn't checked. An empty id throws.
        Libraries.On("GetItemById", GetItemById);
    }

    public User Alice { get; }

    public Fake<IUserManager> Users { get; } = Fake<IUserManager>.Create();

    public Fake<ILibraryManager> Libraries { get; } = Fake<ILibraryManager>.Create();

    public Guid AddLibrary(string name, bool open)
    {
        CollectionFolder folder = new() { Id = Guid.NewGuid(), Name = name };
        return Add(folder, open);
    }

    public Guid Add(BaseItem item, bool open)
    {
        _items[item.Id] = item;
        if (!open)
        {
            _denied.Add(item.Id);
        }

        return item.Id;
    }

    public ClaimsPrincipal SignedIn() => new(new ClaimsIdentity([new Claim("Jellyfin-UserId", Alice.Id.ToString("N", CultureInfo.InvariantCulture))]));

    private object? GetItemById(MethodInfo method, object?[] args)
    {
        if ((Guid)args[0]! == Guid.Empty)
        {
            throw new ArgumentException("Guid can't be empty", nameof(args));
        }

        BaseItem? item = _items.GetValueOrDefault((Guid)args[0]!);
        bool checkedForUser = args.Length > 1 && args[1] is not null;
        Type wanted = method.IsGenericMethod ? method.GetGenericArguments()[0] : typeof(BaseItem);
        return item is not null && wanted.IsInstanceOfType(item) && !(checkedForUser && _denied.Contains(item.Id)) ? item : null;
    }
}
