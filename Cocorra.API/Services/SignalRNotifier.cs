using System;
using System.Threading.Tasks;
using Cocorra.API.Hubs;
using Cocorra.BLL.Services.RealTimeNotifier;
using Microsoft.AspNetCore.SignalR;

namespace Cocorra.API.Services
{
    /// <summary>
    /// Concrete implementation of IRealTimeNotifier using SignalR's IHubContext.
    /// Registered in DI at the API layer, injected into BLL services via the interface.
    /// </summary>
    public class SignalRNotifier : IRealTimeNotifier
    {
        private readonly IHubContext<RoomHub> _roomHubContext;
        private readonly IStaffConnectionRevoker _staffConnectionRevoker;

        public SignalRNotifier(IHubContext<RoomHub> roomHubContext, IStaffConnectionRevoker staffConnectionRevoker)
        {
            _roomHubContext = roomHubContext;
            _staffConnectionRevoker = staffConnectionRevoker;
        }

        public async Task ForceLogoutAsync(Guid userId, string reason, DateTimeOffset? lockoutEnd = null)
        {
            try
            {
                await _roomHubContext.Clients.User(userId.ToString())
                    .SendAsync("ForceLogout", new
                    {
                        Reason = reason,
                        Timestamp = DateTime.UtcNow,
                        LockoutEnd = lockoutEnd?.UtcDateTime.ToString("O")
                    });
            }
            catch { /* SignalR broadcast failure must not block admin actions */ }

            // A forced logout (ban, mute) must also end any staff support session the account holds.
            await _staffConnectionRevoker.RevokeAsync(userId);
        }

        public async Task RoomEndedAsync(Guid roomId, string message)
        {
            try
            {
                await _roomHubContext.Clients.Group(roomId.ToString())
                    .SendAsync("RoomEnded", new
                    {
                        RoomId = roomId,
                        Message = message
                    });
            }
            catch { /* The room is already ended in the database; a failed broadcast
                       must not stop the sweep from moving on to the next room. */ }
        }
    }
}
