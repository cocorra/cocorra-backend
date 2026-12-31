using Cocorra.BLL.Base;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Cocorra.Tests;

public sealed class HostFirstEntrySqlServerTests : IClassFixture<HostFirstEntrySqlServerTests.SqlServerDatabase>
{
    private readonly SqlServerDatabase _database;

    public HostFirstEntrySqlServerTests(SqlServerDatabase database) => _database = database;

    [LocalDbFact]
    public async Task StartScheduledRoom_WhilePushBlocked_PersistsLiveStampAndHostRowBeforeWaiting()
    {
        var (roomId, hostId, reminderUser) = await SeedStartableScheduledRoomAsync();
        var userManager = TestIdentityHelper.CreateMockUserManager();
        userManager.Setup(m => m.FindByIdAsync(reminderUser.Id.ToString())).ReturnsAsync(reminderUser);
        var (push, pushStarted, release) = BlockPush();
        await using var startDb = _database.CreateContext();
        var service = CreateService(startDb, push: push, userManager: userManager);

        var startTask = service.StartScheduledRoomAsync(roomId, hostId);
        await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using var checkDb = _database.CreateContext();
            var storedRoom = await checkDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
            Assert.Equal(RoomStatus.Live, storedRoom.Status);
            Assert.NotNull(storedRoom.WentLiveAt);
            Assert.NotNull(storedRoom.HostDisconnectedAt);
            Assert.InRange(
                (storedRoom.HostDisconnectedAt.Value - storedRoom.WentLiveAt.Value).TotalSeconds,
                208,
                212);

            var hostRows = await checkDb.RoomParticipants.AsNoTracking()
                .Where(p => p.RoomId == roomId && p.UserId == hostId)
                .ToListAsync();
            var hostParticipant = Assert.Single(hostRows);
            Assert.Equal(ParticipantStatus.Active, hostParticipant.Status);
            Assert.True(hostParticipant.IsOnStage);
            Assert.Equal(1, await checkDb.RoomParticipants.AsNoTracking().CountAsync(p => p.RoomId == roomId));
        }
        finally
        {
            release.SetResult();
        }

        var result = await startTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(result.Succeeded, result.Message);
    }

    [LocalDbFact]
    public async Task StartScheduledRoom_HostJoinsWhilePushBlocked_StartStillSucceedsWithOneHostRow()
    {
        var (roomId, hostId, reminderUser) = await SeedStartableScheduledRoomAsync();
        var userManager = TestIdentityHelper.CreateMockUserManager();
        userManager.Setup(m => m.FindByIdAsync(reminderUser.Id.ToString())).ReturnsAsync(reminderUser);
        var (push, pushStarted, release) = BlockPush();
        await using var startDb = _database.CreateContext();
        var service = CreateService(startDb, push: push, userManager: userManager);

        var startTask = service.StartScheduledRoomAsync(roomId, hostId);
        await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using var joinDb = _database.CreateContext();
            var liveKit = new Mock<ILiveKitService>();
            liveKit.Setup(l => l.GenerateToken(
                    It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Returns("livekit-token");
            var joinService = CreateService(joinDb, liveKit: liveKit);

            var joinResult = await joinService.JoinRoomAsync(roomId, hostId);

            Assert.True(joinResult.Succeeded, joinResult.Message);
        }
        finally
        {
            release.SetResult();
        }

        var startResult = await startTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(startResult.Succeeded, startResult.Message);

        await using var checkDb = _database.CreateContext();
        var room = await checkDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
        Assert.Equal(RoomStatus.Live, room.Status);
        var hostRows = await checkDb.RoomParticipants.AsNoTracking()
            .Where(p => p.RoomId == roomId && p.UserId == hostId)
            .ToListAsync();
        Assert.Single(hostRows);
        Assert.Equal(1, await checkDb.RoomParticipants.AsNoTracking().CountAsync(p => p.RoomId == roomId));
    }

    [LocalDbFact]
    public async Task StartScheduledRoom_StampClearedWhilePushBlocked_StaysClearedAndSweepKeepsRoomLive()
    {
        var (roomId, hostId, reminderUser) = await SeedStartableScheduledRoomAsync();
        var userManager = TestIdentityHelper.CreateMockUserManager();
        userManager.Setup(m => m.FindByIdAsync(reminderUser.Id.ToString())).ReturnsAsync(reminderUser);
        var (push, pushStarted, release) = BlockPush();
        await using var startDb = _database.CreateContext();
        var service = CreateService(startDb, push: push, userManager: userManager);

        var startTask = service.StartScheduledRoomAsync(roomId, hostId);
        await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using var clearDb = _database.CreateContext();
            var clearService = CreateService(clearDb);
            Assert.True(await clearService.ClearHostDisconnectedAsync(roomId, hostId));
        }
        finally
        {
            release.SetResult();
        }

        var startResult = await startTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(startResult.Succeeded, startResult.Message);

        await using (var checkDb = _database.CreateContext())
        {
            var storedRoom = await checkDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
            Assert.Null(storedRoom.HostDisconnectedAt);
        }

        await using (var sweepDb = _database.CreateContext())
        {
            var sweepService = CreateService(sweepDb);
            var ended = await sweepService.EndRoomsWithExpiredHostGraceAsync(
                DateTime.UtcNow.AddDays(365));
            Assert.Empty(ended);
        }

        await using (var finalDb = _database.CreateContext())
        {
            var storedRoom = await finalDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
            Assert.Null(storedRoom.HostDisconnectedAt);
            Assert.Equal(RoomStatus.Live, storedRoom.Status);
        }
    }

    [LocalDbFact]
    public async Task StartScheduledRoom_ByNonHost_IsRefusedWithoutPersistingAnything()
    {
        await _database.ResetAsync();
        Guid roomId;
        Guid outsiderId;
        await using (var seedDb = _database.CreateContext())
        {
            var host = await SeedUserAsync(seedDb, "Host", "Owner");
            var outsider = await SeedUserAsync(seedDb, "Outsider", "User");
            outsiderId = outsider.Id;
            var room = await SeedRoomAsync(seedDb, host.Id, RoomStatus.Scheduled, "Scheduled Room");
            roomId = room.Id;
        }

        await using (var startDb = _database.CreateContext())
        {
            var service = CreateService(startDb);
            var result = await service.StartScheduledRoomAsync(roomId, outsiderId);

            Assert.False(result.Succeeded);
            Assert.Equal(ErrorCodes.RoomHostOnly, result.ErrorCode);
        }

        await using (var checkDb = _database.CreateContext())
        {
            var storedRoom = await checkDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
            Assert.Equal(RoomStatus.Scheduled, storedRoom.Status);
            Assert.Null(storedRoom.HostDisconnectedAt);
            Assert.Equal(0, await checkDb.RoomParticipants.AsNoTracking().CountAsync(p => p.RoomId == roomId));
        }
    }

    [LocalDbFact]
    public async Task Sweep_StampClearedWhileEndingFirstRoom_SkipsSecondRoom()
    {
        await _database.ResetAsync();
        var cutoff = DateTime.UtcNow;
        Guid firstRoomId;
        Guid secondRoomId;
        Guid hostId;
        await using (var seedDb = _database.CreateContext())
        {
            var host = await SeedUserAsync(seedDb, "Host", "Race");
            var listener = await SeedUserAsync(seedDb, "Listener", "Race");
            hostId = host.Id;
            var first = await SeedRoomAsync(
                seedDb, host.Id, RoomStatus.Live, "First Room",
                hostDisconnectedAt: cutoff.AddMinutes(-10), wentLiveAt: cutoff.AddMinutes(-30));
            var second = await SeedRoomAsync(
                seedDb, host.Id, RoomStatus.Live, "Second Room",
                hostDisconnectedAt: cutoff.AddMinutes(-5), wentLiveAt: cutoff.AddMinutes(-30));
            firstRoomId = first.Id;
            secondRoomId = second.Id;
            await SeedParticipantAsync(seedDb, firstRoomId, host.Id, ParticipantStatus.Active, true);
            await SeedParticipantAsync(seedDb, firstRoomId, listener.Id, ParticipantStatus.Active, false);
            await SeedParticipantAsync(seedDb, secondRoomId, host.Id, ParticipantStatus.Active, true);
            await SeedParticipantAsync(seedDb, secondRoomId, listener.Id, ParticipantStatus.Active, false);
        }

        var liveKit = new Mock<ILiveKitService>();
        liveKit.Setup(l => l.CloseRoomAsync(firstRoomId)).Returns(async () =>
        {
            await using var otherDb = _database.CreateContext();
            var otherService = CreateService(otherDb);
            var cleared = await otherService.ClearHostDisconnectedAsync(secondRoomId, hostId);
            Assert.True(cleared);
        });

        await using (var sweepDb = _database.CreateContext())
        {
            var service = CreateService(sweepDb, liveKit: liveKit);
            var ended = await service.EndRoomsWithExpiredHostGraceAsync(cutoff);

            Assert.Single(ended);
            Assert.Equal(firstRoomId, ended[0]);
        }

        liveKit.Verify(l => l.CloseRoomAsync(firstRoomId), Times.Once);
        liveKit.Verify(l => l.CloseRoomAsync(secondRoomId), Times.Never);

        await using var verifyDb = _database.CreateContext();
        var firstStored = await verifyDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == firstRoomId);
        var secondStored = await verifyDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == secondRoomId);
        Assert.Equal(RoomStatus.Ended, firstStored.Status);
        Assert.Null(firstStored.HostDisconnectedAt);
        Assert.Equal(RoomStatus.Live, secondStored.Status);
        Assert.Null(secondStored.HostDisconnectedAt);

        var firstParticipants = await verifyDb.RoomParticipants.AsNoTracking()
            .Where(p => p.RoomId == firstRoomId).ToListAsync();
        var secondParticipants = await verifyDb.RoomParticipants.AsNoTracking()
            .Where(p => p.RoomId == secondRoomId).ToListAsync();
        Assert.NotEmpty(firstParticipants);
        Assert.All(firstParticipants, p => Assert.NotEqual(ParticipantStatus.Active, p.Status));
        Assert.NotEmpty(secondParticipants);
        Assert.All(secondParticipants, p => Assert.Equal(ParticipantStatus.Active, p.Status));
    }

    [LocalDbFact]
    public async Task IsHostGraceExpiredAsync_IsTrue_ForLiveRoomWithStampBeforeCutoff()
    {
        await _database.ResetAsync();
        var cutoff = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        await using var db = _database.CreateContext();
        var host = await SeedUserAsync(db, "Host", "Expired");
        var room = await SeedRoomAsync(
            db, host.Id, RoomStatus.Live, "Live Expired",
            hostDisconnectedAt: cutoff.AddSeconds(-1), wentLiveAt: cutoff.AddMinutes(-10));

        var repo = new RoomRepository(db);

        Assert.True(await repo.IsHostGraceExpiredAsync(room.Id, cutoff));
    }

    [LocalDbFact]
    public async Task IsHostGraceExpiredAsync_IsFalse_ForNullStampEqualStampEndedRoomAndUnknownId()
    {
        await _database.ResetAsync();
        var cutoff = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        await using var db = _database.CreateContext();
        var host = await SeedUserAsync(db, "Host", "NotExpired");
        var nullStamp = await SeedRoomAsync(
            db, host.Id, RoomStatus.Live, "Live Null Stamp",
            hostDisconnectedAt: null, wentLiveAt: cutoff.AddMinutes(-10));
        var equalStamp = await SeedRoomAsync(
            db, host.Id, RoomStatus.Live, "Live Equal Stamp",
            hostDisconnectedAt: cutoff, wentLiveAt: cutoff.AddMinutes(-10));
        var endedRoom = await SeedRoomAsync(
            db, host.Id, RoomStatus.Ended, "Ended Old Stamp",
            hostDisconnectedAt: cutoff.AddMinutes(-5), wentLiveAt: cutoff.AddMinutes(-30));
        var repo = new RoomRepository(db);

        Assert.False(await repo.IsHostGraceExpiredAsync(nullStamp.Id, cutoff));
        Assert.False(await repo.IsHostGraceExpiredAsync(equalStamp.Id, cutoff));
        Assert.False(await repo.IsHostGraceExpiredAsync(endedRoom.Id, cutoff));
        Assert.False(await repo.IsHostGraceExpiredAsync(Guid.NewGuid(), cutoff));
    }

    [LocalDbFact]
    public async Task IsHostGraceExpiredAsync_IsFalse_WhenTrackedEntityHasOldStampButOtherContextClearedIt()
    {
        await _database.ResetAsync();
        var cutoff = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var oldStamp = cutoff.AddMinutes(-5);
        Guid roomId;
        Guid hostId;
        await using (var seedDb = _database.CreateContext())
        {
            var host = await SeedUserAsync(seedDb, "Host", "Stale");
            hostId = host.Id;
            var room = await SeedRoomAsync(
                seedDb, host.Id, RoomStatus.Live, "Stale Tracked",
                hostDisconnectedAt: oldStamp, wentLiveAt: cutoff.AddMinutes(-30));
            roomId = room.Id;
        }

        await using var trackingDb = _database.CreateContext();
        var repo = new RoomRepository(trackingDb);
        var tracked = await repo.GetByIdAsync(roomId);
        Assert.NotNull(tracked);
        Assert.Equal(oldStamp, tracked!.HostDisconnectedAt);

        await using (var clearDb = _database.CreateContext())
        {
            var clearService = CreateService(clearDb);
            Assert.True(await clearService.ClearHostDisconnectedAsync(roomId, hostId));
        }

        Assert.Equal(oldStamp, tracked.HostDisconnectedAt);
        Assert.False(await repo.IsHostGraceExpiredAsync(roomId, cutoff));
    }

    private async Task<(Guid RoomId, Guid HostId, ApplicationUser ReminderUser)>
        SeedStartableScheduledRoomAsync()
    {
        await _database.ResetAsync();
        await using var db = _database.CreateContext();
        var host = await SeedUserAsync(db, "Host", "Owner");
        var reminderUser = await SeedUserAsync(db, "Reminder", "Listener", fcmToken: "token-1");
        var room = await SeedRoomAsync(db, host.Id, RoomStatus.Scheduled, "Reminder Room");
        db.RoomReminders.Add(new RoomReminder
        {
            RoomId = room.Id,
            UserId = reminderUser.Id,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return (room.Id, host.Id, reminderUser);
    }

    private static (Mock<IPushNotificationService> Push, TaskCompletionSource Started, TaskCompletionSource Release)
        BlockPush()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var push = new Mock<IPushNotificationService>();
        push.Setup(p => p.SendPushNotificationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((_, _, _, _) => started.TrySetResult())
            .Returns(release.Task);
        return (push, started, release);
    }

    private static RoomService CreateService(
        AppDbContext context,
        Mock<ILiveKitService>? liveKit = null,
        Mock<IPushNotificationService>? push = null,
        Mock<UserManager<ApplicationUser>>? userManager = null)
    {
        var configMock = new Mock<IConfiguration>();
        configMock.Setup(c => c["AppSettings:BaseUrl"]).Returns("https://api.test.com");
        var userManagerMock = userManager ?? TestIdentityHelper.CreateMockUserManager();
        var liveKitSettings = new LiveKitSettings
        {
            ServerUrl = "wss://test.livekit.dev",
            ApiKey = "testkey",
            ApiSecret = "testsecret"
        };

        return new RoomService(
            new RoomRepository(context),
            new Mock<IMediator>().Object,
            new Mock<IUploadImage>().Object,
            configMock.Object,
            (push ?? new Mock<IPushNotificationService>()).Object,
            userManagerMock.Object,
            (liveKit ?? new Mock<ILiveKitService>()).Object,
            Options.Create(liveKitSettings),
            new Mock<IEventTracker>().Object,
            new Mock<ILogger<RoomService>>().Object,
            roomCategoryRepo: new RoomCategoryRepository(context),
            roomLifecycle: Options.Create(new RoomLifecycleSettings()));
    }

    private static async Task<ApplicationUser> SeedUserAsync(
        AppDbContext context,
        string firstName,
        string lastName,
        string? fcmToken = null)
    {
        var id = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = id,
            UserName = $"user-{id:N}",
            NormalizedUserName = $"USER-{id:N}".ToUpperInvariant(),
            Email = $"user-{id:N}@cocorra.test",
            NormalizedEmail = $"USER-{id:N}@COCORRA.TEST",
            FirstName = firstName,
            LastName = lastName,
            Status = UserStatus.Active,
            FcmToken = fcmToken,
            CreatedAt = DateTime.UtcNow
        };
        context.Users.Add(user);
        await context.SaveChangesAsync();
        return user;
    }

    private static async Task<Room> SeedRoomAsync(
        AppDbContext context,
        Guid hostId,
        RoomStatus status,
        string title,
        DateTime? hostDisconnectedAt = null,
        DateTime? wentLiveAt = null)
    {
        var now = DateTime.UtcNow;
        var room = new Room
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            RoomTitle = title,
            Status = status,
            StartDate = now,
            CreatedAt = now,
            Category = RoomCategory.Relationships,
            DefaultSpeakerDurationMinutes = 5,
            DurationHours = 2,
            TotalCapacity = 50,
            StageCapacity = 5,
            WentLiveAt = wentLiveAt,
            HostDisconnectedAt = hostDisconnectedAt
        };
        context.Rooms.Add(room);
        await context.SaveChangesAsync();
        return room;
    }

    private static async Task SeedParticipantAsync(
        AppDbContext context,
        Guid roomId,
        Guid userId,
        ParticipantStatus status,
        bool isOnStage)
    {
        context.RoomParticipants.Add(new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            Status = status,
            IsOnStage = isOnStage,
            IsMuted = false,
            JoinedAt = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
    }

    public sealed class SqlServerDatabase : IAsyncLifetime
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _created;

        public string ConnectionString { get; } =
            $@"Server=(localdb)\MSSQLLocalDB;Database=CocorraHostFirstEntryIT_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        public DbContextOptions<AppDbContext> Options => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(ConnectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

        public AppDbContext CreateContext() => new(Options);

        public async Task EnsureCreatedAsync()
        {
            await _gate.WaitAsync();
            try
            {
                if (_created)
                    return;

                await using var db = new AppDbContext(Options);
                await db.Database.MigrateAsync();
                _created = true;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task ResetAsync()
        {
            await EnsureCreatedAsync();
            await using var db = CreateContext();
            await db.Notifications.ExecuteDeleteAsync();
            await db.RoomReminders.ExecuteDeleteAsync();
            await db.RoomParticipants.ExecuteDeleteAsync();
            await db.Rooms.ExecuteDeleteAsync();
            await db.Users.ExecuteDeleteAsync();
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (!_created)
                return;

            await using var db = new AppDbContext(Options);
            await db.Database.EnsureDeletedAsync();
        }
    }
}
