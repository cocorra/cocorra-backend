using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.RoomDto;

namespace Cocorra.BLL.Services.RoomService;

public interface IRoomCreationSuggestionService
{
    /// <summary>
    /// Distinct title/description templates from rooms <paramref name="hostId"/> created, never
    /// anyone else's. The host's first room in the set comes first; the rest newest first.
    /// </summary>
    Task<Response<IReadOnlyList<RoomCreationSuggestionDto>>> GetSuggestionsAsync(Guid hostId, bool? isPrivate);
}
