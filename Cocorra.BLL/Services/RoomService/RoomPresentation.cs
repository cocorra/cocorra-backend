using Cocorra.BLL.Services.NotificationService;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;

namespace Cocorra.BLL.Services.RoomService;

/// <summary>Media URLs and notification wording shared by the room services.</summary>
internal static class RoomPresentation
{
    public static Notification JoinApprovedNotification(Room room, Guid approvedUserId, string? recipientLanguage)
    {
        var text = NotificationTexts.JoinApproved(recipientLanguage, room.RoomTitle);
        return new()
        {
            UserId = approvedUserId,
            Title = text.Title,
            Message = text.Body,
            Type = NotificationType.RoomReminder,
            ReferenceId = room.Id,
            CreatedAt = DateTime.UtcNow,
            IsRead = false
        };
    }

    /// <summary>Stored paths are relative to <paramref name="baseUrl"/>; absolute URLs pass through.</summary>
    public static string? BuildMediaUrl(string baseUrl, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        if (relativePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || relativePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return relativePath;

        return $"{baseUrl}/{relativePath.Replace("\\", "/").TrimStart('/')}";
    }

    public static ResolvedRoomCategoryDisplay ResolveCategoryDisplay(
        int? categoryId,
        RoomCategory legacyCategory,
        IReadOnlyDictionary<int, RoomCategoryDefinition> categories)
    {
        var effectiveId = RoomCategoryRules.EffectiveId(categoryId, legacyCategory);
        if (!categories.TryGetValue(effectiveId, out var definition))
        {
            effectiveId = RoomCategoryRules.OthersId;
            categories.TryGetValue(effectiveId, out definition);
        }

        return BuildCategoryDisplay(effectiveId, definition);
    }

    /// <summary>
    /// For creation suggestions: an inactive category falls back to Others across all five
    /// fields so accepting a suggestion never fails validation.
    /// </summary>
    public static ResolvedRoomCategoryDisplay ResolveActiveCategoryDisplay(
        int? categoryId,
        RoomCategory legacyCategory,
        IReadOnlyDictionary<int, RoomCategoryDefinition> categories)
    {
        var effectiveId = RoomCategoryRules.EffectiveId(categoryId, legacyCategory);
        if (!categories.TryGetValue(effectiveId, out var definition) || !definition.IsActive)
        {
            effectiveId = RoomCategoryRules.OthersId;
            categories.TryGetValue(effectiveId, out definition);
        }

        return BuildCategoryDisplay(effectiveId, definition);
    }

    private static ResolvedRoomCategoryDisplay BuildCategoryDisplay(
        int effectiveId,
        RoomCategoryDefinition? definition)
    {
        var legacy = RoomCategoryRules.ToLegacyCategory(effectiveId);
        var fallback = RoomCategoryRules.GetBuiltInFallback(effectiveId);
        return new ResolvedRoomCategoryDisplay(
            Category: legacy,
            CategoryName: legacy.ToString(),
            CategoryId: effectiveId,
            CategoryNameAr: definition?.NameAr ?? fallback.NameAr,
            CategoryNameEn: definition?.NameEn ?? fallback.NameEn);
    }
}

internal readonly record struct ResolvedRoomCategoryDisplay(
    RoomCategory Category,
    string CategoryName,
    int CategoryId,
    string CategoryNameAr,
    string CategoryNameEn);
