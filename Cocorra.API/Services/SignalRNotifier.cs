using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Hubs;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cocorra.API.Services
{
    /// <summary>
    /// Concrete implementation of IRealTimeNotifier using SignalR's IHubContext.
    /// Registered in DI at the API layer, injected into BLL services via the interface.
    /// </summary>
    public class SignalRNotifier : IRealTimeNotifier
    {
        public static readonly TimeSpan DefaultLiveKitRemovalTimeout = TimeSpan.FromSeconds(5);

        private readonly IHubContext<RoomHub> _roomHubContext;
        private readonly IStaffConnectionRevoker _staffConnectionRevoker;
        private readonly AppDbContext _dbContext;
        private readonly ILiveKitService _liveKitService;
        private readonly ILogger<SignalRNotifier> _logger;
        private readonly TimeProvider _timeProvider;
        private readonly TimeSpan _liveKitRemovalTimeout;

        public SignalRNotifier(
            IHubContext<RoomHub> roomHubContext,
            IStaffConnectionRevoker staffConnectionRevoker,
            AppDbContext dbContext,
            ILiveKitService liveKitService,
            ILogger<SignalRNotifier>? logger = null,
            TimeProvider? timeProvider = null,
            TimeSpan? liveKitRemovalTimeout = null)
        {
            _roomHubContext = roomHubContext;
            _staffConnectionRevoker = staffConnectionRevoker;
            _dbContext = dbContext;
            _liveKitService = liveKitService;
            _logger = logger ?? NullLogger<SignalRNotifier>.Instance;
            _timeProvider = timeProvider ?? TimeProvider.System;
            _liveKitRemovalTimeout = liveKitRemovalTimeout ?? DefaultLiveKitRemovalTimeout;
        }

        public async Task ForceLogoutAsync(Guid userId, string reason, DateTimeOffset? lockoutEnd = null)
        {
            await SendRoomHubUserEventBestEffortAsync(
                userId,
                "ForceLogout",
                new
                {
                    Reason = reason,
                    Timestamp = DateTime.UtcNow,
                    LockoutEnd = lockoutEnd?.UtcDateTime.ToString("O")
                });

            await TerminateLiveConnectionsAsync(userId);
        }

        public async Task ForceDisconnectAsync(Guid userId, string reason)
        {
            await SendRoomHubUserEventBestEffortAsync(
                userId,
                "ForceDisconnect",
                new { Reason = reason });

            await TerminateLiveConnectionsAsync(userId);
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
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RoomEnded broadcast for room {RoomId} failed.", roomId);
            }
        }

        private async Task SendRoomHubUserEventBestEffortAsync(Guid userId, string eventName, object payload)
        {
            try
            {
                await _roomHubContext.Clients.User(userId.ToString()).SendAsync(eventName, payload);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{EventName} broadcast for user {UserId} failed.", eventName, userId);
            }
        }

        private async Task TerminateLiveConnectionsAsync(Guid userId)
        {
            await RevokeStaffConnectionsBestEffortAsync(userId);
            var activeLiveRoomIds = await QueryActiveLiveRoomIdsBestEffortAsync(userId);
            AbortTrackedConnectionsBestEffort(userId);
            await RemoveFromLiveRoomsBestEffortAsync(activeLiveRoomIds, userId);
        }

        private async Task RevokeStaffConnectionsBestEffortAsync(Guid userId)
        {
            try
            {
                await _staffConnectionRevoker.RevokeAsync(userId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Staff connection revocation for user {UserId} failed.", userId);
            }
        }

        private async Task<IReadOnlyList<Guid>> QueryActiveLiveRoomIdsBestEffortAsync(Guid userId)
        {
            try
            {
                return await _dbContext.RoomParticipants
                    .AsNoTracking()
                    .Where(p => p.UserId == userId
                        && p.Status == ParticipantStatus.Active
                        && p.Room != null
                        && p.Room.Status == RoomStatus.Live)
                    .Select(p => p.RoomId)
                    .Distinct()
                    .ToListAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Querying active live rooms for user {UserId} failed.", userId);
                return Array.Empty<Guid>();
            }
        }

        private async Task RemoveFromLiveRoomsBestEffortAsync(IReadOnlyList<Guid> activeLiveRoomIds, Guid userId)
        {
            foreach (var roomId in activeLiveRoomIds)
            {
                await RemoveParticipantWithTimeoutAsync(roomId, userId);
            }
        }

        private async Task RemoveParticipantWithTimeoutAsync(Guid roomId, Guid userId)
        {
            Task? removal = null;
            try
            {
                removal = _liveKitService.RemoveParticipantAsync(roomId, userId);
                await removal.WaitAsync(_liveKitRemovalTimeout, _timeProvider);
            }
            catch (TimeoutException ex) when (removal != null)
            {
                _logger.LogWarning(
                    ex,
                    "Removing user {UserId} from LiveKit room {RoomId} timed out.",
                    userId,
                    roomId);
                ObserveLateLiveKitFault(removal, roomId, userId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Removing user {UserId} from LiveKit room {RoomId} failed.",
                    userId,
                    roomId);
            }
        }

        private void ObserveLateLiveKitFault(Task removal, Guid roomId, Guid userId)
        {
            _ = removal.ContinueWith(
                t => _logger.LogWarning(
                    t.Exception?.GetBaseException(),
                    "Timed-out LiveKit removal for user {UserId} in room {RoomId} faulted later.",
                    userId,
                    roomId),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private void AbortTrackedConnectionsBestEffort(Guid userId)
        {
            foreach (var context in UserConnectionRegistry.TakeConnections(userId))
            {
                try
                {
                    context.Abort();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Aborting connection {ConnectionId} for user {UserId} failed.",
                        context.ConnectionId,
                        userId);
                }
            }
        }
    }
}
