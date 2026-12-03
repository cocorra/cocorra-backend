namespace Cocorra.DAL.DTOS.RoomDto;

/// <summary>Optional body of POST /Room/{id}/Join. Required only for private rooms.</summary>
public class JoinRoomRequestDto
{
    public string? InviteToken { get; set; }
}
