using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Repository.RoomRepository;

namespace Cocorra.BLL.Services.RoomService;

public class RoomCreationSuggestionService : ResponseHandler, IRoomCreationSuggestionService
{
    private const int MaxSuggestions = 10;

    // Enough history to surface a host's recurring sessions without scanning every room they ever ran.
    private const int MaxRoomsScanned = 500;

    private readonly IRoomRepository _roomRepo;

    public RoomCreationSuggestionService(IRoomRepository roomRepo)
    {
        _roomRepo = roomRepo;
    }

    public async Task<Response<IReadOnlyList<RoomCreationSuggestionDto>>> GetSuggestionsAsync(Guid hostId, bool? isPrivate)
    {
        var rows = await _roomRepo.GetHostRoomTemplateRowsAsync(hostId, isPrivate, MaxRoomsScanned);
        if (rows.Count == 0)
            return Success<IReadOnlyList<RoomCreationSuggestionDto>>(Array.Empty<RoomCreationSuggestionDto>());

        var firstRoomId = rows.MinBy(r => (r.CreatedAt, r.RoomId))!.RoomId;

        var templates = rows
            .GroupBy(r => new TemplateKey(Normalize(r.Title), Normalize(r.Description), r.IsPrivate))
            .Select(group => ToSuggestion(group.ToList(), firstRoomId))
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

    private static RoomCreationSuggestionDto ToSuggestion(IReadOnlyList<RoomTemplateRow> uses, Guid firstRoomId)
    {
        var latest = uses.MaxBy(u => u.CreatedAt)!;
        return new RoomCreationSuggestionDto
        {
            Title = latest.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(latest.Description) ? null : latest.Description.Trim(),
            Category = latest.Category,
            CategoryName = latest.Category.ToString(),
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
