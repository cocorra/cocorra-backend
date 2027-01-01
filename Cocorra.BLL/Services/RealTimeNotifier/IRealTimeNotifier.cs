using System;
using System.Threading.Tasks;

namespace Cocorra.BLL.Services.RealTimeNotifier
{
    public static class SessionTerminationReasons
    {
        public const string AccountBanned = "Your account has been banned.";
        public const string AccountRejected = "Your account has been rejected.";
    }

    /// <summary>
    /// Abstraction for broadcasting real-time events to connected clients.
    /// Decouples the BLL from SignalR hub implementations in the API layer.
    /// </summary>
    public interface IRealTimeNotifier
    {
        /// <summary>
        /// Sends a ForceLogout event to a specific user, revokes staff hub groups,
        /// removes them from live room audio, and aborts all tracked hub connections.
        /// </summary>
        Task ForceLogoutAsync(Guid userId, string reason, DateTimeOffset? lockoutEnd = null);

        /// <summary>
        /// Sends a ForceDisconnect event to a rejected user (who has no lockout), revokes
        /// staff hub groups, removes them from live room audio, and aborts all tracked hub
        /// connections.
        /// </summary>
        Task ForceDisconnectAsync(Guid userId, string reason);

        /// <summary>
        /// Tells everyone still in a room that it has ended. Used by
        /// HostReconnectGraceService, which ends rooms from outside any hub invocation and so
        /// has no Clients.Group of its own to broadcast on.
        /// </summary>
        Task RoomEndedAsync(Guid roomId, string message);
    }
}
