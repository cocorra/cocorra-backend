using Cocorra.DAL.Enums;

namespace Cocorra.DAL.Repository.RoomTopicRepository;

public sealed record HostedRoomTopicRow(
    string Title,
    string? Description,
    RoomCategory Category,
    int? CategoryId,
    DateTime HostedAt);

public interface IRoomTopicRepository
{
    /// <summary>
    /// The latest <paramref name="maxRooms"/> public rooms of any active host that went live and
    /// had at least one guest, newest first.
    /// </summary>
    Task<List<HostedRoomTopicRow>> GetRecentlyHostedAsync(int maxRooms);
}
