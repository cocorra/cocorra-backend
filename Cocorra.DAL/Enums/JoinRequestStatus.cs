namespace Cocorra.DAL.Enums;

/// <summary>Where the caller stands at a private room's door.</summary>
public enum JoinRequestStatus
{
    None,
    Pending,
    Approved,
    Rejected,
    Kicked
}
