using Cocorra.BLL.Base;
using Cocorra.DAL.Models;

namespace Cocorra.BLL.Services.RoomService;

public abstract class PrivateRoomServiceBase : ResponseHandler
{
    /// <summary>Null when the caller is the private room's host or an Admin.</summary>
    protected Response<T>? RefuseUnlessManageable<T>(Room? room, Guid callerId, bool callerIsAdmin)
    {
        if (room == null)
            return NotFound<T>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);

        if (room.HostId != callerId && !callerIsAdmin)
            return Forbidden<T>("Only the room's host or an admin can manage this private room.").WithErrorCode(ErrorCodes.RoomHostOnly);

        if (!room.IsPrivate)
            return BadRequest<T>("This room is not private.");

        return null;
    }
}
