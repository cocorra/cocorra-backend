using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.GenericRepository;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cocorra.DAL.Repository.RoomRepository
{
    public sealed record AdminRoomRow(Room Room, int ListenersCount)
    {
        public RoomCompletion State { get; init; }
        public double? Seconds { get; init; }
        public double? Percent { get; init; }
    }

    public sealed record RoomTemplateRow(
        Guid RoomId,
        string Title,
        string? Description,
        RoomCategory Category,
        int? CategoryId,
        int DurationHours,
        bool IsPrivate,
        DateTime CreatedAt);

    public sealed record AdminRoomHostRow(
        Guid HostId,
        string? FirstName,
        string? LastName,
        string? UserName,
        string? Email,
        int RoomCount);

    public sealed record ActiveSpeakerTurnRow(
        Guid RoomId,
        Guid UserId,
        int DefaultSpeakerDurationMinutes,
        int ExtraMinutesGranted,
        double TotalSpokenSeconds,
        DateTime LastUnmutedAt,
        string? FirstName,
        string? LastName,
        string? UserName,
        string? Email);

    public sealed record ExhaustedMutedSpeakerRow(Guid RoomId, Guid UserId);

    public sealed record EndSpeakerTurnRequest(
        Guid RoomId,
        Guid UserId,
        DateTime ExpectedLastUnmutedAt,
        int ExpectedExtraMinutesGranted,
        double SpokenSecondsToAdd);

    public sealed record MuteSpeakerTurnRequest(
        Guid RoomId,
        Guid UserId,
        DateTime ExpectedLastUnmutedAt,
        double SpokenSecondsToAdd);

    public sealed record UnmuteSpeakerTurnRequest(
        Guid RoomId,
        Guid UserId,
        int MinimumExtraMinutesGranted,
        double ExpectedTotalSpokenSeconds,
        DateTime UnmutedAtUtc);

    public sealed record GrantExtraTimeRequest(
        Guid RoomId,
        Guid UserId,
        int MinutesToAdd,
        bool ExpectedIsMuted);

    public sealed record SpeakerTurnStateRow(
        RoomStatus RoomStatus,
        int DefaultSpeakerDurationMinutes,
        ParticipantStatus ParticipantStatus,
        bool IsOnStage,
        bool IsMuted,
        int ExtraMinutesGranted,
        double TotalSpokenSeconds,
        DateTime? LastUnmutedAt);

    public interface IRoomRepository : IGenericRepositoryAsync<Room>
    {
        // 1. دوال القراءة (Read)
        Task<RoomParticipant?> GetParticipantAsync(Guid roomId, Guid userId);
        Task<List<RoomParticipant>> GetRoomParticipantsAsync(Guid roomId);
        Task<List<RoomParticipant>> GetStageSpeakersAsync(Guid roomId);

        // 2. النواقص: دوال التعديل الخاصة بالمشاركين (Write)
        Task AddParticipantAsync(RoomParticipant participant);
        Task UpdateParticipantAsync(RoomParticipant participant);
        Task ResetParticipantStageStateAsync(RoomParticipant participant);
        Task RemoveParticipantAsync(RoomParticipant participant);
        Task<List<RoomReminder>> GetRemindersByRoomIdAsync(Guid roomId);
        Task RemoveRemindersAsync(IEnumerable<RoomReminder> reminders);
        Task AddNotificationsAsync(IEnumerable<Notification> notifications);

        /// <summary>
        /// Live and Scheduled rooms for the feed. Private rooms hidden from the feed are still
        /// returned to their own host.
        /// </summary>
        Task<List<Room>> GetActiveRoomsAsync(Guid viewerId, RoomCategory? categoryId = null, int pageNumber = 1, int pageSize = 20, int? roomCategoryId = null);

        /// <summary>Untracked, with Host loaded.</summary>
        Task<Room?> GetByInviteTokenAsync(string inviteToken);

        /// <summary>
        /// Sets a private room's token only if it still equals <paramref name="expectedToken"/>
        /// (null meaning "has none yet"), so of two concurrent rotations exactly one wins.
        /// Bypasses the change tracker: a tracked copy of the room keeps its old token.
        /// </summary>
        Task<bool> TryReplaceInviteTokenAsync(Guid roomId, string? expectedToken, string newToken);

        /// <summary>
        /// Moves a participant from <paramref name="from"/> to <paramref name="to"/> only if it is
        /// still in <paramref name="from"/>, so of two concurrent decisions exactly one applies.
        /// Bypasses the change tracker.
        /// </summary>
        Task<bool> TryChangeParticipantStatusAsync(Guid roomId, Guid userId, ParticipantStatus from, ParticipantStatus to);

        /// <summary>
        /// The host's <paramref name="maxRecentRows"/> newest rooms, plus their very first room
        /// when it is older than those.
        /// </summary>
        Task<List<RoomTemplateRow>> GetHostRoomTemplateRowsAsync(Guid hostId, bool? isPrivate, int maxRecentRows);
        Task<RoomReminder?> GetRoomReminderAsync(Guid roomId, Guid userId);
        Task<int> GetRoomRemindersCountAsync(Guid roomId);
        Task AddRoomReminderAsync(RoomReminder reminder);
        Task RemoveRoomReminderAsync(RoomReminder reminder);

        Task<(int TotalCount, List<AdminRoomRow> Items)> GetAdminRoomsPageAsync(AdminRoomListQuery query);
        Task<List<AdminRoomHostRow>> GetAdminRoomHostsAsync(AdminRoomScope scope);

        /// <summary>
        /// Live rooms whose host has been absent since before <paramref name="disconnectedBefore"/> — the
        /// grace window has expired and the session should be closed. Ordered oldest first so
        /// a backlog after a restart is cleared in the order the rooms were abandoned.
        /// </summary>
        Task<List<Room>> GetRoomsWithExpiredHostGraceAsync(DateTime disconnectedBefore);

        /// <summary>
        /// Whether that is still true for one room, read from the database and not from the
        /// tracked entity, which can be older than the host's return.
        /// </summary>
        Task<bool> IsHostGraceExpiredAsync(Guid roomId, DateTime disconnectedBefore);

        /// <summary>
        /// Live rooms that went live before <paramref name="wentLiveBefore"/>, oldest first.
        ///
        /// <para>
        /// A prefilter, not the answer: each room's real deadline depends on its own
        /// DurationHours, so the caller passes the cutoff for the <i>shortest</i> bookable
        /// duration and applies the per-room deadline itself. Deliberately a plain comparison
        /// with no date arithmetic in the query — the arithmetic would have to be translated by
        /// every provider, including the SQLite used in tests.
        /// </para>
        ///
        /// <para>
        /// Rooms with a null WentLiveAt are excluded; see Room.WentLiveAt for why those are
        /// exempt rather than backfilled.
        /// </para>
        /// </summary>
        Task<List<Room>> GetLiveRoomsStartedBeforeAsync(DateTime wentLiveBefore);

        Task<List<ActiveSpeakerTurnRow>> GetActiveUnmutedStageSpeakersAsync(CancellationToken ct = default);

        Task<bool> TryEndExhaustedSpeakerTurnAsync(EndSpeakerTurnRequest request, CancellationToken ct = default);

        Task<bool> TrySelfMuteSpeakerTurnAsync(MuteSpeakerTurnRequest request, CancellationToken ct = default);

        Task<bool> TryUnmuteSpeakerTurnAsync(UnmuteSpeakerTurnRequest request, CancellationToken ct = default);

        Task<SpeakerTurnStateRow?> GetFreshSpeakerTurnStateAsync(Guid roomId, Guid userId, CancellationToken ct = default);

        Task<int?> TryGrantExtraTimeAsync(GrantExtraTimeRequest request, CancellationToken ct = default);

        Task<List<ExhaustedMutedSpeakerRow>> GetExhaustedMutedStageSpeakersAsync(CancellationToken ct = default);
    }
}