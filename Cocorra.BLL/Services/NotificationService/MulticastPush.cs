using System;
using System.Collections.Generic;

namespace Cocorra.BLL.Services.NotificationService;

/// <summary>One push for many phones.</summary>
/// <param name="Picture">Shown by the Android tray next to the text, also while the app is closed.</param>
public record MulticastPush(
    string Title,
    string Body,
    Dictionary<string, string>? Data = null,
    Uri? Picture = null);
