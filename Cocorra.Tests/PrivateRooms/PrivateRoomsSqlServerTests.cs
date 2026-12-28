using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests.PrivateRooms;

public sealed class PrivateRoomsSqlServerTests : IClassFixture<PrivateRoomsSqlServerTests.SqlServerDatabase>
{
    private const string PrePrivateRoomsMigration = "20261129133339_AddRecycleBin";

    private readonly SqlServerDatabase _database;

    public PrivateRoomsSqlServerTests(SqlServerDatabase database) => _database = database;

    [LocalDbFact]
    public async Task Migration_AddPrivateRoomLinksAndHostApproval_BackfillsPreservesRowsAndEnforcesFilteredUniqueIndex()
    {
        var dbName = $"CocorraPrivateRoomsMigIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

        var hostId = Guid.NewGuid();
        var memberId = Guid.NewGuid();
        var publicRoomId = Guid.NewGuid();
        var privateRoomId = Guid.NewGuid();
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            await using (var db = new AppDbContext(options))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(PrePrivateRoomsMigration);

                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [AspNetUsers]
                        ([Id], [AccessFailedCount], [Age], [CreateAt], [Email], [EmailConfirmed], [FirstName], [LastName],
                         [LockoutEnabled], [NormalizedEmail], [NormalizedUserName], [PhoneNumberConfirmed],
                         [RefreshTokenExpiryTime], [SecurityStamp], [Status], [TwoFactorEnabled], [UserName])
                    VALUES
                        ({hostId}, 0, 30, {now}, {"host@mig.test"}, 1, {"Legacy"}, {"Host"},
                         0, {"HOST@MIG.TEST"}, {"HOST@MIG.TEST"}, 0,
                         {now}, {Guid.NewGuid().ToString()}, {(int)UserStatus.Active}, 0, {"host@mig.test"}),
                        ({memberId}, 0, 26, {now}, {"member@mig.test"}, 1, {"Legacy"}, {"Member"},
                         0, {"MEMBER@MIG.TEST"}, {"MEMBER@MIG.TEST"}, 0,
                         {now}, {Guid.NewGuid().ToString()}, {(int)UserStatus.Active}, 0, {"member@mig.test"});");

                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [Rooms]
                        ([Id], [Category], [CreatedAt], [DefaultSpeakerDurationMinutes], [Description], [DurationHours],
                         [HostId], [IsPrivate], [RoomTitle], [SelectionMode], [StageCapacity], [StartDate], [status],
                         [TotalCapacity], [WentLiveAt])
                    VALUES
                        ({publicRoomId}, {(int)RoomCategory.MentalHealth}, {now}, 5, {"Legacy public"}, 2,
                         {hostId}, 0, {"Legacy Public Room"}, {(int)RoomSelectionMode.Manual_CoachDecision}, 5, {now}, {(int)RoomStatus.Live},
                         50, {now}),
                        ({privateRoomId}, {(int)RoomCategory.Relationships}, {now}, 5, {"Legacy private"}, 3,
                         {hostId}, 1, {"Legacy Private Room"}, {(int)RoomSelectionMode.Manual_CoachDecision}, 5, {now}, {(int)RoomStatus.Live},
                         50, {now});");

                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [RoomParticipants]
                        ([RoomId], [UserId], [ExtraMinutesGranted], [IsHandRaised], [IsMuted], [IsOnStage],
                         [JoinedAt], [RejoinCount], [Status], [TotalSpokenSeconds])
                    VALUES
                        ({privateRoomId}, {memberId}, 0, 0, 1, 0, {now}, 0, {(int)ParticipantStatus.Active}, 0);");

                await migrator.MigrateAsync();
            }

            await using (var verifyDb = new AppDbContext(options))
            {
                var publicRoom = await verifyDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == publicRoomId);
                Assert.Equal("Legacy Public Room", publicRoom.RoomTitle);
                Assert.Equal(RoomStatus.Live, publicRoom.Status);
                Assert.False(publicRoom.IsPrivate);
                Assert.True(publicRoom.ShowInPublicFeed);
                Assert.False(publicRoom.RequireHostApproval);
                Assert.Null(publicRoom.InviteToken);

                var privateRoom = await verifyDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == privateRoomId);
                Assert.Equal("Legacy Private Room", privateRoom.RoomTitle);
                Assert.Equal(RoomStatus.Live, privateRoom.Status);
                Assert.True(privateRoom.IsPrivate);
                Assert.True(privateRoom.ShowInPublicFeed);
                Assert.True(privateRoom.RequireHostApproval);
                Assert.Null(privateRoom.InviteToken);

                var participant = await verifyDb.RoomParticipants.AsNoTracking()
                    .SingleAsync(p => p.RoomId == privateRoomId && p.UserId == memberId);
                Assert.Equal(ParticipantStatus.Active, participant.Status);
            }

            await using (var sqlConn = new SqlConnection(connectionString))
            {
                await sqlConn.OpenAsync();
                await using var cmd = sqlConn.CreateCommand();
                cmd.CommandText = @"
                    SELECT is_unique, has_filter
                    FROM sys.indexes
                    WHERE object_id = OBJECT_ID(N'[dbo].[Rooms]')
                      AND name = N'IX_Rooms_InviteToken';";

                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.True(reader.GetBoolean(0));
                Assert.True(reader.GetBoolean(1));
            }

            var sharedToken = InviteCodeGenerator.Generate();
            await using (var dupDb = new AppDbContext(options))
            {
                dupDb.Rooms.Add(new Room
                {
                    Id = Guid.NewGuid(),
                    HostId = hostId,
                    RoomTitle = "Another Null Token Room",
                    Category = RoomCategory.Others,
                    DurationHours = 2,
                    Status = RoomStatus.Live,
                    IsPrivate = false,
                    ShowInPublicFeed = true,
                    RequireHostApproval = false,
                    InviteToken = null,
                    StartDate = now,
                    CreatedAt = now
                });
                dupDb.Rooms.Add(new Room
                {
                    Id = Guid.NewGuid(),
                    HostId = hostId,
                    RoomTitle = "First With Token",
                    Category = RoomCategory.Others,
                    DurationHours = 2,
                    Status = RoomStatus.Live,
                    IsPrivate = true,
                    ShowInPublicFeed = true,
                    RequireHostApproval = true,
                    InviteToken = sharedToken,
                    StartDate = now,
                    CreatedAt = now
                });
                await dupDb.SaveChangesAsync();
            }

            await using (var collisionDb = new AppDbContext(options))
            {
                collisionDb.Rooms.Add(new Room
                {
                    Id = Guid.NewGuid(),
                    HostId = hostId,
                    RoomTitle = "Duplicate Token Room",
                    Category = RoomCategory.Others,
                    DurationHours = 2,
                    Status = RoomStatus.Live,
                    IsPrivate = true,
                    ShowInPublicFeed = true,
                    RequireHostApproval = true,
                    InviteToken = sharedToken,
                    StartDate = now,
                    CreatedAt = now
                });

                await Assert.ThrowsAsync<DbUpdateException>(() => collisionDb.SaveChangesAsync());
            }
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task ConcurrentRegenerateShareLink_OnSqlServer_ExactlyOneWinsOtherConflictsAndDbMatchesWinner()
    {
        await _database.ResetAsync();
        var host = await _database.CreateUserAsync(AppRoles.Coach, "Host", "SqlRace");
        var admin = await _database.CreateUserAsync(AppRoles.Admin, "Admin", "SqlRace");
        var room = await _database.SeedRoomAsync(host.Id, title: "SQL Race Room", isPrivate: true);
        var oldToken = room.InviteToken!;
        var barrier = new AsyncTwoPartyBarrier();

        var results = await Task.WhenAll(
            _database.WithShareLinkServiceAsync(
                s => s.RegenerateShareLinkAsync(room.Id, host.Id, callerIsAdmin: false),
                replaceTokenBarrier: barrier),
            _database.WithShareLinkServiceAsync(
                s => s.RegenerateShareLinkAsync(room.Id, admin.Id, callerIsAdmin: true),
                replaceTokenBarrier: barrier));

        Assert.Equal(1, results.Count(r => r.Succeeded && r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => !r.Succeeded && r.StatusCode == HttpStatusCode.Conflict));

        var winner = results.Single(r => r.Succeeded);
        Assert.NotEqual(oldToken, winner.Data!.InviteToken);

        var persisted = await _database.ReadRoomAsync(room.Id);
        Assert.Equal(winner.Data.InviteToken, persisted.InviteToken);

        var audit = Assert.Single(await _database.ReadAuditLogsAsync());
        Assert.Equal(AuditActions.RoomShareLinkRegenerated, audit.Action);
    }

    [LocalDbFact]
    public async Task ConcurrentApproveAndReject_OnSqlServer_ExactlyOneWinsStatusAndAuditMatchWinner()
    {
        await _database.ResetAsync();
        var host = await _database.CreateUserAsync(AppRoles.Coach, "Host", "SqlApprove");
        var admin = await _database.CreateUserAsync(AppRoles.Admin, "Admin", "SqlReject");
        var guest = await _database.CreateUserAsync(AppRoles.User, "Pending", "Guest");
        var room = await _database.SeedRoomAsync(host.Id, title: "SQL Queue Room", isPrivate: true, requireHostApproval: true);
        await _database.SeedParticipantAsync(room.Id, guest.Id, ParticipantStatus.PendingApproval);
        var barrier = new AsyncTwoPartyBarrier();

        var approveTask = _database.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, guest.Id, approve: true, host.Id, callerIsAdmin: false),
            changeStatusBarrier: barrier);
        var rejectTask = _database.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, guest.Id, approve: false, admin.Id, callerIsAdmin: true),
            changeStatusBarrier: barrier);

        await Task.WhenAll(approveTask, rejectTask);
        var approveResult = await approveTask;
        var rejectResult = await rejectTask;

        var statuses = new[] { approveResult.StatusCode, rejectResult.StatusCode };
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.Conflict));

        var persisted = await _database.ReadParticipantAsync(room.Id, guest.Id);
        var audit = Assert.Single(await _database.ReadAuditLogsAsync());

        if (approveResult.Succeeded)
        {
            Assert.Equal(ParticipantStatus.Active, persisted!.Status);
            Assert.Equal(AuditActions.RoomUserApproved, audit.Action);
        }
        else
        {
            Assert.True(rejectResult.Succeeded);
            Assert.Equal(ParticipantStatus.Rejected, persisted!.Status);
            Assert.Equal(AuditActions.RoomJoinRequestRejected, audit.Action);
        }
    }

    [LocalDbFact]
    public async Task GetAdminRoomsAsync_IsPrivateFilterOnSqlServer_FiltersHistoryAndFeedScopesWithAccurateTotalCount()
    {
        await _database.ResetAsync();
        var host = await _database.CreateUserAsync(AppRoles.Coach, "AdminFilter", "Sql");
        var t0 = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);

        var endedPrivate = await _database.SeedRoomAsync(host.Id, "Ended Private", RoomStatus.Ended, isPrivate: true, startDate: t0.AddHours(1));
        var endedPublic = await _database.SeedRoomAsync(host.Id, "Ended Public", RoomStatus.Ended, isPrivate: false, leaveTokenNull: true, startDate: t0.AddHours(2));
        var livePrivate = await _database.SeedRoomAsync(host.Id, "Live Private", RoomStatus.Live, isPrivate: true, showInPublicFeed: false, startDate: t0.AddHours(3));
        var scheduledPublic = await _database.SeedRoomAsync(host.Id, "Scheduled Public", RoomStatus.Scheduled, isPrivate: false, leaveTokenNull: true, startDate: t0.AddHours(4));

        AdminRoomListQuery BuildQuery(AdminRoomScope scope, bool? isPrivate) => new(
            scope,
            Search: null,
            Category: null,
            HostId: null,
            From: null,
            To: null,
            HasFeedback: null,
            SortBy: AdminRoomSortField.Date,
            SortDir: SortDirection.Desc,
            PageNumber: 1,
            PageSize: 20)
        {
            IsPrivate = isPrivate
        };

        var historyPrivate = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _database.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(AdminRoomScope.Ended, true))));
        Assert.Equal(1, historyPrivate.TotalCount);
        Assert.Equal(new[] { endedPrivate.Id }, historyPrivate.Data!.Select(r => r.Id).ToArray());

        var historyPublic = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _database.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(AdminRoomScope.Ended, false))));
        Assert.Equal(1, historyPublic.TotalCount);
        Assert.Equal(new[] { endedPublic.Id }, historyPublic.Data!.Select(r => r.Id).ToArray());

        var historyAll = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _database.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(AdminRoomScope.Ended, null))));
        Assert.Equal(2, historyAll.TotalCount);

        var feedPrivate = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _database.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(AdminRoomScope.Active, true))));
        Assert.Equal(1, feedPrivate.TotalCount);
        Assert.Equal(new[] { livePrivate.Id }, feedPrivate.Data!.Select(r => r.Id).ToArray());

        var feedPublic = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _database.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(AdminRoomScope.Active, false))));
        Assert.Equal(1, feedPublic.TotalCount);
        Assert.Equal(new[] { scheduledPublic.Id }, feedPublic.Data!.Select(r => r.Id).ToArray());

        var feedAll = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _database.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(AdminRoomScope.Active, null))));
        Assert.Equal(2, feedAll.TotalCount);
    }

    [LocalDbFact]
    public async Task EndToEnd_PrivateRoomLifecycleOnSqlServer_EnforcesTokenApprovalReconnectRotationAndKick()
    {
        await _database.ResetAsync();
        var host = await _database.CreateUserAsync(AppRoles.Coach, "Coach", "E2E");
        var guest = await _database.CreateUserAsync(AppRoles.User, "Regular", "Guest");
        var kickedUser = await _database.CreateUserAsync(AppRoles.User, "Kicked", "User");

        var created = await _database.WithRoomServiceAsync(s => s.CreateRoomAsync(
            new CreateRoomDto
            {
                RoomTitle = "SQL Server Private E2E",
                Description = "Full lifecycle check",
                DurationHours = 2,
                Category = RoomCategory.MentalHealth,
                IsPrivate = true
            },
            host.Id));

        Assert.True(created.Succeeded, created.Message);
        var roomId = created.Data;
        var shareMeta = Assert.IsType<RoomShareLinkDto>(created.Meta);
        var originalToken = shareMeta.InviteToken;

        var withoutToken = await _database.WithRoomServiceAsync(s => s.JoinRoomAsync(roomId, guest.Id, inviteToken: null));
        Assert.Equal(HttpStatusCode.Forbidden, withoutToken.StatusCode);
        Assert.Equal("This room is private. Join using the invite link.", withoutToken.Message);

        var withToken = await _database.WithRoomServiceAsync(s => s.JoinRoomAsync(roomId, guest.Id, originalToken));
        Assert.True(withToken.Succeeded, withToken.Message);
        Assert.True(withToken.Data!.AwaitingHostApproval);
        Assert.Null(withToken.Data.LiveKitToken);
        Assert.Equal(ParticipantStatus.PendingApproval, (await _database.ReadParticipantAsync(roomId, guest.Id))!.Status);

        var approved = await _database.WithJoinRequestServiceAsync(
            s => s.RespondAsync(roomId, guest.Id, approve: true, host.Id, callerIsAdmin: false));
        Assert.True(approved.Succeeded, approved.Message);
        Assert.Equal(ParticipantStatus.Active, (await _database.ReadParticipantAsync(roomId, guest.Id))!.Status);

        var admittedJoin = await _database.WithRoomServiceAsync(s => s.JoinRoomAsync(roomId, guest.Id, inviteToken: null));
        Assert.True(admittedJoin.Succeeded, admittedJoin.Message);
        Assert.False(string.IsNullOrEmpty(admittedJoin.Data!.LiveKitToken));

        await _database.WithRoomServiceAsync(s => s.LeaveRoomCleanupAsync(roomId, guest.Id));
        Assert.Equal(ParticipantStatus.Left, (await _database.ReadParticipantAsync(roomId, guest.Id))!.Status);

        var regenerated = await _database.WithShareLinkServiceAsync(
            s => s.RegenerateShareLinkAsync(roomId, host.Id, callerIsAdmin: false));
        Assert.True(regenerated.Succeeded, regenerated.Message);
        var newToken = regenerated.Data!.InviteToken;
        Assert.NotEqual(originalToken, newToken);

        var reconnectWithoutToken = await _database.WithRoomServiceAsync(s => s.JoinRoomAsync(roomId, guest.Id, inviteToken: null));
        Assert.True(reconnectWithoutToken.Succeeded, reconnectWithoutToken.Message);
        Assert.False(string.IsNullOrEmpty(reconnectWithoutToken.Data!.LiveKitToken));
        Assert.Equal(ParticipantStatus.Active, (await _database.ReadParticipantAsync(roomId, guest.Id))!.Status);

        await _database.SeedParticipantAsync(roomId, kickedUser.Id, ParticipantStatus.Kicked);

        var kickedWithNewToken = await _database.WithRoomServiceAsync(s => s.JoinRoomAsync(roomId, kickedUser.Id, newToken));
        Assert.False(kickedWithNewToken.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, kickedWithNewToken.StatusCode);
        Assert.Equal("You are banned from this room.", kickedWithNewToken.Message);
    }

    [LocalDbFact]
    public async Task ResolveByInviteTokenAsync_SwappedCaseTokenOnSqlServer_ReturnsNotFoundAndJoinReturnsForbidden()
    {
        await _database.ResetAsync();
        var host = await _database.CreateUserAsync(AppRoles.Coach, "Case", "Host");
        var guest = await _database.CreateUserAsync(AppRoles.User, "Case", "Guest");

        const string exactToken = "AbCdEfGhIjKlMnOpQrSt_-";
        var swappedCaseToken = new string(exactToken
            .Select(c => char.IsLetter(c) ? (char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)) : c)
            .ToArray());

        Assert.True(InviteCodeGenerator.IsWellFormed(exactToken));
        Assert.True(InviteCodeGenerator.IsWellFormed(swappedCaseToken));
        Assert.NotEqual(exactToken, swappedCaseToken);

        var room = await _database.SeedRoomAsync(
            host.Id,
            "Case Sensitive Token Room",
            isPrivate: true,
            requireHostApproval: false,
            inviteToken: exactToken);

        var swappedResolve = await _database.WithShareLinkServiceAsync(
            s => s.ResolveByInviteTokenAsync(swappedCaseToken, guest.Id));
        Assert.False(swappedResolve.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, swappedResolve.StatusCode);

        var exactResolve = await _database.WithShareLinkServiceAsync(
            s => s.ResolveByInviteTokenAsync(exactToken, guest.Id));
        Assert.True(exactResolve.Succeeded, exactResolve.Message);
        Assert.Equal(HttpStatusCode.OK, exactResolve.StatusCode);
        Assert.NotNull(exactResolve.Data);
        Assert.Equal(room.Id, exactResolve.Data!.RoomId);

        var swappedJoin = await _database.WithRoomServiceAsync(
            s => s.JoinRoomAsync(room.Id, guest.Id, swappedCaseToken));
        Assert.False(swappedJoin.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, swappedJoin.StatusCode);
        Assert.Equal("This room is private. Join using the invite link.", swappedJoin.Message);
        Assert.Null(swappedJoin.Data);

        Assert.Null(await _database.ReadParticipantAsync(room.Id, guest.Id));
        Assert.Empty(await _database.ReadNotificationsAsync());
        Assert.Empty(await _database.ReadAuditLogsAsync());
        Assert.Empty(_database.PublishedEvents);
    }

    public sealed class SqlServerDatabase : IAsyncLifetime
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly ConcurrentQueue<INotification> _publishedEvents = new();
        private ServiceProvider? _services;
        private IConfiguration? _configuration;
        private bool _created;

        public IReadOnlyList<INotification> PublishedEvents => _publishedEvents.ToList();

        public string ConnectionString { get; } =
            $@"Server=(localdb)\MSSQLLocalDB;Database=CocorraPrivateRoomsIT_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        public InviteSettings InviteSettings { get; } = new()
        {
            PublicBaseUrl = "https://cocorraapp.com",
            PrivateRoomPath = "join-room"
        };

        public LiveKitSettings LiveKitSettings { get; } = new()
        {
            ServerUrl = "wss://test.livekit.dev",
            ApiKey = "key",
            ApiSecret = "secret"
        };

        public async Task EnsureCreatedAsync()
        {
            await _gate.WaitAsync();
            try
            {
                if (_created)
                    return;

                _configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["AppSettings:BaseUrl"] = "https://api.cocorra.test"
                    })
                    .Build();

                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppDbContext>(o =>
                    o.UseSqlServer(ConnectionString, sql => sql.MigrationsAssembly("Cocorra.DAL")));
                services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
                {
                    options.User.RequireUniqueEmail = false;
                })
                .AddEntityFrameworkStores<AppDbContext>()
                .AddDefaultTokenProviders();

                _services = services.BuildServiceProvider();

                await using var scope = _services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();

                var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                {
                    if (!await roleManager.RoleExistsAsync(role))
                        await roleManager.CreateAsync(new IdentityRole<Guid>(role));
                }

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
            while (_publishedEvents.TryDequeue(out _)) { }
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.AuditLogs.ExecuteDeleteAsync();
            await db.Notifications.ExecuteDeleteAsync();
            await db.RoomFeedbacks.ExecuteDeleteAsync();
            await db.RoomReminders.ExecuteDeleteAsync();
            await db.RoomParticipants.ExecuteDeleteAsync();
            await db.Rooms.ExecuteDeleteAsync();
            await db.UserRoles.ExecuteDeleteAsync();
            await db.Users.ExecuteDeleteAsync();
        }

        public async Task<ApplicationUser> CreateUserAsync(string role, string firstName, string lastName)
        {
            await using var scope = _services!.CreateAsyncScope();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var id = Guid.NewGuid();
            var user = new ApplicationUser
            {
                Id = id,
                UserName = $"{firstName.ToLowerInvariant()}-{id:N}",
                Email = $"{firstName.ToLowerInvariant()}-{id:N}@sql.test",
                FirstName = firstName,
                LastName = lastName,
                Status = UserStatus.Active
            };

            Assert.True((await userManager.CreateAsync(user)).Succeeded);
            Assert.True((await userManager.AddToRoleAsync(user, role)).Succeeded);
            return user;
        }

        public async Task<Room> SeedRoomAsync(
            Guid hostId,
            string title,
            RoomStatus status = RoomStatus.Live,
            bool isPrivate = true,
            bool showInPublicFeed = true,
            bool requireHostApproval = true,
            bool leaveTokenNull = false,
            DateTime? startDate = null,
            string? inviteToken = null)
        {
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = startDate ?? DateTime.UtcNow;
            var room = new Room
            {
                Id = Guid.NewGuid(),
                HostId = hostId,
                RoomTitle = title,
                Status = status,
                IsPrivate = isPrivate,
                ShowInPublicFeed = showInPublicFeed,
                RequireHostApproval = requireHostApproval,
                InviteToken = leaveTokenNull ? null : (inviteToken ?? (isPrivate ? InviteCodeGenerator.Generate() : null)),
                Category = RoomCategory.MentalHealth,
                DurationHours = 2,
                TotalCapacity = 50,
                StageCapacity = 5,
                DefaultSpeakerDurationMinutes = 5,
                StartDate = now,
                CreatedAt = now,
                WentLiveAt = status == RoomStatus.Live ? now : null
            };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            return room;
        }

        public async Task SeedParticipantAsync(Guid roomId, Guid userId, ParticipantStatus status)
        {
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.RoomParticipants.Add(new RoomParticipant
            {
                RoomId = roomId,
                UserId = userId,
                Status = status,
                JoinedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        public async Task<Room> ReadRoomAsync(Guid roomId)
        {
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
        }

        public async Task<RoomParticipant?> ReadParticipantAsync(Guid roomId, Guid userId)
        {
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.RoomParticipants.AsNoTracking()
                .SingleOrDefaultAsync(p => p.RoomId == roomId && p.UserId == userId);
        }

        public async Task<List<AuditLog>> ReadAuditLogsAsync()
        {
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.AuditLogs.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
        }

        public async Task<List<Notification>> ReadNotificationsAsync()
        {
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Notifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync();
        }

        public async Task<TResult> WithRoomServiceAsync<TResult>(Func<RoomService, Task<TResult>> action)
        {
            await using var scope = _services!.CreateAsyncScope();
            return await action(BuildRoomService(scope, new RoomRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>())));
        }

        public async Task WithRoomServiceAsync(Func<RoomService, Task> action)
        {
            await using var scope = _services!.CreateAsyncScope();
            await action(BuildRoomService(scope, new RoomRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>())));
        }

        internal async Task<TResult> WithShareLinkServiceAsync<TResult>(
            Func<RoomShareLinkService, Task<TResult>> action,
            AsyncTwoPartyBarrier? replaceTokenBarrier = null)
        {
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            IRoomRepository repo = replaceTokenBarrier == null
                ? new RoomRepository(db)
                : new GatedRoomRepository(db, replaceTokenBarrier: replaceTokenBarrier);
            var auditLog = new AuditLogService(
                new AuditLogRepository(db),
                Mock.Of<IHttpContextAccessor>(),
                NullLogger<AuditLogService>.Instance);

            var service = new RoomShareLinkService(
                repo,
                new RoomCategoryRepository(db),
                userManager,
                auditLog,
                Options.Create(InviteSettings),
                _configuration!);
            return await action(service);
        }

        internal async Task<TResult> WithJoinRequestServiceAsync<TResult>(
            Func<RoomJoinRequestService, Task<TResult>> action,
            AsyncTwoPartyBarrier? changeStatusBarrier = null)
        {
            await using var scope = _services!.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            IRoomRepository repo = changeStatusBarrier == null
                ? new RoomRepository(db)
                : new GatedRoomRepository(db, changeStatusBarrier: changeStatusBarrier);
            var auditLog = new AuditLogService(
                new AuditLogRepository(db),
                Mock.Of<IHttpContextAccessor>(),
                NullLogger<AuditLogService>.Instance);

            var service = new RoomJoinRequestService(
                repo,
                BuildRoomService(scope, repo),
                userManager,
                Mock.Of<IPushNotificationService>(),
                Mock.Of<IMediator>(),
                auditLog,
                Mock.Of<IEventTracker>(),
                _configuration!);
            return await action(service);
        }

        private RoomService BuildRoomService(IServiceScope scope, IRoomRepository repo)
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var auditLog = new AuditLogService(
                new AuditLogRepository(db),
                Mock.Of<IHttpContextAccessor>(),
                NullLogger<AuditLogService>.Instance);

            var liveKitMock = new Mock<ILiveKitService>();
            liveKitMock
                .Setup(l => l.GenerateToken(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>()))
                .Returns((Guid r, Guid u, string _, bool _) => $"sql-lk-{r:N}-{u:N}");
            liveKitMock
                .Setup(l => l.EnsureRoomExistsAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>()))
                .ReturnsAsync(true);

            var mediatorMock = new Mock<IMediator>();
            mediatorMock
                .Setup(m => m.Publish(It.IsAny<INotification>(), It.IsAny<CancellationToken>()))
                .Callback<INotification, CancellationToken>((n, _) => _publishedEvents.Enqueue(n))
                .Returns(Task.CompletedTask);

            return new RoomService(
                repo,
                mediatorMock.Object,
                Mock.Of<IUploadImage>(),
                _configuration!,
                Mock.Of<IPushNotificationService>(),
                userManager,
                liveKitMock.Object,
                Options.Create(LiveKitSettings),
                Mock.Of<IEventTracker>(),
                NullLogger<RoomService>.Instance,
                auditLog,
                Options.Create(InviteSettings),
                new RoomCategoryRepository(db));
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (!_created)
                return;

            try
            {
                await using var scope = _services!.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureDeletedAsync();
            }
            finally
            {
                if (_services != null)
                    await _services.DisposeAsync();
            }
        }
    }
}
