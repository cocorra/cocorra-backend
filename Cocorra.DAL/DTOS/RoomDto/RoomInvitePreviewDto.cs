using System;
using Cocorra.DAL.Enums;

namespace Cocorra.DAL.DTOS.RoomDto;

/// <summary>Room card shown when a private-room link is opened. Carries no participants and no token.</summary>
public class RoomInvitePreviewDto
{
    public Guid RoomId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public RoomCategory Category { get; set; }
    public string CategoryName { get; set; } = string.Empty;
    public int CategoryId { get; set; }
    public string CategoryNameAr { get; set; } = string.Empty;
    public string CategoryNameEn { get; set; } = string.Empty;
    public Guid HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string? CoverImageUrl { get; set; }
    public RoomStatus Status { get; set; }
    public DateTime ScheduledAt { get; set; }
    public int DurationHours { get; set; }
    public bool IsPrivate { get; set; }

    /// <summary>When true, joining with this link puts the caller in the host's waiting room.</summary>
    public bool RequireHostApproval { get; set; }
}
