// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Threading;
using System.Threading.Tasks;
using Bingebase.MediaServers.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;

namespace Bingebase.Emby
{
    /// <summary>
    /// Captures playback (start, progress, pause, stop) and played marks for linked users, and runs
    /// the 1-minute timer: send the outbox, the 10-minute heartbeat, retired tokens.
    /// </summary>
    public sealed class EntryPoint : IServerEntryPoint
    {
        private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

        private readonly BingebaseRuntime _runtime;
        private readonly ISessionManager _sessionManager;
        private readonly IUserDataManager _userDataManager;
        private Timer? _timer;
        private int _ticking;

        public EntryPoint(
            IServerApplicationHost appHost,
            IApplicationPaths paths,
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            ISessionManager sessionManager,
            ILogManager logManager)
        {
            _runtime = BingebaseRuntime.Get(appHost, paths, libraryManager, userManager, userDataManager, logManager);
            _sessionManager = sessionManager;
            _userDataManager = userDataManager;
        }

        public void Run()
        {
            _sessionManager.PlaybackStart += OnPlaybackStart;
            _sessionManager.PlaybackProgress += OnPlaybackProgress;
            _sessionManager.PlaybackStopped += OnPlaybackStopped;
            _userDataManager.UserDataSaved += OnUserDataSaved;
            // First tick soon after start: the heartbeat "once at server start".
            _timer = new Timer(OnTick, null, TimeSpan.FromSeconds(30), Tick);
            _runtime.Log.Info("Bingebase: listening for playback and marks (" + _runtime.Links.Linked().Count + " linked users, " + _runtime.Outbox.Count() + " events waiting)");
        }

        public void Dispose()
        {
            _sessionManager.PlaybackStart -= OnPlaybackStart;
            _sessionManager.PlaybackProgress -= OnPlaybackProgress;
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
            _userDataManager.UserDataSaved -= OnUserDataSaved;
            _timer?.Dispose();
            _timer = null;
            // Server shutdown: the library listeners go, and a two-way run stops after its current write
            // (its cursor and journal are saved).
            _runtime.Dispose();
        }

        private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e) => Handle(e, s => _runtime.Capture.Start(s));

        private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e) => Handle(e, s => _runtime.Capture.Progress(s));

        private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e) => Handle(e, s =>
        {
            s.PlayedToCompletion = e.PlayedToCompletion;
            _runtime.Capture.Stop(s);
        });

        private void Handle(PlaybackProgressEventArgs e, Action<PlaybackSnapshot> capture)
        {
            try
            {
                if (!EmbyItems.IsSupported(e.Item) || e.Users == null)
                {
                    return;
                }

                var item = EmbyItems.ToMediaItem(e.Item, _runtime.LibraryManager);
                foreach (var user in e.Users)
                {
                    capture(new PlaybackSnapshot
                    {
                        ServerUserId = EmbyMapping.Id(user.Id),
                        Item = item,
                        PositionTicks = e.PlaybackPositionTicks,
                        RuntimeTicks = e.Item.RunTimeTicks,
                        IsPaused = e.IsPaused,
                        PlaySessionId = e.PlaySessionId,
                        Device = new DeviceInfo { Id = e.DeviceId, Name = e.DeviceName, Client = e.ClientName },
                    });
                }
            }
            catch (Exception ex)
            {
                // Never let a plugin error reach Emby's playback path.
                _runtime.Log.Error("Bingebase: could not capture a playback event", ex);
            }
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            try
            {
                if (e.Item != null && e.User != null && e.SaveReason == UserDataSaveReason.TogglePlayed)
                {
                    var userId = EmbyMapping.Id(e.User.Id);
                    var itemId = e.Item.InternalId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (_runtime.TwoWay.IsEcho(userId, itemId, EmbyTwoWayHost.State(e.UserData)))
                    {
                        // The plugin's own two-way write or Undo coming back (inline as it saves, or later): never sent back as a mark.
                        _runtime.Log.Debug(LogLines.OwnWriteEcho(userId, itemId));
                        return;
                    }
                }

                if (!EmbyItems.IsSupported(e.Item) || e.UserData == null || e.User == null)
                {
                    return;
                }

                string type;
                switch (e.SaveReason)
                {
                    case UserDataSaveReason.TogglePlayed:
                        type = e.UserData.Played ? Wire.EventPlayed : Wire.EventUnplayed;
                        break;
                    case UserDataSaveReason.UpdateUserRating:
                        // Favourite changes come under this reason (and rating changes, sent the same way; the server only logs them).
                        type = e.UserData.IsFavorite ? Wire.EventFavorite : Wire.EventUnfavorite;
                        break;
                    default:
                        // Import, playback saves and other updates are not marks.
                        return;
                }

                var item = EmbyItems.ToMediaItem(e.Item!, _runtime.LibraryManager, e.UserData);
                _runtime.Capture.Mark(EmbyMapping.Id(e.User.Id), item, type);
            }
            catch (Exception ex)
            {
                _runtime.Log.Error("Bingebase: could not capture a mark", ex);
            }
        }

        private void OnTick(object? state)
        {
            if (Interlocked.Exchange(ref _ticking, 1) == 1)
            {
                return;
            }

            Task.Run(async () =>
            {
                try
                {
                    // Emby runs entry points once it has started; the first tick is 30 seconds later. A
                    // catch-up cut off by the restart goes on now (in the background).
                    _runtime.Imports.ResumeUnfinishedOnce();
                    await _runtime.Sender.FlushAsync(false, CancellationToken.None).ConfigureAwait(false);
                    await _runtime.Heartbeat.SendDueAsync(false, CancellationToken.None).ConfigureAwait(false);
                    await _runtime.Pairing.RetryRetiredAsync(CancellationToken.None).ConfigureAwait(false);
                    // Two-way sync: pulls that are due (every poll_after, and after each heartbeat) start in the background.
                    _runtime.TwoWay.Tick();
                }
                catch (Exception ex)
                {
                    _runtime.Log.Error("Bingebase: background send failed", ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _ticking, 0);
                }
            });
        }
    }
}
