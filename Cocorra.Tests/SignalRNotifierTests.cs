using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Hubs;
using Cocorra.API.Services;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class SignalRNotifierTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _dbContext;
    private readonly Mock<IHubContext<RoomHub>> _roomHubContextMock = new();
    private readonly Mock<IHubClients> _clientsMock = new();
    private readonly Mock<IClientProxy> _userProxyMock = new();
    private readonly Mock<IClientProxy> _groupProxyMock = new();
    private readonly Mock<IStaffConnectionRevoker> _revokerMock = new();
    private readonly Mock<ILiveKitService> _liveKitMock = new();
    private readonly CapturingLogger<SignalRNotifier> _logger = new();
    private readonly SignalRNotifier _notifier;

    public SignalRNotifierTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;
        _dbContext = new AppDbContext(options);
        _dbContext.Database.EnsureCreated();

        _roomHubContextMock.Setup(h => h.Clients).Returns(_clientsMock.Object);
        _clientsMock.Setup(c => c.User(It.IsAny<string>())).Returns(_userProxyMock.Object);
        _clientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(_groupProxyMock.Object);

        _notifier = new SignalRNotifier(
            _roomHubContextMock.Object,
            _revokerMock.Object,
            _dbContext,
            _liveKitMock.Object,
            _logger);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _connection.Dispose();
    }

    private static Mock<HubCallerContext> CreateConnection(Guid userId, string? connectionId = null)
    {
        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns(connectionId ?? $"conn-{Guid.NewGuid():N}");
        context.SetupGet(c => c.UserIdentifier).Returns(userId.ToString());
        context.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);
        context.SetupGet(c => c.Features).Returns(new FeatureCollection());
        return context;
    }

    private async Task<ApplicationUser> SeedUserAsync(string prefix)
    {
        var id = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = id,
            UserName = $"{prefix}-{id:N}",
            NormalizedUserName = $"{prefix}-{id:N}".ToUpperInvariant(),
            Email = $"{prefix}-{id:N}@cocorra.test",
            NormalizedEmail = $"{prefix}-{id:N}@cocorra.test".ToUpperInvariant(),
            FirstName = prefix,
            LastName = "User",
            Status = UserStatus.Active
        };
        _dbContext.Users.Add(user);
        await _dbContext.SaveChangesAsync();
        return user;
    }

    private async Task<Room> SeedRoomAsync(Guid hostId, RoomStatus status)
    {
        var room = new Room
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            RoomTitle = $"Room-{status}",
            Category = RoomCategory.MentalHealth,
            Status = status,
            StartDate = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        };
        _dbContext.Rooms.Add(room);
        await _dbContext.SaveChangesAsync();
        return room;
    }

    private async Task SeedParticipantAsync(Guid roomId, Guid userId, ParticipantStatus status)
    {
        _dbContext.RoomParticipants.Add(new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            Status = status,
            JoinedAt = DateTime.UtcNow
        });
        await _dbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task ForceLogoutAsync_RunsStepsInOrder_RemovesOnlyActiveLiveRoomsAndAbortsOnlyTargetConnections()
    {
        var host = await SeedUserAsync("host");
        var victim = await SeedUserAsync("victim");
        var bystander = await SeedUserAsync("bystander");

        var liveActiveRoom1 = await SeedRoomAsync(host.Id, RoomStatus.Live);
        var liveActiveRoom2 = await SeedRoomAsync(host.Id, RoomStatus.Live);
        var liveLeftRoom = await SeedRoomAsync(host.Id, RoomStatus.Live);
        var liveKickedRoom = await SeedRoomAsync(host.Id, RoomStatus.Live);
        var livePendingRoom = await SeedRoomAsync(host.Id, RoomStatus.Live);
        var scheduledRoom = await SeedRoomAsync(host.Id, RoomStatus.Scheduled);
        var endedRoom = await SeedRoomAsync(host.Id, RoomStatus.Ended);

        await SeedParticipantAsync(liveActiveRoom1.Id, victim.Id, ParticipantStatus.Active);
        await SeedParticipantAsync(liveActiveRoom2.Id, victim.Id, ParticipantStatus.Active);
        await SeedParticipantAsync(liveActiveRoom1.Id, bystander.Id, ParticipantStatus.Active);
        await SeedParticipantAsync(liveLeftRoom.Id, victim.Id, ParticipantStatus.Left);
        await SeedParticipantAsync(liveKickedRoom.Id, victim.Id, ParticipantStatus.Kicked);
        await SeedParticipantAsync(livePendingRoom.Id, victim.Id, ParticipantStatus.PendingApproval);
        await SeedParticipantAsync(scheduledRoom.Id, victim.Id, ParticipantStatus.Active);
        await SeedParticipantAsync(endedRoom.Id, victim.Id, ParticipantStatus.Active);

        var order = new List<string>();
        object? capturedPayload = null;
        _userProxyMock
            .Setup(p => p.SendCoreAsync("ForceLogout", It.IsAny<object?[]>(), default))
            .Callback<string, object?[], CancellationToken>((_, args, _) =>
            {
                order.Add("send");
                capturedPayload = args[0];
            })
            .Returns(Task.CompletedTask);
        _revokerMock
            .Setup(r => r.RevokeAsync(victim.Id))
            .Callback(() => order.Add("revoke"))
            .Returns(Task.CompletedTask);
        _liveKitMock
            .Setup(l => l.RemoveParticipantAsync(It.IsAny<Guid>(), victim.Id))
            .Callback<Guid, Guid>((_, _) => order.Add("livekit"))
            .Returns(Task.CompletedTask);

        var victimRoomConn = CreateConnection(victim.Id);
        var victimTextConn = CreateConnection(victim.Id);
        var victimChatConn = CreateConnection(victim.Id);
        var bystanderConn = CreateConnection(bystander.Id);
        victimRoomConn.Setup(c => c.Abort()).Callback(() => order.Add("abort"));
        victimTextConn.Setup(c => c.Abort()).Callback(() => order.Add("abort"));
        victimChatConn.Setup(c => c.Abort()).Callback(() => order.Add("abort"));

        UserConnectionRegistry.Track(victimRoomConn.Object);
        UserConnectionRegistry.Track(victimTextConn.Object);
        UserConnectionRegistry.Track(victimChatConn.Object);
        UserConnectionRegistry.Track(bystanderConn.Object);

        try
        {
            await _notifier.ForceLogoutAsync(victim.Id, "Account banned");

            Assert.NotNull(capturedPayload);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(capturedPayload));
            Assert.Equal("Account banned", doc.RootElement.GetProperty("Reason").GetString());
            Assert.True(doc.RootElement.TryGetProperty("Timestamp", out _));
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("LockoutEnd").ValueKind);

            Assert.Equal(new[] { "send", "revoke", "abort", "abort", "abort", "livekit", "livekit" }, order);
            _liveKitMock.Verify(l => l.RemoveParticipantAsync(liveActiveRoom1.Id, victim.Id), Times.Once);
            _liveKitMock.Verify(l => l.RemoveParticipantAsync(liveActiveRoom2.Id, victim.Id), Times.Once);
            _liveKitMock.Verify(l => l.RemoveParticipantAsync(It.IsAny<Guid>(), victim.Id), Times.Exactly(2));
            _liveKitMock.Verify(l => l.RemoveParticipantAsync(It.IsAny<Guid>(), bystander.Id), Times.Never);

            victimRoomConn.Verify(c => c.Abort(), Times.Once);
            victimTextConn.Verify(c => c.Abort(), Times.Once);
            victimChatConn.Verify(c => c.Abort(), Times.Once);
            bystanderConn.Verify(c => c.Abort(), Times.Never);
        }
        finally
        {
            UserConnectionRegistry.TakeConnections(bystander.Id);
        }
    }

    public static TheoryData<DateTimeOffset> LockoutEndCases => new()
    {
        new DateTimeOffset(2027, 5, 1, 14, 30, 0, TimeSpan.Zero),
        new DateTimeOffset(2027, 5, 1, 16, 30, 0, TimeSpan.FromHours(2)),
        DateTimeOffset.MaxValue
    };

    [Theory]
    [MemberData(nameof(LockoutEndCases))]
    public async Task ForceLogoutAsync_WithLockoutEnd_SerializesLockoutEndInUtcRoundTripFormat(DateTimeOffset lockoutEnd)
    {
        var userId = Guid.NewGuid();
        object? capturedPayload = null;

        _userProxyMock
            .Setup(p => p.SendCoreAsync("ForceLogout", It.IsAny<object?[]>(), default))
            .Callback<string, object?[], CancellationToken>((_, args, _) => capturedPayload = args[0])
            .Returns(Task.CompletedTask);

        await _notifier.ForceLogoutAsync(userId, "Account suspended", lockoutEnd);

        Assert.NotNull(capturedPayload);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(capturedPayload));
        Assert.Equal("Account suspended", doc.RootElement.GetProperty("Reason").GetString());
        var formatted = doc.RootElement.GetProperty("LockoutEnd").GetString();
        Assert.Equal(lockoutEnd.UtcDateTime.ToString("O"), formatted);
        Assert.EndsWith("Z", formatted);
    }

    [Fact]
    public async Task ForceDisconnectAsync_SendsForceDisconnectAndRunsStaffRevokeLiveKitAndAbort()
    {
        var host = await SeedUserAsync("host");
        var rejected = await SeedUserAsync("rejected");
        var liveRoom = await SeedRoomAsync(host.Id, RoomStatus.Live);
        await SeedParticipantAsync(liveRoom.Id, rejected.Id, ParticipantStatus.Active);

        object? capturedPayload = null;
        _userProxyMock
            .Setup(p => p.SendCoreAsync("ForceDisconnect", It.IsAny<object?[]>(), default))
            .Callback<string, object?[], CancellationToken>((_, args, _) => capturedPayload = args[0])
            .Returns(Task.CompletedTask);

        var conn = CreateConnection(rejected.Id);
        UserConnectionRegistry.Track(conn.Object);

        await _notifier.ForceDisconnectAsync(rejected.Id, "Your account has been rejected.");

        _userProxyMock.Verify(p => p.SendCoreAsync("ForceDisconnect", It.Is<object?[]>(a => a.Length == 1), default), Times.Once);
        _userProxyMock.Verify(p => p.SendCoreAsync("ForceLogout", It.IsAny<object?[]>(), default), Times.Never);
        Assert.NotNull(capturedPayload);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(capturedPayload));
        Assert.Equal("Your account has been rejected.", doc.RootElement.GetProperty("Reason").GetString());
        Assert.False(doc.RootElement.TryGetProperty("LockoutEnd", out _));

        _revokerMock.Verify(r => r.RevokeAsync(rejected.Id), Times.Once);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(liveRoom.Id, rejected.Id), Times.Once);
        conn.Verify(c => c.Abort(), Times.Once);
    }

    [Fact]
    public async Task ForceLogoutAsync_WhenSignalRStaffRevokeLiveKitAndOneAbortThrow_LogsAllAndCompletesRemainingSteps()
    {
        var host = await SeedUserAsync("host");
        var victim = await SeedUserAsync("victim");
        var room1 = await SeedRoomAsync(host.Id, RoomStatus.Live);
        var room2 = await SeedRoomAsync(host.Id, RoomStatus.Live);
        await SeedParticipantAsync(room1.Id, victim.Id, ParticipantStatus.Active);
        await SeedParticipantAsync(room2.Id, victim.Id, ParticipantStatus.Active);

        _userProxyMock
            .Setup(p => p.SendCoreAsync("ForceLogout", It.IsAny<object?[]>(), default))
            .ThrowsAsync(new InvalidOperationException("SignalR backplane unavailable"));
        _revokerMock
            .Setup(r => r.RevokeAsync(victim.Id))
            .ThrowsAsync(new InvalidOperationException("SupportHub revoke failed"));
        _liveKitMock
            .Setup(l => l.RemoveParticipantAsync(room1.Id, victim.Id))
            .ThrowsAsync(new InvalidOperationException("LiveKit room1 timeout"));

        var brokenConn = CreateConnection(victim.Id);
        brokenConn.Setup(c => c.Abort()).Throws(new ObjectDisposedException("connection"));
        var healthyConn = CreateConnection(victim.Id);
        UserConnectionRegistry.Track(brokenConn.Object);
        UserConnectionRegistry.Track(healthyConn.Object);

        var exception = await Record.ExceptionAsync(() => _notifier.ForceLogoutAsync(victim.Id, "Account suspended"));

        Assert.Null(exception);
        _revokerMock.Verify(r => r.RevokeAsync(victim.Id), Times.Once);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(room1.Id, victim.Id), Times.Once);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(room2.Id, victim.Id), Times.Once);
        brokenConn.Verify(c => c.Abort(), Times.Once);
        healthyConn.Verify(c => c.Abort(), Times.Once);
        Assert.Equal(4, _logger.Warnings.Count);
    }

    [Fact]
    public async Task ForceLogoutAsync_WhenDatabaseQueryFails_LogsWarningAndStillAbortsTrackedConnections()
    {
        var victimId = Guid.NewGuid();
        var conn = CreateConnection(victimId);
        UserConnectionRegistry.Track(conn.Object);

        _connection.Close();

        var exception = await Record.ExceptionAsync(() => _notifier.ForceLogoutAsync(victimId, "Account banned"));

        Assert.Null(exception);
        _revokerMock.Verify(r => r.RevokeAsync(victimId), Times.Once);
        conn.Verify(c => c.Abort(), Times.Once);
        Assert.Contains(_logger.Warnings, w => w.Contains("active live rooms", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ForceLogoutAsync_WhenLiveKitHangs_AbortsTrackedConnectionsBeforeLiveKitAndCompletesAfterTimeout()
    {
        var host = await SeedUserAsync("hanghost");
        var victim = await SeedUserAsync("hangvictim");
        var hangingRoom = await SeedRoomAsync(host.Id, RoomStatus.Live);
        var healthyRoom = await SeedRoomAsync(host.Id, RoomStatus.Live);
        await SeedParticipantAsync(hangingRoom.Id, victim.Id, ParticipantStatus.Active);
        await SeedParticipantAsync(healthyRoom.Id, victim.Id, ParticipantStatus.Active);

        var conn = CreateConnection(victim.Id);
        var abortedBeforeLiveKit = false;
        conn.Setup(c => c.Abort()).Callback(() => abortedBeforeLiveKit = true);
        UserConnectionRegistry.Track(conn.Object);

        var abortObservedInsideHangingLiveKit = false;
        var neverCompleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _liveKitMock
            .Setup(l => l.RemoveParticipantAsync(hangingRoom.Id, victim.Id))
            .Returns(() =>
            {
                abortObservedInsideHangingLiveKit = abortedBeforeLiveKit;
                return neverCompleting.Task;
            });
        _liveKitMock
            .Setup(l => l.RemoveParticipantAsync(healthyRoom.Id, victim.Id))
            .Returns(Task.CompletedTask);

        var boundedNotifier = new SignalRNotifier(
            _roomHubContextMock.Object,
            _revokerMock.Object,
            _dbContext,
            _liveKitMock.Object,
            _logger,
            TimeProvider.System,
            TimeSpan.FromMilliseconds(50));

        await boundedNotifier.ForceLogoutAsync(victim.Id, "Account banned", DateTimeOffset.MaxValue)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(abortObservedInsideHangingLiveKit);
        conn.Verify(c => c.Abort(), Times.Once);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(hangingRoom.Id, victim.Id), Times.Once);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(healthyRoom.Id, victim.Id), Times.Once);
        Assert.Contains(_logger.Warnings, w => w.Contains("timed out", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ServiceCollection_ResolvesSignalRNotifierAndAccountDeletionWithDefaultTimeout()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_roomHubContextMock.Object);
        services.AddSingleton(_revokerMock.Object);
        services.AddSingleton(_dbContext);
        services.AddSingleton(_liveKitMock.Object);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Mock.Of<IRoomService>());
        services.AddSingleton(Mock.Of<Cocorra.BLL.Services.Upload.IUploadVoice>());
        services.AddSingleton(Mock.Of<Cocorra.BLL.Services.Upload.IUploadImage>());
        services.AddSingleton(Mock.Of<Cocorra.BLL.Services.Email.IEmailQueue>());
        services.AddSingleton(Mock.Of<Cocorra.BLL.Services.AuditLogs.IAuditLogService>());
        services.AddSingleton(Mock.Of<IEventTracker>());
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<Microsoft.AspNetCore.Identity.IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AppDbContext>();
        services.AddScoped<Cocorra.BLL.Services.RealTimeNotifier.IRealTimeNotifier, SignalRNotifier>();
        services.AddScoped<Cocorra.BLL.Services.RealTimeNotifier.IUserSessionTerminator, SignalRSessionTerminator>();
        services.AddScoped<Cocorra.BLL.Services.AccountDeletion.IAccountDeletionService, Cocorra.BLL.Services.AccountDeletion.AccountDeletionService>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.IsType<SignalRNotifier>(
            scope.ServiceProvider.GetRequiredService<Cocorra.BLL.Services.RealTimeNotifier.IRealTimeNotifier>());
        Assert.IsType<Cocorra.BLL.Services.AccountDeletion.AccountDeletionService>(
            scope.ServiceProvider.GetRequiredService<Cocorra.BLL.Services.AccountDeletion.IAccountDeletionService>());
    }

    [Fact]
    public async Task ForceLogoutAsync_BannedHostInRoomHub_PreservesRoomHubTrackingSoOnDisconnectedStartsGraceRule()
    {
        var host = await SeedUserAsync("livehost");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live);
        await SeedParticipantAsync(room.Id, host.Id, ParticipantStatus.Active);

        var roomRepoMock = new Mock<IRoomRepository>();
        var roomServiceMock = new Mock<IRoomService>();
        var hubClientsMock = new Mock<IHubCallerClients>();
        var callerProxy = new Mock<ISingleClientProxy>();
        var groupProxy = new Mock<IClientProxy>();
        var groupManager = new Mock<IGroupManager>();
        hubClientsMock.Setup(c => c.Caller).Returns(callerProxy.Object);
        hubClientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(groupProxy.Object);

        roomRepoMock.Setup(r => r.GetByIdAsync(room.Id)).ReturnsAsync(room);
        roomRepoMock.Setup(r => r.GetParticipantAsync(room.Id, host.Id)).ReturnsAsync(new RoomParticipant
        {
            RoomId = room.Id,
            UserId = host.Id,
            Status = ParticipantStatus.Active,
            IsOnStage = true,
            User = host
        });
        roomServiceMock.Setup(s => s.MarkHostDisconnectedAsync(room.Id, host.Id)).ReturnsAsync(true);
        _liveKitMock.Setup(l => l.GenerateToken(room.Id, host.Id, It.IsAny<string>(), true)).Returns("lk-token");

        var connId = $"host-room-{Guid.NewGuid():N}";
        var hostContext = CreateConnection(host.Id, connId);
        hostContext.SetupGet(c => c.User).Returns(new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, host.Id.ToString()) }, "TestAuth")));

        var hub = new RoomHub(
            roomRepoMock.Object,
            roomServiceMock.Object,
            Mock.Of<IChatService>(),
            Mock.Of<IDirectMessageNotifier>(),
            _liveKitMock.Object,
            Options.Create(new LiveKitSettings { ServerUrl = "wss://lk.test", ApiKey = "k", ApiSecret = "s" }),
            Mock.Of<IEventTracker>(),
            Options.Create(new RoomLifecycleSettings { HostReconnectGraceSeconds = 120 }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RoomHub>.Instance)
        {
            Context = hostContext.Object,
            Clients = hubClientsMock.Object,
            Groups = groupManager.Object
        };

        await hub.OnConnectedAsync();
        await hub.JoinRoom(room.Id.ToString());

        var stillTrackedAtAbort = false;
        hostContext.Setup(c => c.Abort()).Callback(() =>
        {
            stillTrackedAtAbort = RoomHub.GetConnectionsForUser(host.Id).Contains(connId);
            hub.OnDisconnectedAsync(null).GetAwaiter().GetResult();
        });

        await _notifier.ForceLogoutAsync(host.Id, "Your account has been banned.", DateTimeOffset.MaxValue);

        Assert.True(stillTrackedAtAbort);
        _liveKitMock.Verify(l => l.RemoveParticipantAsync(room.Id, host.Id), Times.Once);
        roomServiceMock.Verify(s => s.MarkHostDisconnectedAsync(room.Id, host.Id), Times.Once);
        roomServiceMock.Verify(s => s.LeaveRoomCleanupAsync(room.Id, host.Id), Times.Once);
        groupProxy.Verify(g => g.SendCoreAsync("HostDisconnected", It.IsAny<object?[]>(), default), Times.Once);
        Assert.Empty(RoomHub.GetConnectionsForUser(host.Id));
    }

    [Fact]
    public async Task RoomEndedAsync_BroadcastsToRoomGroupWithoutRevoking_AndLogsSendFailure()
    {
        var roomId = Guid.NewGuid();
        _groupProxyMock
            .Setup(p => p.SendCoreAsync("RoomEnded", It.IsAny<object?[]>(), default))
            .ThrowsAsync(new InvalidOperationException("Broadcast failed"));

        var exception = await Record.ExceptionAsync(() => _notifier.RoomEndedAsync(roomId, "Ended"));

        Assert.Null(exception);
        _clientsMock.Verify(c => c.Group(roomId.ToString()), Times.Once);
        _groupProxyMock.Verify(p => p.SendCoreAsync("RoomEnded", It.Is<object?[]>(a => a.Length == 1), default), Times.Once);
        _revokerMock.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
        Assert.Single(_logger.Warnings);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }
}
