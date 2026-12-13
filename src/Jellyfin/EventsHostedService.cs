// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Threading;
using System.Threading.Tasks;
using Bingebase.MediaServers.Core;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;

namespace Bingebase.Jellyfin
{
    /// <summary>
    /// Listens to Jellyfin: playback start / progress / stop and user-data saves (only "toggle
    /// played" and favourite changes; never Jellyfin's own import saves or the saves playback
    /// causes). Each becomes an event in the outbox. A minute timer sends what waits, the
    /// heartbeats that are due, and retries removing old links (the "to unlink" list).
    /// </summary>
    public sealed class EventsHostedService : IHostedService, IDisposable
    {
        private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

        private readonly BingebaseRuntime _runtime;
        private readonly ISessionManager _sessionManager;
        private readonly IServerApplicationHost _appHost;
        private readonly IUserDataManager _userDataManager;
        private Timer? _timer;
        private int _ticking;

        public EventsHostedService(BingebaseRuntime runtime, ISessionManager sessionManager, IUserDataManager userDataManager, IServerApplicationHost appHost)
        {
            _runtime = runtime;
            _appHost = appHost;
            _sessionManager = sessionManager;
            _userDataManager = userDataManager;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            _sessionManager.PlaybackStart += OnPlaybackStart;
            _sessionManager.PlaybackProgress += OnPlaybackProgress;
            _sessionManager.PlaybackStopped += OnPlaybackStopped;
            _userDataManager.UserDataSaved += OnUserDataSaved;
            // First tick soon after start: the heartbeat "once at server start".
            _timer = new Timer(OnTick, null, TimeSpan.FromSeconds(30), Tick);
            _runtime.Log.Info("Bingebase: listening for playback and marks (" + _runtime.Links.Linked().Count + " linked users, " + _runtime.Outbox.Count() + " events waiting)");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            _sessionManager.PlaybackStart -= OnPlaybackStart;
            _sessionManager.PlaybackProgress -= OnPlaybackProgress;
            _sessionManager.PlaybackStopped -= OnPlaybackStopped;
            _userDataManager.UserDataSaved -= OnUserDataSaved;
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            // Server shutdown: a two-way run stops after its current write; its cursor and journal are saved.
            _runtime.TwoWay.Dispose();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            _timer?.Dispose();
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
                if (!JellyfinItems.IsSupported(e.Item) || e.Users == null)
                {
                    return;
                }

                var item = JellyfinItems.ToMediaItem(e.Item);
                foreach (var user in e.Users)
                {
                    capture(new PlaybackSnapshot
                    {
                        ServerUserId = user.Id.ToString("N"),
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
                // Never let a plugin error reach Jellyfin's playback path.
                _runtime.Log.Error("Bingebase: could not capture a playback event", ex);
            }
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            try
            {
                if (e.Item != null
                    && e.SaveReason == UserDataSaveReason.TogglePlayed
                    && _runtime.TwoWay.IsEcho(e.UserId.ToString("N"), e.Item.Id.ToString("N"), JellyfinTwoWayHost.State(e.UserData)))
                {
                    // The plugin's own two-way write or Undo coming back (inline as it saves, or later): never sent back as a mark.
                    _runtime.Log.Debug(LogLines.OwnWriteEcho(e.UserId.ToString("N"), e.Item.Id.ToString("N")));
                    return;
                }

                if (!JellyfinItems.IsSupported(e.Item) || e.UserData == null)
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
                        // Jellyfin saves favourite changes under this reason (and rating changes, sent the same way; the server only logs them).
                        type = e.UserData.IsFavorite ? Wire.EventFavorite : Wire.EventUnfavorite;
                        break;
                    default:
                        // Import, playback saves and other updates are not marks.
                        return;
                }

                var item = JellyfinItems.ToMediaItem(e.Item!, e.UserData);
                _runtime.Capture.Mark(e.UserId.ToString("N"), item, type);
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
                    if (_appHost.CoreStartupHasCompleted)
                    {
                        // Once Jellyfin has started: a catch-up cut off by the restart goes on (in the background).
                        _runtime.Imports.ResumeUnfinishedOnce();
                    }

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
