using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;

namespace Cocorra.DAL.Repository.RoomRepository;

internal sealed class Broadcast
{
    private const double CompletionThresholdRatio = 0.75;
    private const int DroppedThresholdMinutes = 5;

    public required Room Room { get; init; }
    public int EffectiveCategoryId { get; init; }
    public RoomCompletion State { get; init; }
    public double? Seconds { get; init; }
    public double? Percent { get; init; }

    public static IQueryable<Broadcast> Measure(IQueryable<Room> rooms, DateTime now) =>
        from entry in rooms.WithEffectiveCategory()
        let room = entry.Room
        let start = room.ActualStartedAtUtc
        let end = room.Status == RoomStatus.Live ? now : room.ActualEndedAtUtc
        let booked = room.InitialBookedDurationMinutes
        let tracked = start != null && end != null && end >= start && booked != null && booked > 0
        let seconds = tracked
            ? (DateOnly.FromDateTime(end!.Value).DayNumber - DateOnly.FromDateTime(start!.Value).DayNumber) * 86400.0
              + (end.Value.Hour - start.Value.Hour) * 3600
              + (end.Value.Minute - start.Value.Minute) * 60
              + end.Value.Second - start.Value.Second
              + (end.Value.Millisecond - start.Value.Millisecond) / 1000.0
            : (double?)null
        select new Broadcast
        {
            Room = room,
            EffectiveCategoryId = entry.EffectiveCategoryId,
            Seconds = seconds,
            Percent = tracked ? seconds * 100 / (booked * 60.0) : null,
            State = room.Status == RoomStatus.Scheduled ||
                    (start == null && room.WentLiveAt == null && end == null && booked > 0 && room.Status != RoomStatus.Live)
                ? RoomCompletion.NeverWentLive
                : !tracked ? RoomCompletion.Untracked
                : end >= start!.Value.AddSeconds(booked!.Value * (60 * CompletionThresholdRatio)) ? RoomCompletion.Completed
                : room.Status == RoomStatus.Live ? RoomCompletion.InProgress
                : end < start.Value.AddMinutes(DroppedThresholdMinutes) ? RoomCompletion.Dropped
                : RoomCompletion.Partial
        };
}
