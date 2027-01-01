using Cocorra.DAL.Enums;

namespace Cocorra.DAL.DTOS.RoomDto;

/// <summary>A title another room used recently, ready to prefill the create-room form. Never names its host.</summary>
public class RecentRoomTopicDto
{
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public RoomCategory Category { get; set; }
    public string CategoryName { get; set; } = string.Empty;
    public int CategoryId { get; set; }
    public string CategoryNameAr { get; set; } = string.Empty;
    public string CategoryNameEn { get; set; } = string.Empty;
    public DateTime LastHostedAt { get; set; }
}
