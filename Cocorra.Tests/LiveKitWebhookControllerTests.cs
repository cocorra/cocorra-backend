using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Cocorra.API.Controllers;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using Livekit.Server.Sdk.Dotnet;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using Room = Cocorra.DAL.Models.Room;

namespace Cocorra.Tests;

public sealed class LiveKitWebhookControllerTests : IDisposable
{
    private const string ApiKey = "webhook_test_api_key_12345";
    private const string ApiSecret = "webhook_test_api_secret_must_be_at_least_32_bytes_long!";
    private static readonly DateTimeOffset FixedNow = new(2027, 2, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _dbOptions;
    private readonly AppDbContext _dbContext;
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly Mock<ILiveKitService> _liveKitMock = new();
    private readonly CapturingLogger<LiveKitWebhookController> _logger = new();

    public LiveKitWebhookControllerTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        _dbContext = new AppDbContext(_dbOptions);
        _dbContext.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _connection.Dispose();
    }

    private LiveKitWebhookController CreateController(IRoomRepository? roomRepo = null)
    {
        return new LiveKitWebhookController(
            _eventTrackerMock.Object,
            roomRepo ?? new RoomRepository(_dbContext),
            _liveKitMock.Object,
            Options.Create(new LiveKitSettings
            {
                ServerUrl = "wss://lk.cocorra.test",
                ApiKey = ApiKey,
                ApiSecret = ApiSecret
            }),
            _logger,
            _dbContext,
            new FixedTimeProvider(FixedNow));
    }

    private static void AttachSignedParticipantJoinedRequest(
        LiveKitWebhookController controller,
        Guid roomId,
        Guid userId)
    {
        var payload = JsonSerializer.Serialize(new
        {
            @event = "participant_joined",
            room = new { name = roomId.ToString() },
            participant = new { identity = userId.ToString() }
        });

        var sha256 = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        var authToken = new AccessToken(ApiKey, ApiSecret)
            .WithSha256(sha256)
            .ToJwt();

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        httpContext.Request.ContentType = "application/webhook+json";
        httpContext.Request.Headers.Authorization = authToken;

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    private async Task<(Room Room, ApplicationUser Participant)> SeedLiveRoomWithParticipantAsync(
        UserStatus participantStatus,
        bool lockoutEnabled = false,
        DateTimeOffset? lockoutEnd = null)
    {
        var host = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"host-{Guid.NewGuid():N}",
            NormalizedUserName = $"HOST-{Guid.NewGuid():N}",
            Email = $"host-{Guid.NewGuid():N}@cocorra.test",
            NormalizedEmail = $"HOST-{Guid.NewGuid():N}@COCORRA.TEST",
            Status = UserStatus.Active
        };
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"user-{Guid.NewGuid():N}",
            NormalizedUserName = $"USER-{Guid.NewGuid():N}",
            Email = $"user-{Guid.NewGuid():N}@cocorra.test",
            NormalizedEmail = $"USER-{Guid.NewGuid():N}@COCORRA.TEST",
            Status = participantStatus,
            LockoutEnabled = lockoutEnabled,
            LockoutEnd = lockoutEnd
        };
        var room = new Room
        {
            Id = Guid.NewGuid(),
            HostId = host.Id,
            RoomTitle = "Live Voice Room",
            Category = RoomCategory.MentalHealth,
            Status = RoomStatus.Live,
            StartDate = FixedNow.UtcDateTime.AddMinutes(-10),
            CreatedAt = FixedNow.UtcDateTime.AddMinutes(-10)
        };
        var participant = new RoomParticipant
        {
            RoomId = room.Id,
            UserId = user.Id,
            Status = ParticipantStatus.Active,
            JoinedAt = FixedNow.UtcDateTime.AddMinutes(-5)
        };

        await using var seedDb = new AppDbContext(_dbOptions);
        seedDb.Users.AddRange(host, user);
        seedDb.Rooms.Add(room);
        seedDb.RoomParticipants.Add(participant);
        await seedDb.SaveChangesAsync();
        return (room, user);
    }

    [Theory]
    [InlineData("banned", "user_banned")]
    [InlineData("rejected", "user_rejected")]
    [InlineData("deleted", "user_deleted")]
    [InlineData("locked", "user_locked_out")]
    [InlineData("missing", "user_not_found")]
    public async Task Receive_ParticipantJoinedForDisallowedOrMissingAccount_EvictsAndLogsReasonFromFreshRead(
        string scenario,
        string expectedReason)
    {
        Guid roomId;
        Guid userId;
        IRoomRepository? customRepo = null;

        if (scenario == "missing")
        {
            roomId = Guid.NewGuid();
            userId = Guid.NewGuid();
            var repoMock = new Mock<IRoomRepository>();
            repoMock.Setup(r => r.GetByIdAsync(roomId))
                .ReturnsAsync(new Room { Id = roomId, Status = RoomStatus.Live });
            repoMock.Setup(r => r.GetParticipantAsync(roomId, userId))
                .ReturnsAsync(new RoomParticipant { RoomId = roomId, UserId = userId, Status = ParticipantStatus.Active });
            customRepo = repoMock.Object;
        }
        else
        {
            var (room, user) = await SeedLiveRoomWithParticipantAsync(UserStatus.Active);
            roomId = room.Id;
            userId = user.Id;

            // Load and track the Active user in _dbContext first, then mutate in another context
            // to prove enforcement performs a fresh untracked database read.
            Assert.NotNull(await _dbContext.Users.FindAsync(userId));

            await using var writerDb = new AppDbContext(_dbOptions);
            var stored = await writerDb.Users.SingleAsync(u => u.Id == userId);
            switch (scenario)
            {
                case "banned":
                    stored.Status = UserStatus.Banned;
                    break;
                case "rejected":
                    stored.Status = UserStatus.Rejected;
                    break;
                case "deleted":
                    stored.Status = UserStatus.Deleted;
                    break;
                case "locked":
                    stored.LockoutEnabled = true;
                    stored.LockoutEnd = FixedNow.AddHours(24);
                    break;
            }
            await writerDb.SaveChangesAsync();
        }

        var controller = CreateController(customRepo);
        AttachSignedParticipantJoinedRequest(controller, roomId, userId);

        var result = await controller.Receive();

        Assert.IsType<OkResult>(result);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(roomId, userId), Times.Once);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(expectedReason));

        if (scenario != "missing")
        {
            await using var verifyDb = new AppDbContext(_dbOptions);
            var participantRow = await verifyDb.RoomParticipants.AsNoTracking()
                .SingleAsync(p => p.RoomId == roomId && p.UserId == userId);
            Assert.Equal(ParticipantStatus.Active, participantRow.Status);
        }
    }

    [Fact]
    public async Task Receive_ParticipantJoinedForActiveAccountWhoseLockoutEnded_DoesNotEvict()
    {
        var (room, user) = await SeedLiveRoomWithParticipantAsync(
            UserStatus.Active,
            lockoutEnabled: true,
            lockoutEnd: FixedNow.AddSeconds(-1));

        var controller = CreateController();
        AttachSignedParticipantJoinedRequest(controller, room.Id, user.Id);

        var result = await controller.Receive();

        Assert.IsType<OkResult>(result);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task Receive_WhenAccountDatabaseReadFails_LogsErrorAndReturnsOkWithoutThrowing()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var repoMock = new Mock<IRoomRepository>();
        repoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, Status = RoomStatus.Live });
        repoMock.Setup(r => r.GetParticipantAsync(roomId, userId))
            .ReturnsAsync(new RoomParticipant { RoomId = roomId, UserId = userId, Status = ParticipantStatus.Active });

        _connection.Close();

        var controller = CreateController(repoMock.Object);
        AttachSignedParticipantJoinedRequest(controller, roomId, userId);

        var result = await controller.Receive();

        Assert.IsType<OkResult>(result);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Error);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
