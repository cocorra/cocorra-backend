using System.Collections.Concurrent;
using System.Security.Claims;
using Cocorra.API.Hubs;
using Cocorra.API.Services;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.GenericRepository;
using Cocorra.DAL.Repository.RoomRepository;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public partial class SpeakingTimeLimitTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"cocorra-speakingtime-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;
    private readonly ServiceProvider _baseProvider;
    private readonly Mock<ILiveKitService> _liveKitMock = new();
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly Mock<IHubContext<RoomHub>> _hubContextMock = new();
    private readonly Mock<IHubClients> _hubClientsMock = new();
    private readonly ConcurrentDictionary<string, List<(string Method, object? Payload, CancellationToken Token)>> _broadcasts = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));

    public SpeakingTimeLimitTests()
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connectionString));
        services.AddScoped<IRoomRepository, RoomRepository>();
        services.AddScoped(_ => _liveKitMock.Object);
        services.AddSingleton(_ => _eventTrackerMock.Object);
        _baseProvider = services.BuildServiceProvider();

        using var scope = _baseProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");

        _eventTrackerMock.SetupGet(e => e.HighFrequencyEventsEnabled).Returns(true);
        _eventTrackerMock.SetupGet(e => e.NewEventEmissionEnabled).Returns(true);

        _hubContextMock.Setup(h => h.Clients).Returns(_hubClientsMock.Object);
        _hubClientsMock.Setup(c => c.Group(It.IsAny<string>()))
            .Returns((string groupName) => CreateRecordingProxy(groupName));
    }

    public void Dispose()
    {
        _baseProvider.Dispose();
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(path); }
            catch (IOException) { }
        }
    }

    private IClientProxy CreateRecordingProxy(string groupName)
    {
        var proxy = new Mock<IClientProxy>();
        proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((method, args, token) =>
            {
                var list = _broadcasts.GetOrAdd(groupName, _ => new List<(string, object?, CancellationToken)>());
                lock (list)
                    list.Add((method, args.Length > 0 ? args[0] : null, token));
            })
            .Returns(Task.CompletedTask);
        return proxy.Object;
    }

    private IReadOnlyList<(string Method, object? Payload, CancellationToken Token)> BroadcastsFor(Guid roomId)
    {
        if (!_broadcasts.TryGetValue(roomId.ToString(), out var list))
            return Array.Empty<(string, object?, CancellationToken)>();
        lock (list)
            return list.ToList();
    }

    private SpeakingTimeLimitService CreateService(
        IServiceScopeFactory? scopeFactory = null,
        IHubContext<RoomHub>? hubContext = null,
        RoomLifecycleSettings? settings = null,
        TimeProvider? timeProvider = null) =>
        new(
            scopeFactory ?? _baseProvider.GetRequiredService<IServiceScopeFactory>(),
            hubContext ?? _hubContextMock.Object,
            NullLogger<SpeakingTimeLimitService>.Instance,
            Options.Create(settings ?? new RoomLifecycleSettings()),
            timeProvider ?? _clock);

    private ServiceProvider BuildScopedProvider(
        Func<AppDbContext, IRoomRepository>? repoFactory = null,
        Func<IServiceProvider, ILiveKitService>? liveKitFactory = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connectionString));
        if (repoFactory is null)
            services.AddScoped<IRoomRepository, RoomRepository>();
        else
            services.AddScoped(sp => repoFactory(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped(sp => liveKitFactory is null ? _liveKitMock.Object : liveKitFactory(sp));
        services.AddSingleton(_ => _eventTrackerMock.Object);
        return services.BuildServiceProvider();
    }

    private (IServiceScope Scope, RoomService Service) CreateRoomService(
        Func<AppDbContext, IRoomRepository>? repoFactory = null)
    {
        var scope = _baseProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repo = repoFactory is null ? new RoomRepository(db) : repoFactory(db);

        var userStoreMock = new Mock<IUserStore<ApplicationUser>>();
        var userManager = new UserManager<ApplicationUser>(
            userStoreMock.Object,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            Array.Empty<IUserValidator<ApplicationUser>>(),
            Array.Empty<IPasswordValidator<ApplicationUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            scope.ServiceProvider,
            NullLogger<UserManager<ApplicationUser>>.Instance);

        var service = new RoomService(
            repo,
            new Mock<IMediator>().Object,
            new Mock<IUploadImage>().Object,
            new ConfigurationBuilder().Build(),
            new Mock<IPushNotificationService>().Object,
            userManager,
            _liveKitMock.Object,
            Options.Create(new LiveKitSettings
            {
                ServerUrl = "wss://test.livekit.dev",
                ApiKey = "key",
                ApiSecret = "secret"
            }),
            _eventTrackerMock.Object,
            NullLogger<RoomService>.Instance);

        return (scope, service);
    }

    private (IServiceScope Scope, RoomHub Hub) CreateRoomHub(
        Guid callerId,
        Func<AppDbContext, IRoomRepository>? repoFactory = null)
    {
        var scope = _baseProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repo = repoFactory is null ? new RoomRepository(db) : repoFactory(db);

        var hub = new RoomHub(
            repo,
            new Mock<IRoomService>().Object,
            new Mock<IChatService>().Object,
            new Mock<IDirectMessageNotifier>().Object,
            _liveKitMock.Object,
            Options.Create(new LiveKitSettings
            {
                ServerUrl = "wss://test.livekit.dev",
                ApiKey = "key",
                ApiSecret = "secret"
            }),
            _eventTrackerMock.Object,
            Options.Create(new RoomLifecycleSettings()),
            NullLogger<RoomHub>.Instance);

        var contextMock = new Mock<HubCallerContext>();
        contextMock.Setup(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, callerId.ToString()) }, "TestAuth")));
        contextMock.Setup(c => c.ConnectionId).Returns($"conn-{Guid.NewGuid():N}");
        contextMock.Setup(c => c.UserIdentifier).Returns(callerId.ToString());
        contextMock.Setup(c => c.ConnectionAborted).Returns(CancellationToken.None);

        var clientsMock = new Mock<IHubCallerClients>();
        var callerProxyMock = new Mock<ISingleClientProxy>();
        clientsMock.Setup(c => c.Caller).Returns(callerProxyMock.Object);
        clientsMock.Setup(c => c.Group(It.IsAny<string>()))
            .Returns((string g) => CreateRecordingProxy(g));

        hub.Context = contextMock.Object;
        hub.Clients = clientsMock.Object;
        hub.Groups = new Mock<IGroupManager>().Object;
        return (scope, hub);
    }

    private async Task<ApplicationUser> SeedUserAsync(
        string firstName = "Sara",
        string lastName = "Ali",
        string? userName = null,
        string? email = null)
    {
        using var scope = _baseProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = id,
            FirstName = firstName,
            LastName = lastName,
            UserName = userName ?? $"user-{id:N}",
            Email = email ?? $"user-{id:N}@cocorra.test",
            Status = UserStatus.Active,
            CreatedAt = _clock.GetUtcNow().UtcDateTime.AddDays(-1)
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private async Task<Room> SeedRoomAsync(
        Guid hostId,
        RoomStatus status = RoomStatus.Live,
        int defaultSpeakerDurationMinutes = 5)
    {
        using var scope = _baseProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var room = new Room
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            RoomTitle = "Voice Session",
            Status = status,
            Category = RoomCategory.MentalHealth,
            DefaultSpeakerDurationMinutes = defaultSpeakerDurationMinutes,
            DurationHours = 2,
            TotalCapacity = 50,
            StageCapacity = 5,
            CreatedAt = now.AddMinutes(-30),
            StartDate = now.AddMinutes(-30),
            WentLiveAt = status == RoomStatus.Live ? now.AddMinutes(-30) : null
        };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room;
    }

    private async Task<RoomParticipant> SeedParticipantAsync(
        Guid roomId,
        Guid userId,
        ParticipantStatus status = ParticipantStatus.Active,
        bool isOnStage = true,
        bool isMuted = false,
        bool isHandRaised = false,
        double totalSpokenSeconds = 0,
        DateTime? lastUnmutedAt = null,
        int extraMinutesGranted = 0)
    {
        using var scope = _baseProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            Status = status,
            IsOnStage = isOnStage,
            IsMuted = isMuted,
            IsHandRaised = isHandRaised,
            TotalSpokenSeconds = totalSpokenSeconds,
            LastUnmutedAt = lastUnmutedAt,
            ExtraMinutesGranted = extraMinutesGranted,
            JoinedAt = _clock.GetUtcNow().UtcDateTime.AddMinutes(-20)
        };
        db.RoomParticipants.Add(participant);
        await db.SaveChangesAsync();
        return participant;
    }

    private async Task<RoomParticipant> ReadParticipantAsync(Guid roomId, Guid userId)
    {
        using var scope = _baseProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.RoomParticipants.AsNoTracking()
            .SingleAsync(p => p.RoomId == roomId && p.UserId == userId);
    }

    private async Task<ApplicationUser> ReadUserAsync(Guid userId)
    {
        using var scope = _baseProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private async Task WithDbAsync(Func<AppDbContext, Task> action)
    {
        using var scope = _baseProvider.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static T? ReadProp<T>(object? obj, string name) =>
        obj is null ? default : (T?)obj.GetType().GetProperty(name)?.GetValue(obj);

    // ===================================================================
    // Shared Calculation Boundaries
    // ===================================================================

    [Theory]
    [InlineData(5, 0, 200, 99.9, false, 99.9, 0.1)]
    [InlineData(5, 0, 200, 100.0, true, 100.0, 0.0)]
    [InlineData(5, 2, 0, 419.5, false, 419.5, 0.5)]
    [InlineData(5, 2, 0, 420.0, true, 420.0, 0.0)]
    [InlineData(5, 0, 300, -10.0, true, 0.0, 0.0)]
    public void Calculator_EvaluatesSpeakingTimeBoundaries(
        int defaultMinutes,
        int extraMinutes,
        double totalSpokenSeconds,
        double elapsedSinceUnmuteSeconds,
        bool expectedExhausted,
        double expectedRunningSeconds,
        double expectedRemainingSeconds)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var unmutedSince = now.AddSeconds(-elapsedSinceUnmuteSeconds);

        var snapshot = SpeakingTimeCalculator.Evaluate(
            new SpeakingTimeUsage(defaultMinutes, extraMinutes, totalSpokenSeconds, unmutedSince),
            now);

        Assert.Equal((defaultMinutes + extraMinutes) * 60, snapshot.AllowedSeconds);
        Assert.Equal(expectedRunningSeconds, snapshot.RunningSegmentSeconds, precision: 3);
        Assert.Equal(expectedRemainingSeconds, snapshot.RemainingSeconds, precision: 3);
        Assert.Equal(expectedExhausted, snapshot.IsExhausted);
    }

    // ===================================================================
    // Part 1 & Part 2 End-of-Turn Behavior & Filtering (Real SQLite)
    // ===================================================================

    [Fact]
    public async Task Sweep_EndsExhaustedTurn_PersistsState_MutesLiveKit_Broadcasts_TracksEvent()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Sara", "Ali");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-125);
        await SeedParticipantAsync(room.Id, speaker.Id, totalSpokenSeconds: 180, lastUnmutedAt: unmutedAt);

        object? trackedPayload = null;
        _eventTrackerMock
            .Setup(e => e.Track(EventTypes.MicDeactivated, (Guid?)speaker.Id, It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((_, _, payload) => trackedPayload = payload);

        var ended = await CreateService().SweepAsync();

        Assert.Equal(1, ended);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.True(stored.IsOnStage);
        Assert.Equal(ParticipantStatus.Active, stored.Status);
        Assert.Equal(305, stored.TotalSpokenSeconds, precision: 2);

        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()), Times.Once);
        _liveKitMock.Verify(l => l.UpdateStagePermissionAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<bool>()), Times.Never);

        var micEvent = Assert.Single(BroadcastsFor(room.Id));
        Assert.Equal("MicStatusChanged", micEvent.Method);
        Assert.Equal(speaker.Id, ReadProp<Guid>(micEvent.Payload, "UserId"));
        Assert.True(ReadProp<bool>(micEvent.Payload, "IsMuted"));
        Assert.Equal("Sara Ali", ReadProp<string>(micEvent.Payload, "Name"));
        Assert.Equal(0, ReadProp<int>(micEvent.Payload, "RemainingSeconds"));

        Assert.NotNull(trackedPayload);
        Assert.Equal(room.Id, ReadProp<Guid>(trackedPayload, "roomId"));
        Assert.Equal(125d, ReadProp<double>(trackedPayload, "segmentSeconds"));
        Assert.Equal("time_exhausted", ReadProp<string>(trackedPayload, "reason"));
        Assert.False(ReadProp<bool>(trackedPayload, "wasInitialHostMic"));
    }

    [Fact]
    public async Task Sweep_EvaluatesEachSpeakerWithFreshTimestampFromTimeProvider()
    {
        var host = await SeedUserAsync("Host", "One");
        var speakerA = await SeedUserAsync("First", "Speaker");
        var speakerB = await SeedUserAsync("Second", "Speaker");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var t0 = _clock.GetUtcNow().UtcDateTime;

        await SeedParticipantAsync(room.Id, speakerA.Id, totalSpokenSeconds: 200, lastUnmutedAt: t0.AddSeconds(-105));
        await SeedParticipantAsync(room.Id, speakerB.Id, totalSpokenSeconds: 200, lastUnmutedAt: t0.AddSeconds(-99));

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            afterEndTurnAsync: () =>
            {
                _clock.Advance(TimeSpan.FromSeconds(3));
                return Task.CompletedTask;
            }));

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync();

        Assert.Equal(2, ended);
        Assert.True((await ReadParticipantAsync(room.Id, speakerA.Id)).IsMuted);
        Assert.True((await ReadParticipantAsync(room.Id, speakerB.Id)).IsMuted);
        Assert.Equal(302, (await ReadParticipantAsync(room.Id, speakerB.Id)).TotalSpokenSeconds, precision: 2);
    }

    [Fact]
    public async Task Sweep_WhenHighFrequencyEventsDisabled_EndsTurnWithoutTrackingMicDeactivated()
    {
        _eventTrackerMock.SetupGet(e => e.HighFrequencyEventsEnabled).Returns(false);

        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Mona", "Nour");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        await SeedParticipantAsync(room.Id, speaker.Id, lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-65));

        var ended = await CreateService().SweepAsync();

        Assert.Equal(1, ended);
        Assert.True((await ReadParticipantAsync(room.Id, speaker.Id)).IsMuted);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Single(BroadcastsFor(room.Id));
        _eventTrackerMock.Verify(
            e => e.Track(EventTypes.MicDeactivated, It.IsAny<Guid?>(), It.IsAny<object?>()),
            Times.Never);
    }

    [Fact]
    public async Task Sweep_IgnoresHost_NonLiveRooms_Audience_MutedWithTimeLeft_Inactive_AndUnderLimitSpeakers()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var longAgo = now.AddMinutes(-30);

        var host = await SeedUserAsync("Host", "User");
        var liveRoom = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var scheduledRoom = await SeedRoomAsync(host.Id, RoomStatus.Scheduled, defaultSpeakerDurationMinutes: 5);
        var endedRoom = await SeedRoomAsync(host.Id, RoomStatus.Ended, defaultSpeakerDurationMinutes: 5);
        var cancelledRoom = await SeedRoomAsync(host.Id, RoomStatus.Cancelled, defaultSpeakerDurationMinutes: 5);

        await SeedParticipantAsync(liveRoom.Id, host.Id, isOnStage: true, isMuted: false, totalSpokenSeconds: 600, lastUnmutedAt: longAgo);

        var mutedHostExhausted = await SeedUserAsync("Host", "Two");
        var roomWithMutedHost = await SeedRoomAsync(mutedHostExhausted.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(roomWithMutedHost.Id, mutedHostExhausted.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 600, lastUnmutedAt: null);

        var underLimit = await SeedUserAsync("Under", "Limit");
        await SeedParticipantAsync(liveRoom.Id, underLimit.Id, isOnStage: true, isMuted: false, totalSpokenSeconds: 200, lastUnmutedAt: now.AddSeconds(-99));

        var mutedWithTimeLeft = await SeedUserAsync("Muted", "Remaining");
        await SeedParticipantAsync(liveRoom.Id, mutedWithTimeLeft.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 299, lastUnmutedAt: null);

        var mutedWithExtraTime = await SeedUserAsync("Muted", "Extra");
        await SeedParticipantAsync(liveRoom.Id, mutedWithExtraTime.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 300, lastUnmutedAt: null, extraMinutesGranted: 1);

        var nullTimestamp = await SeedUserAsync("Null", "Stamp");
        await SeedParticipantAsync(liveRoom.Id, nullTimestamp.Id, isOnStage: true, isMuted: false, totalSpokenSeconds: 400, lastUnmutedAt: null);

        var audience = await SeedUserAsync("In", "Audience");
        await SeedParticipantAsync(liveRoom.Id, audience.Id, isOnStage: false, isMuted: true, totalSpokenSeconds: 400, lastUnmutedAt: null);

        var leftUser = await SeedUserAsync("Left", "User");
        await SeedParticipantAsync(liveRoom.Id, leftUser.Id, status: ParticipantStatus.Left, isOnStage: true, isMuted: true, totalSpokenSeconds: 400, lastUnmutedAt: null);

        var kickedUser = await SeedUserAsync("Kicked", "User");
        await SeedParticipantAsync(liveRoom.Id, kickedUser.Id, status: ParticipantStatus.Kicked, isOnStage: true, isMuted: true, totalSpokenSeconds: 400, lastUnmutedAt: null);

        var pendingUser = await SeedUserAsync("Pending", "User");
        await SeedParticipantAsync(liveRoom.Id, pendingUser.Id, status: ParticipantStatus.PendingApproval, isOnStage: true, isMuted: false, totalSpokenSeconds: 400, lastUnmutedAt: longAgo);

        var scheduledSpeaker = await SeedUserAsync("Sched", "Speaker");
        await SeedParticipantAsync(scheduledRoom.Id, scheduledSpeaker.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 400, lastUnmutedAt: null);

        var endedSpeaker = await SeedUserAsync("Ended", "Speaker");
        await SeedParticipantAsync(endedRoom.Id, endedSpeaker.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 400, lastUnmutedAt: null);

        var cancelledSpeaker = await SeedUserAsync("Cancelled", "Speaker");
        await SeedParticipantAsync(cancelledRoom.Id, cancelledSpeaker.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 400, lastUnmutedAt: null);

        var endedCount = await CreateService().SweepAsync();

        Assert.Equal(0, endedCount);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(_broadcasts);
        _eventTrackerMock.Verify(e => e.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);

        Assert.False((await ReadParticipantAsync(liveRoom.Id, host.Id)).IsMuted);
        Assert.False((await ReadParticipantAsync(liveRoom.Id, underLimit.Id)).IsMuted);
    }

    // ===================================================================
    // Stateless Part 2 Media Mute: Failures, Restarts, Reopened Tracks, Grants
    // ===================================================================

    [Fact]
    public async Task Sweep_MediaServerFailsInOneSweep_WorksInNext_NoSecondBroadcastOrEvent()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Salma", "Fathy");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, totalSpokenSeconds: 290, lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-20));

        var attempts = 0;
        _liveKitMock
            .Setup(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                attempts++;
                return attempts == 1
                    ? Task.FromException(new InvalidOperationException("LiveKit transient failure"))
                    : Task.CompletedTask;
            });

        var service = CreateService();

        Assert.Equal(1, await service.SweepAsync());
        Assert.Equal(1, attempts);
        Assert.True((await ReadParticipantAsync(room.Id, speaker.Id)).IsMuted);
        Assert.Single(BroadcastsFor(room.Id));
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, (Guid?)speaker.Id, It.IsAny<object?>()), Times.Once);

        Assert.Equal(0, await service.SweepAsync());
        Assert.Equal(2, attempts);
        Assert.Single(BroadcastsFor(room.Id));
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, (Guid?)speaker.Id, It.IsAny<object?>()), Times.Once);
    }

    [Fact]
    public async Task Sweep_NewServiceInstanceAfterRestart_MutesMutedExhaustedSpeaker()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Restart", "Speaker");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 300, lastUnmutedAt: null);

        var restartedService = CreateService();
        var ended = await restartedService.SweepAsync();

        Assert.Equal(0, ended);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(BroadcastsFor(room.Id));
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);
    }

    [Fact]
    public async Task Sweep_AppReopensTrackAfterToggleMicRefusal_NextSweepMutesAgain()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Reopen", "Speaker");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 305, lastUnmutedAt: null);

        var (hubScope, hub) = CreateRoomHub(speaker.Id);
        using (hubScope)
            await Assert.ThrowsAsync<HubException>(() => hub.ToggleMic(room.Id.ToString(), false));

        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()), Times.Once);

        Assert.Equal(0, await CreateService().SweepAsync());
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GrantExtraTime_WhileMutedAfterFailedMediaMute_MutesBeforeSaveAndNextSweepLeavesHerAlone()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Yara", "Nabil");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, totalSpokenSeconds: 295, lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-10));

        var sequence = new List<string>();
        var firstMuteCall = true;
        _liveKitMock
            .Setup(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (firstMuteCall)
                {
                    firstMuteCall = false;
                    return Task.FromException(new InvalidOperationException("LiveKit down during sweep"));
                }

                sequence.Add("livekit_mute");
                return Task.CompletedTask;
            });

        var service = CreateService();
        Assert.Equal(1, await service.SweepAsync());
        Assert.True((await ReadParticipantAsync(room.Id, speaker.Id)).IsMuted);

        var (hostScope, hostHub) = CreateRoomHub(
            host.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeGrantExtraTimeAsync: () =>
                {
                    sequence.Add("db_save_grant");
                    return Task.CompletedTask;
                }));
        using (hostScope)
            await hostHub.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 5);

        Assert.Equal(new[] { "livekit_mute", "db_save_grant" }, sequence);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.Equal(5, stored.ExtraMinutesGranted);
        Assert.True(stored.IsMuted);

        Assert.Equal(0, await service.SweepAsync());
        Assert.Equal(new[] { "livekit_mute", "db_save_grant" }, sequence);
    }

    [Fact]
    public async Task Sweep_GrantAndUnmuteBetweenPart1AndPart2_Part2LeavesHerAlone()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Dina", "Adel");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id,
            speaker.Id,
            totalSpokenSeconds: 200,
            lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-110));

        var liveKitCallsInGrant = 0;
        var inPart2 = false;
        var liveKitCallsInPart2 = 0;
        _liveKitMock
            .Setup(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                if (inPart2) liveKitCallsInPart2++;
                else liveKitCallsInGrant++;
            })
            .Returns(Task.CompletedTask);

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            beforeQueryExhaustedMutedAsync: async () =>
            {
                var (hostScope, hostHub) = CreateRoomHub(host.Id);
                using (hostScope)
                    await hostHub.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 5);

                var (speakerScope, speakerHub) = CreateRoomHub(speaker.Id);
                using (speakerScope)
                    await speakerHub.ToggleMic(room.Id.ToString(), false);

                inPart2 = true;
            }));

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync();

        Assert.Equal(1, ended);
        Assert.Equal(1, liveKitCallsInGrant);
        Assert.Equal(0, liveKitCallsInPart2);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.False(stored.IsMuted);
        Assert.NotNull(stored.LastUnmutedAt);
        Assert.Equal(5, stored.ExtraMinutesGranted);
    }

    // ===================================================================
    // Concurrency & Load-to-Save Races (Both Orders)
    // ===================================================================

    [Fact]
    public async Task Sweep_TwoConcurrentSweeps_OnlyOneWinsConditionalUpdate()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Nadia", "Kamel");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id,
            speaker.Id,
            totalSpokenSeconds: 200,
            lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-110));

        var barrier = new TwoPartyBarrier();
        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            beforeEndTurnAsync: () => barrier.ArriveAndWaitAsync()));

        var serviceA = CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());
        var serviceB = CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>());

        var results = await Task.WhenAll(serviceA.SweepAsync(), serviceB.SweepAsync());

        Assert.Equal(1, results.Sum());
        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);

        Assert.Single(BroadcastsFor(room.Id));
        _eventTrackerMock.Verify(
            e => e.Track(EventTypes.MicDeactivated, (Guid?)speaker.Id, It.IsAny<object?>()),
            Times.Once);
    }

    [Fact]
    public async Task Race_GrantExtraTime_SweepBetweenLoadAndSave_PreservesTurnEndMutesMediaBeforeGrantAndPreservesExtraMinutes()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Laila", "Samir");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-110);
        await SeedParticipantAsync(room.Id, speaker.Id, totalSpokenSeconds: 200, lastUnmutedAt: unmutedAt);

        var sequence = new List<string>();
        var sweepRan = false;
        var sweepMuteFailed = false;
        _liveKitMock
            .Setup(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (!sweepMuteFailed)
                {
                    sweepMuteFailed = true;
                    return Task.FromException(new InvalidOperationException("LiveKit down during sweep"));
                }

                sequence.Add("grant_livekit_mute");
                return Task.CompletedTask;
            });

        object? extendedPayload = null;
        _eventTrackerMock
            .Setup(e => e.Track(EventTypes.SpeakerTimeExtended, (Guid?)speaker.Id, It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((_, _, payload) => extendedPayload = payload);

        var attempt = 0;
        var (hostScope, hostHub) = CreateRoomHub(
            host.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeGrantExtraTimeAsync: async () =>
                {
                    var current = Interlocked.Increment(ref attempt);
                    sequence.Add($"grant_attempt_{current}");
                    if (!sweepRan)
                    {
                        sweepRan = true;
                        Assert.Equal(1, await CreateService().SweepAsync());
                    }
                }));
        using (hostScope)
            await hostHub.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 5);

        Assert.Equal(new[] { "grant_attempt_1", "grant_livekit_mute", "grant_attempt_2" }, sequence);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);
        Assert.Equal(5, stored.ExtraMinutesGranted);
        Assert.Equal(5, ReadProp<int>(extendedPayload, "totalExtraMinutes"));
        Assert.Contains(BroadcastsFor(room.Id), b => b.Method == "ExtraTimeGranted");
    }

    [Fact]
    public async Task Race_GrantExtraTime_TwoConcurrentGrants_BothCountAndReportRealStoredTotals()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Laila", "Samir");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isMuted: false, totalSpokenSeconds: 60, lastUnmutedAt: DateTime.UtcNow.AddSeconds(-10));

        var extendedEvents = new ConcurrentBag<(int Added, int Total)>();
        _eventTrackerMock
            .Setup(e => e.Track(EventTypes.SpeakerTimeExtended, (Guid?)speaker.Id, It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((_, _, payload) =>
                extendedEvents.Add((ReadProp<int>(payload, "addedMinutes"), ReadProp<int>(payload, "totalExtraMinutes"))));

        var barrier = new TwoPartyBarrier();
        var (hostScopeA, hostHubA) = CreateRoomHub(
            host.Id,
            db => new InterceptingRoomRepository(db, beforeGrantExtraTimeAsync: () => barrier.ArriveAndWaitAsync()));
        var (hostScopeB, hostHubB) = CreateRoomHub(
            host.Id,
            db => new InterceptingRoomRepository(db, beforeGrantExtraTimeAsync: () => barrier.ArriveAndWaitAsync()));

        using (hostScopeA)
        using (hostScopeB)
        {
            await Task.WhenAll(
                hostHubA.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 3),
                hostHubB.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 5));
        }

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.Equal(8, stored.ExtraMinutesGranted);

        var sortedEvents = extendedEvents.OrderBy(e => e.Total).ToArray();
        Assert.Equal(2, sortedEvents.Length);
        Assert.Equal(8, sortedEvents[1].Total);
        Assert.Equal(sortedEvents[0].Added, sortedEvents[0].Total);
        Assert.Equal(8, sortedEvents[0].Added + sortedEvents[1].Added);

        var extraBroadcasts = BroadcastsFor(room.Id).Where(b => b.Method == "ExtraTimeGranted").ToList();
        Assert.Equal(2, extraBroadcasts.Count);
        Assert.Equal(new[] { 3, 5 }, extraBroadcasts.Select(b => ReadProp<int>(b.Payload, "AddedMinutes")).OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task Race_GrantExtraTime_ThreeLostTries_ThrowsClearHubExceptionAndStoresNothing()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Laila", "Samir");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isMuted: false, totalSpokenSeconds: 60, lastUnmutedAt: DateTime.UtcNow.AddSeconds(-10));

        var attempts = 0;
        var (hostScope, hostHub) = CreateRoomHub(
            host.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeGrantExtraTimeAsync: async () =>
                {
                    var nextMuted = Interlocked.Increment(ref attempts) % 2 == 1;
                    await WithDbAsync(otherDb =>
                        otherDb.RoomParticipants
                            .Where(p => p.RoomId == room.Id && p.UserId == speaker.Id)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(p => p.IsMuted, nextMuted)
                                .SetProperty(p => p.LastUnmutedAt, nextMuted ? (DateTime?)null : DateTime.UtcNow)));
                }));

        using (hostScope)
        {
            var ex = await Assert.ThrowsAsync<HubException>(() =>
                hostHub.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 5));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }

        Assert.Equal(3, attempts);
        Assert.Equal(0, (await ReadParticipantAsync(room.Id, speaker.Id)).ExtraMinutesGranted);
        Assert.DoesNotContain(BroadcastsFor(room.Id), b => b.Method == "ExtraTimeGranted");
        _eventTrackerMock.Verify(
            e => e.Track(EventTypes.SpeakerTimeExtended, It.IsAny<Guid?>(), It.IsAny<object?>()),
            Times.Never);
    }

    [Fact]
    public async Task Race_GrantExtraTime_SavesBeforeSweepConditionalUpdate_PreservesUnmutedTurn()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Laila", "Samir");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-110);
        await SeedParticipantAsync(room.Id, speaker.Id, totalSpokenSeconds: 200, lastUnmutedAt: unmutedAt);

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            beforeEndTurnAsync: async () =>
            {
                var (hostScope, hostHub) = CreateRoomHub(host.Id);
                using (hostScope)
                    await hostHub.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 5);
            }));

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync();

        Assert.Equal(0, ended);
        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.False(stored.IsMuted);
        Assert.Equal(unmutedAt, stored.LastUnmutedAt);
        Assert.Equal(5, stored.ExtraMinutesGranted);
        Assert.Equal(200, stored.TotalSpokenSeconds);

        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.DoesNotContain(BroadcastsFor(room.Id), b => b.Method == "MicStatusChanged");
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);
    }

    [Fact]
    public async Task Race_LowerHand_SweepBetweenLoadAndSave_PreservesTurnEndAndDoesNotOverwriteUser()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Original", "Name");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id,
            speaker.Id,
            isOnStage: true,
            isMuted: false,
            isHandRaised: true,
            totalSpokenSeconds: 200,
            lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-110));

        var (speakerScope, speakerHub) = CreateRoomHub(
            speaker.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeSaveChangesAsync: async () =>
                {
                    Assert.Equal(1, await CreateService().SweepAsync());
                    await WithDbAsync(otherDb =>
                        otherDb.Users.Where(u => u.Id == speaker.Id)
                            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FirstName, "Renamed")));
                }));
        using (speakerScope)
            await speakerHub.LowerHand(room.Id.ToString());

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.False(stored.IsHandRaised);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);
        Assert.Equal("Renamed", (await ReadUserAsync(speaker.Id)).FirstName);
    }

    [Fact]
    public async Task Race_LowerHand_SavesBeforeSweepConditionalUpdate_PreservesBoth()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Nour", "Hany");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id,
            speaker.Id,
            isOnStage: true,
            isMuted: false,
            isHandRaised: true,
            totalSpokenSeconds: 200,
            lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-110));

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            beforeEndTurnAsync: async () =>
            {
                var (speakerScope, speakerHub) = CreateRoomHub(speaker.Id);
                using (speakerScope)
                    await speakerHub.LowerHand(room.Id.ToString());
            }));

        Assert.Equal(1, await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync());

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.False(stored.IsHandRaised);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);
    }

    [Fact]
    public async Task Race_ToggleMicMute_SweepBetweenLoadAndSave_PreservesExhaustedTurnEnd()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Hana", "Tarek");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = DateTime.UtcNow.AddSeconds(-99);
        await SeedParticipantAsync(room.Id, speaker.Id, totalSpokenSeconds: 200, lastUnmutedAt: unmutedAt);
        _clock.SetUtcNow(new DateTimeOffset(unmutedAt.AddSeconds(110), TimeSpan.Zero));

        var (speakerScope, speakerHub) = CreateRoomHub(
            speaker.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeSelfMuteAsync: async () =>
                {
                    Assert.Equal(1, await CreateService().SweepAsync());
                }));
        using (speakerScope)
            await speakerHub.ToggleMic(room.Id.ToString(), muteStatus: true);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);
        _eventTrackerMock.Verify(
            e => e.Track(
                EventTypes.MicDeactivated,
                (Guid?)speaker.Id,
                It.Is<object?>(p => ReadProp<string>(p, "reason") == "self_muted")),
            Times.Never);
    }

    [Fact]
    public async Task Race_ToggleMicMute_CommitsBeforeSweepConditionalUpdate_DoesNotDoubleCount()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Hana", "Tarek");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = DateTime.UtcNow.AddSeconds(-120);
        await SeedParticipantAsync(room.Id, speaker.Id, totalSpokenSeconds: 200, lastUnmutedAt: unmutedAt);
        _clock.SetUtcNow(DateTimeOffset.UtcNow);

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            beforeEndTurnAsync: async () =>
            {
                var (hubScope, hub) = CreateRoomHub(speaker.Id);
                using (hubScope)
                    await hub.ToggleMic(room.Id.ToString(), muteStatus: true);
            }));

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync();

        Assert.Equal(0, ended);
        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.InRange(stored.TotalSpokenSeconds, 315, 325);
        _eventTrackerMock.Verify(
            e => e.Track(
                EventTypes.MicDeactivated,
                (Guid?)speaker.Id,
                It.Is<object?>(p => ReadProp<string>(p, "reason") == "time_exhausted")),
            Times.Never);
    }

    [Fact]
    public async Task Race_DuplicateToggleMicUnmute_SweepBetweenLoadAndSave_PreservesTurnEnd()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Maya", "Adel");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = DateTime.UtcNow.AddSeconds(-95);
        await SeedParticipantAsync(room.Id, speaker.Id, isMuted: false, totalSpokenSeconds: 200, lastUnmutedAt: unmutedAt);
        _clock.SetUtcNow(new DateTimeOffset(unmutedAt.AddSeconds(110), TimeSpan.Zero));

        var (speakerScope, speakerHub) = CreateRoomHub(
            speaker.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeGetFreshStateAsync: async () =>
                {
                    Assert.Equal(1, await CreateService().SweepAsync());
                }));
        using (speakerScope)
            await speakerHub.ToggleMic(room.Id.ToString(), muteStatus: false);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);

        var micBroadcasts = BroadcastsFor(room.Id).Where(b => b.Method == "MicStatusChanged").ToList();
        var lastBroadcast = Assert.Single(micBroadcasts);
        Assert.True(ReadProp<bool>(lastBroadcast.Payload, "IsMuted"));
        Assert.Equal(0, ReadProp<int>(lastBroadcast.Payload, "RemainingSeconds"));
    }

    [Fact]
    public async Task Race_DuplicateToggleMicUnmute_SavesBeforeSweepConditionalUpdate_SweepEndsTurn()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Maya", "Adel");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = DateTime.UtcNow.AddSeconds(-95);
        await SeedParticipantAsync(room.Id, speaker.Id, isMuted: false, totalSpokenSeconds: 200, lastUnmutedAt: unmutedAt);
        _clock.SetUtcNow(new DateTimeOffset(unmutedAt.AddSeconds(110), TimeSpan.Zero));

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            beforeEndTurnAsync: async () =>
            {
                var (speakerScope, speakerHub) = CreateRoomHub(speaker.Id);
                using (speakerScope)
                    await speakerHub.ToggleMic(room.Id.ToString(), muteStatus: false);
            }));

        Assert.Equal(1, await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync());

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);

        var micBroadcasts = BroadcastsFor(room.Id).Where(b => b.Method == "MicStatusChanged").ToList();
        Assert.Equal(2, micBroadcasts.Count);
        Assert.False(ReadProp<bool>(micBroadcasts[0].Payload, "IsMuted"));
        Assert.True(ReadProp<bool>(micBroadcasts[^1].Payload, "IsMuted"));
        Assert.Equal(0, ReadProp<int>(micBroadcasts[^1].Payload, "RemainingSeconds"));
    }

    [Theory]
    [InlineData("sweep")]
    [InlineData("move_to_audience")]
    [InlineData("kick")]
    [InlineData("leave")]
    [InlineData("end_room")]
    public async Task Race_ToggleMicUnmute_ConcurrentCloseCommittedBetweenLoadAndSave_RowStaysClosedAndNoUnmuteBroadcast(
        string concurrentAction)
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Farah", "Zaki");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id,
            speaker.Id,
            isOnStage: true,
            isMuted: true,
            totalSpokenSeconds: 200,
            lastUnmutedAt: null);

        var (speakerScope, speakerHub) = CreateRoomHub(
            speaker.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeUnmuteAsync: async () =>
                {
                    switch (concurrentAction)
                    {
                        case "sweep":
                            var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-110);
                            await WithDbAsync(otherDb =>
                                otherDb.RoomParticipants
                                    .Where(p => p.RoomId == room.Id && p.UserId == speaker.Id)
                                    .ExecuteUpdateAsync(s => s
                                        .SetProperty(p => p.IsMuted, false)
                                        .SetProperty(p => p.LastUnmutedAt, unmutedAt)));
                            Assert.Equal(1, await CreateService().SweepAsync());
                            break;

                        case "move_to_audience":
                            var (demoteScope, demoteHub) = CreateRoomHub(host.Id);
                            using (demoteScope)
                                await demoteHub.MoveToAudience(room.Id.ToString(), speaker.Id.ToString());
                            break;

                        case "kick":
                            var (kickScope, kickHub) = CreateRoomHub(host.Id);
                            using (kickScope)
                                await kickHub.KickUser(room.Id.ToString(), speaker.Id.ToString());
                            break;

                        case "leave":
                            var (leaveScope, leaveService) = CreateRoomService();
                            using (leaveScope)
                                await leaveService.LeaveRoomCleanupAsync(room.Id, speaker.Id);
                            break;

                        case "end_room":
                            var (endScope, endService) = CreateRoomService();
                            using (endScope)
                                Assert.True((await endService.EndRoomAsync(room.Id, host.Id)).Succeeded);
                            break;

                        default:
                            throw new ArgumentOutOfRangeException(nameof(concurrentAction), concurrentAction, null);
                    }
                }));

        using (speakerScope)
            await speakerHub.ToggleMic(room.Id.ToString(), muteStatus: false);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        if (concurrentAction == "sweep")
        {
            Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);
            Assert.True(stored.IsOnStage);
        }
        else
        {
            Assert.False(stored.IsOnStage);
        }

        _eventTrackerMock.Verify(
            e => e.Track(EventTypes.MicActivated, It.IsAny<Guid?>(), It.IsAny<object?>()),
            Times.Never);

        var micBroadcasts = BroadcastsFor(room.Id).Where(b => b.Method == "MicStatusChanged").ToList();
        Assert.DoesNotContain(micBroadcasts, b => !ReadProp<bool>(b.Payload, "IsMuted"));
        if (micBroadcasts.Count > 0)
            Assert.True(ReadProp<bool>(micBroadcasts[^1].Payload, "IsMuted"));
    }

    [Fact]
    public async Task Race_ToggleMicUnmute_GrantCommittedBetweenLoadAndSave_StillUnmutesAndKeepsGrant()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Farah", "Zaki");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 200, lastUnmutedAt: null);

        var (speakerScope, speakerHub) = CreateRoomHub(
            speaker.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeUnmuteAsync: async () =>
                {
                    var (hostScope, hostHub) = CreateRoomHub(host.Id);
                    using (hostScope)
                        await hostHub.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 5);
                }));

        using (speakerScope)
            await speakerHub.ToggleMic(room.Id.ToString(), muteStatus: false);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.False(stored.IsMuted);
        Assert.NotNull(stored.LastUnmutedAt);
        Assert.Equal(5, stored.ExtraMinutesGranted);
        var micBroadcast = Assert.Single(BroadcastsFor(room.Id), b => b.Method == "MicStatusChanged");
        Assert.False(ReadProp<bool>(micBroadcast.Payload, "IsMuted"));
    }

    [Fact]
    public async Task ToggleMic_RefusalOnRunningExhaustedTurn_ThenGrantBeforeNextSweep_ClosesTurnWithNoHiddenClock()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Reem", "Kamal");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = DateTime.UtcNow.AddSeconds(-110);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isMuted: false, totalSpokenSeconds: 200, lastUnmutedAt: unmutedAt);

        var deactivatedPayloads = new List<object?>();
        _eventTrackerMock
            .Setup(e => e.Track(EventTypes.MicDeactivated, (Guid?)speaker.Id, It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((_, _, payload) => deactivatedPayloads.Add(payload));

        var (speakerScope, speakerHub) = CreateRoomHub(speaker.Id);
        using (speakerScope)
        {
            var ex = await Assert.ThrowsAsync<HubException>(() =>
                speakerHub.ToggleMic(room.Id.ToString(), muteStatus: false));
            Assert.Equal("Your time is up! The host needs to grant you more time.", ex.Message);
        }

        var afterRefusal = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(afterRefusal.IsMuted);
        Assert.Null(afterRefusal.LastUnmutedAt);
        Assert.InRange(afterRefusal.TotalSpokenSeconds, 308, 320);

        var (hostScope, hostHub) = CreateRoomHub(host.Id);
        using (hostScope)
            await hostHub.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 5);

        _clock.SetUtcNow(DateTimeOffset.UtcNow.AddSeconds(30));
        Assert.Equal(0, await CreateService().SweepAsync());

        var afterGrantAndSweep = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(afterGrantAndSweep.IsMuted);
        Assert.Null(afterGrantAndSweep.LastUnmutedAt);
        Assert.Equal(5, afterGrantAndSweep.ExtraMinutesGranted);
        Assert.Equal(afterRefusal.TotalSpokenSeconds, afterGrantAndSweep.TotalSpokenSeconds, precision: 3);

        var deactivated = Assert.Single(deactivatedPayloads);
        Assert.Equal("time_exhausted", ReadProp<string>(deactivated, "reason"));
        Assert.Equal(room.Id, ReadProp<Guid>(deactivated, "roomId"));
        Assert.False(ReadProp<bool>(deactivated, "wasInitialHostMic"));

        var micBroadcast = Assert.Single(BroadcastsFor(room.Id), b => b.Method == "MicStatusChanged");
        Assert.True(ReadProp<bool>(micBroadcast.Payload, "IsMuted"));
        Assert.Equal(0, ReadProp<int>(micBroadcast.Payload, "RemainingSeconds"));
        Assert.Single(BroadcastsFor(room.Id), b => b.Method == "ExtraTimeGranted");
    }

    [Fact]
    public async Task ToggleMic_RefusalOnRunningExhaustedTurn_WhenSweepEndsTurnFirst_EmitsSingleDeactivationAndBroadcast()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Reem", "Kamal");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        var unmutedAt = DateTime.UtcNow.AddSeconds(-110);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isMuted: false, totalSpokenSeconds: 200, lastUnmutedAt: unmutedAt);
        _clock.SetUtcNow(new DateTimeOffset(unmutedAt.AddSeconds(110), TimeSpan.Zero));

        var (speakerScope, speakerHub) = CreateRoomHub(
            speaker.Id,
            db => new InterceptingRoomRepository(
                db,
                beforeEndTurnAsync: async () =>
                {
                    Assert.Equal(1, await CreateService().SweepAsync());
                }));

        using (speakerScope)
        {
            await Assert.ThrowsAsync<HubException>(() =>
                speakerHub.ToggleMic(room.Id.ToString(), muteStatus: false));
        }

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);

        _eventTrackerMock.Verify(
            e => e.Track(EventTypes.MicDeactivated, (Guid?)speaker.Id, It.IsAny<object?>()),
            Times.Once);
        Assert.Single(BroadcastsFor(room.Id), b => b.Method == "MicStatusChanged");
    }

    [Theory]
    [InlineData("move_to_audience", ParticipantStatus.Active)]
    [InlineData("kick", ParticipantStatus.Kicked)]
    [InlineData("leave", ParticipantStatus.Left)]
    [InlineData("end_room", ParticipantStatus.Left)]
    public async Task Race_StageExit_AgainstConcurrentUnmuteAndExtraTime_WritesResetColumnsAndPreservesExtraMinutes(
        string exitAction,
        ParticipantStatus expectedStatus)
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Salma", "Adel");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id,
            speaker.Id,
            isOnStage: true,
            isMuted: true,
            isHandRaised: false,
            totalSpokenSeconds: 120,
            lastUnmutedAt: null,
            extraMinutesGranted: 0);

        async Task RunConcurrentUnmuteAndGrantAsync()
        {
            if (exitAction == "end_room")
            {
                // EndRoomAsync commits RoomStatus.Ended before loading participants, so
                // ToggleMic(false) would already reject; update the row directly to prove
                // ResetParticipantStageStateAsync still forces the reset columns on save.
                await WithDbAsync(otherDb =>
                    otherDb.RoomParticipants
                        .Where(p => p.RoomId == room.Id && p.UserId == speaker.Id)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(p => p.IsMuted, false)
                            .SetProperty(p => p.LastUnmutedAt, DateTime.UtcNow)));
            }
            else
            {
                var (unmuteScope, unmuteHub) = CreateRoomHub(speaker.Id);
                using (unmuteScope)
                    await unmuteHub.ToggleMic(room.Id.ToString(), muteStatus: false);
            }

            var (grantScope, grantHub) = CreateRoomHub(host.Id);
            using (grantScope)
                await grantHub.GrantExtraTime(room.Id.ToString(), speaker.Id.ToString(), 4);

            var midState = await ReadParticipantAsync(room.Id, speaker.Id);
            Assert.False(midState.IsMuted);
            Assert.NotNull(midState.LastUnmutedAt);
            Assert.Equal(4, midState.ExtraMinutesGranted);
        }

        await ExecuteStageExitAsync(exitAction, room.Id, host.Id, speaker.Id, RunConcurrentUnmuteAndGrantAsync);

        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.Equal(expectedStatus, stored.Status);
        Assert.False(stored.IsOnStage);
        Assert.True(stored.IsMuted);
        Assert.False(stored.IsHandRaised);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(4, stored.ExtraMinutesGranted);
        Assert.Equal(120, stored.TotalSpokenSeconds, precision: 2);
    }

    [Theory]
    [InlineData("move_to_audience", ParticipantStatus.Active)]
    [InlineData("kick", ParticipantStatus.Kicked)]
    [InlineData("leave", ParticipantStatus.Left)]
    [InlineData("end_room", ParticipantStatus.Left)]
    public async Task Race_StageExit_AgainstConcurrentApproveToStageAndExtraTime_WritesResetColumnsAndPreservesExtraMinutes(
        string exitAction,
        ParticipantStatus expectedStatus)
    {
        var host = await SeedUserAsync("Host", "One");
        var participant = await SeedUserAsync("Salma", "Adel");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id,
            participant.Id,
            isOnStage: false,
            isMuted: true,
            isHandRaised: false,
            totalSpokenSeconds: 80,
            lastUnmutedAt: null,
            extraMinutesGranted: 0);

        async Task RunConcurrentApproveAndGrantAsync()
        {
            var (approveScope, approveHub) = CreateRoomHub(host.Id);
            using (approveScope)
                await approveHub.ApproveToStage(room.Id.ToString(), participant.Id.ToString());

            var (grantScope, grantHub) = CreateRoomHub(host.Id);
            using (grantScope)
                await grantHub.GrantExtraTime(room.Id.ToString(), participant.Id.ToString(), 3);

            var midState = await ReadParticipantAsync(room.Id, participant.Id);
            Assert.True(midState.IsOnStage);
            Assert.Equal(3, midState.ExtraMinutesGranted);
        }

        await ExecuteStageExitAsync(exitAction, room.Id, host.Id, participant.Id, RunConcurrentApproveAndGrantAsync);

        var stored = await ReadParticipantAsync(room.Id, participant.Id);
        Assert.Equal(expectedStatus, stored.Status);
        Assert.False(stored.IsOnStage);
        Assert.True(stored.IsMuted);
        Assert.False(stored.IsHandRaised);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(3, stored.ExtraMinutesGranted);
        Assert.Equal(80, stored.TotalSpokenSeconds, precision: 2);
    }

    private async Task ExecuteStageExitAsync(
        string exitAction,
        Guid roomId,
        Guid hostId,
        Guid targetUserId,
        Func<Task> beforeSaveHook)
    {
        var fired = false;
        Func<Task> runOnce = async () =>
        {
            if (fired)
                return;
            fired = true;
            await beforeSaveHook();
        };

        switch (exitAction)
        {
            case "move_to_audience":
                var (demoteScope, demoteHub) = CreateRoomHub(
                    hostId,
                    db => new InterceptingRoomRepository(db, beforeSaveChangesAsync: runOnce));
                using (demoteScope)
                    await demoteHub.MoveToAudience(roomId.ToString(), targetUserId.ToString());
                break;

            case "kick":
                var (kickScope, kickHub) = CreateRoomHub(
                    hostId,
                    db => new InterceptingRoomRepository(db, beforeSaveChangesAsync: runOnce));
                using (kickScope)
                    await kickHub.KickUser(roomId.ToString(), targetUserId.ToString());
                break;

            case "leave":
                var (leaveScope, leaveService) = CreateRoomService(
                    db => new InterceptingRoomRepository(db, beforeSaveChangesAsync: runOnce));
                using (leaveScope)
                    await leaveService.LeaveRoomCleanupAsync(roomId, targetUserId);
                break;

            case "end_room":
                var (endScope, endService) = CreateRoomService(
                    db => new InterceptingRoomRepository(db, beforeSaveChangesAsync: runOnce));
                using (endScope)
                    Assert.True((await endService.EndRoomAsync(roomId, hostId)).Succeeded);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(exitAction), exitAction, null);
        }
    }

    [Fact]
    public async Task Sweep_NoExhaustedMutedSpeakers_DoesNotResolveLiveKitService()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Quiet", "Speaker");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isMuted: false, totalSpokenSeconds: 30, lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-20));

        var liveKitResolved = 0;
        using var provider = BuildScopedProvider(
            liveKitFactory: _ =>
            {
                Interlocked.Increment(ref liveKitResolved);
                throw new InvalidOperationException("ILiveKitService must not be resolved when nobody needs muting.");
            });

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync();

        Assert.Equal(0, ended);
        Assert.Equal(0, liveKitResolved);
    }

    [Fact]
    public async Task Sweep_EmptyLiveKitServerUrl_StillEndsTurnsInDatabaseBroadcastsAndTracks()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("NoUrl", "Speaker");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id,
            speaker.Id,
            isOnStage: true,
            isMuted: false,
            totalSpokenSeconds: 200,
            lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-110));

        using var httpClient = new HttpClient();
        using var provider = BuildScopedProvider(
            liveKitFactory: _ => new LiveKitService(
                httpClient,
                Options.Create(new LiveKitSettings
                {
                    ServerUrl = "",
                    ApiKey = "key",
                    ApiSecret = "secret_must_be_at_least_32_bytes_long!"
                })));

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync();

        Assert.Equal(1, ended);
        var stored = await ReadParticipantAsync(room.Id, speaker.Id);
        Assert.True(stored.IsMuted);
        Assert.Null(stored.LastUnmutedAt);
        Assert.Equal(310, stored.TotalSpokenSeconds, precision: 2);
        Assert.Single(BroadcastsFor(room.Id), b => b.Method == "MicStatusChanged");
        _eventTrackerMock.Verify(
            e => e.Track(EventTypes.MicDeactivated, (Guid?)speaker.Id, It.IsAny<object?>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdateParticipantAsync_DetachedEntity_StillPersistsChanges()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Detached", "Speaker");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(room.Id, speaker.Id, isOnStage: true, isHandRaised: false);

        var detached = await ReadParticipantAsync(room.Id, speaker.Id);
        detached.IsHandRaised = true;

        using (var scope = _baseProvider.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IRoomRepository>();
            await repo.UpdateParticipantAsync(detached);
            await repo.SaveChangesAsync();
        }

        Assert.True((await ReadParticipantAsync(room.Id, speaker.Id)).IsHandRaised);
    }

    // ===================================================================
    // Hanging Media Calls, Concurrency Cap, Rotation, Fault Isolation, Shutdown
    // ===================================================================

    [Fact]
    public async Task Sweep_HangingMediaCall_Part1AlreadyEndedTurns_Part2StopsAtBudgetAndRotatesOrder()
    {
        var host = await SeedUserAsync("Host", "One");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-70);

        var part1Speakers = new[] { await SeedUserAsync("Part1", "A"), await SeedUserAsync("Part1", "B") };
        foreach (var s in part1Speakers)
            await SeedParticipantAsync(room.Id, s.Id, isOnStage: true, isMuted: false, lastUnmutedAt: unmutedAt);

        var part2OnlySpeakers = new[]
        {
            await SeedUserAsync("Part2", "C"),
            await SeedUserAsync("Part2", "D"),
            await SeedUserAsync("Part2", "E"),
            await SeedUserAsync("Part2", "F")
        };
        foreach (var s in part2OnlySpeakers)
            await SeedParticipantAsync(room.Id, s.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 65, lastUnmutedAt: null);

        var firstSweepStarted = new ConcurrentBag<Guid>();
        var inFlight = 0;
        var peakConcurrency = 0;
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _liveKitMock
            .Setup(l => l.MuteParticipantMicrophoneAsync(room.Id, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, CancellationToken>(async (_, uid, ct) =>
            {
                var current = Interlocked.Increment(ref inFlight);
                int prev;
                do
                {
                    prev = Volatile.Read(ref peakConcurrency);
                } while (current > prev && Interlocked.CompareExchange(ref peakConcurrency, current, prev) != prev);

                try
                {
                    firstSweepStarted.Add(uid);
                    if (firstSweepStarted.Count >= SpeakingTimeLimitService.MaxConcurrentMediaMutes)
                        fourStarted.TrySetResult();

                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            });

        var manualClock = new ManualTimerTimeProvider(_clock.GetUtcNow());
        var service = CreateService(timeProvider: manualClock);

        var sweepTask = service.SweepAsync();
        await fourStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        foreach (var s in part1Speakers)
            Assert.True((await ReadParticipantAsync(room.Id, s.Id)).IsMuted);
        Assert.Equal(2, BroadcastsFor(room.Id).Count);
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Exactly(2));

        var part2Budget = await manualClock.WaitForTimerAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(4), part2Budget);
        manualClock.FireNextTimer();

        Assert.Equal(2, await sweepTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(SpeakingTimeLimitService.MaxConcurrentMediaMutes, peakConcurrency);
        Assert.Equal(SpeakingTimeLimitService.MaxConcurrentMediaMutes, firstSweepStarted.Count);

        var allIds = part1Speakers.Concat(part2OnlySpeakers).Select(u => u.Id).ToHashSet();
        var missedInFirstSweep = allIds.Except(firstSweepStarted).ToHashSet();
        Assert.Equal(2, missedInFirstSweep.Count);

        var secondSweepStarted = new ConcurrentBag<Guid>();
        var secondFourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _liveKitMock
            .Setup(l => l.MuteParticipantMicrophoneAsync(room.Id, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, CancellationToken>(async (_, uid, ct) =>
            {
                secondSweepStarted.Add(uid);
                if (secondSweepStarted.Count >= SpeakingTimeLimitService.MaxConcurrentMediaMutes)
                    secondFourStarted.TrySetResult();

                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });

        var secondSweepTask = service.SweepAsync();
        await secondFourStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await manualClock.WaitForTimerAsync(TimeSpan.FromSeconds(5));
        manualClock.FireNextTimer();

        Assert.Equal(0, await secondSweepTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Subset(secondSweepStarted.ToHashSet(), missedInFirstSweep);
    }

    [Fact]
    public async Task Sweep_Part1Failure_DoesNotStopPart2MediaMute()
    {
        var host = await SeedUserAsync("Host", "One");
        var mutedExhausted = await SeedUserAsync("Muted", "Exhausted");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        await SeedParticipantAsync(room.Id, mutedExhausted.Id, isOnStage: true, isMuted: true, totalSpokenSeconds: 70, lastUnmutedAt: null);

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            beforeQuerySpeakersAsync: () => Task.FromException(new InvalidOperationException("Part 1 DB error"))));

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync();

        Assert.Equal(0, ended);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(room.Id, mutedExhausted.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Sweep_OneSpeakerDbFailure_DoesNotStopOtherSpeakersOrRooms()
    {
        var host = await SeedUserAsync("Host", "One");
        var speakerA = await SeedUserAsync("Failing", "Speaker");
        var speakerB = await SeedUserAsync("Healthy", "Speaker");
        var roomA = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        var roomB = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-70);
        await SeedParticipantAsync(roomA.Id, speakerA.Id, lastUnmutedAt: unmutedAt);
        await SeedParticipantAsync(roomB.Id, speakerB.Id, lastUnmutedAt: unmutedAt);

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            beforeEndTurnForUserAsync: (_, uid) => uid == speakerA.Id
                ? Task.FromException(new InvalidOperationException("Simulated DB failure"))
                : Task.CompletedTask));

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>()).SweepAsync();

        Assert.Equal(1, ended);
        Assert.False((await ReadParticipantAsync(roomA.Id, speakerA.Id)).IsMuted);
        Assert.True((await ReadParticipantAsync(roomB.Id, speakerB.Id)).IsMuted);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(roomA.Id, speakerA.Id, It.IsAny<CancellationToken>()), Times.Never);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(roomB.Id, speakerB.Id, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(BroadcastsFor(roomA.Id));
        Assert.Single(BroadcastsFor(roomB.Id));
    }

    [Fact]
    public async Task Sweep_OneRoomSignalRFailure_StillTracksEventAndProcessesOtherRooms()
    {
        var host = await SeedUserAsync("Host", "One");
        var speakerA = await SeedUserAsync("SignalR", "Fail");
        var speakerB = await SeedUserAsync("SignalR", "Ok");
        var roomA = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        var roomB = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-70);
        await SeedParticipantAsync(roomA.Id, speakerA.Id, lastUnmutedAt: unmutedAt);
        await SeedParticipantAsync(roomB.Id, speakerB.Id, lastUnmutedAt: unmutedAt);

        var failingProxy = new Mock<IClientProxy>();
        failingProxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SignalR hub failure"));

        _hubClientsMock.Setup(c => c.Group(roomA.Id.ToString())).Returns(failingProxy.Object);

        var ended = await CreateService().SweepAsync();

        Assert.Equal(2, ended);
        Assert.True((await ReadParticipantAsync(roomA.Id, speakerA.Id)).IsMuted);
        Assert.True((await ReadParticipantAsync(roomB.Id, speakerB.Id)).IsMuted);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(roomA.Id, speakerA.Id, It.IsAny<CancellationToken>()), Times.Once);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(roomB.Id, speakerB.Id, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Single(BroadcastsFor(roomB.Id));
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, (Guid?)speakerA.Id, It.IsAny<object?>()), Times.Once);
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, (Guid?)speakerB.Id, It.IsAny<object?>()), Times.Once);
    }

    [Fact]
    public async Task Sweep_OneSpeakerLiveKitFailure_DoesNotStopOtherSpeakers()
    {
        var host = await SeedUserAsync("Host", "One");
        var speakerA = await SeedUserAsync("Media", "Fail");
        var speakerB = await SeedUserAsync("Media", "Ok");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-70);
        await SeedParticipantAsync(room.Id, speakerA.Id, lastUnmutedAt: unmutedAt);
        await SeedParticipantAsync(room.Id, speakerB.Id, lastUnmutedAt: unmutedAt);

        _liveKitMock.Setup(l => l.MuteParticipantMicrophoneAsync(room.Id, speakerA.Id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("LiveKit timed out for A"));

        var ended = await CreateService().SweepAsync();

        Assert.Equal(2, ended);
        Assert.True((await ReadParticipantAsync(room.Id, speakerA.Id)).IsMuted);
        Assert.True((await ReadParticipantAsync(room.Id, speakerB.Id)).IsMuted);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(room.Id, speakerB.Id, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(2, BroadcastsFor(room.Id).Count);
    }

    [Fact]
    public async Task Sweep_ShutdownRightAfterCommit_StillBroadcastsAndTracksMicDeactivated()
    {
        var host = await SeedUserAsync("Host", "One");
        var speakerA = await SeedUserAsync("First", "Committed");
        var speakerB = await SeedUserAsync("Second", "Skipped");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        var unmutedAt = _clock.GetUtcNow().UtcDateTime.AddSeconds(-70);
        await SeedParticipantAsync(room.Id, speakerA.Id, lastUnmutedAt: unmutedAt);
        await SeedParticipantAsync(room.Id, speakerB.Id, lastUnmutedAt: unmutedAt);

        using var shutdownCts = new CancellationTokenSource();

        using var provider = BuildScopedProvider(db => new InterceptingRoomRepository(
            db,
            afterEndTurnAsync: () =>
            {
                shutdownCts.Cancel();
                return Task.CompletedTask;
            }));

        var ended = await CreateService(scopeFactory: provider.GetRequiredService<IServiceScopeFactory>())
            .SweepAsync(shutdownCts.Token);

        Assert.Equal(1, ended);
        var broadcast = Assert.Single(BroadcastsFor(room.Id));
        Assert.Equal("MicStatusChanged", broadcast.Method);
        Assert.Equal(CancellationToken.None, broadcast.Token);
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Once);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NonShutdownTaskCanceledException_DoesNotStopService()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("Recovered", "Speaker");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 1);
        await SeedParticipantAsync(room.Id, speaker.Id, lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-70));

        var scopeCalls = 0;
        var innerFactory = _baseProvider.GetRequiredService<IServiceScopeFactory>();
        var flakyFactory = new Mock<IServiceScopeFactory>();
        flakyFactory.Setup(f => f.CreateScope()).Returns(() =>
        {
            if (Interlocked.Increment(ref scopeCalls) == 1)
                throw new TaskCanceledException("Non-shutdown transient cancellation");
            return innerFactory.CreateScope();
        });

        var manualClock = new ManualTimerTimeProvider(_clock.GetUtcNow());
        var service = CreateService(
            scopeFactory: flakyFactory.Object,
            settings: new RoomLifecycleSettings(),
            timeProvider: manualClock);

        await service.StartAsync(CancellationToken.None);
        try
        {
            var firstDelay = await manualClock.WaitForTimerAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TimeSpan.FromSeconds(5), firstDelay);

            manualClock.FireNextTimer();
            await WaitForDelayAsync(manualClock, TimeSpan.FromSeconds(5));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.True(scopeCalls >= 2);
        Assert.True((await ReadParticipantAsync(room.Id, speaker.Id)).IsMuted);
        _liveKitMock.Verify(l => l.MuteParticipantMicrophoneAsync(room.Id, speaker.Id, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Single(BroadcastsFor(room.Id));
    }

    private static async Task WaitForDelayAsync(ManualTimerTimeProvider clock, TimeSpan expectedDelay)
    {
        for (var i = 0; i < 4; i++)
        {
            var delay = await clock.WaitForTimerAsync(TimeSpan.FromSeconds(5));
            if (delay == expectedDelay)
                return;
        }

        Assert.Fail($"Expected timer with delay {expectedDelay}.");
    }

    // ===================================================================
    // Test Infrastructure
    // ===================================================================

    private sealed class TwoPartyBarrier
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public async Task ArriveAndWaitAsync()
        {
            if (Interlocked.Increment(ref _arrived) >= 2)
            {
                _released.TrySetResult();
                return;
            }

            await _released.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class InterceptingRoomRepository : RoomRepository, IRoomRepository
    {
        private readonly Func<Task>? _beforeQuerySpeakersAsync;
        private readonly Func<Task>? _beforeQueryExhaustedMutedAsync;
        private readonly Func<Task>? _beforeEndTurnAsync;
        private readonly Func<Guid, Guid, Task>? _beforeEndTurnForUserAsync;
        private readonly Func<Task>? _afterEndTurnAsync;
        private readonly Func<Task>? _beforeSelfMuteAsync;
        private readonly Func<Task>? _beforeUnmuteAsync;
        private readonly Func<Task>? _beforeGetFreshStateAsync;
        private readonly Func<Task>? _beforeGrantExtraTimeAsync;
        private readonly Func<Task>? _beforeSaveChangesAsync;

        public InterceptingRoomRepository(
            AppDbContext dbContext,
            Func<Task>? beforeQuerySpeakersAsync = null,
            Func<Task>? beforeQueryExhaustedMutedAsync = null,
            Func<Task>? beforeEndTurnAsync = null,
            Func<Guid, Guid, Task>? beforeEndTurnForUserAsync = null,
            Func<Task>? afterEndTurnAsync = null,
            Func<Task>? beforeSelfMuteAsync = null,
            Func<Task>? beforeUnmuteAsync = null,
            Func<Task>? beforeGetFreshStateAsync = null,
            Func<Task>? beforeGrantExtraTimeAsync = null,
            Func<Task>? beforeSaveChangesAsync = null)
            : base(dbContext)
        {
            _beforeQuerySpeakersAsync = beforeQuerySpeakersAsync;
            _beforeQueryExhaustedMutedAsync = beforeQueryExhaustedMutedAsync;
            _beforeEndTurnAsync = beforeEndTurnAsync;
            _beforeEndTurnForUserAsync = beforeEndTurnForUserAsync;
            _afterEndTurnAsync = afterEndTurnAsync;
            _beforeSelfMuteAsync = beforeSelfMuteAsync;
            _beforeUnmuteAsync = beforeUnmuteAsync;
            _beforeGetFreshStateAsync = beforeGetFreshStateAsync;
            _beforeGrantExtraTimeAsync = beforeGrantExtraTimeAsync;
            _beforeSaveChangesAsync = beforeSaveChangesAsync;
        }

        async Task<List<ActiveSpeakerTurnRow>> IRoomRepository.GetActiveUnmutedStageSpeakersAsync(CancellationToken ct)
        {
            if (_beforeQuerySpeakersAsync is not null)
                await _beforeQuerySpeakersAsync();

            return await base.GetActiveUnmutedStageSpeakersAsync(ct);
        }

        async Task<List<ExhaustedMutedSpeakerRow>> IRoomRepository.GetExhaustedMutedStageSpeakersAsync(CancellationToken ct)
        {
            if (_beforeQueryExhaustedMutedAsync is not null)
                await _beforeQueryExhaustedMutedAsync();

            return await base.GetExhaustedMutedStageSpeakersAsync(ct);
        }

        async Task<bool> IRoomRepository.TryEndExhaustedSpeakerTurnAsync(
            EndSpeakerTurnRequest request,
            CancellationToken ct)
        {
            if (_beforeEndTurnAsync is not null)
                await _beforeEndTurnAsync();

            if (_beforeEndTurnForUserAsync is not null)
                await _beforeEndTurnForUserAsync(request.RoomId, request.UserId);

            var updated = await base.TryEndExhaustedSpeakerTurnAsync(request, ct);

            if (updated && _afterEndTurnAsync is not null)
                await _afterEndTurnAsync();

            return updated;
        }

        async Task<bool> IRoomRepository.TrySelfMuteSpeakerTurnAsync(
            MuteSpeakerTurnRequest request,
            CancellationToken ct)
        {
            if (_beforeSelfMuteAsync is not null)
                await _beforeSelfMuteAsync();

            return await base.TrySelfMuteSpeakerTurnAsync(request, ct);
        }

        async Task<bool> IRoomRepository.TryUnmuteSpeakerTurnAsync(
            UnmuteSpeakerTurnRequest request,
            CancellationToken ct)
        {
            if (_beforeUnmuteAsync is not null)
                await _beforeUnmuteAsync();

            return await base.TryUnmuteSpeakerTurnAsync(request, ct);
        }

        async Task<SpeakerTurnStateRow?> IRoomRepository.GetFreshSpeakerTurnStateAsync(
            Guid roomId,
            Guid userId,
            CancellationToken ct)
        {
            if (_beforeGetFreshStateAsync is not null)
                await _beforeGetFreshStateAsync();

            return await base.GetFreshSpeakerTurnStateAsync(roomId, userId, ct);
        }

        async Task<int?> IRoomRepository.TryGrantExtraTimeAsync(
            GrantExtraTimeRequest request,
            CancellationToken ct)
        {
            if (_beforeGrantExtraTimeAsync is not null)
                await _beforeGrantExtraTimeAsync();

            return await base.TryGrantExtraTimeAsync(request, ct);
        }

        async Task IGenericRepositoryAsync<Room>.SaveChangesAsync()
        {
            if (_beforeSaveChangesAsync is not null)
                await _beforeSaveChangesAsync();

            await base.SaveChangesAsync();
        }
    }

    private class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset initialUtcNow) => _utcNow = initialUtcNow;

        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class ManualTimerTimeProvider : FakeTimeProvider
    {
        private readonly ConcurrentQueue<ManualTimer> _timers = new();
        private readonly ConcurrentQueue<TimeSpan> _observedDelays = new();
        private readonly SemaphoreSlim _timerCreated = new(0);

        public ManualTimerTimeProvider(DateTimeOffset initialUtcNow) : base(initialUtcNow) { }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            _timers.Enqueue(timer);
            _observedDelays.Enqueue(dueTime);
            _timerCreated.Release();
            return timer;
        }

        public async Task<TimeSpan> WaitForTimerAsync(TimeSpan timeout)
        {
            Assert.True(await _timerCreated.WaitAsync(timeout), "Expected timer to be scheduled.");
            Assert.True(_observedDelays.TryDequeue(out var dueTime));
            return dueTime;
        }

        public void FireNextTimer()
        {
            Assert.True(_timers.TryDequeue(out var timer));
            timer.Fire();
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private int _disposed;

            public ManualTimer(TimerCallback callback, object? state)
            {
                _callback = callback;
                _state = state;
            }

            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0)
                    _callback(_state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
