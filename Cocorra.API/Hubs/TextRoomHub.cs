using System;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.DTOS.ChatDto;
using Cocorra.DAL.DTOS.TextRoomDto;
using Cocorra.DAL.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cocorra.API.Hubs
{
    [Authorize]
    public sealed class TextRoomHub : UserTrackingHub
    {
        public const string StaffMonitorGroup = "text-room-staff";

        public static string RoomGroup(Guid roomId) => $"text-room:{roomId}";

        private readonly ITextRoomService _textRoomService;
        private readonly ITextRoomModerationService _moderationService;
        private readonly IDirectMessageNotifier _dmNotifier;
        private readonly ILogger<TextRoomHub> _logger;

        public TextRoomHub(
            ITextRoomService textRoomService,
            ITextRoomModerationService moderationService,
            IDirectMessageNotifier dmNotifier,
            ILogger<TextRoomHub>? logger = null)
        {
            _textRoomService = textRoomService;
            _moderationService = moderationService;
            _dmNotifier = dmNotifier;
            _logger = logger ?? NullLogger<TextRoomHub>.Instance;
        }

        public async Task<TextRoomJoinResultDto> JoinTextRoom(Guid roomId)
        {
            var userId = RequireUserId();
            var outcome = await _textRoomService.JoinAsync(
                roomId, userId, Context.User.IsTextRoomStaff(), Context.ConnectionId);

            if (outcome.Status is not (TextRoomJoinStatus.Joined or TextRoomJoinStatus.Redirected)
                || outcome.RoomId is not { } joinedRoomId)
            {
                return outcome;
            }

            var groupName = RoomGroup(joinedRoomId);
            try
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, groupName);

                // A kick can finish after JoinAsync released the family lock and before AddToGroupAsync.
                if (await _textRoomService.IsKickedFromFamilyAsync(joinedRoomId, userId))
                {
                    await CleanupFailedJoinAsync(joinedRoomId, userId, groupName);
                    return new TextRoomJoinResultDto { Status = TextRoomJoinStatus.Kicked };
                }

                // A close can finish after JoinAsync released the family lock and before AddToGroupAsync.
                var config = await _textRoomService.GetRoomConfigAsync(
                    joinedRoomId, userId, Context.User.IsTextRoomStaff());
                if (config is { Succeeded: true, Data: { } data }
                    && string.Equals(data.Status, TextRoomStatus.Closed.ToString(), StringComparison.Ordinal))
                {
                    await CleanupFailedJoinAsync(joinedRoomId, userId, groupName);
                    return new TextRoomJoinResultDto { Status = TextRoomJoinStatus.Closed };
                }
            }
            catch
            {
                await CleanupFailedJoinAsync(joinedRoomId, userId, groupName);
                throw;
            }

            return outcome;
        }

        public async Task LeaveTextRoom(Guid roomId)
        {
            var userId = RequireUserId();
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, RoomGroup(roomId));
            await _textRoomService.LeaveAsync(roomId, userId, Context.ConnectionId);
        }

        public Task<SendTextRoomMessageResultDto> SendTextRoomMessage(Guid roomId, string content) =>
            _textRoomService.SendMessageAsync(roomId, RequireUserId(), content, Context.User.IsTextRoomStaff());

        public async Task<Response<MessageDto>> SendTextRoomPrivateMessage(
            Guid roomId, Guid targetUserId, string content)
        {
            var response = await _textRoomService.SendPrivateMessageAsync(roomId, RequireUserId(), targetUserId, content);

            if (response.Succeeded && response.Data is not null)
                await _dmNotifier.DeliverAsync(response.Data);

            return response;
        }

        public async Task JoinStaffMonitor()
        {
            RequireStaffActor();
            await Groups.AddToGroupAsync(Context.ConnectionId, StaffMonitorGroup);
        }

        public Task<Response<string>> DeleteTextRoomMessage(long messageId, string reason) =>
            _moderationService.DeleteMessageAsync(messageId, reason, RequireStaffActor());

        public Task<Response<string>> MuteTextRoomUser(Guid roomId, Guid userId, int minutes, string reason) =>
            _moderationService.MuteUserAsync(roomId, userId, minutes, reason, RequireStaffActor());

        public Task<Response<string>> KickTextRoomUser(Guid roomId, Guid userId, string reason) =>
            _moderationService.KickUserAsync(roomId, userId, reason, RequireStaffActor());

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            await _textRoomService.DisconnectAsync(Context.ConnectionId);
            await base.OnDisconnectedAsync(exception);
        }

        private async Task CleanupFailedJoinAsync(Guid joinedRoomId, Guid userId, string groupName)
        {
            try
            {
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to remove connection {ConnectionId} from group {GroupName} during join cleanup.",
                    Context.ConnectionId,
                    groupName);
            }

            try
            {
                await _textRoomService.LeaveAsync(joinedRoomId, userId, Context.ConnectionId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to clean up presence for user {UserId} in room {RoomId} during join cleanup.",
                    userId,
                    joinedRoomId);
            }
        }

        private Guid RequireUserId()
        {
            if (!Context.User.TryGetUserId(out var userId))
                throw new HubException("Unauthorized");

            return userId;
        }

        private StaffActor RequireStaffActor()
        {
            if (!Context.User.IsTextRoomStaff())
                throw new HubException("Forbidden");

            return Context.User.ToStaffActor() ?? throw new HubException("Forbidden");
        }
    }
}
