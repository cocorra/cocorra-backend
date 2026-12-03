
using MediatR;

namespace Cocorra.BLL.Events
{
    public record UserRequestedToJoinRoomEvent(Guid HostId, Guid UserId, Guid RoomId) : INotification
    {
        public string? UserName { get; init; }
        public string? ProfilePicture { get; init; }
    }

    public record UserApprovedToJoinRoomEvent(Guid TargetUserId, Guid RoomId) : INotification;

    /// <summary>A waiting-room request was approved or declined by the host or an Admin.</summary>
    public record JoinRequestResolvedEvent(Guid TargetUserId, Guid RoomId, bool Approved) : INotification;
}