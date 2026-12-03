using System;

namespace Cocorra.DAL.DTOS.RoomDto;

/// <summary>Only ever returned to the room's host or an Admin.</summary>
public class RoomShareLinkDto
{
    public Guid RoomId { get; set; }
    public string InviteToken { get; set; } = string.Empty;
    public string ShareUrl { get; set; } = string.Empty;
}
