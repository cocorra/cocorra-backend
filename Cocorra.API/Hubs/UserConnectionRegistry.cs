using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Cocorra.API.Hubs
{
    /// <summary>
    /// Every open connection on every <see cref="UserTrackingHub"/>, by user, so a connection
    /// can be aborted from outside a hub invocation. In-process only, like the other hub
    /// trackers: with more than one API instance a connection is only visible to its own node.
    /// </summary>
    public static class UserConnectionRegistry
    {
        private static readonly object Sync = new();
        private static readonly Dictionary<Guid, Dictionary<string, HubCallerContext>> ConnectionsByUser = new();
        private static readonly Dictionary<string, Guid> UserByConnectionId = new();

        public static void Track(HubCallerContext context)
        {
            if (string.IsNullOrEmpty(context.ConnectionId))
                return;

            var userIdRaw = context.UserIdentifier ?? context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdRaw, out var userId))
                return;

            lock (Sync)
            {
                if (UserByConnectionId.TryGetValue(context.ConnectionId, out var existingUserId)
                    && existingUserId != userId)
                {
                    RemoveUserConnectionLocked(existingUserId, context.ConnectionId);
                }

                if (!ConnectionsByUser.TryGetValue(userId, out var userConnections))
                {
                    userConnections = new Dictionary<string, HubCallerContext>(StringComparer.Ordinal);
                    ConnectionsByUser[userId] = userConnections;
                }

                userConnections[context.ConnectionId] = context;
                UserByConnectionId[context.ConnectionId] = userId;
            }
        }

        public static void Untrack(string connectionId)
        {
            if (string.IsNullOrEmpty(connectionId))
                return;

            lock (Sync)
            {
                if (UserByConnectionId.Remove(connectionId, out var userId))
                    RemoveUserConnectionLocked(userId, connectionId);
            }
        }

        /// <summary>Removes and returns the user's connections, so each is aborted exactly once.</summary>
        public static IReadOnlyList<HubCallerContext> TakeConnections(Guid userId)
        {
            lock (Sync)
            {
                if (!ConnectionsByUser.Remove(userId, out var userConnections))
                    return Array.Empty<HubCallerContext>();

                foreach (var connectionId in userConnections.Keys)
                    UserByConnectionId.Remove(connectionId);

                return userConnections.Values.ToArray();
            }
        }

        private static void RemoveUserConnectionLocked(Guid userId, string connectionId)
        {
            if (!ConnectionsByUser.TryGetValue(userId, out var userConnections))
                return;

            userConnections.Remove(connectionId);
            if (userConnections.Count == 0)
                ConnectionsByUser.Remove(userId);
        }
    }

    /// <summary>
    /// Base for every hub whose connections must be revocable. Subclasses that override the
    /// lifecycle methods must keep calling base, or their connections are never tracked.
    /// </summary>
    public abstract class UserTrackingHub : Hub
    {
        private static readonly PathString DefaultHubPath = new("/hubs");

        public override async Task OnConnectedAsync()
        {
            UserConnectionRegistry.Track(Context);
            try
            {
                // Re-validate after tracking so a connection that passed OnTokenValidated before
                // a ban/mute/rejection committed and reached OnConnectedAsync after TakeConnections
                // cannot survive open.
                if (await IsSessionRejectedAsync())
                {
                    UserConnectionRegistry.Untrack(Context.ConnectionId);
                    Context.Abort();
                    return;
                }
            }
            catch
            {
                UserConnectionRegistry.Untrack(Context.ConnectionId);
                throw;
            }

            await base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            UserConnectionRegistry.Untrack(Context.ConnectionId);
            return base.OnDisconnectedAsync(exception);
        }

        private async Task<bool> IsSessionRejectedAsync()
        {
            var httpContext = Context?.Features?.Get<IHttpContextFeature>()?.HttpContext;
            var scopeFactory = httpContext?.RequestServices?.GetService<IServiceScopeFactory>();
            if (scopeFactory is null)
                return false;

            // Fresh scope avoids reading the pre-ban user entity cached in the request scope
            // where OnTokenValidated already queried UserManager.
            await using var scope = scopeFactory.CreateAsyncScope();
            var userManager = scope.ServiceProvider.GetService<UserManager<ApplicationUser>>();
            if (userManager is null)
                return false;

            var path = httpContext!.Request.Path.HasValue ? httpContext.Request.Path : DefaultHubPath;
            var rejection = await TokenSessionValidator.GetRejectionReasonAsync(userManager, Context!.User, path);
            return rejection is not null;
        }
    }
}
