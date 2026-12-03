using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.RoomDto;

namespace Cocorra.BLL.Services.RoomService;

/// <summary>The waiting room of private rooms that require host approval.</summary>
public interface IRoomJoinRequestService
{
    /// <summary>Private rooms only. Same outcome as Join: media access, or a place in the waiting room.</summary>
    Task<Response<JoinRoomResultDto>> RequestJoinAsync(Guid roomId, Guid userId, string? inviteToken);

    /// <summary>Host or Admin only. Oldest request first.</summary>
    Task<Response<IReadOnlyList<RoomJoinRequestDto>>> GetPendingRequestsAsync(Guid roomId, Guid callerId, bool callerIsAdmin);

    /// <summary>Host or Admin only. Conflict when the request was already decided or withdrawn.</summary>
    Task<Response<JoinRequestStatusDto>> RespondAsync(Guid roomId, Guid targetUserId, bool approve, Guid callerId, bool callerIsAdmin);

    /// <summary>Host or Admin only.</summary>
    Task<Response<AdmittedJoinRequestsDto>> ApproveAllAsync(Guid roomId, Guid callerId, bool callerIsAdmin);

    Task<Response<JoinRequestStatusDto>> GetMyJoinStatusAsync(Guid roomId, Guid userId);

    /// <summary>Host or Admin only. Switching approval off admits everyone already waiting.</summary>
    Task<Response<AdmittedJoinRequestsDto>> SetHostApprovalAsync(Guid roomId, bool requireHostApproval, Guid callerId, bool callerIsAdmin);
}
