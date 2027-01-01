using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.BLL.Base;
using Microsoft.AspNetCore.Http;

namespace Cocorra.BLL.Services.RoomService;

public interface IRoomService
{
    Task<Response<Guid>> CreateRoomAsync(CreateRoomDto dto, Guid hostId, IFormFile? roomImage = null);
    Task<Response<JoinRoomResultDto>> JoinRoomAsync(Guid roomId, Guid userId);

    /// <summary>
    /// Private rooms need <paramref name="inviteToken"/> unless the caller is the host, an Admin
    /// or was already admitted; refusals are Forbidden. Public rooms ignore the token.
    /// </summary>
    Task<Response<JoinRoomResultDto>> JoinRoomAsync(Guid roomId, Guid userId, string? inviteToken);
    Task<Response<bool>> ApproveUserAsync(Guid roomId, Guid targetUserId, Guid hostId);
    Task<Response<RoomStateDto>> GetRoomStateAsync(Guid roomId, Guid currentUserId);

    /// <summary>
    /// One active participant's MBTI, for the room's host or an Admin, Coach or Moderator who
    /// is active in the room. Forbidden for anyone else.
    /// </summary>
    Task<Response<ParticipantMbtiDto>> GetParticipantMbtiAsync(Guid roomId, Guid targetUserId, Guid currentUserId);
    Task<Response<IEnumerable<RoomSummaryDto>>> GetRoomsFeedAsync(Guid currentUserId, RoomCategory? categoryId = null, int pageNumber = 1, int pageSize = 20, int? roomCategoryId = null);
    Task<Response<string>> ToggleReminderAsync(Guid roomId, Guid userId);
    Task<Response<string>> StartScheduledRoomAsync(Guid roomId, Guid hostId);
    Task<Response<string>> EndRoomAsync(Guid roomId, Guid hostId, string endReason = RoomEndReasons.HostEnded);
    Task LeaveRoomCleanupAsync(Guid roomId, Guid userId);
    Task<Response<IEnumerable<RoomSummaryDto>>> GetAdminRoomsAsync(AdminRoomListQuery query);
    Task<Response<IEnumerable<AdminRoomHostDto>>> GetAdminRoomHostsAsync(AdminRoomScope scope);

    /// <summary>
    /// Records that the host's connection dropped, starting the reconnect grace window.
    /// The room stays Live and nobody is ejected. Returns false when there is nothing to
    /// hold open — the room is not Live, the user is not its host, or a window is already
    /// running (a second drop must not extend the first one's deadline).
    /// </summary>
    Task<bool> MarkHostDisconnectedAsync(Guid roomId, Guid hostId);

    /// <summary>
    /// Cancels a running grace window because the host is here. Returns true only if a window
    /// was open. That is also the case on her first entry, because a room goes live with the
    /// window running; the caller has to tell that apart from a reconnect.
    /// </summary>
    Task<bool> ClearHostDisconnectedAsync(Guid roomId, Guid hostId);

    /// <summary>
    /// Ends every Live room whose host has been gone, or has never entered, for longer than
    /// the grace window.
    /// Returns the rooms it ended, so the caller can tell their participants.
    /// </summary>
    Task<IReadOnlyList<Guid>> EndRoomsWithExpiredHostGraceAsync(DateTime disconnectedBefore);

    /// <summary>
    /// Ends every Live room that has run past its booked DurationHours plus
    /// <paramref name="overtimeAllowance"/>, measured from when it actually went live.
    /// Returns the rooms it ended, so the caller can tell their participants.
    ///
    /// <para>
    /// DurationHours was validated on creation and then never enforced, so a room the host
    /// never ended stayed Live indefinitely. That is also the only way a participant's LiveKit
    /// token can expire underneath them, since the TTL is longer than any bookable duration —
    /// see LiveKitSettings.TokenTtlMinutes.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<Guid>> EndRoomsPastScheduledDurationAsync(DateTime now, TimeSpan overtimeAllowance);
}
