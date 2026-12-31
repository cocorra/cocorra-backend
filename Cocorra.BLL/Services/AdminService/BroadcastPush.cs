using System;
using System.Collections.Generic;
using System.Linq;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.Enums;

namespace Cocorra.BLL.Services.AdminService;

/// <summary>Turns the message of an admin into the push that the phones receive.</summary>
internal static class BroadcastPush
{
    internal const string KindKey = "kind";

    /// <summary>Folder in wwwroot with one picture per <see cref="BroadcastKind"/>.</summary>
    internal const string PictureFolder = "Push";

    internal static MulticastPush From(SendBroadcastNotificationDto broadcast, string? publicBaseUrl) => new(
        broadcast.Title,
        broadcast.Body,
        DataOf(broadcast),
        broadcast.Kind is { } kind ? PictureOf(kind, publicBaseUrl) : null);

    internal static string PictureFile(BroadcastKind kind) => $"{kind.ToString().ToLowerInvariant()}.jpg";

    /// <summary>The request may bring its own data, but never a kind that skipped the check.</summary>
    private static Dictionary<string, string>? DataOf(SendBroadcastNotificationDto broadcast)
    {
        if (broadcast.Data is null && broadcast.Kind is null)
            return null;

        var data = (broadcast.Data ?? [])
            .Where(entry => !entry.Key.Equals(KindKey, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(entry => entry.Key, entry => entry.Value);
        if (broadcast.Kind is { } kind)
            data[KindKey] = kind.ToString();
        return data;
    }

    /// <summary>FCM refuses the whole push when the address of its picture is not a public one.</summary>
    private static Uri? PictureOf(BroadcastKind kind, string? publicBaseUrl) =>
        Uri.TryCreate($"{publicBaseUrl?.TrimEnd('/')}/{PictureFolder}/{PictureFile(kind)}", UriKind.Absolute, out var picture)
        && picture.Scheme == Uri.UriSchemeHttps
            ? picture
            : null;
}
