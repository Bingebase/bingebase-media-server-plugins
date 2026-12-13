// Bingebase media server plugins. GPL-3.0-only.
#pragma warning disable IDE1006 // The page reads camelCase names, as on Jellyfin.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Bingebase.MediaServers.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Services;

namespace Bingebase.Emby.Api
{
    [Route("/Bingebase/Status", "GET", IsHidden = true)]
    public class GetBingebaseStatus : IReturn<StatusDto>
    {
    }

    [Route("/Bingebase/Users/{UserId}/Link", "POST", IsHidden = true)]
    public class StartBingebaseLink : IReturn<PairingDto>
    {
        public string UserId { get; set; } = string.Empty;
    }

    [Route("/Bingebase/Users/{UserId}/Link", "GET", IsHidden = true)]
    public class GetBingebaseLink : IReturn<PairingDto>
    {
        public string UserId { get; set; } = string.Empty;
    }

    [Route("/Bingebase/Users/{UserId}/Link", "DELETE", IsHidden = true)]
    public class DeleteBingebaseLink : IReturnVoid
    {
        public string UserId { get; set; } = string.Empty;
    }

    [Route("/Bingebase/Users/{UserId}/Import", "POST", IsHidden = true)]
    public class StartBingebaseImport : IReturnVoid
    {
        public string UserId { get; set; } = string.Empty;
    }

    [Route("/Bingebase/Users/{UserId}/TwoWay/{Command}", "POST", IsHidden = true)]
    public class BingebaseTwoWayAction : IReturnVoid
    {
        public string UserId { get; set; } = string.Empty;

        /// <summary>On, Off, Apply, Cancel or Undo.</summary>
        public string Command { get; set; } = string.Empty;
    }

    public class StatusDto
    {
        public bool updateRequired { get; set; }

        public bool syncPaused { get; set; }

        public string serverUrl { get; set; } = string.Empty;

        public string pluginVersion { get; set; } = string.Empty;

        public int outboxDepth { get; set; }

        public string[] recentErrors { get; set; } = Array.Empty<string>();

        public string twoWaySwitchLabel { get; set; } = TwoWayView.SwitchLabel;

        public string twoWaySwitchHelp { get; set; } = TwoWayView.SwitchHelp;

        public List<UserDto> users { get; set; } = new List<UserDto>();
    }

    public class UserDto
    {
        public string id { get; set; } = string.Empty;

        public string? name { get; set; }

        public string summary { get; set; } = string.Empty;

        public string? userCode { get; set; }

        public string? verificationUrl { get; set; }

        public bool linked { get; set; }

        public string? accountDisplayName { get; set; }

        public string? problem { get; set; }

        public string pairing { get; set; } = string.Empty;

        public bool fullImportDone { get; set; }

        public bool importRunning { get; set; }

        public string? lastImportAt { get; set; }

        public bool pausedOnWebsite { get; set; }

        public string? lastError { get; set; }

        public int waiting { get; set; }

        public TwoWayView? twoWay { get; set; }
    }

    public class PairingDto
    {
        public string state { get; set; } = string.Empty;

        public string? userCode { get; set; }

        public string? verificationUrl { get; set; }

        public string? expiresAt { get; set; }

        public string? accountDisplayName { get; set; }

        public string? message { get; set; }
    }

    /// <summary>
    /// The plugin page's endpoints, for server admins only: the admin starts each link and the
    /// person types the code under their own Bingebase account. Tokens and device codes never leave
    /// the server: the page sees only states, user codes and display names.
    /// </summary>
    [Authenticated(Roles = "Admin")]
    public class BingebaseService : IService
    {
        private readonly BingebaseRuntime _runtime;
        private readonly IUserManager _userManager;

        public BingebaseService(
            IServerApplicationHost appHost,
            IApplicationPaths paths,
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            ILogManager logManager)
        {
            _runtime = BingebaseRuntime.Get(appHost, paths, libraryManager, userManager, userDataManager, logManager);
            _userManager = userManager;
        }

        public object Get(GetBingebaseStatus request)
        {
            var links = _runtime.Links.All().ToDictionary(l => l.ServerUserId, StringComparer.Ordinal);
            var status = new StatusDto
            {
                updateRequired = _runtime.Links.UpdateRequired != null,
                syncPaused = BingebaseRuntime.IsSyncPaused(),
                serverUrl = ServerUrl.Resolve(Plugin.Instance?.Configuration.ServerUrl),
                pluginVersion = _runtime.Server.PluginVersion,
                outboxDepth = _runtime.Outbox.Count(),
                recentErrors = _runtime.Errors.Snapshot().ToArray(),
            };
            foreach (var user in _userManager.GetUserList(new UserQuery()))
            {
                var id = EmbyMapping.Id(user.Id);
                links.TryGetValue(id, out var link);
                status.users.Add(Describe(id, user.Name, link));
            }

            return status;
        }

        public async Task<object> Post(StartBingebaseLink request)
        {
            var user = FindUser(request.UserId);
            if (user == null)
            {
                throw new ResourceNotFoundException("No such user.");
            }

            var status = await _runtime.Pairing.StartAsync(EmbyMapping.Id(user.Id), user.Name, CancellationToken.None).ConfigureAwait(false);
            return Pairing(status);
        }

        public object Get(GetBingebaseLink request)
        {
            return Pairing(_runtime.Pairing.GetStatus(Ids.Normalize(request.UserId)));
        }

        public async Task Delete(DeleteBingebaseLink request)
        {
            var id = Ids.Normalize(request.UserId);
            await _runtime.Pairing.UnlinkAsync(id, CancellationToken.None).ConfigureAwait(false);
            _runtime.Outbox.DropUser(id);
            _runtime.TwoWay.OnUnlinked(id);
        }

        /// <summary>
        /// Two-way sync for one user: On (starts the dry run), Off, Apply, Cancel (the dry run), Undo (the
        /// first sync). A refused Apply or Undo (not offered now, or already running) answers 409, as on
        /// Jellyfin; everything else 204.
        /// </summary>
        public object? Post(BingebaseTwoWayAction request)
        {
            var user = FindUser(request.UserId);
            if (user == null)
            {
                throw new ResourceNotFoundException("No such user.");
            }

            var id = EmbyMapping.Id(user.Id);
            switch ((request.Command ?? string.Empty).ToLowerInvariant())
            {
                case "on":
                    _runtime.TwoWay.SetEnabled(id, true);
                    break;
                case "off":
                    _runtime.TwoWay.SetEnabled(id, false);
                    break;
                case "apply":
                    if (!_runtime.TwoWay.Apply(id))
                    {
                        return new StatusOnlyResult(409);
                    }

                    break;
                case "cancel":
                    _runtime.TwoWay.Cancel(id);
                    break;
                case "undo":
                    if (!_runtime.TwoWay.Undo(id))
                    {
                        return new StatusOnlyResult(409);
                    }

                    break;
                default:
                    throw new ResourceNotFoundException("No such action.");
            }

            return null;
        }

        public void Post(StartBingebaseImport request)
        {
            _runtime.Imports.Start(Ids.Normalize(request.UserId));
        }

        private MediaBrowser.Controller.Entities.User? FindUser(string userId)
        {
            return Guid.TryParse(userId, out var guid) ? _userManager.GetUserById(guid) : null;
        }

        private UserDto Describe(string id, string? name, LinkRecord? link)
        {
            var pairing = _runtime.Pairing.GetStatus(id);
            var importRunning = (link?.IsLinked ?? false) && _runtime.Imports.IsRunning(id);
            var waiting = _runtime.Outbox.Count(id);
            var codeShown = pairing.State == PairingState.WaitingForApproval;
            return new UserDto
            {
                id = id,
                name = name,
                summary = LinkSummary.Describe(link, pairing, importRunning, waiting),
                userCode = codeShown ? pairing.UserCode : null,
                verificationUrl = codeShown ? pairing.VerificationUrl : null,
                linked = link?.IsLinked ?? false,
                accountDisplayName = link?.AccountDisplayName,
                problem = link?.Problem,
                pairing = pairing.State.ToString(),
                fullImportDone = link?.FullImportDone ?? false,
                importRunning = importRunning,
                lastImportAt = link?.LastImportAtUtc is DateTime t ? UtcTime.ToWire(t) : null,
                pausedOnWebsite = link?.ServerPaused ?? false,
                lastError = link?.LastError,
                waiting = waiting,
                twoWay = TwoWayView.Describe(_runtime.TwoWay, link, id, DateTime.UtcNow),
            };
        }

        private static PairingDto Pairing(PairingStatus status)
        {
            return new PairingDto
            {
                state = status.State.ToString(),
                userCode = status.UserCode,
                verificationUrl = status.VerificationUrl,
                expiresAt = status.ExpiresAtUtc is DateTime t ? UtcTime.ToWire(t) : null,
                accountDisplayName = status.AccountDisplayName,
                message = status.Message,
            };
        }
    }

    /// <summary>An answer with a status code and no body (Emby's services have no 409 exception).</summary>
    internal sealed class StatusOnlyResult : IHttpResult
    {
        public StatusOnlyResult(int status)
        {
            Status = status;
        }

        public int Status { get; set; }

        public HttpStatusCode StatusCode
        {
            get => (HttpStatusCode)Status;
            set => Status = (int)value;
        }

        public string ContentType { get; set; } = "text/plain";

        public IRequest? RequestContext { get; set; }

        public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>();
    }
}
