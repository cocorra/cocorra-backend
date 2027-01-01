using System.Net;
using System.Security.Claims;
using Cocorra.API.Authorization;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AccountDeletion;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Cocorra.Tests.AccountDeletion;

/// <summary>
/// Runs deletion against a real SQL Server schema built from the shipped migrations. The
/// original bug only exists there: RoomFeedbacks.UserId is NO ACTION, so the old hard delete
/// threw, rolled back, and left an account that could still log in. SQLite's FK handling does
/// not reproduce every SQL Server constraint, which is how the bug got past the SQLite suite.
/// </summary>
public sealed class AccountDeletionSqlServerTests : IClassFixture<AccountDeletionSqlServerTests.SqlServerDatabase>
{
    private const string Password = "Password123!";

    private readonly SqlServerDatabase _database;

    public AccountDeletionSqlServerTests(SqlServerDatabase database) => _database = database;

    [LocalDbFact]
    public async Task DeleteOwnAccount_UserWithFullHistory_SucceedsAndHistoryResolvesToDeletedUser()
    {
        using var h = await Harness.CreateAsync(_database);
        var other = await h.CreateUserAsync("other");
        var victim = await h.CreateUserAsync("victim");
        var history = await h.SeedFullHistoryAsync(victim.Id, other.Id);
        var principalBefore = h.PrincipalFor(victim);

        var result = await h.Deletion.DeleteOwnAccountAsync(victim.Id);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);

        await using var db = h.NewContext();
        Assert.Equal(DeletedAccount.DisplayName, await DisplayNameAsync(db, victim.Id));
        Assert.Equal(2, await db.Messages.CountAsync(m => m.SenderId == victim.Id || m.ReceiverId == victim.Id));
        Assert.True(await db.RoomFeedbacks.AnyAsync(f => f.UserId == victim.Id));
        Assert.True(await db.Reports.AnyAsync(r => r.ReporterId == victim.Id));
        Assert.True(await db.Reports.AnyAsync(r => r.ReportedUserId == victim.Id));
        Assert.True(await db.SupportTickets.AnyAsync(t => t.Id == history.TicketId && t.UserId == victim.Id));
        Assert.True(await db.TextRoomMessages.AnyAsync(m => m.SenderId == victim.Id));
        Assert.True(await db.Rooms.AnyAsync(r => r.Id == history.HostedEndedRoomId));
        Assert.True(await db.RoomParticipants.AnyAsync(p => p.UserId == victim.Id));
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Id == history.PriorAuditLogId && a.ActorUserId == victim.Id));
        Assert.True(await db.UserEvents.AnyAsync(e => e.UserId == victim.Id));
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == AuditActions.UserAccountDeleted && a.TargetUserId == victim.Id));

        var messageSenders = await db.Messages
            .Where(m => m.ReceiverId == other.Id)
            .Join(db.Users, m => m.SenderId, u => u.Id, (m, u) => u.FirstName + " " + u.LastName)
            .ToListAsync();
        Assert.Equal(new[] { DeletedAccount.DisplayName }, messageSenders);

        Assert.False(await db.FriendRequests.AnyAsync(f => f.SenderId == victim.Id || f.ReceiverId == victim.Id));
        Assert.False(await db.UserBlocks.AnyAsync(b => b.BlockerId == victim.Id || b.BlockedId == victim.Id));
        Assert.False(await db.Notifications.AnyAsync(n => n.UserId == victim.Id));
        Assert.False(await db.OtpCodes.AnyAsync(o => o.UserId == victim.Id));
        Assert.False(await db.BlockedDevices.AnyAsync(d => d.ApplicationUserId == victim.Id));
        Assert.False(await db.UserRoles.AnyAsync(r => r.UserId == victim.Id));
        Assert.Equal(SupportChatStatus.Closed, (await db.SupportChats.SingleAsync(c => c.Id == history.SupportChatId)).Status);

        var login = await h.Auth.LoginAsync(new LoginDto { Email = victim.Email, Password = Password });
        Assert.False(login.Succeeded);
        Assert.Null(login.Data);
        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(h.NewUserManager(), principalBefore));

        h.EmailService.Verify(e => e.SendEmailAsync(
            victim.Email!, EmailSubjects.AccountDeleted(SupportedLanguages.Default), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        h.Terminator.Verify(t => t.TerminateAsync(victim.Id, AccountDeletionService.SessionTerminationReason), Times.Once);

        var reRegistered = new ApplicationUser { UserName = victim.Email, Email = victim.Email, FirstName = "New", LastName = "Person" };
        Assert.True((await h.NewUserManager().CreateAsync(reRegistered, Password)).Succeeded);
    }

    [LocalDbFact]
    public async Task DeleteWithCredentials_ValidPassword_DeletesAndBlocksLogin_WrongPasswordRejectedFirst()
    {
        using var h = await Harness.CreateAsync(_database);
        var other = await h.CreateUserAsync("other");
        var victim = await h.CreateUserAsync("webdelete");
        await h.SeedFullHistoryAsync(victim.Id, other.Id);

        var wrong = await h.Deletion.DeleteWithCredentialsAsync(victim.Email!, "WrongPassword1!");
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(AccountDeletionService.InvalidCredentialsMessage, wrong.Message);
        Assert.True((await h.Auth.LoginAsync(new LoginDto { Email = victim.Email, Password = Password })).Succeeded);

        var result = await h.Deletion.DeleteWithCredentialsAsync(victim.Email!, Password);

        Assert.True(result.Succeeded, result.Message);
        var login = await h.Auth.LoginAsync(new LoginDto { Email = victim.Email, Password = Password });
        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.Null(login.Data);
        h.EmailService.Verify(e => e.SendEmailAsync(
            victim.Email!, EmailSubjects.AccountDeleted(SupportedLanguages.Default), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [LocalDbFact]
    public async Task DeleteWithCredentials_BannedUser_ForbiddenAndEmailStaysBlocked()
    {
        using var h = await Harness.CreateAsync(_database);
        var other = await h.CreateUserAsync("other");
        var banned = await h.CreateUserAsync("banned", UserStatus.Banned);
        await h.LockOutAsync(banned);
        await h.SeedFullHistoryAsync(banned.Id, other.Id);

        var result = await h.Deletion.DeleteWithCredentialsAsync(banned.Email!, Password);

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal(AccountDeletionService.LockedAccountMessage, result.Message);

        await using var db = h.NewContext();
        var row = await db.Users.SingleAsync(u => u.Id == banned.Id);
        Assert.Equal(UserStatus.Banned, row.Status);
        Assert.Equal(banned.Email, row.Email);
        Assert.True(await db.FriendRequests.AnyAsync(f => f.SenderId == banned.Id));

        var reRegistration = new ApplicationUser { UserName = banned.Email, Email = banned.Email, FirstName = "Evader", LastName = "X" };
        Assert.False((await h.NewUserManager().CreateAsync(reRegistration, Password)).Succeeded);
        h.EmailService.Verify(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Terminator.Verify(t => t.TerminateAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
    }

    [LocalDbFact]
    public async Task Delete_AdminAccount_ForbiddenOnBothPaths()
    {
        using var h = await Harness.CreateAsync(_database);
        var admin = await h.CreateUserAsync("admin", role: AppRoles.Admin);

        var inApp = await h.Deletion.DeleteOwnAccountAsync(admin.Id);
        var web = await h.Deletion.DeleteWithCredentialsAsync(admin.Email!, Password);

        Assert.Equal(HttpStatusCode.Forbidden, inApp.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, web.StatusCode);
        await using var db = h.NewContext();
        Assert.Equal(UserStatus.Active, (await db.Users.SingleAsync(u => u.Id == admin.Id)).Status);
        Assert.True(await db.UserRoles.AnyAsync(r => r.UserId == admin.Id));
    }

    [LocalDbFact]
    public async Task DeleteOwnAccount_CoachWithStaffAuditTrail_KeepsTrailAndRecordsDeletion()
    {
        using var h = await Harness.CreateAsync(_database);
        var other = await h.CreateUserAsync("other");
        var coach = await h.CreateUserAsync("coach", role: AppRoles.Coach);
        var history = await h.SeedFullHistoryAsync(coach.Id, other.Id);

        var result = await h.Deletion.DeleteOwnAccountAsync(coach.Id);

        Assert.True(result.Succeeded, result.Message);
        await using var db = h.NewContext();
        Assert.True(await db.AuditLogs.AnyAsync(a => a.Id == history.PriorAuditLogId));
        var deletionEntry = await db.AuditLogs.SingleAsync(a => a.Action == AuditActions.UserAccountDeleted && a.TargetUserId == coach.Id);
        Assert.Equal(coach.Id, deletionEntry.ActorUserId);
        Assert.Equal(DeletedAccount.DisplayName, deletionEntry.TargetDisplay);
        Assert.Equal(nameof(UserStatus.Deleted), deletionEntry.ToState);
        Assert.Null((await db.RoomTopicRequests.SingleAsync(r => r.Id == history.TopicRequestTargetingUserId)).TargetCoachId);
        Assert.False(await db.UserRoles.AnyAsync(r => r.UserId == coach.Id));
    }

    private static Task<string> DisplayNameAsync(AppDbContext db, Guid userId) =>
        db.Users.Where(u => u.Id == userId).Select(u => u.FirstName + " " + u.LastName).SingleAsync();

    public sealed record SeededHistory(
        Guid TicketId,
        Guid SupportChatId,
        Guid HostedEndedRoomId,
        long PriorAuditLogId,
        Guid TopicRequestTargetingUserId);

    /// <summary>One migrated database per test class, created on first use so a skipped run never touches SQL Server.</summary>
    public sealed class SqlServerDatabase : IAsyncLifetime
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _created;

        public string ConnectionString { get; } =
            $@"Server=(localdb)\MSSQLLocalDB;Database=CocorraDeletionIT_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        public DbContextOptions<AppDbContext> Options => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(ConnectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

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

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (!_created)
                return;
            await using var db = new AppDbContext(Options);
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly SqlServerDatabase _database;
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;
        private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

        public Mock<IEmailService> EmailService { get; } = new();
        public Mock<IUserSessionTerminator> Terminator { get; } = new();
        public AccountDeletionService Deletion { get; }
        public AuthServices Auth { get; }

        private Harness(SqlServerDatabase database)
        {
            _database = database;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(o => o.UseSqlServer(database.ConnectionString, s => s.MigrationsAssembly("Cocorra.DAL")));
            services.AddIdentityCore<ApplicationUser>()
                .AddRoles<IdentityRole<Guid>>()
                .AddEntityFrameworkStores<AppDbContext>();
            _provider = services.BuildServiceProvider();
            _scope = _provider.CreateScope();

            var sp = _scope.ServiceProvider;
            var context = sp.GetRequiredService<AppDbContext>();
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JWTSetting:securityKey"] = new string('k', 64),
                ["JWTSetting:ValidAudience"] = "cocorra-tests",
                ["JWTSetting:ValidIssuer"] = "cocorra-tests"
            }).Build();
            var emailQueue = new InlineEmailQueue(EmailService.Object, new Mock<IOtpCodeService>().Object);
            var auditLog = new AuditLogService(
                new AuditLogRepository(context), new HttpContextAccessor(), NullLogger<AuditLogService>.Instance);

            Deletion = new AccountDeletionService(
                userManager,
                context,
                new Mock<IRoomService>().Object,
                new Mock<ILiveKitService>().Object,
                new Mock<IUploadVoice>().Object,
                new Mock<IUploadImage>().Object,
                emailQueue,
                auditLog,
                new Mock<IEventTracker>().Object,
                Terminator.Object,
                configuration,
                TimeProvider.System);

            Auth = new AuthServices(
                userManager,
                sp.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                configuration,
                new Mock<IUploadVoice>().Object,
                emailQueue,
                new Mock<IUploadImage>().Object,
                context,
                new Mock<IRoomRepository>().Object,
                new Mock<IEventTracker>().Object,
                new Mock<IBlockedDevicesService>().Object,
                new Mock<IOtpAttemptLimiter>().Object,
                new Mock<IOtpCodeService>().Object);
        }

        public static async Task<Harness> CreateAsync(SqlServerDatabase database)
        {
            await database.EnsureCreatedAsync();
            return new Harness(database);
        }

        public AppDbContext NewContext() => new(_database.Options);

        /// <summary>A manager on a fresh scope, so reads see the database and not this scope's tracked entities.</summary>
        public UserManager<ApplicationUser> NewUserManager() =>
            _provider.CreateScope().ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        public async Task<ApplicationUser> CreateUserAsync(string name, UserStatus status = UserStatus.Active, string role = AppRoles.User)
        {
            var sp = _scope.ServiceProvider;
            var roleManager = sp.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            if (!await roleManager.RoleExistsAsync(role))
                await roleManager.CreateAsync(new IdentityRole<Guid>(role));

            var email = $"{name}.{_tag}@cocorra.test";
            var user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                FirstName = name,
                LastName = "Tester",
                EmailConfirmed = true,
                Status = status,
                Bio = "personal bio",
                ProfilePicturePath = $"profiles/{name}.jpg",
                VoiceVerificationPath = $"voices/{name}.mp3"
            };
            var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var created = await userManager.CreateAsync(user, Password);
            Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(e => e.Description)));
            Assert.True((await userManager.AddToRoleAsync(user, role)).Succeeded);
            return user;
        }

        public async Task LockOutAsync(ApplicationUser user)
        {
            var userManager = _scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await userManager.SetLockoutEnabledAsync(user, true);
            await userManager.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue);
        }

        public ClaimsPrincipal PrincipalFor(ApplicationUser user) => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(SecurityStampClaim.Type, SecurityStampClaim.Compute(user.SecurityStamp))
        }, "Bearer"));

        /// <summary>
        /// Every FK into AspNetUsers that the user can realistically own, including the
        /// RoomFeedbacks row that made the original hard delete fail on SQL Server.
        /// </summary>
        public async Task<SeededHistory> SeedFullHistoryAsync(Guid userId, Guid otherId)
        {
            await using var db = NewContext();
            var now = DateTime.UtcNow;

            var othersRoom = new Room { Id = Guid.NewGuid(), HostId = otherId, RoomTitle = "Other's room", Status = RoomStatus.Ended, StartDate = now, Category = RoomCategory.MentalHealth };
            var hostedEndedRoom = new Room { Id = Guid.NewGuid(), HostId = userId, RoomTitle = "Own ended room", Status = RoomStatus.Ended, StartDate = now, Category = RoomCategory.MentalHealth };
            db.Rooms.AddRange(othersRoom, hostedEndedRoom);
            db.RoomParticipants.Add(new RoomParticipant { RoomId = othersRoom.Id, UserId = userId, Status = ParticipantStatus.Left, JoinedAt = now });
            db.RoomFeedbacks.Add(new RoomFeedback { RoomId = othersRoom.Id, UserId = userId, Rating = 4, Comment = "Good" });
            db.RoomFeedbacks.Add(new RoomFeedback { RoomId = hostedEndedRoom.Id, UserId = otherId, Rating = 5 });
            db.RoomInvites.Add(new RoomInvite { InviteCode = Guid.NewGuid().ToString("N")[..12], RoomId = othersRoom.Id, InviterUserId = otherId, UsedByUserId = userId, ExpiresAt = now.AddDays(1) });

            db.Messages.Add(new Message { SenderId = userId, ReceiverId = otherId, Content = "hello from the deleted user" });
            db.Messages.Add(new Message { SenderId = otherId, ReceiverId = userId, Content = "reply" });

            db.Reports.Add(new Report { ReporterId = userId, ReportedUserId = otherId, Category = ReportCategory.Harassment, Description = "filed" });
            db.Reports.Add(new Report { ReporterId = otherId, ReportedUserId = userId, ReportedRoomId = hostedEndedRoom.Id, Category = ReportCategory.InappropriateContent, Description = "against" });

            var ticket = new SupportTicket { UserId = userId, Type = SupportTicketType.TechnicalProblem, Message = "help" };
            db.SupportTickets.Add(ticket);
            var chat = new SupportChat { Id = Guid.NewGuid(), UserId = userId.ToString(), Status = SupportChatStatus.Pending };
            db.SupportChats.Add(chat);
            db.SupportMessages.Add(new SupportMessage { SupportChatId = chat.Id, SenderId = userId.ToString(), Content = "hi support" });

            var textRoom = new TextRoom { Title = "Lounge" };
            db.TextRooms.Add(textRoom);
            db.TextRoomParticipants.Add(new TextRoomParticipant { TextRoom = textRoom, UserId = userId });
            db.TextRoomMessages.Add(new TextRoomMessage { TextRoom = textRoom, SenderId = userId, Content = "text room message" });

            db.FriendRequests.Add(new FriendRequest { SenderId = userId, ReceiverId = otherId, Status = FriendRequestStatus.Accepted });
            db.UserBlocks.Add(new UserBlock { BlockerId = userId, BlockedId = otherId });
            db.Notifications.Add(new Notification { UserId = userId, Title = "t", Message = "m", Type = NotificationType.System });
            db.OtpCodes.Add(new OtpCode { UserId = userId, Purpose = "EmailConfirmation", CodeHash = new byte[] { 1, 2, 3 }, ExpiresAt = now.AddMinutes(5) });
            db.BlockedDevices.Add(new BlockedDevices { ApplicationUserId = userId, DeviceId = $"device-{_tag}", IsBlocked = false });

            var ownTopic = new RoomTopicRequest { TopicTitle = "Own topic", RequesterId = userId };
            var topicForUser = new RoomTopicRequest { TopicTitle = "Asked of user", RequesterId = otherId, TargetCoachId = userId };
            db.RoomTopicRequests.AddRange(ownTopic, topicForUser);
            db.TopicVotes.Add(new TopicVote { UserId = userId, TopicRequest = topicForUser });

            var priorAudit = new AuditLog { Action = AuditActions.RoomCreated, ActorUserId = userId, TargetDisplay = "staff action" };
            db.AuditLogs.Add(priorAudit);
            db.UserEvents.Add(new UserEvent { UserId = userId, EventType = "room_joined" });

            await db.SaveChangesAsync();
            return new SeededHistory(ticket.Id, chat.Id, hostedEndedRoom.Id, priorAudit.Id, topicForUser.Id);
        }

        public void Dispose()
        {
            _scope.Dispose();
            _provider.Dispose();
        }
    }
}
