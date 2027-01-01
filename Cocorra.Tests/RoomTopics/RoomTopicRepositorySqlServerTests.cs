using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomTopicRepository;
using Cocorra.Tests.Helpers;

namespace Cocorra.Tests.RoomTopics;

/// <summary>The recent-titles query on the engine production runs, where SQLite can hide a translation failure.</summary>
public sealed class RoomTopicRepositorySqlServerTests : IClassFixture<HostFirstEntrySqlServerTests.SqlServerDatabase>
{
    private static readonly DateTime Now = new(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);
    private readonly HostFirstEntrySqlServerTests.SqlServerDatabase _database;

    public RoomTopicRepositorySqlServerTests(HostFirstEntrySqlServerTests.SqlServerDatabase database) => _database = database;

    [LocalDbFact]
    public async Task NewestHostedPublicRooms_WithinTheLimit()
    {
        await _database.ResetAsync();
        await using var db = _database.CreateContext();
        var host = AddUser(db);
        var guest = AddUser(db);
        AddRoom(db, host, guest, "Older", startedAt: Now.AddDays(-3));
        AddRoom(db, host, guest, "Newest", startedAt: Now.AddDays(-1));
        AddRoom(db, host, guest, "No recorded start", startedAt: null, plannedFor: Now.AddDays(-2));
        AddRoom(db, host, guest, "Secret", startedAt: Now, isPrivate: true);
        AddRoom(db, host, guest, "Only knocked", startedAt: Now, guestStatus: ParticipantStatus.PendingApproval);
        AddRoom(db, host, host, "Host alone", startedAt: Now);
        AddRoom(db, host, guest, "Cancelled", startedAt: Now, status: RoomStatus.Cancelled);
        await db.SaveChangesAsync();
        var repository = new RoomTopicRepository(db);

        var all = await repository.GetRecentlyHostedAsync(50);
        var firstTwo = await repository.GetRecentlyHostedAsync(2);

        Assert.Equal(["Newest", "No recorded start", "Older"], all.Select(r => r.Title));
        Assert.Equal(Now.AddDays(-2), all[1].HostedAt);
        Assert.Equal(["Newest", "No recorded start"], firstTwo.Select(r => r.Title));
    }

    private static ApplicationUser AddUser(AppDbContext db)
    {
        var id = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = id, UserName = $"{id:N}", Email = $"{id:N}@cocorra.test", FirstName = "Test", LastName = "User",
            Status = UserStatus.Active
        };
        db.Users.Add(user);
        return user;
    }

    private static void AddRoom(
        AppDbContext db,
        ApplicationUser host,
        ApplicationUser participant,
        string title,
        DateTime? startedAt,
        DateTime? plannedFor = null,
        bool isPrivate = false,
        RoomStatus status = RoomStatus.Ended,
        ParticipantStatus guestStatus = ParticipantStatus.Left)
    {
        var room = new Room
        {
            Id = Guid.NewGuid(), HostId = host.Id, RoomTitle = title, IsPrivate = isPrivate, Status = status,
            Category = RoomCategory.Others, StartDate = plannedFor ?? Now.AddDays(-30), ActualStartedAtUtc = startedAt
        };
        db.Rooms.Add(room);
        db.RoomParticipants.Add(new RoomParticipant { RoomId = room.Id, UserId = participant.Id, Status = guestStatus });
    }
}
