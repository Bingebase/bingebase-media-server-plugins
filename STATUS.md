# Status (version 1.2.0.0, 13 Dec 2026)

## Target

Jellyfin 12.4 or newer: net10.0, `Jellyfin.Controller` and `Jellyfin.Model` 12.4.0, targetAbi
12.4.0.0. Jellyfin loads a plugin when its version is at least the targetAbi.

Emby Server 4.10 (tested on 4.10.3.0). Built against `MediaBrowser.Server.Core` 4.9.1.90,
netstandard2.0, reference only; Emby 4.10.3 runs it on its bundled .NET 6. One file,
`Bingebase.Emby.dll`. Emby Premiere is not needed.

Server contract version 2 (two-way sync; the server still accepts 1).

## Works

- Core (netstandard2.0, no packages): every endpoint and every answer of the contract (anything
  else, or a body that is not the contract's JSON, backs off like a 5xx and keeps the token; a 429
  pauses every token call of the server), the outbox (saved before it is sent, in order, original
  times, backoff, 10-minute and 30-day limits, a cap, recovery from a corrupt file, concurrent
  writers), byte and count limits, item mapping (identified items only, id keys in any case, tmdb,
  tvdb and imdb only, series ids plus season and episode for episodes), UTC times with
  milliseconds, pairing with re-link, the import in resumable batches, the heartbeat, token
  redaction.
- 361 unit tests, all passing (`dotnet test tests/Core.Tests`).
- Both plugin pages update by themselves while a code waits or an import runs, and say the result
  in plain words. Links the server sends reach the page only as absolute https addresses.
- Tested end to end on Jellyfin 12.4 and Emby 4.10.3 against a local Bingebase: link through the
  consent screen, first import, live playback with Watching now (a stop at 95% counted once at its
  time, one at 20% not), played and unplayed marks, the outbox across an outage of Bingebase and a
  restart of the media server, a link revoked on Bingebase and linked again, two server users on
  two accounts, and the official Jellyfin Webhook plugin on the same account (each play counted
  once).
- The release: added as a repository on a fresh Jellyfin 12.4 (manifest behind two redirects, as
  served from bingebase.com and GitHub), installed from the catalog, active after a restart, then
  linked. The Emby file downloaded through the same redirects, loaded by Emby 4.10.3, linked, and
  unloaded cleanly at shutdown.

- Updates: with `"autoUpdate": true` in the installed version's meta.json, Jellyfin's "Update
  Plugins" task installed a newer version from the repository by itself; with false it did not.
  Every version is built with true.

## Two-way sync (beta, Bingebase PRO)

Run against the real Bingebase service with a test account, on Jellyfin 12.4 and Emby 4.10.3
(macOS), each with a small library of 15 movies and 8 episodes:

- The heartbeat's "not allowed" state and its link reach both plugin pages. With the server switch
  on in that state, nothing runs ("not_allowed; nothing applied").
- Once allowed: the dry run read the account's 1,541 watches and would mark 12 movies and 8
  episodes, with the page's sentence and examples. Apply marked those 20 items on each server.
- Nothing came back: no played or unplayed event was captured or sent after Apply or Undo, and
  "Send plays to Bingebase" sent nothing ("20 marked by two-way sync not sent back").
- A person's own mark after Apply is still sent: a movie marked played by hand on Jellyfin reached
  Bingebase, and the Emby server's next pull marked it there, without sending it back.
- Undo put back all 20 items on each server.
- Apply and Undo pressed during a full library refresh waited for the scan, then finished with all
  items marked and all put back.
- A link revoked on Bingebase: the next heartbeat stopped two-way sync, deleted the catch-up list
  and asked to link again; a new link starts with two-way sync off.
- Emby shut down with two-way sync on: the entry point was disposed with no error after it, and
  the next start-up did not report a catch-up cut off by a restart.

Not proven yet:

- A late echo (an event after the guard's window) on a real server, and the long write stall seen
  once on a test server: unit tests only.
- The Emby shutdown while an Apply is running (the test library was too small to catch one).
- The "needs PRO" state from the real heartbeat.
- Timing and memory on a small NAS or Raspberry Pi class machine, and on a real library of real
  size and metadata.
- A cancelled library read with a second run waiting on it, and a scan that never ends (the 2-hour
  stop and the 15-minute retry): unit tests only.
- The catch-up resumed after a restart during the first import on a real server.
- Other server versions, and Linux, Windows or Docker.
- Accepted limit: a restart inside the 10-minute Undo window can take one person's "unplayed" of
  an item Undo just put back for Undo's own.

## Not tested yet

- A play from a signed-in client on a real Jellyfin, Jellyfin on Linux or Windows, Emby on Linux
  or Windows, Emby 4.9 (the build's reference version).
- A Sidekiq worker on the Bingebase side killed in the middle of a batch.

## Left out of this version

- Per-user library selection: every movie and TV library the user can see is used.
- Favourites are sent on Jellyfin's `UpdateUserRating` save (rating changes share it); Bingebase
  only records them.
- The heartbeat's `messages` are not shown on the page; the page always says
  "bingebase.com/activate", even with a development server URL.
- On Emby, Link is on the admin plugin page, as on Jellyfin; there is no page for each user.
- Emby's own plugin catalog: the file is installed by hand for now.

## Notes

- Jellyfin counts any stop past 5% as played for items shorter than `MinResumeDurationSeconds`
  (300 s by default), and the plugin sends Jellyfin's `PlayedToCompletion`. Test videos must be
  longer than that, or the setting lowered.
- The server name on the consent screen is the media server's own name, which defaults to the
  machine's host name.
- A plugin removed without Unlink keeps its link on Bingebase; the Webhook plugin's plays count
  again 35 minutes after the plugin's last call (the heartbeat comes every 10 minutes).
- The Webhook plugin sends only the first episode of a multi-episode file; this plugin sends both.
