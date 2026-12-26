namespace Cocorra.DAL.DTOS.RoomDto;

/// <summary>
/// One participant's MBTI for room staff, fetched after a UserJoined broadcast, which goes to
/// the whole room and so cannot carry it. Mbti is a four-letter type such as "INTJ", or null.
/// </summary>
public class ParticipantMbtiDto
{
    public Guid UserId { get; set; }
    public string? Mbti { get; set; }
}
