# Home Screen Sections, our fork

@standards/guidelines.md

Read the guidelines above in full before writing or reviewing C# here. What is particular to this repo:

- **It is a fork, and the plugin is upstream's design.** That includes what our own plugins may not do: it rewrites the web client's home script as it is served (`Helpers/TransformationPatches.cs`, through the File Transformation plugin). That stays. We don't add to it, we don't rip it out, and when it doesn't fit the web client it leaves the script alone (`WebClient/HomeChunk.cs`; the names it needs are in `home-chunk.json` beside it).
- **The rules bind the lines we add,** not upstream's. Its code keeps its style: no reformatting, renames or reordered usings.
- **Our code goes in new files.** Inside upstream's files we add only the few lines that call it, marked `homelab:` with why. Each change is its own commit, so the next upstream release merges around it. The branch `homelab/<version>` carries them on upstream's release.
- **Nothing is offered upstream:** no pull requests, issues or comments.
- **Official hooks first.** Private access to Jellyfin, or replacing or wrapping one of its services, only after a conversation with the maintainer. Rewriting running code is banned in what we add. An exception to any rule needs its written reason beside the code.
- **Controller actions here name Jellyfin's types in their signatures.** A type the server no longer has would stop it starting, so a build for a new Jellyfin version is started against that version before it ships. Add no more of them.
- **This repo is public:** nothing private in a file or a commit message: no names, addresses or hosts, and no notes about a running server. Test data uses made-up names (alice, example.com).

Where our parts are: `Library/` (who may see what, the theme catalogues, the queries rows share), `Services/SectionResultCache.cs` (rows kept per viewer; its header says what makes one stale), `Data/PageBuild.cs` and `PageInputs.cs` (building and keeping a page's list of rows), `HomeScreen/Sections/ThemeSection.cs`.

## Build and test

```sh
tests/run       # our tests, against the Jellyfin version we ship for; needs the .NET 10 SDK. Not in upstream's solution
tests/check     # the rules in standards/, on our lines; also names the commit we forked at
dotnet build src/Jellyfin.Plugin.HomeScreenSections/Jellyfin.Plugin.HomeScreenSections.csproj -c Release -p:JellyfinVersion=12.4.0 -p:GitBranch=main -o build
```

`-p:GitBranch` is only there because upstream's project file can't read the branch in a git worktree; nothing uses it. `tests/run` says how to test against a deployment's own settings, catalogues and web client.

The tests don't see how Jellyfin loads the plugin or what its database returns: after a change to a query, a service or a controller, compare the rows in a real Jellyfin, for an account that may open every library and one that may not.

A release is a tag `<version>-homelab.<n>`; `.github/workflows/homelab-release.yml` runs both scripts, then builds it. `standards/` is a copy shared between repos: don't edit it here.
