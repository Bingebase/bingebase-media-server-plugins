// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Bingebase.MediaServers.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;

namespace Bingebase.Emby
{
    /// <summary>
    /// The core's services, wired once for this server. Emby builds the entry point, the scheduled
    /// task and the page service separately, each with Emby's own services injected; the first one
    /// creates this and the others share it.
    /// </summary>
    public sealed class BingebaseRuntime : IDisposable
    {
        private static readonly object CreateGate = new object();
        private static BingebaseRuntime? _instance;
        private bool _disposed;
        private readonly HttpClient _http;
        private readonly ICoreLogger _log;
        private readonly ILibraryManager _libraryManager;

        private BingebaseRuntime(
            IServerApplicationHost appHost,
            IApplicationPaths paths,
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            ILogManager logManager)
        {
            _libraryManager = libraryManager;
            LibraryManager = libraryManager;
            UserManager = userManager;
            _log = new RedactingLogger(new EmbyCoreLogger(logManager.GetLogger("Bingebase")));
            DataFolder = Path.Combine(paths.PluginConfigurationsPath, "Bingebase");
            Directory.CreateDirectory(DataFolder);

            Server = new ServerIdentity
            {
                Kind = "emby",
                ProductName = "Emby",
                ServerId = Ids.Normalize(appHost.SystemId),
                ServerName = appHost.FriendlyName,
                ServerVersion = appHost.ApplicationVersion?.ToString() ?? string.Empty,
                PluginName = "Bingebase.Emby",
                PluginVersion = typeof(BingebaseRuntime).Assembly.GetName().Version?.ToString() ?? "1.0.0.0",
                Runtime = RuntimeInformation.FrameworkDescription,
                OsArch = (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win" : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx" : "linux")
                    + "-" + RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            };

            Errors = new RecentErrors(SystemClock.Instance);
            _http = new HttpClient(new HttpClientHandler());
            Api = new BingebaseApiClient(_http, () => ServerUrl.Resolve(Plugin.Instance?.Configuration.ServerUrl, null, _log), Server);
            Links = new LinkStore(DataFolder, RestrictToOwner, SystemClock.Instance, _log);
            Outbox = new Outbox(DataFolder, SystemClock.Instance, _log);
            Sender = new OutboxSender(Outbox, Links, Api, SystemClock.Instance, _log, Errors, IsSyncPaused);
            Capture = new EventCapture(Outbox, Links, Sender.Kick, SystemClock.Instance, _log, IsSyncPaused);
            Pairing = new PairingManager(Api, Links, SystemClock.Instance, _log, null, Outbox);
            Heartbeat = new HeartbeatService(Api, Links, Outbox, Capture, Errors, SystemClock.Instance, _log, CountLibrary);
            ImportSource = new EmbyImportSource(libraryManager, userManager, userDataManager);
            // The catch-up and the first import leave out what two-way sync marked and nobody touched since
            // (its play came from Bingebase). TwoWay is set below, before any import can run.
            Imports = new ImportCoordinator(Api, Links, ImportSource, Outbox, Sender, SystemClock.Instance, _log, Errors, IsSyncPaused, (user, item) => TwoWay?.IsOwnImportItem(user, item) == true);
            TwoWay = new TwoWayService(
                Api,
                Links,
                new TwoWayStore(DataFolder, SystemClock.Instance, _log),
                new TwoWayJournal(DataFolder, SystemClock.Instance, _log),
                new EmbyTwoWayHost(libraryManager, userManager, userDataManager),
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
                Imports.Start(user);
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

        public IImportSource ImportSource { get; }

        public ImportCoordinator Imports { get; }

        public TwoWayService TwoWay { get; }

        public ILibraryManager LibraryManager { get; }

        public IUserManager UserManager { get; }

        public ICoreLogger Log => _log;

        public static bool IsSyncPaused() => Plugin.Instance?.Configuration.PauseSync ?? false;

        public static BingebaseRuntime Get(
            IServerApplicationHost appHost,
            IApplicationPaths paths,
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            ILogManager logManager)
        {
            lock (CreateGate)
            {
                return _instance ??= new BingebaseRuntime(appHost, paths, libraryManager, userManager, userDataManager, logManager);
            }
        }

        public Task<ImportRunResult?> RunImportAsync(string serverUserId, CancellationToken cancellationToken) => Imports.RunAsync(serverUserId, cancellationToken);

        /// <summary>
        /// Emby disposes the entry point at shutdown (and when the plugin is removed or updated): the
        /// library listeners go, any two-way run stops, and the next <see cref="Get"/> builds a new runtime.
        /// </summary>
        public void Dispose()
        {
            lock (CreateGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (ReferenceEquals(_instance, this))
                {
                    _instance = null;
                }
            }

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
            return _libraryManager.GetInternalItemIds(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Movie", "Episode" },
                IsVirtualItem = false,
                Recursive = true,
            }).Length;
        }

        [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
        private static extern int Chmod(string path, int mode);

        /// <summary>links.json holds tokens: owner read/write only (0600) where the platform has Unix modes.</summary>
        private static void RestrictToOwner(string path)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return;
            }

            try
            {
                Chmod(path, 0x180); // 0600
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                // A platform without libc chmod: the data folder's own permissions apply.
            }
        }
    }

    /// <summary>The core's logger on top of Emby's. Messages go in as a format argument, so a brace in one is never read as a format item.</summary>
    internal sealed class EmbyCoreLogger : ICoreLogger
    {
        private readonly ILogger _logger;

        public EmbyCoreLogger(ILogger logger)
        {
            _logger = logger;
        }

        public void Debug(string message) => _logger.Debug("{0}", Trim(message));

        public void Info(string message) => _logger.Info("{0}", Trim(message));

        public void Warn(string message) => _logger.Warn("{0}", Trim(message));

        public void Error(string message, Exception? exception = null) => _logger.Error("{0}", Trim(message));

        // Emby already prints the logger name ("Bingebase: "); the core's own prefix would double it.
        private static string Trim(string message) =>
            message.StartsWith("Bingebase: ", StringComparison.Ordinal) ? message.Substring("Bingebase: ".Length) : message;
    }
}
