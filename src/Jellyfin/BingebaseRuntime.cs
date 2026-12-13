// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Bingebase.MediaServers.Core;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Bingebase.Jellyfin
{
    /// <summary>
    /// The core's services, wired once for this server (a DI singleton). Host classes (events,
    /// scheduled task, page endpoints) all go through it.
    /// </summary>
    public sealed class BingebaseRuntime : IDisposable
    {
        private readonly HttpClient _http;
        private readonly ICoreLogger _log;
        private readonly ILibraryManager _libraryManager;

        public BingebaseRuntime(
            IServerApplicationHost appHost,
            IApplicationPaths paths,
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            ILoggerFactory loggerFactory)
        {
            _libraryManager = libraryManager;
            _log = new RedactingLogger(new JellyfinCoreLogger(loggerFactory.CreateLogger("Bingebase")));
            DataFolder = Path.Combine(paths.PluginConfigurationsPath, "Bingebase");
            Directory.CreateDirectory(DataFolder);

            Server = new ServerIdentity
            {
                Kind = "jellyfin",
                ProductName = "Jellyfin",
                ServerId = Ids.Normalize(appHost.SystemId),
                ServerName = appHost.FriendlyName,
                ServerVersion = appHost.ApplicationVersionString,
                PluginName = "Bingebase.Jellyfin",
                PluginVersion = typeof(BingebaseRuntime).Assembly.GetName().Version?.ToString() ?? "1.0.0.0",
                Runtime = "net" + Environment.Version.Major + "." + Environment.Version.Minor,
                OsArch = RuntimeInformation.RuntimeIdentifier,
            };

            Errors = new RecentErrors(SystemClock.Instance);
            _http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
            Api = new BingebaseApiClient(_http, () => ServerUrl.Resolve(Plugin.Instance?.Configuration.ServerUrl, null, _log), Server);
            Links = new LinkStore(DataFolder, RestrictToOwner, SystemClock.Instance, _log);
            Outbox = new Outbox(DataFolder, SystemClock.Instance, _log);
            Sender = new OutboxSender(Outbox, Links, Api, SystemClock.Instance, _log, Errors, IsSyncPaused);
            Capture = new EventCapture(Outbox, Links, Sender.Kick, SystemClock.Instance, _log, IsSyncPaused);
            Pairing = new PairingManager(Api, Links, SystemClock.Instance, _log, null, Outbox);
            Heartbeat = new HeartbeatService(Api, Links, Outbox, Capture, Errors, SystemClock.Instance, _log, CountLibrary);
            CatchUpLists = new PlayedSnapshots(DataFolder, _log);
            // Revoked on Bingebase (the next heartbeat or send learns it): the list of played ids goes too.
            Links.LinkLost += CatchUpLists.Forget;
            ImportSource = new JellyfinImportSource(libraryManager, userManager, userDataManager, CatchUpLists);
            // The catch-up and the first import leave out what two-way sync marked and nobody touched since
            // (its play came from Bingebase). TwoWay is set below, before any import can run.
            // Version 1.0's catch-up read nothing (see JellyfinImportSource): the first catch-up after the
            // upgrade reads the last 30 days once; what Bingebase has already is counted, not added again.
            Imports = new ImportCoordinator(Api, Links, ImportSource, Outbox, Sender, SystemClock.Instance, _log, Errors, IsSyncPaused, (user, item) => TwoWay?.IsOwnImportItem(user, item) == true, FirstCatchUpWindow);
            TwoWay = new TwoWayService(
                Api,
                Links,
                new TwoWayStore(DataFolder, SystemClock.Instance, _log),
                new TwoWayJournal(DataFolder, SystemClock.Instance, _log),
                new JellyfinTwoWayHost(libraryManager, userManager, userDataManager),
                new OwnWrites(SystemClock.Instance),
                Outbox,
                SystemClock.Instance,
                _log,
                Errors,
                null,
                IsSyncPaused);
            // A new run then reads the library again instead of joining an index read before the change.
            _libraryManager.ItemAdded += OnLibraryChanged;
            _libraryManager.ItemUpdated += OnLibraryChanged;
            _libraryManager.ItemRemoved += OnLibraryChanged;
            Pairing.Linked += user =>
            {
                // A pairing always leaves two-way sync off for this user (it never turns it on).
                TwoWay.OnLinked(user);
                StartImport(user);
            };
        }

        public string DataFolder { get; }

        public ServerIdentity Server { get; }

        public RecentErrors Errors { get; }

        public BingebaseApiClient Api { get; }

        public LinkStore Links { get; }

        public Outbox Outbox { get; }

        public OutboxSender Sender { get; }

        public EventCapture Capture { get; }

        public PairingManager Pairing { get; }

        public HeartbeatService Heartbeat { get; }

        /// <summary>The first catch-up after an upgrade from 1.0 reads this far back, once.</summary>
        public static readonly TimeSpan FirstCatchUpWindow = TimeSpan.FromDays(30);

        public IImportSource ImportSource { get; }

        /// <summary>The played ids each user had when their last import run completed (the catch-up's safety net).</summary>
        public PlayedSnapshots CatchUpLists { get; }

        public ImportCoordinator Imports { get; }

        public TwoWayService TwoWay { get; }

        public ICoreLogger Log => _log;

        public static bool IsSyncPaused() => Plugin.Instance?.Configuration.PauseSync ?? false;

        /// <summary>Starts the import of one user in the background (see <see cref="ImportCoordinator"/>).</summary>
        public void StartImport(string serverUserId) => Imports.Start(serverUserId);

        public Task<ImportRunResult?> RunImportAsync(string serverUserId, CancellationToken cancellationToken) => Imports.RunAsync(serverUserId, cancellationToken);

        public void Dispose()
        {
            _libraryManager.ItemAdded -= OnLibraryChanged;
            _libraryManager.ItemUpdated -= OnLibraryChanged;
            _libraryManager.ItemRemoved -= OnLibraryChanged;
            TwoWay.Dispose();
            _http.Dispose();
        }

        private void OnLibraryChanged(object? sender, ItemChangeEventArgs e)
        {
            var item = e.Item;
            if (item is MediaBrowser.Controller.Entities.Movies.Movie || item is MediaBrowser.Controller.Entities.TV.Episode || item is MediaBrowser.Controller.Entities.TV.Series)
            {
                TwoWay.LibraryChanged();
            }
        }

        private int? CountLibrary()
        {
            return _libraryManager.GetCount(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
                IsVirtualItem = false,
                Recursive = true,
            });
        }

        /// <summary>links.json holds tokens: owner read/write only (0600) where the platform has Unix modes.</summary>
        private static void RestrictToOwner(string path)
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    /// <summary>The core's logger on top of Jellyfin's.</summary>
    internal sealed class JellyfinCoreLogger : ICoreLogger
    {
        private readonly ILogger _logger;

        public JellyfinCoreLogger(ILogger logger)
        {
            _logger = logger;
        }

        public void Debug(string message) => _logger.LogDebug("{Message}", Trim(message));

        public void Info(string message) => _logger.LogInformation("{Message}", Trim(message));

        public void Warn(string message) => _logger.LogWarning("{Message}", Trim(message));

        public void Error(string message, Exception? exception = null) => _logger.LogError("{Message}", Trim(message));

        // Jellyfin already prints the category ("Bingebase: "); the core's own prefix would double it.
        private static string Trim(string message) =>
            message.StartsWith("Bingebase: ", StringComparison.Ordinal) ? message.Substring("Bingebase: ".Length) : message;
    }
}
