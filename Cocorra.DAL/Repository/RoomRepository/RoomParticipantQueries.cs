using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;

namespace Cocorra.DAL.Repository.RoomRepository;

public static class RoomParticipantQueries
{
    /// <summary>
    /// People who got into someone else's room. A host has a row in her own room, and so does
    /// anyone who knocked on a private room, so a plain row count includes people who never
    /// entered as guests. One case cannot be told apart: ending a room turns an unanswered
    /// knock into <see cref="ParticipantStatus.Left"/>, the same as a guest who stayed.
    /// </summary>
    public static IQueryable<RoomParticipant> WhoEnteredAsGuests(this IQueryable<RoomParticipant> participants) =>
        participants.Where(p => p.UserId != p.Room!.HostId
                             && p.Status != ParticipantStatus.PendingApproval
                             && p.Status != ParticipantStatus.Rejected);

    /// <summary>
    /// Opened the microphone at least once. Read from the participant row because raw mic events
    /// are deleted after 180 days, which would empty every older week.
    /// </summary>
    public static IQueryable<RoomParticipant> WhoSpoke(this IQueryable<RoomParticipant> participants) =>
        participants.Where(p => p.TotalSpokenSeconds > 0);
}
