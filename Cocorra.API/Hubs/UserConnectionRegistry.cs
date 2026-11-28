using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;

namespace Cocorra.API.Hubs
{
    /// <summary>
    /// Every open connection on every <see cref="UserTrackingHub"/>, by user, so a connection
    /// can be aborted from outside a hub invocation. In-process only, like the other hub
    /// trackers: with more than one API instance a connection is only visible to its own node.
    /// </summary>
    public static class UserConnectionRegistry
    {
        private static readonly ConcurrentDictionary<string, (Guid UserId, HubCallerContext Context)> Connections = new();

        public static void Track(HubCallerContext context)
        {
            var userIdRaw = context.UserIdentifier ?? context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (Guid.TryParse(userIdRaw, out var userId))
                Connections[context.ConnectionId] = (userId, context);
        }

        public static void Untrack(string connectionId) => Connections.TryRemove(connectionId, out _);

        /// <summary>Removes and returns the user's connections, so each is aborted exactly once.</summary>
        public static IReadOnlyList<HubCallerContext> TakeConnections(Guid userId)
        {
            var taken = new List<HubCallerContext>();
            foreach (var entry in Connections)
            {
                if (entry.Value.UserId == userId && Connections.TryRemove(entry.Key, out var tracked))
                    taken.Add(tracked.Context);
            }
            return taken;
        }
    }

    /// <summary>
    /// Base for every hub whose connections must be revocable. Subclasses that override the
    /// lifecycle methods must keep calling base, or their connections are never tracked.
    /// </summary>
    public abstract class UserTrackingHub : Hub
    {
        public override Task OnConnectedAsync()
        {
            UserConnectionRegistry.Track(Context);
            return base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            UserConnectionRegistry.Untrack(Context.ConnectionId);
            return base.OnDisconnectedAsync(exception);
        }
    }
}
