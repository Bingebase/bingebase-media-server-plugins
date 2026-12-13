// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Bingebase.Emby
{
    /// <summary>
    /// Every 6 hours by default (editable under Scheduled Tasks): sends what waits in the outbox,
    /// then for each linked user finishes the first import or sends what was marked played since
    /// the last run (plays made while either side was down, clients that never report).
    /// </summary>
    public sealed class CatchUpTask : IScheduledTask
    {
        private readonly BingebaseRuntime _runtime;

        public CatchUpTask(
            IServerApplicationHost appHost,
            IApplicationPaths paths,
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            ILogManager logManager)
        {
            _runtime = BingebaseRuntime.Get(appHost, paths, libraryManager, userManager, userDataManager, logManager);
        }

        public string Name => "Send plays to Bingebase";

        public string Key => "BingebaseCatchUp";

        public string Description => "Sends waiting plays and marks, then the plays saved since the last run, for every linked user.";

        public string Category => "Bingebase";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return new[]
            {
                new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerInterval, IntervalTicks = TimeSpan.FromHours(6).Ticks },
            };
        }

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            if (BingebaseRuntime.IsSyncPaused())
            {
                _runtime.Log.Info("Bingebase: sync is paused in the plugin settings; nothing sent");
                return;
            }

            await _runtime.Sender.FlushAsync(true, cancellationToken).ConfigureAwait(false);
            progress.Report(10);
            var links = _runtime.Links.Linked();
            for (var i = 0; i < links.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _runtime.RunImportAsync(links[i].ServerUserId, cancellationToken).ConfigureAwait(false);
                progress.Report(10 + (80.0 * (i + 1) / links.Count));
            }

            await _runtime.Heartbeat.SendDueAsync(false, cancellationToken).ConfigureAwait(false);
            progress.Report(100);
        }
    }
}
