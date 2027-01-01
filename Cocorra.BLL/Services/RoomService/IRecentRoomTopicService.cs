using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.RoomDto;

namespace Cocorra.BLL.Services.RoomService;

public interface IRecentRoomTopicService
{
    /// <summary>
    /// Titles used lately by any host, newest first, with spelling variants of one title merged
    /// into its latest use. Public rooms only, and never with the host's identity.
    /// </summary>
    Task<Response<IReadOnlyList<RecentRoomTopicDto>>> GetRecentAsync();
}
