using Cocorra.BLL.Base;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomTopicRepository;

namespace Cocorra.BLL.Services.RoomService;

public class RecentRoomTopicService : ResponseHandler, IRecentRoomTopicService
{
    private const int MaxTopics = 10;

    // Hosts repeat titles, so ten different ones can take far more than ten rooms to find.
    private const int MaxRoomsScanned = 300;

    private readonly IRoomTopicRepository _topicRepo;
    private readonly IRoomCategoryRepository _roomCategoryRepo;

    public RecentRoomTopicService(IRoomTopicRepository topicRepo, IRoomCategoryRepository roomCategoryRepo)
    {
        _topicRepo = topicRepo;
        _roomCategoryRepo = roomCategoryRepo;
    }

    public async Task<Response<IReadOnlyList<RecentRoomTopicDto>>> GetRecentAsync()
    {
        var hosted = await _topicRepo.GetRecentlyHostedAsync(MaxRoomsScanned);
        var latestUses = hosted
            .Where(room => !string.IsNullOrWhiteSpace(room.Title))
            .DistinctBy(room => TitleKey(room.Title))
            .Take(MaxTopics)
            .ToList();
        if (latestUses.Count == 0)
            return Success<IReadOnlyList<RecentRoomTopicDto>>([]);

        var categories = await _roomCategoryRepo.GetLookupAsync();
        return Success<IReadOnlyList<RecentRoomTopicDto>>(
            latestUses.Select(room => ToDto(room, categories)).ToList());
    }

    private static string TitleKey(string title)
    {
        var normalized = TextNormalizer.NormalizeTerm(title);
        return normalized.Length > 0 ? normalized : title.Trim();
    }

    private static RecentRoomTopicDto ToDto(
        HostedRoomTopicRow room,
        IReadOnlyDictionary<int, RoomCategoryDefinition> categories)
    {
        var category = RoomPresentation.ResolveActiveCategoryDisplay(room.CategoryId, room.Category, categories);
        return new RecentRoomTopicDto
        {
            Title = room.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(room.Description) ? null : room.Description.Trim(),
            Category = category.Category,
            CategoryName = category.CategoryName,
            CategoryId = category.CategoryId,
            CategoryNameAr = category.CategoryNameAr,
            CategoryNameEn = category.CategoryNameEn,
            LastHostedAt = room.HostedAt
        };
    }
}
