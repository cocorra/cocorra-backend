using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;

namespace Cocorra.BLL.Services.RoomService;

public class RoomCreationSuggestionService : ResponseHandler, IRoomCreationSuggestionService
{
    private const int MaxSuggestions = 10;

    // Enough history to surface a host's recurring sessions without scanning every room they ever ran.
    private const int MaxRoomsScanned = 500;

    private readonly IRoomRepository _roomRepo;
    private readonly IRoomCategoryRepository _roomCategoryRepo;

    public RoomCreationSuggestionService(
        IRoomRepository roomRepo,
        IRoomCategoryRepository roomCategoryRepo)
    {
        _roomRepo = roomRepo;
        _roomCategoryRepo = roomCategoryRepo;
    }

    public async Task<Response<IReadOnlyList<RoomCreationSuggestionDto>>> GetSuggestionsAsync(Guid hostId, bool? isPrivate)
    {
        var rows = await _roomRepo.GetHostRoomTemplateRowsAsync(hostId, isPrivate, MaxRoomsScanned);
        if (rows.Count == 0)
            return Success<IReadOnlyList<RoomCreationSuggestionDto>>(Array.Empty<RoomCreationSuggestionDto>());

        var categories = await _roomCategoryRepo.GetLookupAsync();
        var firstRoomId = rows.MinBy(r => (r.CreatedAt, r.RoomId))!.RoomId;

        var templates = rows
            .GroupBy(r => new TemplateKey(Normalize(r.Title), Normalize(r.Description), r.IsPrivate))
            .Select(group => ToSuggestion(group.ToList(), firstRoomId, categories))
            .ToList();

        var ordered = templates
            .Where(t => t.IsFirstRoom)
            .Concat(templates
                .Where(t => !t.IsFirstRoom)
                .OrderByDescending(t => t.LastUsedAt)
                .ThenByDescending(t => t.UseCount))
            .Take(MaxSuggestions)
            .ToList();

        return Success<IReadOnlyList<RoomCreationSuggestionDto>>(ordered);
    }

    private static RoomCreationSuggestionDto ToSuggestion(
        IReadOnlyList<RoomTemplateRow> uses,
        Guid firstRoomId,
        IReadOnlyDictionary<int, RoomCategoryDefinition> categories)
    {
        var latest = uses.MaxBy(u => u.CreatedAt)!;
        var categoryDisplay = RoomPresentation.ResolveActiveCategoryDisplay(latest.CategoryId, latest.Category, categories);
        return new RoomCreationSuggestionDto
        {
            Title = latest.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(latest.Description) ? null : latest.Description.Trim(),
            Category = categoryDisplay.Category,
            CategoryName = categoryDisplay.CategoryName,
            CategoryId = categoryDisplay.CategoryId,
            CategoryNameAr = categoryDisplay.CategoryNameAr,
            CategoryNameEn = categoryDisplay.CategoryNameEn,
            DurationHours = latest.DurationHours,
            IsPrivate = latest.IsPrivate,
            FirstUsedAt = uses.Min(u => u.CreatedAt),
            LastUsedAt = latest.CreatedAt,
            UseCount = uses.Count,
            IsFirstRoom = uses.Any(u => u.RoomId == firstRoomId)
        };
    }

    private static string Normalize(string? text) =>
        string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant();

    private sealed record TemplateKey(string Title, string Description, bool IsPrivate);
}
