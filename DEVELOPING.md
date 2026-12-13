# Developing

## Layout

```
src/Core/            shared core, netstandard2.0, no packages, no Jellyfin or Emby types
  Wire.cs            EVERY wire detail of the server contract: paths, fields, codes, limits,
                     times, the retry table. A contract change should be an edit here.
  ApiClient.cs       one method per endpoint; answers classified into ApiOutcome
  Outbox.cs          events on disk before they are sent (outbox.json, atomic writes)
  OutboxSender.cs    sends the outbox per user, in order, 100 per request, retry rules
  EventCapture.cs    playback and mark callbacks into events (progress gate, pause/resume)
  Pairing.cs         device-code linking, unlink, the "to unlink" list of old tokens
  ImportRunner.cs    first import and catch-up in batches with a saved cursor
  Heartbeat.cs       heartbeat every 10 minutes per link
  LinkStore.cs       links.json (tokens, import state), mode 0600 through the host
  Items.cs           host item to the contract's item descriptor
  ImportStatus.cs    one import per user at a time (ImportCoordinator), its saved result, and
                     the plain-words line each plugin page shows (LinkSummary)
  LogLines.cs        the log lines that follow one play: captured, sent, waiting
  UtcTime.cs, Json.cs, Logging.cs (redaction), ServerUrl.cs, AtomicFile.cs
src/Jellyfin/        the Jellyfin 12.4 host (net10.0); compiles src/Core/**/*.cs into its one DLL
  Plugin.cs, PluginServiceRegistrator.cs, BingebaseRuntime.cs (wires the core)
  EventsHostedService.cs (ISessionManager and IUserDataManager events, a minute timer)
  CatchUpTask.cs (IScheduledTask, every 6 h), JellyfinImportSource.cs, JellyfinItems.cs
  Api/BingebaseController.cs (admin-only endpoints for the page)
  Configuration/configPage.html (the plugin page), build.yaml (JPRM)
src/Emby/            the Emby host (netstandard2.0, MediaBrowser.Server.Core as reference only);
                     compiles src/Core/**/*.cs into its one DLL
  Plugin.cs (BasePlugin, IHasWebPages), BingebaseRuntime.cs (wires the core once)
  EntryPoint.cs (IServerEntryPoint: ISessionManager and IUserDataManager events, a minute timer)
  CatchUpTask.cs, EmbyImportSource.cs, EmbyItems.cs, EmbyMapping.cs (pure, unit tested)
  Api/BingebaseService.cs (IService routes, admin only, same JSON as the Jellyfin controller)
  Configuration/bingebase.html + bingebase.js (Emby's view + AMD controller)
tests/Core.Tests/    xunit tests of the core against a fake HTTP handler, plus EmbyMapping.cs
assets/              bingebase.png (the plugin's picture in Jellyfin's catalog)
scripts/             build.sh, release.sh, run-local-jellyfin.sh
```

Keep the core free of host types and packages: both hosts compile the same sources.

## Toolchain

.NET SDK 10 (10.0.405 is what this was built with). If `dotnet` is not on your PATH, use the full
path, for example `~/.dotnet/dotnet`.

```
dotnet build BingebaseMediaServerPlugins.slnx -c Release
dotnet test tests/Core.Tests
./scripts/build.sh        # artifacts/jellyfin/Bingebase_<version>/ + zip + its MD5,
                          # artifacts/emby/Bingebase.Emby.dll
```

The Jellyfin line is set in one place: `JellyfinPackageVersion` in `Directory.Build.props` (now
12.4.0) and `targetAbi` in `src/Jellyfin/build.yaml` (now 12.4.0.0). Jellyfin loads a plugin when
`server version >= targetAbi`. To support 12.0 to 12.3 as well, build against 12.0.0 and set
targetAbi 12.0.0.0, then test on 12.0 and the newest 12.x.

The Emby line is `EmbyPackageVersion` (4.9.1.90, the newest stable `MediaBrowser.Server.Core` on
NuGet, as Emby's own SDK templates use). The DLL references it only (`ExcludeAssets runtime`);
Emby 4.10 runs it on its bundled .NET 6. Emby ids: users and items as Emby's API writes them
(user Guid in the "N" form, item id the internal number such as "12").

## The server contract

The source of truth for every request and answer is the contract document of the Bingebase
server (contract version 2, which adds two-way sync; the server still accepts 1). `src/Core/Wire.cs`
holds every wire detail of it. The plugin sends `X-Bingebase-Contract: 2` on every call; the server
sends `two_way` in the heartbeat and link answers only to contract 2, with `two_way_pro_url`
(needs_pro) or `two_way_allow_url` (not_allowed) beside it. A blocked plugin makes no GET /changes
call; a blocked answer from /changes is still handled (as a fallback) and keeps the cursor.

Two-way sync lives in the core: `TwoWaySync.cs` (the runs and the page actions behind
`ITwoWayHost`, which each server implements in `JellyfinTwoWayHost.cs` and `EmbyTwoWayHost.cs`),
`TwoWayMatching.cs` (the one-pass library index), `TwoWayStore.cs`, `TwoWayJournal.cs`,
`OwnWrites.cs` (the echo guard the UserDataSaved listeners check first) and `TwoWayView.cs` (the
page's words, shared by both pages).

The echo guard. Both servers raise UserDataSaved inline while the plugin writes, with the same
"toggle played" reason as a person's click. Just before each write the plugin registers the user,
the item AND the exact value it writes (played, play count, last played date); the listeners ask
the guard first, for "toggle played" saves only, with the value the event carries, and drop the
event only on an exact match, once. The plugin's own event arrives inline and uses its entry up
before the write returns, so a person's click right after (on the same item or another) finds
nothing and is sent, even when it leaves the same value: on both servers marking an already played
item played changes neither its count nor its date (seen on test servers: the person marked
the same item 29 ms after the plugin's write on Jellyfin and 7 ms after on Emby, leaving the same
count and date, and that mark reached Bingebase while the plugin's own write did not). An entry also expires after 10 seconds. What can
still be lost: only if a server ever raised the plugin's event late, a person's save of exactly the
same value on the same item within those 10 seconds would be taken for the plugin's.

The journal (`twoway-journal.jsonl`) is append-only: one JSON line per change (`put` or `del`, the
whole entry each time), flushed before the call returns. A batch's `put` lines are written before
its marks; when that fails (`JournalWriteException`) the batch is not run and the run stops with a
problem on the page, the cursor before the page. The file is rewritten (atomically) only to compact
it: when entries older than 30 days go, and when superseded lines outnumber the live ones. A line cut
short by a crash is skipped on load, and the next append starts with a newline when the file does
not end in one, so the cut line cannot swallow the next one.

The catch-up and the first import ask `TwoWayService.IsOwnImportItem` for each played item: an item
whose played state (count, date) is exactly what the plugin's latest journal entry left is not sent,
because its play came from Bingebase.

## Release

1. Set the version in `Directory.Build.props` (`BingebasePluginVersion`) and `src/Jellyfin/build.yaml`
   (`version`), and the one-line `changelog` in build.yaml.
2. Download `manifest.json` from the latest release, then run
   `RELEASE_REPO=<owner>/<name> ./scripts/release.sh <that manifest.json>` (the repository the
   release is published in: it is written into each version's address). It builds both plugins and writes
   `artifacts/release/v<version>/`: `bingebase_<version>.zip`, `manifest.json` (this version first,
   then the earlier ones, each pointing at the zip of its own release, with its MD5, targetAbi and
   time, and the catalog picture's address), `Bingebase.Emby.dll`, `bingebase.png` (the catalog
   picture, from `assets/bingebase.png`) and `SHA256SUMS`.
3. Tag `v<version>` and attach the five files to the GitHub release of that tag.

The release files hold nothing of the machine that built them:

- Release builds carry no debug information (no `.pdb`, and no path to one in the DLL), and the
  compiler maps the source folder to `/_/` (`Directory.Build.props`).
- Every date written (`meta.json`, the zip's entries, the manifest's time) is the last commit's
  (`SOURCE_DATE_EPOCH`). The zip's entries have mode 644 and no extra fields, so two builds of one
  commit give the same files.
- `scripts/release.sh` stops if any release file, the zip's contents included, holds a home or temp
  folder path (`/Users/`, `/home/`, `C:\Users\`, `/private/var/`, `/tmp/`) in ASCII or UTF-16.
- The DLLs' informational version carries the commit id of the build (`1.2.0.0+<commit>`), so
  release from a commit that is published.

Jellyfin servers read `https://bingebase.com/jellyfin/manifest.json` and Emby users download
`https://bingebase.com/emby/Bingebase.Emby.dll`; the Bingebase website redirects both to the files
of the latest release, so a release changes nothing there. A version's zip must never be replaced
once published: servers check it against the MD5 in the manifest.

Every version's `meta.json` says `"autoUpdate": true` (scripts/build.sh). Jellyfin keeps the flag of
the version installed, and its "Update Plugins" task installs a newer version from the repository
only when that flag is true. So a version built without it would stop its servers from updating
by themselves.

## Run against a local Jellyfin

Download the server for your platform from the official site (repo.jellyfin.org, "macos" or
"portable" builds; the macOS tarball runs without installing anything), unpack it in a folder of
its own, then:

```
./scripts/run-local-jellyfin.sh <unpacked folder>/jellyfin <scratch folder> 18096
```

The script copies the freshly built plugin into the server's plugins folder. To try an install
from a repository instead, start the `jellyfin` binary yourself with the same folders and no
plugin in them.

Everything the server writes goes under `<scratch folder>`. It listens on 127.0.0.1 only, with
auto-discovery and UPnP off. Open http://127.0.0.1:18096, finish the setup wizard, then Dashboard,
Plugins, Bingebase. Stop it with Ctrl-C.

## Run against a local Emby

Download `embyserver-osx-arm64-<version>.zip` (or the Linux build) from the Emby.Releases page on
GitHub, unpack it in a folder of its own, write `<data>/config/system.xml` with
`HttpServerPortNumber` 18097, `EnableUPnP` false and `LocalNetworkAddresses` 127.0.0.1 before the
first start, copy `artifacts/emby/Bingebase.Emby.dll` into `<data>/plugins/`, then:

```
EmbyServer.app/Contents/MacOS/EmbyServer EmbyServer.app/Contents/MacOS/EmbyServer.dll \
  -programdata <data> -nointerface -noautorunwebapp -skipsingleinstance
```

`-skipsingleinstance` lets it run beside another Emby on the same machine; use a port other than
the real one (8096). Emby has no switch for its LAN discovery answer (UDP 7359): when another Emby
holds that port the bind simply fails, which is harmless. Finish the setup wizard at
http://127.0.0.1:18097, then Settings, Plugins, Bingebase.

## Point the plugin at a local Bingebase

The plugin talks to https://bingebase.com unless told otherwise:

1. The plugin page, Advanced, "Bingebase server URL", or
2. the environment variable `BINGEBASE_SERVER_URL` of the Jellyfin or Emby process (read only
   when set).

The URL must be https, or http on a loopback host (`http://127.0.0.1:3101`). The Rails side needs
`MEDIA_SERVER_PLUGINS_ENABLED=true` (or `admins` / `staff`) and its migrations; while it is off
every endpoint answers 404 and the plugin backs off for hours.

## The Jellyfin catch-up

The Jellyfin catch-up (`JellyfinImportSource`). Jellyfin 10.11 / 12's `MinDateLastSavedForUser`
matches the item's metadata date, not the user's data, so version 1.0's catch-up never read a play
made since the last run. And `BaseItem.MarkPlayed` in 12.4 sets
`LastPlayedDate = datePlayed ?? the old date ?? now` (read in the IL of the 12.4.0 package; the
API's `POST /UserPlayedItems/{id}` passes the client's optional date through), so a client that
marks without a date keeps the item's old last played date: a hand mark on an item started long
ago looks old. So the catch-up builds its list once per run:
- the played items sorted by date played, newest first (the user's own `LastPlayedDate`, checked on
  12.4), read in pages of 200; an item without a date is skipped, and the walk stops at the first
  real date older than the window start (`CatchUpRuns.PlayedSince`), wherever the server sorts items
  without a date: only what was played since is read, never the whole played set;
- then the played items that were not played when the last run completed, whatever their date: the
  ids of all played movies and episodes (one `GetItemIds` query, ids only) against the list kept in
  `catchup-played-{user}.txt` (`PlayedSnapshots`), which is written only when a run completes
  (`IImportRunEvents.RunCompleted`), so a run that stops is read again in full.

A run that resumes after a restart finds its list again by the window start compared at the
millisecond (the saved cursor keeps milliseconds, the clock has ticks). When the list has to be
built again in the middle of a run (start above 0, after a restart), the played ids read then are
not kept at the end: an item that the rebuilt list put before the resume point would otherwise
never be sent, so the next run compares with the older list and sends it. A link revoked on
Bingebase removes the user's list at the next heartbeat that learns of it (`LinkStore.LinkLost`), as
Unlink does.

The live event stays the main path; this is the safety net. It does not catch an item that was
unmarked and marked again without a date between two completed runs (played at both), nor a date
change alone on an item that stays played. The first catch-up after an upgrade from 1.0 reads the
last 30 days once (`ImportRunner`'s first catch-up window, `catch_up_widened` in links.json, set
when that run starts) to recover what 1.0 never sent; the server counts what it has already.

At start-up a catch-up that a restart cut off goes on at once (`ImportCoordinator.ResumeUnfinishedOnce`,
both hosts) instead of waiting for the scheduled task.

## Rules kept from the Kodi add-on

- Every time is sent as UTC with milliseconds and a Z. A Jellyfin date of Kind Unspecified is UTC
  (marked, never shifted); Kind Local is converted. Emby's DateTimeOffset is converted by its
  offset.
- An event is saved to the outbox before it is sent, with the time it happened; a resend keeps its
  id and its time.
- A 401 clears that user's token and drops what was queued for them; the page asks to link again.
- Only identified items are sent (contract section 5, "Ids are required"): a movie needs a tmdb
  or imdb id, an episode its series' ids and numbers. Provider id keys are read in any case (Jellyfin `Tmdb`, Emby `IMDB`) and only
  tmdb, tvdb and imdb are sent (`ItemMapper`).
- Tokens and device codes never appear in a log line (`RedactingLogger` masks them anyway).
