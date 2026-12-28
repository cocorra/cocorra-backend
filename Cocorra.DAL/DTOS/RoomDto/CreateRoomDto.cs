using System.ComponentModel.DataAnnotations;
using Cocorra.DAL.Enums;

namespace Cocorra.DAL.DTOS.RoomDto;

public class CreateRoomDto
{
    [Required]
    [MaxLength(100)]
    public string RoomTitle { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>
    /// Planned start as an instant with an offset ("Z" or "+02:00"); offset-less values are
    /// rejected. Omitted or in the past, the room goes live immediately.
    /// </summary>
    public DateTime? ScheduledStartDate { get; set; }

    /// <summary>
    /// Room duration in hours. Only 2 or 3 are accepted.
    /// </summary>
    [Required]
    public int DurationHours { get; set; } = 2;

    /// <summary>Link-only room: non-hosts need the invite token to join.</summary>
    public bool IsPrivate { get; set; } = false;

    /// <summary>Private rooms only: false hides the room from the public feed. Ignored for public rooms.</summary>
    public bool ShowInPublicFeed { get; set; } = true;

    /// <summary>Private rooms only: link holders wait for the host to admit them. Omitted means true.</summary>
    public bool? RequireHostApproval { get; set; }
    public int TotalCapacity { get; set; } = 50;
    public int StageCapacity { get; set; } = 5;
    public int DefaultSpeakerDurationMinutes { get; set; } = 5;
    public RoomSelectionMode SelectionMode { get; set; } = RoomSelectionMode.Manual_CoachDecision;

    public RoomCategory? Category { get; set; }

    public int? CategoryId { get; set; }
}