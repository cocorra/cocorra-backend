using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;

namespace Cocorra.BLL.Services.RoomService;

/// <summary>Display names, media URLs and notification wording shared by the room services.</summary>
internal static class RoomPresentation
{
    public static string? ResolveDisplayNameOrNull(string? firstName, string? lastName, string? userName, string? email)
    {
        var fullName = $"{firstName} {lastName}".Trim();
        if (!string.IsNullOrWhiteSpace(fullName)) return fullName;
        if (!string.IsNullOrWhiteSpace(userName)) return userName.Trim();
        if (!string.IsNullOrWhiteSpace(email)) return email.Trim();
        return null;
    }

    public static string ResolveFullName(ApplicationUser? user, string fallback = "Unknown") =>
        user == null
            ? fallback
            : ResolveDisplayNameOrNull(user.FirstName, user.LastName, user.UserName, user.Email) ?? fallback;

    public static Notification JoinApprovedNotification(Room room, Guid approvedUserId) => new()
    {
        UserId = approvedUserId,
        Title = "Request Approved ✅",
        Message = $"Your request to join the room '{room.RoomTitle}' has been approved! You can enter now.",
        Type = NotificationType.RoomReminder,
        ReferenceId = room.Id,
        CreatedAt = DateTime.UtcNow,
        IsRead = false
    };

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
}
