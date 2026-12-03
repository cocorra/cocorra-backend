using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Cocorra.DAL.Enums;

namespace Cocorra.DAL.DTOS.RoomDto;

public class RoomJoinRequestDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? ProfilePicture { get; set; }
    public DateTime RequestedAt { get; set; }
}

public class JoinRequestStatusDto
{
    public Guid RoomId { get; set; }
    public Guid UserId { get; set; }
    public JoinRequestStatus Status { get; set; }
    public bool IsPrivate { get; set; }
    public bool RequireHostApproval { get; set; }
}

public class RespondJoinRequestDto
{
    [Required]
    public bool? Approve { get; set; }
}

public class SetHostApprovalDto
{
    [Required]
    public bool? RequireHostApproval { get; set; }
}

public class AdmittedJoinRequestsDto
{
    public Guid RoomId { get; set; }
    public bool RequireHostApproval { get; set; }
    public IReadOnlyList<Guid> AdmittedUserIds { get; set; } = Array.Empty<Guid>();
}
