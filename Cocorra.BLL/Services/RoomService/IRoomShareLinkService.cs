using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.RoomDto;

namespace Cocorra.BLL.Services.RoomService;

/// <summary>The invite link of a private (link-only) room: reading, rotating and resolving it.</summary>
public interface IRoomShareLinkService
{
    /// <summary>Host or Admin only. Issues a token on first use for rooms created before link-only access.</summary>
    Task<Response<RoomShareLinkDto>> GetShareLinkAsync(Guid roomId, Guid callerId, bool callerIsAdmin);

    /// <summary>Host or Admin only. The previous token stops working immediately.</summary>
    Task<Response<RoomShareLinkDto>> RegenerateShareLinkAsync(Guid roomId, Guid callerId, bool callerIsAdmin);

    Task<Response<RoomInvitePreviewDto>> ResolveByInviteTokenAsync(string inviteToken, Guid callerId);
}
