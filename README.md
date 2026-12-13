# Bingebase plugins for Jellyfin and Emby

Adds the plays of your Jellyfin or Emby users to their own Bingebase accounts, and shows on
Bingebase what is playing right now. Both plugins share one core, so they send the same things in
the same way.

Version 1.2.0.0. Jellyfin installs it from the Bingebase plugin repository; Emby takes one file.

## Requirements

- Jellyfin 12.4 or newer, or Emby Server 4.10 or newer (tested on 4.10.3.0). Emby Premiere is not
  needed: the plugin works the same on a server without it.
- A Bingebase account for each person you link.

## Install

**Jellyfin**

1. Dashboard, Plugins, Repositories: add a repository named "Bingebase" with the URL
   `https://bingebase.com/jellyfin/manifest.json`.
2. In the plugin catalog, install "Bingebase", then restart the server.
3. The plugin appears under Dashboard, Plugins, as "Bingebase". New versions show up in the
   catalog like those of any other plugin, and Jellyfin's "Update Plugins" task installs them.

By hand instead: stop Jellyfin, unpack the `bingebase_<version>.zip` of a release into a folder
named `Bingebase_<version>` inside Jellyfin's `plugins` folder (for example
`/var/lib/jellyfin/plugins/Bingebase_1.2.0.0/`), then start Jellyfin.

**Emby**

1. Download `Bingebase.Emby.dll` from `https://bingebase.com/emby/Bingebase.Emby.dll` (the latest
   release's file). It is the only file.
2. Copy it into the `plugins` folder of Emby's data folder (for example
   `/var/lib/emby/plugins/` on Linux, `~/.config/emby-server/plugins/` for the macOS app).
3. Restart Emby. The plugin appears under Settings, Plugins, as "Bingebase". For a new version,
   replace the file and restart again.

## Link a user

1. Open the plugin's page (Jellyfin: Dashboard, Plugins, Bingebase; Emby: Settings, Plugins,
   Bingebase). Every server user is listed.
2. Press **Link** next to a user. The page shows a six-character code.
3. The person goes to bingebase.com/activate, signs in to **their own** Bingebase account, types the
   code and presses Allow.
4. Within a few seconds the row reads "Linked to <their Bingebase name>" without reloading the
   page. The plugin then imports what this user has already watched on the server, and the row
   shows the result when it is done, for example "Imported 12 plays, 3 not matched.".

Each server user is linked separately, to one Bingebase account. Linking a user again replaces the
old link. **Unlink** removes the link here and on Bingebase; nothing already added to the account is
removed. If a link is removed on the Bingebase side, the row asks you to link again.

The page also has "Pause sending to Bingebase" (nothing is captured or sent while it is on; plays
already waiting are kept). The scheduled task "Send plays to Bingebase" runs every 6 hours by
default; **Send plays now** on a user's row runs it for that user at once. A run that a server
restart cut off goes on by itself about 30 seconds after the server has started.

## Already using the Webhook plugin?

A server that already sends plays to Bingebase through the official Webhook plugin can keep it.
While a user is linked through this plugin, Bingebase counts each play once, from the plugin, and
ignores the webhook's copy. If the plugin stops (uninstalled, server down, unlinked), the webhook
takes over again 35 minutes after the plugin's last contact.

## What is sent

Only for linked users, only movies and episodes:

- **Playback**: start, progress (at most every 30 seconds), pause, resume and stop, with the
  position, the length, the server's own "played to completion", the play session id, and the
  device and app name (shown in Watching now on Bingebase). Bingebase decides what counts as
  watched.
- **Marks**: when someone marks an item played or unplayed, or changes a favourite. Bingebase adds
  a watch for "played" only when the account has none for that title; unplayed and favourites are
  recorded but change nothing yet.
- **Import**: once after linking, then every 6 hours for what changed: played movies and episodes
  with their play count and last played date.
- **For each item**: title, year, the TMDB, IMDb and TVDB ids the server holds (for an episode, the
  series' ids and the episode's own ids, the season and episode numbers), and the server's item id.
  Only items the server has identified are sent: a movie needs its TMDB or IMDb id, an episode its
  series' ids with its season and episode numbers. An unidentified file (for example an episode
  sitting in a Movies library under its file name) is never sent, so Bingebase never guesses from a
  file name.
- **Heartbeat** every 10 minutes: server name and id, server and plugin versions, operating
  system, how many items wait to be sent, the number of movies and episodes in the library, how
  many users are linked, the last playback time, and the last few error lines.

Nothing else is read or sent: no file paths, no other users, no passwords. All times are sent in
UTC.

## Two-way sync (Bingebase PRO, beta)

Two-way sync is a beta, offered to Bingebase PRO accounts. It works the other way round: what a
linked user watched on Bingebase (in the apps, on the website, from another server) is marked
played for that user on this server.

**Two switches, both needed.** On Bingebase, the account allows two-way sync for this link. On
this server, an admin turns on "Mark Bingebase watches as played here" in the user's "Two-way sync"
block on the plugin page. The server switch is off for every user until an admin turns it on;
linking or re-linking never turns it on, and a new link starts with it off again. The block shows
only when Bingebase offers two-way sync for the link. When the account needs Bingebase PRO the
block says "Two-way sync needs Bingebase PRO." with a link (both links come with the heartbeat); when the account has not allowed it
yet, "Allow it on Bingebase first." In both cases nothing is marked, and everything else (plays,
marks, import, the link) goes on as before.

**The first sync is a dry run.** Turning the switch on reads the whole Bingebase history without
changing anything and shows what it would do: "N items are watched on Bingebase but not marked
here: X movies and Y episodes. K watched titles are not in this library.", with a few examples by
name. Only Apply marks them; Cancel turns the switch off again. After that, new watches are pulled
every few minutes and marked as they come.

**How items are found.** By TMDB, IMDb and TVDB ids only, never by title. A movie by its ids; an
episode through its series' ids, then its own ids, else its season and episode number. Every copy
of an item is marked (several versions, the same film in two libraries). Titles the library does
not hold are counted, never named. Episodes whose own ids this library has under a series with
other ids are counted apart ("held here under a series whose ids differ from Bingebase's: check
that series' TMDB or TVDB id"), so a series identified differently here shows up.

**What is never done.**

- Bingebase never marks anything unplayed here. Only "Undo the first sync" (below) does, and only
  for items the first sync marked.
- An item that is already played is left as it is: its play count and last played date stay.
  An unplayed item becomes played with a play count of 1 (or the count it had) and the Bingebase
  watch date as its last played date when it has none. When the title was watched more than once,
  the item ends with the last watch's date; a later watch moves only a date the plugin wrote itself.
- A partly watched item that gets marked loses its resume position and leaves Continue Watching,
  as when a person marks it played. Undo puts the position back.
- The plugin's own marks are never sent back to Bingebase: not as marks, and not by "Send plays
  to Bingebase" (the catch-up) or the first import. Those leave out every item still exactly as
  two-way sync marked it. A person's later play of the item changes its count or date, and is sent.
- A manual "played" on an item still exactly as two-way sync left it is not sent, because Bingebase
  already holds that watch.
- Nothing is read for other users, and nothing runs while sync is paused on the plugin page.
- An item in a library the user cannot see is never marked: the plugin checks each item for the
  user before it marks it.
- A large first sync takes a while on purpose: the plugin writes 25 items, then pauses at least
  half a second (as long as the batch took, on a slow server). 16,000 marks took about 7 to 8
  minutes on a test server.
- Apply and Undo wait while the server scans or refreshes its libraries; the block then says
  "Waiting for the library scan to finish." Turning the switch off ends the wait. After two hours of
  waiting Apply stops for now, keeps what it marked, and goes on by itself 15 minutes later; Undo
  stops with what it put back kept, and stays offered for the rest.

**Undo the first sync.** For 30 days after Apply the block offers "Undo the first sync". It marks
unplayed again only the items the first sync marked, and only those still exactly as it left them
(still played, same play count and date, no resume position). An item someone played, started again
or changed since is left alone. This holds even when the user lost access to the item's library
since: Undo only takes back the plugin's own marks. Undo puts back the item's play count, date and resume position as
they were before the first sync.
Undo asks for a second press. After 30 days the record of the first sync is deleted and Undo is
gone.

The work runs in the background in small batches, stops on server shutdown, unlink or switch off,
and resumes after a restart where it stopped. Clients show the new played marks within a second or
so. One log line per run, with counts only:

```
two-way dry run for server user 7a43c316...: 1209 watches read in 2 pages; would mark 2 movies and 2 episodes (4 items); 2 already played, 1203 not in the library, 0 without ids
two-way first sync for server user 7a43c316...: 1209 watches read in 2 pages; marked 2 movies and 2 episodes (4 items); ...; cursor saved
```

## Following a play in the server log

The plugin writes one line per captured play or mark and one per request it sends, with server ids,
counts and UTC times only (no titles, no tokens, no Bingebase account names):

```
captured stop movie item 12 for server user 637f82e5... at 2026-12-11T18:33:30.107Z (95%)
sent 1 event for server user 637f82e5...: 1 accepted, 0 duplicate, 0 ignored, 0 invalid
1 event waiting (NetworkError, next try in 30 s)
```

"accepted" means Bingebase took the event; whether it became a watch depends on its own rules
(a stop at 20% is accepted but adds no watch). Progress ticks and heartbeats are logged at debug
level only.

## Where data is kept on the server

Paths are inside the server's `plugins/configurations` folder.

- `Bingebase.Jellyfin.xml` or `Bingebase.Emby.xml`: the settings (pause, the advanced server URL).
  The server lets any admin read this file, so it holds no secrets.
- `Bingebase/links.json`: one link token per linked user, readable by the server's own account
  only (mode 0600 where the system supports it). A token can only send plays for its own link; it
  cannot read the Bingebase account.
- `Bingebase/catchup-played-<user>.txt` (Jellyfin only): the ids of the items the user had played
  when the last import or catch-up completed, so the next catch-up finds a mark that kept an old
  date. Removed when the user is unlinked.
- `Bingebase/outbox.json`: plays and marks waiting to be sent. Every play is saved here before it
  is sent, so a network outage or a restart loses nothing. Live events are kept 10 minutes at most,
  plays and marks 30 days.
- `Bingebase/twoway.json`: two-way sync per user: the server switch, where the last pull stopped,
  the dry run counts and a few example names from this library.
- `Bingebase/twoway-journal.jsonl`: every played mark two-way sync made (server item and user id,
  the state before and after, the time), one line per change, kept 30 days for Undo, then deleted.
  A mark's line is on disk before the mark is written; when it cannot be written, the batch is not
  written either, and the page shows the problem.

Tokens never appear in the server log.

## Licence

GPL-3.0 (see LICENSE). The GPL grants no rights to the Bingebase name or logo.

Additional permission under GNU GPL version 3 section 7: if you modify this program, or any
covered work, by linking or combining it with the Jellyfin server libraries or the Emby Server
libraries (or modified versions of them), the licensors of this program grant you additional
permission to convey the resulting work.
