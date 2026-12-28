using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.RoomCategoryService;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RoomCategoryDto;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AnalyticsRepository;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.PrivateRooms;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Cocorra.Tests.RoomCategories;

public sealed class RoomCategoryAnalyticsTests : IDisposable
{
    private readonly SqliteTestHost _host = new();
    private readonly StaffActor _admin = new(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);

    public void Dispose() => _host.Dispose();

    private RoomCategoryService CreateCategoryService(AppDbContext db) => new(
        new RoomCategoryRepository(db),
        new AuditLogService(new AuditLogRepository(db), Mock.Of<IHttpContextAccessor>(), NullLogger<AuditLogService>.Instance),
        TimeProvider.System);

    private static ApplicationUser NewUser(string prefix)
    {
        var id = Guid.NewGuid();
        return new ApplicationUser
        {
            Id = id,
            UserName = $"{prefix}-{id:N}",
            Email = $"{prefix}-{id:N}@analytics.test",
            FirstName = prefix,
            LastName = "User",
            Status = UserStatus.Active,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
    }

    [Fact]
    public async Task AnalyticsQueries_GroupByEffectiveCategoryLabelWithCurrentEnglishNameAndExposeInactiveAndLegacyRows()
    {
        var t0 = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);
        int parentingId;
        int inactiveRetiredId;
        Guid parentingRoomId, retiredRoomId, renamedMhRoomId, nullZeroRoomId, null99RoomId;

        using (var scope = _host.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var catService = CreateCategoryService(db);

            // Rename built-in Mental Health (2) -> Mental Wellness; add active custom (Parenting) and inactive custom (Retired Topic).
            Assert.True((await catService.UpdateAsync(
                RoomCategoryRules.MentalHealthId,
                new UpdateRoomCategoryDto { NameAr = "العافية النفسية", NameEn = "Mental Wellness", SortOrder = 2, IsActive = true },
                _admin)).Succeeded);

            var parenting = await catService.CreateAsync(new CreateRoomCategoryDto { NameAr = "التربية", NameEn = "Parenting" }, _admin);
            Assert.True(parenting.Succeeded);
            parentingId = parenting.Data!.Id;

            var retired = await catService.CreateAsync(new CreateRoomCategoryDto { NameAr = "موضوع قديم", NameEn = "Retired Topic" }, _admin);
            Assert.True(retired.Succeeded);
            inactiveRetiredId = retired.Data!.Id;
            Assert.True((await catService.UpdateAsync(
                inactiveRetiredId,
                new UpdateRoomCategoryDto { NameAr = "موضوع قديم", NameEn = "Retired Topic", SortOrder = 5, IsActive = false },
                _admin)).Succeeded);

            var host = NewUser("host");
            var reporter = NewUser("reporter");
            var listeners = Enumerable.Range(0, 6).Select(i => NewUser($"u{i}")).ToArray();
            db.Users.AddRange(new[] { host, reporter }.Concat(listeners));

            parentingRoomId = Guid.NewGuid();
            retiredRoomId = Guid.NewGuid();
            renamedMhRoomId = Guid.NewGuid();
            nullZeroRoomId = Guid.NewGuid();
            null99RoomId = Guid.NewGuid();

            db.Rooms.AddRange(
                new Room { Id = parentingRoomId, HostId = host.Id, RoomTitle = "Parenting Talk", Category = RoomCategory.Others, CategoryId = parentingId, Status = RoomStatus.Live, CreatedAt = t0, StartDate = t0 },
                new Room { Id = retiredRoomId, HostId = host.Id, RoomTitle = "Retired Talk", Category = RoomCategory.Others, CategoryId = inactiveRetiredId, Status = RoomStatus.Ended, CreatedAt = t0.AddHours(1), StartDate = t0.AddHours(1) },
                new Room { Id = renamedMhRoomId, HostId = host.Id, RoomTitle = "Wellness Talk", Category = RoomCategory.MentalHealth, CategoryId = null, Status = RoomStatus.Live, CreatedAt = t0.AddHours(2), StartDate = t0.AddHours(2) },
                new Room { Id = nullZeroRoomId, HostId = host.Id, RoomTitle = "Legacy Zero", Category = (RoomCategory)0, CategoryId = null, Status = RoomStatus.Ended, CreatedAt = t0.AddHours(3), StartDate = t0.AddHours(3) },
                new Room { Id = null99RoomId, HostId = host.Id, RoomTitle = "Legacy 99", Category = (RoomCategory)99, CategoryId = null, Status = RoomStatus.Ended, CreatedAt = t0.AddHours(4), StartDate = t0.AddHours(4) });

            // Non-host joins: Parenting = 2, Retired = 1, Wellness = 2, Legacy Zero (Others) = 1. Relationships has 0 joins.
            db.RoomParticipants.AddRange(
                new RoomParticipant { RoomId = parentingRoomId, UserId = host.Id, JoinedAt = t0.AddMinutes(5) }, // host excluded from exposure
                new RoomParticipant { RoomId = parentingRoomId, UserId = listeners[0].Id, JoinedAt = t0.AddMinutes(10) },
                new RoomParticipant { RoomId = parentingRoomId, UserId = listeners[1].Id, JoinedAt = t0.AddMinutes(11) },
                new RoomParticipant { RoomId = retiredRoomId, UserId = listeners[2].Id, JoinedAt = t0.AddHours(1).AddMinutes(10) },
                new RoomParticipant { RoomId = renamedMhRoomId, UserId = listeners[3].Id, JoinedAt = t0.AddHours(2).AddMinutes(10) },
                new RoomParticipant { RoomId = renamedMhRoomId, UserId = listeners[4].Id, JoinedAt = t0.AddHours(2).AddMinutes(11) },
                new RoomParticipant { RoomId = nullZeroRoomId, UserId = listeners[5].Id, JoinedAt = t0.AddHours(3).AddMinutes(10) });

            // Reports: 2 in Retired (spike in inactive custom!), 1 in Parenting, 1 in Legacy Zero (Others), 1 without room context.
            db.Reports.AddRange(
                new Report { Id = Guid.NewGuid(), ReporterId = reporter.Id, ReportedRoomId = retiredRoomId, Description = "r1", CreatedAt = t0.AddHours(1).AddMinutes(20) },
                new Report { Id = Guid.NewGuid(), ReporterId = reporter.Id, ReportedRoomId = retiredRoomId, Description = "r2", CreatedAt = t0.AddHours(1).AddMinutes(25) },
                new Report { Id = Guid.NewGuid(), ReporterId = reporter.Id, ReportedRoomId = parentingRoomId, Description = "r3", CreatedAt = t0.AddMinutes(20) },
                new Report { Id = Guid.NewGuid(), ReporterId = reporter.Id, ReportedRoomId = nullZeroRoomId, Description = "r4", CreatedAt = t0.AddHours(3).AddMinutes(20) },
                new Report { Id = Guid.NewGuid(), ReporterId = reporter.Id, ReportedRoomId = null, Description = "no room", CreatedAt = t0.AddHours(3).AddMinutes(30) });

            // RoomJoined events for GetMostActiveRoomsAsync
            db.UserEvents.AddRange(
                new UserEvent { EventId = Guid.NewGuid(), EventType = EventTypes.RoomJoined, UserId = listeners[0].Id, RoomId = parentingRoomId, OccurredAtUtc = t0.AddMinutes(10) },
                new UserEvent { EventId = Guid.NewGuid(), EventType = EventTypes.RoomJoined, UserId = listeners[1].Id, RoomId = parentingRoomId, OccurredAtUtc = t0.AddMinutes(11) },
                new UserEvent { EventId = Guid.NewGuid(), EventType = EventTypes.RoomJoined, UserId = listeners[2].Id, RoomId = parentingRoomId, OccurredAtUtc = t0.AddMinutes(12) },
                new UserEvent { EventId = Guid.NewGuid(), EventType = EventTypes.RoomJoined, UserId = listeners[3].Id, RoomId = renamedMhRoomId, OccurredAtUtc = t0.AddHours(2).AddMinutes(10) },
                new UserEvent { EventId = Guid.NewGuid(), EventType = EventTypes.RoomJoined, UserId = listeners[4].Id, RoomId = renamedMhRoomId, OccurredAtUtc = t0.AddHours(2).AddMinutes(11) },
                new UserEvent { EventId = Guid.NewGuid(), EventType = EventTypes.RoomJoined, UserId = listeners[5].Id, RoomId = nullZeroRoomId, OccurredAtUtc = t0.AddHours(3).AddMinutes(10) });

            await db.SaveChangesAsync();
        }

        using (var scope = _host.CreateScope())
        {
            var repo = new AnalyticsRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            var from = t0.AddDays(-1);
            var to = t0.AddDays(1);

            // 1. GetRoomAnalyticsAsync
            var roomAnalytics = await repo.GetRoomAnalyticsAsync(from, to);
            Assert.Equal(5, roomAnalytics.TotalRooms);
            var breakdown = roomAnalytics.RoomsByCategory.ToDictionary(c => c.Category);
            Assert.Equal(new HashSet<string> { "Others", "Parenting", "Retired Topic", "Mental Wellness" }, breakdown.Keys.ToHashSet());
            Assert.Equal(2, breakdown["Others"].Count);
            Assert.Equal(1, breakdown["Parenting"].Count);
            Assert.Equal(1, breakdown["Retired Topic"].Count);
            Assert.Equal(1, breakdown["Mental Wellness"].Count);

            var topRooms = roomAnalytics.TopRooms.ToDictionary(r => r.RoomId);
            Assert.Equal("Parenting", topRooms[parentingRoomId].Category);
            Assert.Equal("Retired Topic", topRooms[retiredRoomId].Category);
            Assert.Equal("Mental Wellness", topRooms[renamedMhRoomId].Category);
            Assert.Equal("Others", topRooms[nullZeroRoomId].Category);
            Assert.Equal("Others", topRooms[null99RoomId].Category);

            // 2. GetMostActiveRoomsAsync
            var mostActive = await repo.GetMostActiveRoomsAsync(from, to);
            Assert.Equal(3, mostActive.Count);
            Assert.Equal((parentingRoomId, "Parenting", 3), (mostActive[0].RoomId, mostActive[0].Category, mostActive[0].JoinEvents));
            Assert.Equal((renamedMhRoomId, "Mental Wellness", 2), (mostActive[1].RoomId, mostActive[1].Category, mostActive[1].JoinEvents));
            Assert.Equal((nullZeroRoomId, "Others", 1), (mostActive[2].RoomId, mostActive[2].Category, mostActive[2].JoinEvents));

            // 3. GetReportRateByCategoryAsync
            var reportRate = await repo.GetReportRateByCategoryAsync(from, to);
            Assert.Equal(5, reportRate.TotalReports);
            Assert.Equal(1, reportRate.ReportsWithoutRoomContext);

            // Must include all 5 categories in the table, including inactive Retired Topic and zero-join Relationships.
            var rateByCat = reportRate.Categories.ToDictionary(c => c.Category);
            Assert.Equal(
                new HashSet<string> { "Relationships", "Mental Wellness", "Others", "Parenting", "Retired Topic" },
                rateByCat.Keys.ToHashSet());

            // Inactive custom category is NOT pooled into Others: spike (2 reports / 1 join = 2000) stands out at the top.
            Assert.Equal("Retired Topic", reportRate.Categories.First().Category);
            Assert.Equal((2, 1, 1, 2000.0), (rateByCat["Retired Topic"].ReportCount, rateByCat["Retired Topic"].RoomJoins, rateByCat["Retired Topic"].RoomsInCategory, rateByCat["Retired Topic"].ReportsPer1000Joins));
            Assert.Equal((1, 1, 2, 1000.0), (rateByCat["Others"].ReportCount, rateByCat["Others"].RoomJoins, rateByCat["Others"].RoomsInCategory, rateByCat["Others"].ReportsPer1000Joins));
            Assert.Equal((1, 2, 1, 500.0), (rateByCat["Parenting"].ReportCount, rateByCat["Parenting"].RoomJoins, rateByCat["Parenting"].RoomsInCategory, rateByCat["Parenting"].ReportsPer1000Joins));
            Assert.Equal((0, 2, 1, 0.0), (rateByCat["Mental Wellness"].ReportCount, rateByCat["Mental Wellness"].RoomJoins, rateByCat["Mental Wellness"].RoomsInCategory, rateByCat["Mental Wellness"].ReportsPer1000Joins));
            Assert.Equal((0, 0, 0), (rateByCat["Relationships"].ReportCount, rateByCat["Relationships"].RoomJoins, rateByCat["Relationships"].RoomsInCategory));
            Assert.Null(rateByCat["Relationships"].ReportsPer1000Joins);
        }
    }

    [Fact]
    public async Task RoomLifecycleEvents_EmitCategoryIdBesideUnchangedCategoryAcrossCreateStartAndEnd()
    {
        using var roomHost = new PrivateRoomTestHost();
        var recorded = new List<(string EventType, string PayloadJson)>();

        roomHost.EventTrackerMock.SetupGet(e => e.NewEventEmissionEnabled).Returns(true);
        roomHost.EventTrackerMock
            .Setup(e => e.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((type, _, props) =>
                recorded.Add((type, JsonSerializer.Serialize(props))));
        roomHost.EventTrackerMock
            .Setup(e => e.Track(
                It.IsAny<string>(),
                It.IsAny<Guid?>(),
                It.IsAny<object?>(),
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<byte>()))
            .Callback<string, Guid?, object?, string?, Guid?, Guid?, byte>((type, _, props, _, _, _, _) =>
                recorded.Add((type, JsonSerializer.Serialize(props))));

        var host = await roomHost.CreateUserAsync(AppRoles.Coach, "Event", "Host");

        var customId = 0;
        await roomHost.WithDbAsync(async db =>
        {
            var created = await CreateCategoryService(db).CreateAsync(
                new CreateRoomCategoryDto { NameAr = "التربية", NameEn = "Parenting" }, _admin);
            Assert.True(created.Succeeded);
            customId = created.Data!.Id;
        });

        // 1. Created directly live (RoomCreated + RoomWentLive path 1: created_live)
        var liveCreate = await roomHost.WithRoomServiceAsync(s => s.CreateRoomAsync(
            new CreateRoomDto { RoomTitle = "Live Custom", DurationHours = 2, CategoryId = customId },
            host.Id));
        Assert.True(liveCreate.Succeeded);

        // 2. Scheduled then started (RoomCreated + RoomWentLive path 2: scheduled_started + RoomEnded)
        var scheduledCreate = await roomHost.WithRoomServiceAsync(s => s.CreateRoomAsync(
            new CreateRoomDto
            {
                RoomTitle = "Scheduled Custom",
                DurationHours = 2,
                CategoryId = customId,
                ScheduledStartDate = DateTime.UtcNow.AddHours(2)
            },
            host.Id));
        Assert.True(scheduledCreate.Succeeded);

        Assert.True((await roomHost.WithRoomServiceAsync(s => s.StartScheduledRoomAsync(scheduledCreate.Data, host.Id))).Succeeded);
        Assert.True((await roomHost.WithRoomServiceAsync(s => s.EndRoomAsync(scheduledCreate.Data, host.Id))).Succeeded);

        // 3. Legacy room with NULL CategoryId and Category = 0 ended -> categoryId = 3
        var legacyZeroRoom = new Room
        {
            Id = Guid.NewGuid(),
            HostId = host.Id,
            RoomTitle = "Legacy Zero Ended",
            Category = (RoomCategory)0,
            CategoryId = null,
            Status = RoomStatus.Live,
            DurationHours = 2,
            StartDate = DateTime.UtcNow.AddMinutes(-10),
            WentLiveAt = DateTime.UtcNow.AddMinutes(-10),
            CreatedAt = DateTime.UtcNow.AddMinutes(-10)
        };
        await roomHost.WithDbAsync(async db =>
        {
            db.Rooms.Add(legacyZeroRoom);
            await db.SaveChangesAsync();
        });
        Assert.True((await roomHost.WithRoomServiceAsync(s => s.EndRoomAsync(legacyZeroRoom.Id, host.Id))).Succeeded);

        // Assert RoomCreated (first live create)
        var createdEvents = recorded.Where(e => e.EventType == EventTypes.RoomCreated).ToList();
        Assert.Equal(2, createdEvents.Count);
        foreach (var ev in createdEvents)
        {
            using var doc = JsonDocument.Parse(ev.PayloadJson);
            Assert.Equal("Others", doc.RootElement.GetProperty("category").GetString());
            Assert.Equal(customId, doc.RootElement.GetProperty("categoryId").GetInt32());
        }

        // Assert RoomWentLive (both start paths)
        var wentLiveEvents = recorded.Where(e => e.EventType == EventTypes.RoomWentLive).ToList();
        Assert.Equal(2, wentLiveEvents.Count);
        using (var path1 = JsonDocument.Parse(wentLiveEvents[0].PayloadJson))
        {
            Assert.Equal("created_live", path1.RootElement.GetProperty("startPath").GetString());
            Assert.Equal("Others", path1.RootElement.GetProperty("category").GetString());
            Assert.Equal(customId, path1.RootElement.GetProperty("categoryId").GetInt32());
        }
        using (var path2 = JsonDocument.Parse(wentLiveEvents[1].PayloadJson))
        {
            Assert.Equal("scheduled_started", path2.RootElement.GetProperty("startPath").GetString());
            Assert.Equal("Others", path2.RootElement.GetProperty("category").GetString());
            Assert.Equal(customId, path2.RootElement.GetProperty("categoryId").GetInt32());
        }

        // Assert RoomEnded (custom category + legacy NULL/0 room)
        var endedEvents = recorded.Where(e => e.EventType == EventTypes.RoomEnded).ToList();
        Assert.Equal(2, endedEvents.Count);
        using (var customEnded = JsonDocument.Parse(endedEvents[0].PayloadJson))
        {
            Assert.Equal("Others", customEnded.RootElement.GetProperty("category").GetString());
            Assert.Equal(customId, customEnded.RootElement.GetProperty("categoryId").GetInt32());
        }
        using (var legacyEnded = JsonDocument.Parse(endedEvents[1].PayloadJson))
        {
            Assert.Equal("0", legacyEnded.RootElement.GetProperty("category").GetString());
            Assert.Equal(RoomCategoryRules.OthersId, legacyEnded.RootElement.GetProperty("categoryId").GetInt32());
        }
    }
}
