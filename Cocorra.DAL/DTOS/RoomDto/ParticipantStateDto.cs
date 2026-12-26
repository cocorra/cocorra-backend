using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Serialization;

namespace Cocorra.DAL.DTOS.RoomDto;

// Registered without a discriminator so a StaffParticipantStateDto serializes its extra
// property and nothing else changes on the wire. The base shape never carries mbti at all.
[JsonDerivedType(typeof(StaffParticipantStateDto))]
public class ParticipantStateDto
{
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? ProfilePicture { get; set; }
    public bool IsOnStage { get; set; }
    public bool IsMuted { get; set; }
    public bool IsHandRaised { get; set; }
    public DateTime JoinedAt { get; set; }
}

/// <summary>
/// Participant row sent only to room staff (the room's host, or an Admin, Coach or Moderator).
/// Ordinary users get <see cref="ParticipantStateDto"/>, so the mbti key is absent from their
/// response instead of merely null. For staff it is always written: a four-letter type such
/// as "INTJ", or null when the user has none on file.
/// </summary>
public class StaffParticipantStateDto : ParticipantStateDto
{
    public string? Mbti { get; set; }
}
