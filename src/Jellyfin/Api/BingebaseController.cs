// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Bingebase.MediaServers.Core;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Bingebase.Jellyfin.Api
{
    /// <summary>
    /// The plugin page's endpoints. Admin only: on Jellyfin the admin starts each link and the
    /// person types the code under their own Bingebase account. Tokens and device codes never
    /// leave the server: the page sees only states, user codes and display names.
    /// </summary>
    [ApiController]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Route("Bingebase")]
    [Produces(MediaTypeNames.Application.Json)]
    public class BingebaseController : ControllerBase
    {
        private readonly BingebaseRuntime _runtime;
        private readonly IUserManager _userManager;

        public BingebaseController(BingebaseRuntime runtime, IUserManager userManager)
        {
            _runtime = runtime;
            _userManager = userManager;
        }

        /// <summary>Every known link and pairing, for the page.</summary>
        [HttpGet("Status")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetStatus()
        {
            var links = _runtime.Links.All().ToDictionary(l => l.ServerUserId, StringComparer.Ordinal);
            var users = new List<object>();
            foreach (var user in _userManager.GetUsers())
            {
                var id = user.Id.ToString("N");
                links.TryGetValue(id, out var link);
                users.Add(Describe(id, user.Username, link));
            }

            return new
            {
                updateRequired = _runtime.Links.UpdateRequired != null,
                syncPaused = BingebaseRuntime.IsSyncPaused(),
                serverUrl = ServerUrl.Resolve(Plugin.Instance?.Configuration.ServerUrl),
                pluginVersion = _runtime.Server.PluginVersion,
                outboxDepth = _runtime.Outbox.Count(),
                recentErrors = _runtime.Errors.Snapshot(),
                twoWaySwitchLabel = TwoWayView.SwitchLabel,
                twoWaySwitchHelp = TwoWayView.SwitchHelp,
                users,
            };
        }

        /// <summary>Starts linking a server user: returns the code to type at the verification URL.</summary>
        [HttpPost("Users/{userId}/Link")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<ActionResult<object>> StartLink([FromRoute] Guid userId, CancellationToken cancellationToken)
        {
            var user = _userManager.GetUserById(userId);
            if (user == null)
            {
                return NotFound();
            }

            var status = await _runtime.Pairing.StartAsync(userId.ToString("N"), user.Username, cancellationToken).ConfigureAwait(false);
            return Pairing(status);
        }

        /// <summary>Where linking stands (the page polls this every 5 seconds).</summary>
        [HttpGet("Users/{userId}/Link")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public ActionResult<object> GetLink([FromRoute] Guid userId)
        {
            return Pairing(_runtime.Pairing.GetStatus(userId.ToString("N")));
        }

        /// <summary>Unlinks a server user (DELETE on the Bingebase side, best effort) and drops what waits for them.</summary>
        [HttpDelete("Users/{userId}/Link")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        public async Task<ActionResult> Unlink([FromRoute] Guid userId, CancellationToken cancellationToken)
        {
            var id = userId.ToString("N");
            await _runtime.Pairing.UnlinkAsync(id, cancellationToken).ConfigureAwait(false);
            _runtime.Outbox.DropUser(id);
            _runtime.TwoWay.OnUnlinked(id);
            _runtime.CatchUpLists.Forget(id);
            return NoContent();
        }

        /// <summary>
        /// Two-way sync for one user: On (starts the dry run), Off, Apply (after the dry run), Cancel
        /// (the dry run: back to off), Undo (the first sync). Runs go on in the background.
        /// </summary>
        [HttpPost("Users/{userId}/TwoWay/{command}")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public ActionResult TwoWay([FromRoute] Guid userId, [FromRoute] string command)
        {
            var id = userId.ToString("N");
            switch ((command ?? string.Empty).ToLowerInvariant())
            {
                case "on":
                    _runtime.TwoWay.SetEnabled(id, true);
                    return NoContent();
                case "off":
                    _runtime.TwoWay.SetEnabled(id, false);
                    return NoContent();
                case "apply":
                    return _runtime.TwoWay.Apply(id) ? NoContent() : Conflict();
                case "cancel":
                    _runtime.TwoWay.Cancel(id);
                    return NoContent();
                case "undo":
                    return _runtime.TwoWay.Undo(id) ? NoContent() : Conflict();
                default:
                    return NotFound();
            }
        }

        /// <summary>Starts the import (or catch-up) for a linked user now, in the background.</summary>
        [HttpPost("Users/{userId}/Import")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        public ActionResult StartImport([FromRoute] Guid userId)
        {
            _runtime.StartImport(userId.ToString("N"));
            return Accepted();
        }

        private object Describe(string id, string? name, LinkRecord? link)
        {
            var pairing = _runtime.Pairing.GetStatus(id);
            var importRunning = (link?.IsLinked ?? false) && _runtime.Imports.IsRunning(id);
            var waiting = _runtime.Outbox.Count(id);
            var codeShown = pairing.State == PairingState.WaitingForApproval;
            return new
            {
                id,
                name,
                summary = LinkSummary.Describe(link, pairing, importRunning, waiting),
                userCode = codeShown ? pairing.UserCode : null,
                verificationUrl = codeShown ? pairing.VerificationUrl : null,
                linked = link?.IsLinked ?? false,
                accountDisplayName = link?.AccountDisplayName,
                problem = link?.Problem,
                pairing = pairing.State.ToString(),
                fullImportDone = link?.FullImportDone ?? false,
                importRunning,
                lastImportAt = link?.LastImportAtUtc is DateTime t ? UtcTime.ToWire(t) : null,
                pausedOnWebsite = link?.ServerPaused ?? false,
                lastError = link?.LastError,
                waiting,
                twoWay = TwoWayView.Describe(_runtime.TwoWay, link, id, DateTime.UtcNow),
            };
        }

        private static object Pairing(PairingStatus status)
        {
            return new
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
}
