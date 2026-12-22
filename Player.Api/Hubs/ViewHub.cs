// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Player.Api.ViewModels;
using Microsoft.AspNetCore.SignalR;
using System.Threading;
using System.Threading.Tasks;
using Player.Api.Services;
using Player.Api.Extensions;
using Microsoft.Extensions.Logging;

namespace Player.Api.Hubs
{
    [Authorize(AuthenticationSchemes = "Bearer")]
    public class ViewHub : Hub
    {
        private const string ViewStartTimesKey = "viewStartTimes";

        private readonly INotificationService _notificationService;
        private readonly CancellationToken _ct;
        private readonly IPresenceService _presenceService;
        private readonly IXApiService _xApiService;
        private readonly ILogger<ViewHub> _logger;

        public ViewHub(
            INotificationService notificationService,
            IPresenceService presenceService,
            IXApiService xApiService,
            ILogger<ViewHub> logger)
        {
            _notificationService = notificationService;
            CancellationTokenSource source = new CancellationTokenSource();
            _ct = source.Token;
            _presenceService = presenceService;
            _xApiService = xApiService;
            _logger = logger;
        }

        public async Task Join(string idString)
        {
            var id = Guid.Parse(idString);
            var notification = await _notificationService.JoinView(id, _ct);

            if (!notification.WasSuccess)
            {
                await Clients.Caller.SendAsync("Reply", notification);
                return;
            }

            // Group names are compared as strings, so name the group by the parsed id: the server sends to
            // id.ToString(), whatever casing or braces the caller used.
            await Groups.AddToGroupAsync(Context.ConnectionId, id.ToString());

            try
            {
                var presenceId = await _presenceService.AddConnectionToView(
                    id,
                    Context.User.GetId(),
                    Context.ConnectionId,
                    _ct);
                Context.Items["presenceId"] = presenceId;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to register presence for View {ViewId}", id);
            }

            // Kept on the connection so that leaving can report how long the view was open. A repeated Join
            // keeps the first time.
            GetViewStartTimes().TryAdd(id, Stopwatch.GetTimestamp());

            try
            {
                // Emit xAPI view viewed statement when user joins hub
                await _xApiService.EmitViewViewedAsync(id, _ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to emit xAPI view viewed statement for View {ViewId}", id);
            }

            await Clients.Caller.SendAsync("Reply", notification);
        }

        public async Task Post(string idString, string data)
        {
            var id = Guid.Parse(idString);
            var incomingData = new Notification();
            incomingData.Text = data;
            incomingData.Subject = "View Notification";
            var notification = await _notificationService.PostToView(id, incomingData, _ct);
            if (notification.ToId != id)
            {
                notification.Text = "Message was not sent";
                await Clients.Caller.SendAsync("Reply", notification);
            }
            else
            {
                await Clients.Group(id.ToString()).SendAsync("Reply", notification);
            }
        }

        public async Task GetHistory(string idString)
        {
            var id = Guid.Parse(idString);
            var notifications = await _notificationService.GetByViewAsync(id, _ct);
            await Clients.Caller.SendAsync("History", notifications);
        }

        public async Task Leave(string idString)
        {
            var endedAt = Stopwatch.GetTimestamp();
            await RemovePresence();

            // A connection is only ever in a group named by a valid id, so there is nothing to leave otherwise.
            if (Guid.TryParse(idString, out var id))
            {
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, id.ToString());
                await EmitViewTerminated(id, endedAt);
            }
        }

        public override async Task OnDisconnectedAsync(Exception ex)
        {
            var endedAt = Stopwatch.GetTimestamp();
            await RemovePresence();

            // A closed tab never calls Leave, so any view still open on this connection ends here.
            foreach (var viewId in GetViewStartTimes().Keys)
            {
                await EmitViewTerminated(viewId, endedAt);
            }

            await base.OnDisconnectedAsync(ex);
        }

        /// <summary>
        /// Removes this connection from the presence service. A failure is logged rather than thrown, so that
        /// the caller still leaves the view and its end is still recorded.
        /// </summary>
        private async Task RemovePresence()
        {
            if (Context.Items["presenceId"] is not Guid presenceId)
                return;

            try
            {
                await _presenceService.RemoveConnectionFromView(presenceId, Context.User.GetId(), Context.ConnectionId, _ct);
                Context.Items.Remove("presenceId");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to remove presence {PresenceId}", presenceId);
            }
        }

        /// <summary>
        /// Emits the xAPI terminated statement for a view this connection joined, with the time from
        /// joining until <paramref name="endedAt"/>. Does nothing for a view it did not join, or has already left.
        /// </summary>
        private async Task EmitViewTerminated(Guid viewId, long endedAt)
        {
            if (!GetViewStartTimes().TryRemove(viewId, out var startedAt))
                return;

            try
            {
                await _xApiService.EmitViewTerminatedAsync(viewId, Stopwatch.GetElapsedTime(startedAt, endedAt), _ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to emit xAPI view terminated statement for View {ViewId}", viewId);
            }
        }

        /// <summary>When this connection joined each view it is in, as <see cref="Stopwatch"/> timestamps.</summary>
        private ConcurrentDictionary<Guid, long> GetViewStartTimes()
        {
            if (Context.Items.TryGetValue(ViewStartTimesKey, out var value) &&
                value is ConcurrentDictionary<Guid, long> startTimes)
            {
                return startTimes;
            }

            startTimes = new ConcurrentDictionary<Guid, long>();
            Context.Items[ViewStartTimesKey] = startTimes;
            return startTimes;
        }

        // return user statuses for accessible teams and subscribe to updates
        public async Task<IEnumerable<ViewPresence>> JoinPresence(Guid viewId)
        {
            var groups = await _presenceService.GetGroupsByViewId(viewId);

            foreach (var group in groups)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, group);
            }

            return await _presenceService.GetPresenceByViewId(viewId);
        }

        public async Task<IEnumerable<ViewPresence>> JoinPresenceForTeam(Guid viewId, Guid? teamId)
        {
            var groups = await _presenceService.GetGroupsByViewId(viewId, teamId);

            foreach (var group in groups)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, group);
            }

            return await _presenceService.GetPresenceByViewId(viewId, teamId);
        }

        public async Task LeavePresence(Guid viewId)
        {
            var groups = await _presenceService.GetGroupsByViewId(viewId);

            foreach (var group in groups)
            {
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
            }
        }

        public async Task LeavePresenceForTeam(Guid viewId, Guid? teamId)
        {
            var groups = await _presenceService.GetGroupsByViewId(viewId, teamId);

            foreach (var group in groups)
            {
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
            }
        }
    }
}
