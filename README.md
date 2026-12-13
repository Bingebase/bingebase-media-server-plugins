# Bingebase plugins for Jellyfin and Emby

Adds the plays of your Jellyfin or Emby users to their own Bingebase accounts, and shows on
Bingebase what is playing right now. Both plugins share one core, so they send the same things in
the same way.

Version 1.1.0.1. Jellyfin installs it from the Bingebase plugin repository; Emby takes one file.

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
`/var/lib/jellyfin/plugins/Bingebase_1.1.0.1/`), then start Jellyfin.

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
default; **Send plays now** on a user's row runs it for that user at once.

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

Tokens never appear in the server log.

## Licence

GPL-3.0 (see LICENSE). The GPL grants no rights to the Bingebase name or logo.

Additional permission under GNU GPL version 3 section 7: if you modify this program, or any
covered work, by linking or combining it with the Jellyfin server libraries or the Emby Server
libraries (or modified versions of them), the licensors of this program grant you additional
permission to convey the resulting work.
