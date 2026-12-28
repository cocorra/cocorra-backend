using System;
using Cocorra.DAL.Enums;

namespace Cocorra.DAL.DTOS.RoomDto;

/// <summary>A reusable title/description template from rooms the caller hosted before.</summary>
public class RoomCreationSuggestionDto
{
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public RoomCategory Category { get; set; }
    public string CategoryName { get; set; } = string.Empty;
    public int CategoryId { get; set; }
    public string CategoryNameAr { get; set; } = string.Empty;
    public string CategoryNameEn { get; set; } = string.Empty;
    public int DurationHours { get; set; }
    public bool IsPrivate { get; set; }
    public DateTime FirstUsedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public int UseCount { get; set; }

    /// <summary>True for the template of the host's first room in the requested set; always listed first.</summary>
    public bool IsFirstRoom { get; set; }
}
