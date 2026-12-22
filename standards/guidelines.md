# C# for our Jellyfin plugins

Read this in full before writing or reviewing C# in any of our plugin repos. Adopted 2026-12-22, checked against .NET 10 and Jellyfin 12.4. Each repo carries its own copy, in `standards/`: a change to a rule is made in every copy. It leaves out what you already do and what the build enforces ([last section](#what-the-build-enforces)); what remains is what a compiler can't see.

## Where your code runs

- **In Jellyfin's process.** One thread pool, one heap, one SQLite database, shared with playback for everyone. There is no sandbox: your leak is the server's leak.
- **As singletons, for the server's lifetime, called from many threads at once.** Controllers are the only per-request objects.
- **Four ways to take the server down**, each easy to write by accident:
  1. An exception leaving an `async void` method, a timer callback or a thread-pool work item ends the process.
  2. An exception leaving `BackgroundService.ExecuteAsync` stops the host: Jellyfin sets no `HostOptions`, and .NET's default is `StopHost`.
  3. A controller action whose signature names a Jellyfin type the server no longer has stops start-up (proven on 12.4). Jellyfin's load check (`PluginManager.LoadAssemblies`) loads every type and turns the plugin off cleanly when one can't load, but it doesn't read signatures; MVC does, and nothing catches it. In our own plugins, actions name only our own types and ASP.NET's, with a test that holds it. A fork whose actions name Jellyfin's types is started against the new server version before that version ships.
  4. A constructor that throws in anything Jellyfin builds by type scan (a scheduled task, the plugin class) marks the whole plugin failed.
- **Against an API that makes no promises.** Nearly a third of the files a plugin compiles against have nullable analysis switched off, and behaviour changes between releases without notice. What you rely on, you pin with a test.

## Four levels

- **Banned:** don't. If you think you must, stop and raise it with the maintainer before writing it.
- **Conversation first:** only after the maintainer has agreed to it; then it also needs its reason at the site.
- **Reason:** allowed with the reason stated at the site. The reason says why the rule's risk doesn't apply here, not what the code does.
  - A rule the build enforces: `#pragma warning disable XX0000 // reason`, restored after the statement.
  - The `!` operator: `// ! reason` on the line above.
  - A rule the build can't see: a comment starting `// Reason:`.
- **Care:** a trap to check for, every time.

## 1. Async and background work

**1.1 Banned: blocking on a task** (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`, `Thread.Sleep`). Each blocked call holds a pool thread while its own continuation queues for one; under load the pool runs dry and every request in Jellyfin stalls with the CPU idle. Make the caller `async` all the way up. When Jellyfin's interface is synchronous and the data is asynchronous, compute it ahead (a cache filled by a background service) and read the cached value.

**1.2 Banned: `async void`, and an `async` lambda handed to anything that expects a plain delegate** (an event, `Timer`, `List.ForEach`, `Parallel.ForEach`). The caller can't await it, and its exception ends the process. An event handler that needs async work enqueues and returns:

```csharp
// bad: async void in disguise; an exception here ends Jellyfin
_library.ItemAdded += async (_, e) => await RebuildAsync(e.Item);

// good: the handler only enqueues; one reader owns the work, its errors and its shutdown
_library.ItemAdded += OnItemAdded;
private void OnItemAdded(object? sender, ItemChangeEventArgs e) => _queue.Writer.TryWrite(e.Item.Id);
```

**1.3 Reason: starting work nobody awaits** (`Task.Run`, `_ = SomethingAsync()`). The reason names all four: who owns the task, what catches its exception, what bounds how many can pile up, and what stops it at shutdown. The default shape is a bounded `Channel<T>` read by one `BackgroundService`. `task.WaitAsync(timeout)` abandons the work, it doesn't cancel it: the thread stays busy, so bound those too.

**1.4 Banned: an exception with nowhere to go.** The outermost frame of every background loop, timer callback, queued work item and handler of a Jellyfin event is a catch-all that logs the exception and carries on (or switches the feature off). This is where `catch (Exception)` is required, not just allowed.

**1.5 Care: cancellation.**
- Every `async` method takes a `CancellationToken` and passes it on; a controller action takes one as a parameter (it is the request's); a background service uses its stopping token.
- `OperationCanceledException` is not a failure: let it through, never log it as an error, never retry on it.
- A `CancellationTokenSource` you create, you dispose. A timeout is a linked source with `CancelAfter`, in a `using`.

**1.6 Care: start-up.** `IHostedService.StartAsync` runs inside Jellyfin's start-up and delays it; do nothing slow there and never throw. Long work belongs in `BackgroundService.ExecuteAsync`, which on .NET 10 runs wholly in the background.

**1.7 Care: `Task.WhenAll`.** The tasks run at once: they must not share a `DbContext`, a `List` or an `HttpContext`. `await` rethrows only the first exception; the rest are in `task.Exception`.

**1.8 Banned: waiting by polling** (`SpinWait`, a loop that sleeps and re-checks shared state) and raw `new Thread`. If the thing waited for fails, the waiter spins forever on a core. Wait on a `Task` or `TaskCompletionSource`, with a timeout.

`ConfigureAwait(false)` does nothing in Jellyfin's host (it has no synchronization context). Don't add it; leave it where a file already uses it.

## 2. Shared state and locks

**2.1 Banned: a field written after construction with no stated guard.** Next to the field, say what protects it: `// guarded by _gate`, or "replaced whole, read with Volatile.Read". Prefer, in order: no shared state; an immutable snapshot swapped in one assignment; a concurrent collection; a `Lock`. `static` mutable state is banned outright (`static readonly` of an immutable value is fine).

**2.2 Banned: calling out while holding a lock:** into Jellyfin, a callback, an event, a send to a client, I/O. Jellyfin takes its own locks, so lock order becomes a deadlock; a slow client stalls everyone waiting. Copy what you need under the lock, release, then call.

```csharp
// bad                                  // good
lock (_gate)                            List<SessionInfo> members;
{                                       lock (_gate) { members = [.. _members.Values]; }
    foreach (var s in _members.Values)  foreach (var s in members)
        Send(s, message);                   await SendAsync(s, message, token);
}
```

Where holding a lock across a Jellyfin call is the design (a wrapper that must see calls in order), that is a **Reason**, and the lock order is written at the field.

**2.3 Care: `ConcurrentDictionary` makes single calls atomic, nothing more.**
- `ContainsKey` then `TryAdd`, or read-modify-write on a value, is a race: use `AddOrUpdate`/`TryUpdate`.
- `GetOrAdd`'s factory can run several times for one key (18 times in our check). It must be cheap and free of side effects, or store a `Lazy<T>`.
- A mutable object stored in it is not protected by it.
- `.Count`, `.Values`, `.Keys` and `ToArray` lock the whole dictionary and copy: not on a hot path.

**2.4 Care: `SemaphoreSlim`** is the lock for code that awaits. Release in `finally`; pass the token to `WaitAsync`; it is **not** re-entrant, so a method holding it that calls another method taking it hangs forever.

**2.5 Banned: a cache without a bound, or whose key omits something the value depends on.** Beside every cache, state four things:
- **Its key:** anything computed for a user has the user id in it, and so does anything filtered by library access or parental rating. Built only from values we chose, never free text from a request.
- **Its bound:** a size limit or an expiry. Jellyfin's injected `IMemoryCache` is one unbounded cache for the whole server: prefix your keys and always set an expiry, or own a `MemoryCache` with a `SizeLimit`.
- **What invalidates it:** every event, a viewer's policy change (`IUserManager.OnUserUpdated`) included, or the oldest answer it may serve.
- **That fresh means fresh:** an answer is stored as current only if nothing it depends on changed while it was being computed, and never when it was built from another cache's stale answer.

A delegate kept for later captures `this` as soon as it touches a field; one stored from a controller pins the request. Copy what it needs into locals.

**2.6 Care: a type that guards state with a lock returns copies or immutable views,** never its own mutable objects.

## 3. Failing, and saying so

**3.1 Banned: a `catch` that hides a failure.** No empty catch; no catch that returns "nothing found" for "it broke" (an empty home row and a database error must not look the same); no log without the exception object as the first argument.

**3.2 Reason: `catch (Exception)`.** Allowed at the boundaries of 1.4 and around one item of a batch so the rest still run. The reason says what the safe outcome is.

**3.3 Banned: only logging the failure of a safety action.** Where the action *is* the protection (sign out, revoke, delete, deny), a failure is returned to the caller, retried or escalated. And ask of every early `return` in security code: is doing nothing the safe outcome here? "Fail closed" must hold on the paths nobody thought about.

**3.4 Care: fail safe towards stock Jellyfin, loudly.** When something of ours can't work (an unsupported server version, a missing internal), log one Error that names it and leave Jellyfin's own behaviour in place. Never silently off: every path that disables a feature logs once. A `?.` or `?? empty` on something that must exist is such a path.

**3.5 Banned in logs, exception messages and URLs:** passwords, tokens, API keys, secrets. A `record` prints every member in its generated `ToString()`, so a record that carries a secret is one `LogDebug("{Response}", r)` from leaking it: use a class, or override `PrintMembers`.

**3.6 Care: log volume.** Nothing at Information per request or per item; a repeating failure logs at Warning once per interval, not once per process and not every time.

## 4. Jellyfin's library and database

**4.1 Reason: a library query without all three:** the `User` (so library access and parental rating apply), a `Limit`, and filtering and ordering done by the query. Loading "everything, then `Where`" over tens of thousands of items is how a home screen gets slow.

```csharp
// bad: every episode in the library, fully built, filtered in memory, no access check
var recent = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Episode] })
    .Where(i => i.DateCreated > cutoff).Take(20);

// good
var recent = _library.GetItemList(new InternalItemsQuery(user)
{
    IncludeItemTypes = [BaseItemKind.Episode], MinDateCreated = cutoff,
    OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)], Limit = 20,
});
```

**4.2 Care: two traps in Jellyfin's query object.**
- **An empty id list means no filter.** `ItemIds = []` (and `TopParentIds`, `AncestorIds`) returns everything. Return early when the list is empty.
- **Passing the user limits a query to their libraries only if it names no parent and no ids.** With `ParentId` or `ItemIds` set, only the parental rating applies. An id you put in a query must come from an access-checked lookup: `GetItemById<T>(id, user)`.

**4.3 Banned: a query per item in a loop,** including one hidden in a LINQ lambda (`.Where(x => Query(x))`). One query for the ids, then one for what you need about all of them; look in `ILibraryManager` for the batch call (`GetPlayedAndTotalCountBatch`, `GetNextUpEpisodesBatch`, `GetLatestItemList`) before writing a loop. Say what the query doesn't need: default `DtoOptions` join images and every user's play state. Convert to DTOs only the items the row shows, with `GetBaseItemDtos`.

**4.4 Care: lazy sequences.** A LINQ chain runs again each time it is enumerated (query included). Materialise once with `ToList()` when you'll read it twice, and never return one that outlives its `DbContext`.

**4.5 Care: EF Core.** Inject `IDbContextFactory<JellyfinDbContext>`, never a context. One context per operation, `await using`, used by one thread, every call awaited before the next. `AsNoTracking()` for reads. Check that a query translates to SQL rather than pulling rows to filter in memory.

**4.6 Reason: writing Jellyfin's database directly.** Go through its managers: they keep caches, events and SQLite's single writer consistent (a device row deleted behind `DeviceManager` still authenticates from its cache).

## 5. Controllers and filters

**5.1 Banned: an action without an explicit authorization attribute.** Jellyfin has no fallback policy: a controller with no `[Authorize]` is public. Admin actions carry `[Authorize(Policy = Policies.RequiresElevation)]` **and** check the caller in the body, so losing an attribute in a refactor is not an open door.

**5.2 Banned: taking the caller's identity from the request.** The user comes from the token (`IAuthorizationContext.GetAuthorizationInfo`), never from a `userId` parameter. An id in the request names the *target*, and the code checks the caller may act on it. Decide what API keys may do; default: refuse them.

**5.3 Reason: a global MVC filter or middleware.** It runs on every request to Jellyfin, playback included. It does no I/O, takes no lock, calls `next` exactly once, catches its own exceptions and falls through to stock behaviour, and matches by endpoint metadata (`ControllerActionDescriptor`), not by path strings.

**5.4 Care:** return materialised results, not a lazy `IEnumerable`; bound every `limit`; build HTML or JavaScript from data only through an encoder; never fetch a URL that came from a request (server-side request forgery) or `Path.Combine` a name that did (a rooted or `..` segment escapes the directory: resolve with `Path.GetFullPath` and check the prefix).

## 6. Lifetimes: DI, events, disposal, HTTP

**6.1 Care: constructors only store their arguments.** No queries, no I/O, no `.First()`: a throw there fails the whole plugin. Work happens on first use or in a hosted service.

**6.2 Banned: a singleton holding something shorter-lived:** a `DbContext`, an `HttpContext`, a scoped service, a user or item entity kept "for later". Background work that needs a scoped service creates a scope (`IServiceScopeFactory`). Entities are looked up again by id when needed.

**6.3 Care: events.** Every `+=` on a Jellyfin service has a `-=` in `Dispose`, so the handler is a named method, not a lambda. Handlers return at once and never throw (1.2, 1.4). Know how each event reaches you:
- `IEventConsumer<T>`: awaited by the publisher, so slow means the user waits; exceptions are caught and logged by Jellyfin, so **throwing cannot veto anything**. Prefer this form where it exists.
- Events raised through `EventHelper` (session started/ended): run later on the pool, possibly after a new object with the same id has replaced the subject.
- Plain events (`UserDataSaved`, most others): run inline on Jellyfin's thread; your exception becomes Jellyfin's.

**6.4 Care: what you create, you dispose** (`using` / `await using`): responses, streams, token sources, contexts, SkiaSharp objects (native memory the GC can't see). A class with a disposable field is `sealed`, `IDisposable`, and disposes it.

**6.5 Care: HTTP out.** The client comes from `IHttpClientFactory`. Per-request headers go on the `HttpRequestMessage`. Every call has a token and a timeout, disposes its response, and checks the status. Decide per failure whether it means "skip", "retry later" or "stop", and never let "couldn't reach it" be read as "it's empty".

## 7. Null, time, text, numbers

**7.1 Reason: the `!` operator.** It deletes a compiler check; it doesn't add a runtime one. Restructure first (a `Try…(out)` with `[NotNullWhen(true)]`, a small result type) and annotate what's left.

**7.2 Care: nullable annotations are compile-time only.** Anything from outside can be null whatever its type says: JSON, XML settings, Jellyfin's return values, reflection. Check once at the boundary. `First()` and `Single()` on data are a crash waiting for the empty case.

**7.3 Care: time.** Inject `TimeProvider`. Wall-clock time is for timestamps people read; intervals and timeouts use `GetTimestamp()`/`GetElapsedTime()`, which don't jump when the clock is corrected. Store UTC. `DateTime.Parse` of a `…Z` string returns *local* time unless told `RoundtripKind`: prefer `DateTimeOffset`.

**7.4 Care: text.** The build makes you pick a comparison and a culture; pick `Ordinal`/`OrdinalIgnoreCase` and `InvariantCulture` unless the text is shown to a person. On a German server `double.Parse("1.5")` is 15. Decide and state case-sensitivity for every key that is a user name, device id or provider id.

**7.5 Care: secrets.** Generate with `RandomNumberGenerator`; compare with `CryptographicOperations.FixedTimeEquals`; store a hash. Ids chosen by a client (Jellyfin's device id) are attacker input, not identity.

**7.6 Care: numbers.** `int` arithmetic overflows silently: `ms * 10_000` goes negative past 3.5 minutes. Use `TimeSpan`, or `long` from the first operand. An enum accepts any number from JSON or a cast: validate with `Enum.IsDefined`. `Random.Next(min, max)` never returns `max`, and throws when `min > max`.

## 8. Serialization and settings

**8.1 Care: JSON.** System.Text.Json for our code; one `static readonly JsonSerializerOptions` per shape. Its defaults are case-sensitive, ignore unknown members and leave missing ones `null` without complaint: mark what must be present `required`. Never mix its attributes with Newtonsoft's on one type; each ignores the other's.

**8.2 Banned: a settings class whose `List<T>` property has a non-empty default.** `XmlSerializer` *adds* the file's items to it, so the defaults double on every load. Initialise empty and apply defaults in code (arrays are replaced, not appended).

**8.3 Care: settings can vanish.** If the XML can't be read, Jellyfin constructs the class's defaults and **writes them over the file**. So the defaults are the failure state: make them the safe values (off, empty), and never change a setting's type or shape in a way old files can't load. Jellyfin replaces the configuration object on save: read `Plugin.Instance.Configuration` when you need it, don't keep it, and don't mutate it without saving.

**8.4 Care: files.** Ours live under Jellyfin's data directory, never the plugin's folder (replaced at every start), and are written whole to a temporary file, flushed, then renamed over the original. Files we read from a ConfigMap or Secret are symbolic links, and on Linux a link's write time and length are the link's own: they never change when the content does. Resolve the target first (`ResolveLinkTarget`), or compare a hash.

## 9. Jellyfin's internals

**9.1 Official hooks first.** DI, `IEventConsumer`, an MVC filter, an authentication provider, a scheduled task, a hosted service: use the extension point if there is one.

**9.2 Conversation first: reflection on non-public members, replacing or wrapping a Jellyfin service, loading assemblies.** Only when there is no hook, and only after the maintainer has agreed. Then all of these hold:
- one class owns every such access, resolved once at start;
- a member that isn't there logs an Error and leaves stock behaviour (3.4), on a version the plugin wasn't built for too;
- a test pins each member or behaviour to Jellyfin's source, so a version bump fails CI, not production;
- a type that derives from Jellyfin's needs no special visibility: Jellyfin loads every type before using the plugin and turns it off if one fails (`PluginManager.LoadAssemblies`, 12.4). Check that this still holds when moving to a new Jellyfin version.

**9.3 Banned in our own plugins: rewriting running code** (Harmony or any other runtime patching, editing the web client's files as they are served). A fork whose upstream is built that way keeps upstream's design; we add no new rewriting to it, and what is there fails to stock behaviour.

**9.4 Banned: changing process-wide state:** default culture, thread-pool limits, `AppContext` switches, environment variables, `JsonConvert.DefaultSettings`, global exception handlers.

**9.5 Care: other plugins.** Each plugin loads in its own context: the same type from two plugins is two types. Across that boundary pass strings and primitives, not typed objects.

**9.6 Care: every assumption about Jellyfin gets a comment naming the Jellyfin file, and a test that breaks when it changes.** Where you can, run the tests against Jellyfin's real classes (its source compiled into the test project, hash-pinned, with the pinned version checked against the package version) instead of a fake of them.

## 10. Tests

- **Our own plugins ship with tests;** a change without one says why.
- **What must be covered:** every refusal in security code, and the failure of every safety action (the sign-out that throws); each concurrency invariant; each version gate and pinned internal.
- **Time is faked** (`FakeTimeProvider`). No sleeps, no "wait 300 ms then assert nothing happened": wait on a signal the code gives, with a timeout so a hang fails instead of stalling CI.
- **Races are forced, not hoped for:** a seam or a `Barrier` that puts two threads at the exact point, rather than a loop with sleeps.
- **A fake is stricter than the real thing:** it throws on calls the test didn't expect, and can be told to fail. Assertions are on our code's output, never on the fake's.
- Test methods are `async Task`; async set-up goes in `IAsyncLifetime`, not a blocking constructor.

## 11. Forks

- **Our code goes in new files.** Inside upstream's files we add only the line or two that calls ours.
- **Banned in upstream's files:** reformatting, renames, reordered usings, drive-by fixes. Each is a conflict at the next upstream release.
- **Upstream's code that breaks these rules is reported, not fixed,** unless the maintainer asks for a fix to carry. A carried fix is one small commit of its own, so the next upstream release merges around it.
- **Nothing is offered upstream:** no pull requests, issues or comments. We carry our own fixes.
- These rules apply to every line we add; the fork check (`dotnet/check-changed-lines`) runs them on exactly those lines, and only those.

## What the build enforces

So you know why it failed. The list and each rule's reason, beside this file: `dotnet/Standards.globalconfig`, `dotnet/BannedSymbols.txt`.

| Family | Examples |
|---|---|
| Blocking and lost tasks | `.Result`, `.Wait()`, `async void`, an un-awaited call, a token not forwarded |
| Banned APIs (the message says which allow a stated reason) | `Thread.Sleep`, `DateTime.Now`/`UtcNow`, `new HttpClient()`, `Task.Run`, `Timer`, `BindingFlags.NonPublic`, `SaveChanges`, `new Random()`, `Console`, process-wide setters |
| Disposal | created and not disposed; a disposable field never disposed |
| Culture | a string comparison, format or parse with no culture or comparison given; a string-keyed collection with no comparer |
| Exceptions and logs | `catch (Exception)` without its reason, `throw ex`, `throw new Exception`, interpolated log messages |
| Nullability | every nullable warning; `!` without its `// !` reason |
| Shape | classes not `sealed`, `lock` on anything but a `Lock`, a regex without a timeout, a lazy sequence enumerated twice |

## Before you say it's done

- The build and tests pass with no new suppression that lacks a reason.
- Every new field in a long-lived object has its guard written beside it.
- Every new background task, timer, subscription and cache has an owner, a bound and an end.
- Every new endpoint: attribute, caller from the token, target checked, limit bounded.
- Every new reliance on Jellyfin's behaviour: comment and pinning test.
- In a fork: `git diff` against upstream touches upstream's files only at the seams.
