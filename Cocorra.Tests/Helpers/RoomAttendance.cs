using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Models.Analytics;

namespace Cocorra.Tests.Helpers;

/// <summary>Stored rooms and who came to them, for tests that count people. Call SaveChanges on the context after.</summary>
internal sealed class RoomAttendance(AppDbContext db)
{
    public ApplicationUser AddPerson()
    {
        var id = Guid.NewGuid();
        var person = new ApplicationUser
        {
            Id = id, UserName = $"{id:N}", Email = $"{id:N}@cocorra.test", FirstName = "Test", LastName = "Person"
        };
        db.Users.Add(person);
        return person;
    }

    public Room AddRoom(DateTime createdAt, ApplicationUser? host = null)
    {
        var room = new Room
        {
            Id = Guid.NewGuid(), HostId = (host ?? AddPerson()).Id, RoomTitle = "Session", Status = RoomStatus.Ended,
            Category = RoomCategory.Others, CreatedAt = createdAt, StartDate = createdAt
        };
        db.Rooms.Add(room);
        return room;
    }

    public void AddEntry(
        Room room,
        ApplicationUser person,
        DateTime joinedAt,
        double spokenSeconds = 0,
        ParticipantStatus status = ParticipantStatus.Left) =>
        db.RoomParticipants.Add(new RoomParticipant
        {
            RoomId = room.Id, UserId = person.Id, JoinedAt = joinedAt, TotalSpokenSeconds = spokenSeconds, Status = status
        });

    /// <summary>One room at <paramref name="at"/> with new guests, the first <paramref name="speakers"/> of whom spoke.</summary>
    public void AddFullRoom(DateTime at, int guests, int speakers = 0)
    {
        var room = AddRoom(at);
        for (var i = 0; i < guests; i++)
            AddEntry(room, AddPerson(), at, spokenSeconds: i < speakers ? 30 : 0);
    }

    /// <summary>
    /// Marks a day as measured. Its people counts are absurd on purpose, so a figure built from
    /// them instead of from the people themselves cannot pass.
    /// </summary>
    public void AddMeasuredDay(DateOnly date) =>
        db.DailyPlatformMetrics.Add(new DailyPlatformMetrics
        {
            Date = date, DistinctJoiningUsers = 1000, DistinctSpeakingUsers = 900, DistinctActiveHosts = 800
        });
}
