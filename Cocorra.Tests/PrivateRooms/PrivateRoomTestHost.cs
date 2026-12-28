using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Hubs;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.StaffActivityService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Repository.UserRepository;
using MediatR;
using Microsoft.AspNetCore.Http;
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

namespace Cocorra.Tests.PrivateRooms;

public sealed record RecordedPush(string FcmToken, string Title, string Body, Dictionary<string, string> Data);

public sealed class AsyncTwoPartyBarrier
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

internal sealed class GatedRoomRepository : RoomRepository, IRoomRepository
{
    private readonly AsyncTwoPartyBarrier? _replaceTokenBarrier;
    private readonly AsyncTwoPartyBarrier? _changeStatusBarrier;

    public GatedRoomRepository(
        AppDbContext dbContext,
        AsyncTwoPartyBarrier? replaceTokenBarrier = null,
        AsyncTwoPartyBarrier? changeStatusBarrier = null)
        : base(dbContext)
    {
        _replaceTokenBarrier = replaceTokenBarrier;
        _changeStatusBarrier = changeStatusBarrier;
    }

    async Task<bool> IRoomRepository.TryReplaceInviteTokenAsync(Guid roomId, string? expectedToken, string newToken)
    {
        if (_replaceTokenBarrier != null)
            await _replaceTokenBarrier.ArriveAndWaitAsync();

        return await base.TryReplaceInviteTokenAsync(roomId, expectedToken, newToken);
    }

    async Task<bool> IRoomRepository.TryChangeParticipantStatusAsync(
        Guid roomId,
        Guid userId,
        ParticipantStatus from,
        ParticipantStatus to)
    {
        if (_changeStatusBarrier != null)
            await _changeStatusBarrier.ArriveAndWaitAsync();

        return await base.TryChangeParticipantStatusAsync(roomId, userId, from, to);
    }
}

public sealed class PrivateRoomTestHost : IDisposable
{
    public const string MediaBaseUrl = "https://api.cocorra.test";
    public const string PublicBaseUrl = "https://cocorraapp.com";

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"cocorra-privaterooms-{Guid.NewGuid():N}.db");
    private readonly ServiceProvider _services;
    private readonly IConfiguration _configuration;
    private readonly ConcurrentQueue<INotification> _publishedEvents = new();
    private readonly ConcurrentQueue<RecordedPush> _sentPushes = new();

    public InviteSettings InviteSettings { get; } = new()
    {
        PublicBaseUrl = PublicBaseUrl,
        PrivateRoomPath = "join-room"
    };

    public LiveKitSettings LiveKitSettings { get; } = new()
    {
        ServerUrl = "wss://test.livekit.dev",
        ApiKey = "test-key",
        ApiSecret = "test-secret"
    };

    public Mock<IMediator> MediatorMock { get; } = new();
    public Mock<IUploadImage> UploadImageMock { get; } = new();
    public Mock<IPushNotificationService> PushServiceMock { get; } = new();
    public Mock<ILiveKitService> LiveKitServiceMock { get; } = new();
    public Mock<IEventTracker> EventTrackerMock { get; } = new();
    public Mock<IHttpContextAccessor> HttpContextAccessorMock { get; } = new();

    public IReadOnlyList<INotification> PublishedEvents => _publishedEvents.ToList();
    public IReadOnlyList<T> PublishedEventsOfType<T>() where T : INotification => _publishedEvents.OfType<T>().ToList();
    public IReadOnlyList<RecordedPush> SentPushes => _sentPushes.ToList();

    public void ClearRecordedSideEffects()
    {
        while (_publishedEvents.TryDequeue(out _)) { }
        while (_sentPushes.TryDequeue(out _)) { }
    }

    public PrivateRoomTestHost()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppSettings:BaseUrl"] = MediaBaseUrl
            })
            .Build();

        MediatorMock
            .Setup(m => m.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
            .Callback<INotification, CancellationToken>((n, _) => _publishedEvents.Enqueue(n))
            .Returns(Task.CompletedTask);

        PushServiceMock
            .Setup(p => p.SendPushNotificationAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((token, title, body, data) =>
                _sentPushes.Enqueue(new RecordedPush(token, title, body, data)))
            .Returns(Task.CompletedTask);

        LiveKitServiceMock
            .Setup(l => l.GenerateToken(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((Guid roomId, Guid userId, string _, bool _) => $"lk-{roomId:N}-{userId:N}");

        LiveKitServiceMock
            .Setup(l => l.EnsureRoomExistsAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>()))
            .ReturnsAsync(true);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connectionString));
        services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = false;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");

        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in AppRoles.All)
        {
            roleManager.CreateAsync(new IdentityRole<Guid>(role)).GetAwaiter().GetResult();
        }
    }

    public AsyncServiceScope CreateScope() => _services.CreateAsyncScope();

    public async Task<ApplicationUser> CreateUserAsync(
        string role = AppRoles.User,
        string firstName = "Test",
        string lastName = "User",
        UserStatus status = UserStatus.Active,
        string? fcmToken = null,
        string? profilePicturePath = null)
    {
        await using var scope = CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var id = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = id,
            UserName = $"{firstName.ToLowerInvariant()}-{id:N}",
            Email = $"{firstName.ToLowerInvariant()}-{id:N}@cocorra.test",
            FirstName = firstName,
            LastName = lastName,
            Status = status,
            FcmToken = fcmToken,
            ProfilePicturePath = profilePicturePath,
            CreatedAt = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc)
        };

        var created = await userManager.CreateAsync(user);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));

        if (!string.IsNullOrWhiteSpace(role))
        {
            var roled = await userManager.AddToRoleAsync(user, role);
            Assert.True(roled.Succeeded, string.Join("; ", roled.Errors.Select(e => e.Description)));
        }

        return user;
    }

    public async Task<Room> SeedRoomAsync(
        Guid hostId,
        string title = "Private Session",
        RoomStatus status = RoomStatus.Live,
        bool isPrivate = true,
        bool showInPublicFeed = true,
        bool requireHostApproval = true,
        string? inviteToken = null,
        bool leaveTokenNull = false,
        RoomCategory category = RoomCategory.MentalHealth,
        int durationHours = 2,
        int totalCapacity = 50,
        int stageCapacity = 5,
        DateTime? createdAt = null,
        DateTime? startDate = null,
        string? description = "Session description",
        string? imagePath = null)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = createdAt ?? DateTime.UtcNow;
        var resolvedToken = leaveTokenNull
            ? null
            : inviteToken ?? (isPrivate ? InviteCodeGenerator.Generate() : null);

        var room = new Room
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            RoomTitle = title,
            Description = description,
            Status = status,
            IsPrivate = isPrivate,
            ShowInPublicFeed = showInPublicFeed,
            RequireHostApproval = requireHostApproval,
            InviteToken = resolvedToken,
            Category = category,
            DurationHours = durationHours,
            TotalCapacity = totalCapacity,
            StageCapacity = stageCapacity,
            DefaultSpeakerDurationMinutes = 5,
            CreatedAt = now,
            StartDate = startDate ?? (status == RoomStatus.Scheduled ? now.AddHours(1) : now),
            WentLiveAt = status == RoomStatus.Live ? now : null,
            ImagePath = imagePath
        };

        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room;
    }

    public async Task<RoomParticipant> SeedParticipantAsync(
        Guid roomId,
        Guid userId,
        ParticipantStatus status = ParticipantStatus.Active,
        bool isOnStage = false,
        bool isMuted = true,
        bool isHandRaised = false,
        DateTime? joinedAt = null,
        DateTime? leftAt = null,
        int rejoinCount = 0,
        DateTime? lastJoinedAt = null)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            Status = status,
            IsOnStage = isOnStage,
            IsMuted = isMuted,
            IsHandRaised = isHandRaised,
            JoinedAt = joinedAt ?? DateTime.UtcNow,
            LeftAt = leftAt,
            RejoinCount = rejoinCount,
            LastJoinedAt = lastJoinedAt
        };

        db.RoomParticipants.Add(participant);
        await db.SaveChangesAsync();
        return participant;
    }

    public async Task WithDbAsync(Func<AppDbContext, Task> action)
    {
        await using var scope = CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task<Room> ReadRoomAsync(Guid roomId)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
    }

    public async Task<RoomParticipant?> ReadParticipantAsync(Guid roomId, Guid userId)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.RoomParticipants.AsNoTracking()
            .SingleOrDefaultAsync(p => p.RoomId == roomId && p.UserId == userId);
    }

    public async Task<List<RoomParticipant>> ReadParticipantsAsync(Guid roomId)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.RoomParticipants.AsNoTracking()
            .Where(p => p.RoomId == roomId)
            .ToListAsync();
    }

    public async Task<List<AuditLog>> ReadAuditLogsAsync()
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AuditLogs.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
    }

    public async Task<List<Notification>> ReadNotificationsAsync()
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Notifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync();
    }

    internal RoomService CreateRoomServiceInScope(IServiceScope scope, IRoomRepository? repoOverride = null)
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var auditLog = new AuditLogService(
            new AuditLogRepository(db),
            HttpContextAccessorMock.Object,
            NullLogger<AuditLogService>.Instance);

        return new RoomService(
            repoOverride ?? new RoomRepository(db),
            MediatorMock.Object,
            UploadImageMock.Object,
            _configuration,
            PushServiceMock.Object,
            userManager,
            LiveKitServiceMock.Object,
            Options.Create(LiveKitSettings),
            EventTrackerMock.Object,
            NullLogger<RoomService>.Instance,
            auditLog,
            Options.Create(InviteSettings),
            new RoomCategoryRepository(db));
    }

    internal RoomShareLinkService CreateShareLinkServiceInScope(IServiceScope scope, IRoomRepository? repoOverride = null)
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var auditLog = new AuditLogService(
            new AuditLogRepository(db),
            HttpContextAccessorMock.Object,
            NullLogger<AuditLogService>.Instance);

        return new RoomShareLinkService(
            repoOverride ?? new RoomRepository(db),
            new RoomCategoryRepository(db),
            userManager,
            auditLog,
            Options.Create(InviteSettings),
            _configuration);
    }

    internal RoomJoinRequestService CreateJoinRequestServiceInScope(IServiceScope scope, IRoomRepository? repoOverride = null)
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var repo = repoOverride ?? new RoomRepository(db);
        var auditLog = new AuditLogService(
            new AuditLogRepository(db),
            HttpContextAccessorMock.Object,
            NullLogger<AuditLogService>.Instance);

        var roomService = CreateRoomServiceInScope(scope, repo);

        return new RoomJoinRequestService(
            repo,
            roomService,
            userManager,
            PushServiceMock.Object,
            MediatorMock.Object,
            auditLog,
            EventTrackerMock.Object,
            _configuration);
    }

    public async Task<TResult> WithRoomServiceAsync<TResult>(Func<RoomService, Task<TResult>> action)
    {
        await using var scope = CreateScope();
        return await action(CreateRoomServiceInScope(scope));
    }

    public async Task WithRoomServiceAsync(Func<RoomService, Task> action)
    {
        await using var scope = CreateScope();
        await action(CreateRoomServiceInScope(scope));
    }

    public async Task<TResult> WithShareLinkServiceAsync<TResult>(
        Func<RoomShareLinkService, Task<TResult>> action,
        AsyncTwoPartyBarrier? replaceTokenBarrier = null)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        IRoomRepository repo = replaceTokenBarrier == null
            ? new RoomRepository(db)
            : new GatedRoomRepository(db, replaceTokenBarrier: replaceTokenBarrier);
        return await action(CreateShareLinkServiceInScope(scope, repo));
    }

    public async Task<TResult> WithJoinRequestServiceAsync<TResult>(
        Func<RoomJoinRequestService, Task<TResult>> action,
        AsyncTwoPartyBarrier? changeStatusBarrier = null)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        IRoomRepository repo = changeStatusBarrier == null
            ? new RoomRepository(db)
            : new GatedRoomRepository(db, changeStatusBarrier: changeStatusBarrier);
        return await action(CreateJoinRequestServiceInScope(scope, repo));
    }

    public async Task<TResult> WithSuggestionServiceAsync<TResult>(Func<RoomCreationSuggestionService, Task<TResult>> action)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await action(new RoomCreationSuggestionService(new RoomRepository(db), new RoomCategoryRepository(db)));
    }

    public async Task<TResult> WithStaffActivityServiceAsync<TResult>(Func<StaffActivityService, Task<TResult>> action)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var service = new StaffActivityService(
            userManager,
            new AuditLogRepository(db),
            new UserRepository(db),
            _configuration,
            NullLogger<StaffActivityService>.Instance);
        return await action(service);
    }

    public (AsyncServiceScope Scope, RoomHub Hub, Mock<IGroupManager> GroupsMock, Mock<IClientProxy> GroupProxyMock, Mock<ISingleClientProxy> CallerProxyMock)
        CreateRoomHub(Guid callerId, params string[] callerRoles)
    {
        var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var auditLog = new AuditLogService(
            new AuditLogRepository(db),
            HttpContextAccessorMock.Object,
            NullLogger<AuditLogService>.Instance);

        var hub = new RoomHub(
            new RoomRepository(db),
            CreateRoomServiceInScope(scope),
            new Mock<IChatService>().Object,
            new Mock<IDirectMessageNotifier>().Object,
            LiveKitServiceMock.Object,
            Options.Create(LiveKitSettings),
            EventTrackerMock.Object,
            Options.Create(new RoomLifecycleSettings()),
            NullLogger<RoomHub>.Instance,
            auditLog);

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, callerId.ToString()) };
        foreach (var role in callerRoles)
            claims.Add(new Claim(ClaimTypes.Role, role));

        var contextMock = new Mock<HubCallerContext>();
        contextMock.Setup(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")));
        contextMock.Setup(c => c.ConnectionId).Returns($"conn-{Guid.NewGuid():N}");
        contextMock.Setup(c => c.UserIdentifier).Returns(callerId.ToString());
        contextMock.Setup(c => c.ConnectionAborted).Returns(CancellationToken.None);

        var clientsMock = new Mock<IHubCallerClients>();
        var groupProxyMock = new Mock<IClientProxy>();
        var callerProxyMock = new Mock<ISingleClientProxy>();
        var groupsMock = new Mock<IGroupManager>();
        clientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(groupProxyMock.Object);
        clientsMock.Setup(c => c.Caller).Returns(callerProxyMock.Object);

        hub.Context = contextMock.Object;
        hub.Clients = clientsMock.Object;
        hub.Groups = groupsMock.Object;

        return (scope, hub, groupsMock, groupProxyMock, callerProxyMock);
    }

    public void Dispose()
    {
        _services.Dispose();
        foreach (var path in new[] { _databasePath, _databasePath + "-wal", _databasePath + "-shm" })
        {
            try { File.Delete(path); }
            catch (IOException) { }
        }
    }
}
