using System.Collections;
using Jellyfin.Plugin.HomeScreenSections.Configuration;
using Jellyfin.Plugin.HomeScreenSections.Controllers;
using Jellyfin.Plugin.HomeScreenSections.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.HomeScreenSections.Tests;

/// <summary>A library page is listed and opened only for viewers who may open the library.</summary>
[Collection(PluginInstance.Name)]
public sealed class LibraryAccessTests
{
    private readonly Server _server = new();
    private readonly Guid _open;
    private readonly Guid _denied;
    private readonly HomeScreenController _controller;

    public LibraryAccessTests(PluginFixture plugin)
    {
        plugin.Save(new PluginConfiguration
        {
            Enabled = true,
            LibraryPages = [new LibraryPage { Library = "Kids" }, new LibraryPage { Library = "Films" }]
        });
        _open = _server.AddLibrary("Kids", open: true);
        _denied = _server.AddLibrary("Films", open: false);
        _controller = NewController();
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = _server.SignedIn() } };
    }

    [Fact]
    public void Only_open_libraries_pages_are_listed() => Assert.Equal(["Kids"], ListedPages());

    [Fact]
    public void An_api_key_has_no_viewer_and_no_pages()
    {
        _controller.ControllerContext.HttpContext = new DefaultHttpContext();

        Assert.Empty(ListedPages());
    }

    [Fact]
    public async Task A_denied_librarys_page_is_not_found()
    {
        Assert.IsType<NotFoundResult>((await _controller.GetHomeScreenSections(_server.Alice.Id, null, library: _denied)).Result);
        Assert.IsType<NotFoundResult>(_controller.GetSectionContent("Theme", _server.Alice.Id, "Films/x", null, _denied).Result);
    }

    [Fact]
    public async Task A_film_named_like_a_library_is_not_its_page()
    {
        Guid film = _server.Add(new Movie { Id = Guid.NewGuid(), Name = "Kids" }, open: true);

        Assert.IsType<NotFoundResult>((await _controller.GetHomeScreenSections(_server.Alice.Id, null, library: film)).Result);
    }

    [Fact]
    public void A_folder_that_is_no_library_is_not_one()
    {
        Guid folder = _server.Add(new Folder { Id = Guid.NewGuid(), Name = "Folder" }, open: true);

        Assert.Null(_server.Libraries.Proxy.OpenLibrary(_server.Alice, folder));
    }

    [Fact]
    public void An_open_library_is_found_by_id_and_by_name()
    {
        Assert.Equal(_open, _server.Libraries.Proxy.OpenLibrary(_server.Alice, _open)?.Id);
        Assert.Equal(_open, _server.Libraries.Proxy.OpenLibrary(_server.Alice, "kids")?.Id);
        Assert.Null(_server.Libraries.Proxy.OpenLibrary(_server.Alice, "Films"));
        Assert.Null(_server.Libraries.Proxy.OpenLibrary(_server.Alice, "No such library"));
    }

    private HomeScreenController NewController() => new(null!, null!, null!, null!, null!, null!, _server.Users.Proxy, _server.Libraries.Proxy, null!);

    private string[] ListedPages()
    {
        object meta = Assert.IsType<OkObjectResult>(_controller.GetUserMeta().Result).Value!;
        IEnumerable pages = (IEnumerable)meta.GetType().GetProperty("LibraryPages")!.GetValue(meta)!;
        return [.. pages.Cast<object>().Select(p => (string)p.GetType().GetProperty("Name")!.GetValue(p)!)];
    }
}
