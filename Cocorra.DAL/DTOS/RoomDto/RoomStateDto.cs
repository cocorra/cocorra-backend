using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Cocorra.DAL.Enums;

namespace Cocorra.DAL.DTOS.RoomDto;

public class RoomStateDto
{
    public Guid RoomId { get; set; }
    public string RoomTitle { get; set; } = string.Empty;
    public Guid HostId { get; set; }
    public string HostName { get; set; } = string.Empty;
    public string? HostProfilePicture { get; set; }
    public int TotalCapacity { get; set; }
    public int StageCapacity { get; set; }
    public RoomCategory Category { get; set; }
    public string CategoryName { get; set; } = string.Empty;
    public int CategoryId { get; set; }
    public string CategoryNameAr { get; set; } = string.Empty;
    public string CategoryNameEn { get; set; } = string.Empty;
    public bool IsPrivate { get; set; }
    public bool RequireHostApproval { get; set; }
    public List<ParticipantStateDto> Participants { get; set; } = new List<ParticipantStateDto>();

    /// <summary>
    /// Indicates whether the requesting user is currently on stage (always true for the host).
    /// </summary>
    public bool IsOnStage { get; set; } = false;

    /// <summary>
    /// LiveKit JWT token for the requesting user to connect to the media server.
    /// </summary>
    public string? LiveKitToken { get; set; }

    /// <summary>
    /// The LiveKit server WebSocket URL.
    /// </summary>
    public string? LiveKitServerUrl { get; set; }

    /// <summary>
    /// Optional dynamic ICE / STUN / TURN servers configuration for WebRTC connectivity.
    /// </summary>
    [JsonPropertyName("iceServers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<IceServerDto>? IceServers { get; set; }
}
