using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.SupportService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.SupportRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class ReportActionPermissionTests : IDisposable
{
    private const string StaffDenialMessage = "Moderators cannot take actions against staff accounts.";
    private const string VoiceVerificationDenialMessage = "Moderators cannot take actions against accounts in voice verification.";
    private const string AdminDenialMessage = "Cannot take disciplinary actions on an Admin account.";
    private const string RejectedDenialMessage = "Only an Admin can take actions against a rejected account.";
    private const string AccountDeletedMessage = "User account has already been deleted.";
    private const string AlreadyHandledMessage = "This report has already been handled.";
    private const string InvalidReasonMessage = "A reason between 3 and 1000 characters is required.";
    private const string InvalidStatusMessage = "Invalid report status. Allowed values: Open, Resolved, Rejected.";

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;
    private readonly FakePrivateFileUrlIssuer _fileUrls = new();
    private readonly Mock<IUploadImage> _uploadImageMock = new();
    private readonly Mock<IUploadVoice> _uploadVoiceMock = new();
    private readonly Mock<IRealTimeNotifier> _realTimeNotifierMock = new();
    private readonly Mock<IPushNotificationService> _pushServiceMock = new();
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly Mock<IHttpContextAccessor> _httpContextAccessorMock = new();

    public ReportActionPermissionTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _services = BuildServiceProvider(options => options.UseSqlite(_connection));
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }

    private static ServiceProvider BuildServiceProvider(
        Action<DbContextOptionsBuilder> configureDb,
        bool enableWal = false)
    {
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddDbContext<AppDbContext>(configureDb);
        serviceCollection.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = false;
            options.Lockout.AllowedForNewUsers = false;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        var provider = serviceCollection.BuildServiceProvider();

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        if (enableWal)
        {
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        }

        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in AppRoles.All)
        {
            roleManager.CreateAsync(new IdentityRole<Guid>(role)).GetAwaiter().GetResult();
        }

        return provider;
    }

    private (IServiceScope Scope, SupportService Service, AppDbContext Db, UserManager<ApplicationUser> UserManager) CreateHarness(
        IServiceProvider? provider = null)
    {
        var scope = (provider ?? _services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var supportRepo = new SupportRepository(db);
        var notificationRepo = new NotificationRepository(db);
        var auditLogService = new AuditLogService(
            new AuditLogRepository(db),
            _httpContextAccessorMock.Object,
            NullLogger<AuditLogService>.Instance);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppSettings:BaseUrl"] = "https://api.example.com"
            })
            .Build();

        var service = new SupportService(
            supportRepo,
            _uploadImageMock.Object,
            _uploadVoiceMock.Object,
            userManager,
            notificationRepo,
            _realTimeNotifierMock.Object,
            _pushServiceMock.Object,
            _eventTrackerMock.Object,
            NullLogger<SupportService>.Instance,
            _fileUrls,
            config,
            auditLogService);

        return (scope, service, db, userManager);
    }

    private Task<ApplicationUser> CreateUserWithRoleAsync(
        string role,
        string? emailPrefix = null,
        UserStatus status = UserStatus.Active,
        string? firstName = null,
        string? lastName = null,
        IServiceProvider? provider = null) =>
        CreateUserWithRolesAsync(new[] { role }, emailPrefix, status, firstName, lastName, provider);

    private async Task<ApplicationUser> CreateUserWithRolesAsync(
        IEnumerable<string> roles,
        string? emailPrefix = null,
        UserStatus status = UserStatus.Active,
        string? firstName = null,
        string? lastName = null,
        IServiceProvider? provider = null)
    {
        using var scope = (provider ?? _services).CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

        var roleList = roles.ToList();
        var primaryLabel = roleList.FirstOrDefault() ?? "NoRole";
        var id = Guid.NewGuid();
        var tag = emailPrefix ?? primaryLabel.ToLowerInvariant();
        var user = new ApplicationUser
        {
            Id = id,
            UserName = $"{tag}-{id:N}",
            Email = $"{tag}-{id:N}@cocorra.test",
            FirstName = firstName ?? primaryLabel,
            LastName = lastName ?? "Account",
            Status = status,
            RefreshToken = $"refresh-{id:N}",
            FcmToken = $"fcm-{id:N}"
        };

        var createResult = await userManager.CreateAsync(user);
        Assert.True(createResult.Succeeded);

        foreach (var role in roleList)
        {
            var roleResult = await userManager.AddToRoleAsync(user, role);
            Assert.True(roleResult.Succeeded);
        }

        return (await userManager.FindByIdAsync(id.ToString()))!;
    }

    private async Task<Room> SeedRoomAsync(
        Guid hostId,
        string title = "Voice Session",
        IServiceProvider? provider = null)
    {
        using var scope = (provider ?? _services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var room = new Room
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            RoomTitle = title,
            Category = RoomCategory.MentalHealth,
            Status = RoomStatus.Live,
            StartDate = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow
        };

        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return room;
    }

    private async Task<Report> SeedReportAsync(
        Guid reporterId,
        Guid? reportedUserId,
        ReportCategory category = ReportCategory.Harassment,
        ReportStatus statusCode = ReportStatus.Open,
        DateTime? createdAt = null,
        Guid? reportedRoomId = null,
        DateTime? resolvedAt = null,
        IServiceProvider? provider = null)
    {
        using var scope = (provider ?? _services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var report = new Report
        {
            Id = Guid.NewGuid(),
            ReporterId = reporterId,
            ReportedUserId = reportedUserId,
            ReportedRoomId = reportedRoomId,
            Category = category,
            Description = "Reported behavior",
            Status = statusCode.ToString(),
            StatusCode = statusCode,
            ResolvedAt = resolvedAt ?? (statusCode == ReportStatus.Open ? null : DateTime.UtcNow.AddMinutes(-5)),
            CreatedAt = createdAt ?? DateTime.UtcNow
        };

        db.Reports.Add(report);
        await db.SaveChangesAsync();
        return report;
    }

    private async Task<List<AuditLog>> ReadAuditLogsAsync(IServiceProvider? provider = null)
    {
        using var scope = (provider ?? _services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AuditLogs.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
    }

    private async Task<Report> ReadReportAsync(Guid reportId, IServiceProvider? provider = null)
    {
        using var scope = (provider ?? _services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Reports.AsNoTracking().SingleAsync(r => r.Id == reportId);
    }

    private async Task<ApplicationUser> ReadUserAsync(Guid userId, IServiceProvider? provider = null)
    {
        using var scope = (provider ?? _services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private async Task<List<Notification>> ReadNotificationsAsync(Guid userId, IServiceProvider? provider = null)
    {
        using var scope = (provider ?? _services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Notifications.AsNoTracking().Where(n => n.UserId == userId).ToListAsync();
    }

    public static TheoryData<string[], UserStatus, bool, string> ModeratorForbiddenStatusTargets => new()
    {
        { new[] { AppRoles.Moderator }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { AppRoles.Coach }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { AppRoles.RecordReviewer }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { AppRoles.Moderator, AppRoles.Coach }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { AppRoles.Moderator }, UserStatus.Active, true, StaffDenialMessage },
        { new[] { AppRoles.User }, UserStatus.Pending, false, VoiceVerificationDenialMessage },
        { new[] { AppRoles.User }, UserStatus.ReRecord, false, VoiceVerificationDenialMessage },
        { new[] { AppRoles.User }, UserStatus.Rejected, false, RejectedDenialMessage }
    };

    [Theory]
    [MemberData(nameof(ModeratorForbiddenStatusTargets))]
    public async Task UpdateReportStatusAsync_ModeratorAgainstProtectedOrVoiceVerificationTarget_ReturnsForbiddenAndLeavesStateUntouched(
        string[] targetRoles,
        UserStatus targetStatus,
        bool callerIsTarget,
        string expectedMessage)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var target = await CreateUserWithRolesAsync(targetRoles, "target", targetStatus);
        var caller = callerIsTarget ? target : await CreateUserWithRoleAsync(AppRoles.Moderator, "caller");
        var report = await SeedReportAsync(reporter.Id, target.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.UpdateReportStatusAsync(
                report.Id,
                "Resolved",
                "Moderator attempted to close protected report",
                caller.Id,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Equal(expectedMessage, result.Message);
        }

        var persisted = await ReadReportAsync(report.Id);
        Assert.Equal("Open", persisted.Status);
        Assert.Equal(ReportStatus.Open, persisted.StatusCode);
        Assert.Null(persisted.ResolvedAt);
        Assert.Null(persisted.UpdatedAt);
        Assert.Empty(await ReadAuditLogsAsync());
    }

    [Fact]
    public async Task UpdateReportStatusAsync_ModeratorAgainstPlainActiveUser_UpdatesReportAndWritesTrimmedAuditRow()
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var target = await CreateUserWithRoleAsync(AppRoles.User, "plain", UserStatus.Active);
        var moderator = await CreateUserWithRoleAsync(AppRoles.Moderator, "mod");
        var report = await SeedReportAsync(reporter.Id, target.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.UpdateReportStatusAsync(
                report.Id,
                "Resolved",
                "  Confirmed issue and closed report  ",
                moderator.Id,
                callerIsAdmin: false);

            Assert.True(result.Succeeded);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }

        var persisted = await ReadReportAsync(report.Id);
        Assert.Equal("Resolved", persisted.Status);
        Assert.Equal(ReportStatus.Resolved, persisted.StatusCode);
        Assert.NotNull(persisted.ResolvedAt);
        Assert.NotNull(persisted.UpdatedAt);

        var audit = Assert.Single(await ReadAuditLogsAsync());
        Assert.Equal(AuditActions.ReportStatusChanged, audit.Action);
        Assert.Equal(AuditCategories.Report, audit.Category);
        Assert.Equal(AuditEntityTypes.Report, audit.EntityType);
        Assert.Equal(report.Id.ToString(), audit.EntityId);
        Assert.Equal(moderator.Id, audit.ActorUserId);
        Assert.Equal(target.Id, audit.TargetUserId);
        Assert.Equal("Open", audit.FromState);
        Assert.Equal("Resolved", audit.ToState);
        Assert.Equal("Confirmed issue and closed report", audit.Reason);
    }

    [Fact]
    public async Task UpdateReportStatusAsync_ModeratorAgainstRoomOnlyReport_UpdatesReportAndWritesAuditRow()
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var host = await CreateUserWithRoleAsync(AppRoles.User, "roomhost");
        var moderator = await CreateUserWithRoleAsync(AppRoles.Moderator, "mod");
        var room = await SeedRoomAsync(host.Id, "Community Room");
        var report = await SeedReportAsync(reporter.Id, reportedUserId: null, reportedRoomId: room.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.UpdateReportStatusAsync(
                report.Id,
                "Resolved",
                "  Room behavior reviewed  ",
                moderator.Id,
                callerIsAdmin: false);

            Assert.True(result.Succeeded);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }

        var persisted = await ReadReportAsync(report.Id);
        Assert.Equal("Resolved", persisted.Status);
        Assert.Equal(ReportStatus.Resolved, persisted.StatusCode);
        Assert.NotNull(persisted.ResolvedAt);
        Assert.NotNull(persisted.UpdatedAt);

        var audit = Assert.Single(await ReadAuditLogsAsync());
        Assert.Equal(AuditActions.ReportStatusChanged, audit.Action);
        Assert.Equal(report.Id.ToString(), audit.EntityId);
        Assert.Equal(moderator.Id, audit.ActorUserId);
        Assert.Null(audit.TargetUserId);
        Assert.Equal("Open", audit.FromState);
        Assert.Equal("Resolved", audit.ToState);
        Assert.Equal("Room behavior reviewed", audit.Reason);
    }

    [Theory]
    [InlineData("ReportedAdmin")]
    [InlineData("ReportedMultiRoleAdmin")]
    [InlineData("ReporterAdmin")]
    [InlineData("AdminHostedRoom")]
    public async Task UpdateReportStatusAsync_ModeratorAgainstReportInvolvingAdmin_ReturnsNotFoundAndLeavesStateUntouched(
        string scenario)
    {
        var admin = await CreateUserWithRoleAsync(AppRoles.Admin, "adminparty");
        var dualRoleAdmin = await CreateUserWithRolesAsync(new[] { AppRoles.Coach, AppRoles.Admin }, "dualadmin");
        var plainA = await CreateUserWithRoleAsync(AppRoles.User, "plaina");
        var plainB = await CreateUserWithRoleAsync(AppRoles.User, "plainb");
        var moderator = await CreateUserWithRoleAsync(AppRoles.Moderator, "mod");
        var adminRoom = await SeedRoomAsync(admin.Id, "Admin Lounge");

        var report = scenario switch
        {
            "ReportedAdmin" => await SeedReportAsync(plainA.Id, admin.Id),
            "ReportedMultiRoleAdmin" => await SeedReportAsync(plainA.Id, dualRoleAdmin.Id),
            "ReporterAdmin" => await SeedReportAsync(admin.Id, plainB.Id),
            "AdminHostedRoom" => await SeedReportAsync(plainA.Id, reportedUserId: null, reportedRoomId: adminRoom.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.UpdateReportStatusAsync(
                report.Id,
                "Resolved",
                "Valid moderation reason",
                moderator.Id,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
            Assert.Equal("Report not found.", result.Message);
        }

        var persisted = await ReadReportAsync(report.Id);
        Assert.Equal("Open", persisted.Status);
        Assert.Equal(ReportStatus.Open, persisted.StatusCode);
        Assert.Null(persisted.ResolvedAt);
        Assert.Null(persisted.UpdatedAt);
        Assert.Empty(await ReadAuditLogsAsync());
    }

    public static TheoryData<string[], UserStatus> AdminAllowedStatusTargets => new()
    {
        { new[] { AppRoles.Moderator }, UserStatus.Active },
        { new[] { AppRoles.Coach }, UserStatus.Active },
        { new[] { AppRoles.RecordReviewer }, UserStatus.Active },
        { new[] { AppRoles.Moderator, AppRoles.Coach }, UserStatus.Active },
        { new[] { AppRoles.User }, UserStatus.Pending },
        { new[] { AppRoles.User }, UserStatus.ReRecord },
        { new[] { AppRoles.User }, UserStatus.Rejected },
        { new[] { AppRoles.Admin }, UserStatus.Active }
    };

    [Theory]
    [MemberData(nameof(AdminAllowedStatusTargets))]
    public async Task UpdateReportStatusAsync_AdminAgainstStaffPendingAndAdminTargets_UpdatesReportAndWritesAuditRow(
        string[] targetRoles,
        UserStatus targetStatus)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var target = await CreateUserWithRolesAsync(targetRoles, "target", targetStatus);
        var admin = await CreateUserWithRoleAsync(AppRoles.Admin, "admin");
        var report = await SeedReportAsync(reporter.Id, target.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.UpdateReportStatusAsync(
                report.Id,
                "Resolved",
                "  Admin triage decision  ",
                admin.Id,
                callerIsAdmin: true);

            Assert.True(result.Succeeded);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }

        var persisted = await ReadReportAsync(report.Id);
        Assert.Equal("Resolved", persisted.Status);
        Assert.Equal(ReportStatus.Resolved, persisted.StatusCode);
        Assert.NotNull(persisted.ResolvedAt);
        Assert.NotNull(persisted.UpdatedAt);

        var audit = Assert.Single(await ReadAuditLogsAsync());
        Assert.Equal(AuditActions.ReportStatusChanged, audit.Action);
        Assert.Equal(admin.Id, audit.ActorUserId);
        Assert.Equal(target.Id, audit.TargetUserId);
        Assert.Equal("Open", audit.FromState);
        Assert.Equal("Resolved", audit.ToState);
        Assert.Equal("Admin triage decision", audit.Reason);
    }

    public static TheoryData<string?> InvalidReasons => new()
    {
        null,
        "",
        "  ",
        "ab",
        "  ab  ",
        new string('x', 1001)
    };

    [Theory]
    [MemberData(nameof(InvalidReasons))]
    public async Task UpdateReportStatusAsync_ModeratorWithInvalidReasonAgainstStaffTarget_ReturnsBadRequestBeforeTargetCheck(
        string? invalidReason)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var staffTarget = await CreateUserWithRoleAsync(AppRoles.Moderator, "stafftarget");
        var caller = await CreateUserWithRoleAsync(AppRoles.Moderator, "caller");
        var report = await SeedReportAsync(reporter.Id, staffTarget.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.UpdateReportStatusAsync(
                report.Id,
                "Resolved",
                invalidReason,
                caller.Id,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(InvalidReasonMessage, result.Message);
        }

        var persisted = await ReadReportAsync(report.Id);
        Assert.Equal("Open", persisted.Status);
        Assert.Equal(ReportStatus.Open, persisted.StatusCode);
        Assert.Null(persisted.ResolvedAt);
        Assert.Empty(await ReadAuditLogsAsync());
    }

    [Theory]
    [InlineData("Investigating")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1")]
    public async Task UpdateReportStatusAsync_ModeratorWithInvalidStatusAgainstStaffTarget_ReturnsBadRequestBeforeTargetCheck(
        string invalidStatus)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var staffTarget = await CreateUserWithRoleAsync(AppRoles.Coach, "stafftarget");
        var caller = await CreateUserWithRoleAsync(AppRoles.Moderator, "caller");
        var report = await SeedReportAsync(reporter.Id, staffTarget.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.UpdateReportStatusAsync(
                report.Id,
                invalidStatus,
                "Valid reason text",
                caller.Id,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(InvalidStatusMessage, result.Message);
        }

        var persisted = await ReadReportAsync(report.Id);
        Assert.Equal("Open", persisted.Status);
        Assert.Equal(ReportStatus.Open, persisted.StatusCode);
        Assert.Null(persisted.ResolvedAt);
        Assert.Empty(await ReadAuditLogsAsync());
    }

    public static TheoryData<ReportStatus, string, string, UserStatus, string, string> SameStatusProtectedTargetCases => new()
    {
        { ReportStatus.Open, "Open", AppRoles.Moderator, UserStatus.Active, "abc", StaffDenialMessage },
        { ReportStatus.Resolved, "Resolved", AppRoles.Coach, UserStatus.Active, new string('r', 1000), StaffDenialMessage },
        { ReportStatus.Open, "Open", AppRoles.User, UserStatus.Pending, "Valid reason text", VoiceVerificationDenialMessage }
    };

    [Theory]
    [MemberData(nameof(SameStatusProtectedTargetCases))]
    public async Task UpdateReportStatusAsync_ModeratorWithSameStatusAgainstProtectedTarget_ReturnsForbiddenBeforeAlreadyInStatusCheck(
        ReportStatus initialStatus,
        string requestedStatus,
        string targetRole,
        UserStatus targetStatus,
        string validReason,
        string expectedMessage)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var target = await CreateUserWithRoleAsync(targetRole, "target", targetStatus);
        var caller = await CreateUserWithRoleAsync(AppRoles.Moderator, "caller");
        var initialResolvedAt = initialStatus == ReportStatus.Open ? (DateTime?)null : new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        var report = await SeedReportAsync(reporter.Id, target.Id, statusCode: initialStatus, resolvedAt: initialResolvedAt);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.UpdateReportStatusAsync(
                report.Id,
                requestedStatus,
                validReason,
                caller.Id,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Equal(expectedMessage, result.Message);
        }

        var persisted = await ReadReportAsync(report.Id);
        Assert.Equal(initialStatus.ToString(), persisted.Status);
        Assert.Equal(initialStatus, persisted.StatusCode);
        Assert.Equal(initialResolvedAt, persisted.ResolvedAt);
        Assert.Null(persisted.UpdatedAt);
        Assert.Empty(await ReadAuditLogsAsync());
    }

    [Fact]
    public async Task GetFilteredReportsAsync_AsModerator_PopulatesFlagsAndReasonsForEveryTargetKind()
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var plainActive = await CreateUserWithRoleAsync(AppRoles.User, "plainactive", UserStatus.Active);
        var moderatorTarget = await CreateUserWithRoleAsync(AppRoles.Moderator, "modtarget", UserStatus.Active);
        var coachTarget = await CreateUserWithRoleAsync(AppRoles.Coach, "coachtarget", UserStatus.Active);
        var reviewerTarget = await CreateUserWithRoleAsync(AppRoles.RecordReviewer, "revtarget", UserStatus.Active);
        var multiRoleStaff = await CreateUserWithRolesAsync(new[] { AppRoles.Moderator, AppRoles.Coach }, "multistaff", UserStatus.Active);
        var pendingTarget = await CreateUserWithRoleAsync(AppRoles.User, "pendingtarget", UserStatus.Pending);
        var reRecordTarget = await CreateUserWithRoleAsync(AppRoles.User, "rerecordtarget", UserStatus.ReRecord);
        var rejectedTarget = await CreateUserWithRoleAsync(AppRoles.User, "rejectedtarget", UserStatus.Rejected);
        var deletedTarget = await CreateUserWithRoleAsync(AppRoles.User, "deletedtarget", UserStatus.Deleted);
        var adminTarget = await CreateUserWithRoleAsync(AppRoles.Admin, "admintarget", UserStatus.Active);
        var room = await SeedRoomAsync(plainActive.Id, "Public Lounge");

        var staffModReport = await SeedReportAsync(reporter.Id, moderatorTarget.Id);
        var staffCoachReport = await SeedReportAsync(reporter.Id, coachTarget.Id);
        var staffReviewerReport = await SeedReportAsync(reporter.Id, reviewerTarget.Id);
        var multiRoleReport = await SeedReportAsync(reporter.Id, multiRoleStaff.Id);
        var staffResolvedReport = await SeedReportAsync(reporter.Id, moderatorTarget.Id, statusCode: ReportStatus.Resolved);
        var pendingReport = await SeedReportAsync(reporter.Id, pendingTarget.Id);
        var reRecordReport = await SeedReportAsync(reporter.Id, reRecordTarget.Id);
        var rejectedReport = await SeedReportAsync(reporter.Id, rejectedTarget.Id);
        var deletedOpenReport = await SeedReportAsync(reporter.Id, deletedTarget.Id);
        var plainOpenReport = await SeedReportAsync(reporter.Id, plainActive.Id);
        var plainResolvedReport = await SeedReportAsync(reporter.Id, plainActive.Id, statusCode: ReportStatus.Resolved);
        var roomOnlyOpenReport = await SeedReportAsync(reporter.Id, reportedUserId: null, reportedRoomId: room.Id);
        var adminTargetReport = await SeedReportAsync(reporter.Id, adminTarget.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var queryResult = await service.GetFilteredReportsAsync(
                new ReportListQuery(null, null, null, false, 1, 50),
                callerIsAdmin: false);
            var legacyResult = await service.GetFilteredReportsAsync(null, null, 1, 50, callerIsAdmin: false);

            foreach (var page in new[] { queryResult, legacyResult })
            {
                Assert.True(page.Succeeded);
                var byId = page.Data!.ToDictionary(r => r.Id);
                Assert.DoesNotContain(adminTargetReport.Id, byId.Keys);

                AssertFlags(byId[staffModReport.Id], false, false, StaffDenialMessage, false);
                AssertFlags(byId[staffCoachReport.Id], false, false, StaffDenialMessage, false);
                AssertFlags(byId[staffReviewerReport.Id], false, false, StaffDenialMessage, false);
                AssertFlags(byId[multiRoleReport.Id], false, false, StaffDenialMessage, false);
                AssertFlags(byId[staffResolvedReport.Id], false, false, StaffDenialMessage, false);
                AssertFlags(byId[pendingReport.Id], false, false, VoiceVerificationDenialMessage, false);
                AssertFlags(byId[reRecordReport.Id], false, false, VoiceVerificationDenialMessage, false);
                AssertFlags(byId[rejectedReport.Id], false, false, RejectedDenialMessage, false);
                AssertFlags(byId[deletedOpenReport.Id], true, true, null, false);
                AssertFlags(byId[plainOpenReport.Id], true, true, null, true);
                AssertFlags(byId[plainResolvedReport.Id], false, true, AlreadyHandledMessage, false);
                AssertFlags(byId[roomOnlyOpenReport.Id], true, true, null, false);
            }
        }
    }

    [Fact]
    public async Task GetFilteredReportsAsync_AsAdmin_PopulatesFlagsForAdminStaffPendingAndPlainTargets()
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var adminTarget = await CreateUserWithRoleAsync(AppRoles.Admin, "admintarget", UserStatus.Active);
        var staffTarget = await CreateUserWithRoleAsync(AppRoles.Moderator, "modtarget", UserStatus.Active);
        var multiRoleStaff = await CreateUserWithRolesAsync(new[] { AppRoles.Moderator, AppRoles.Coach }, "multistaff", UserStatus.Active);
        var pendingTarget = await CreateUserWithRoleAsync(AppRoles.User, "pendingtarget", UserStatus.Pending);
        var rejectedTarget = await CreateUserWithRoleAsync(AppRoles.User, "rejectedtarget", UserStatus.Rejected);
        var deletedTarget = await CreateUserWithRoleAsync(AppRoles.User, "deletedtarget", UserStatus.Deleted);
        var plainTarget = await CreateUserWithRoleAsync(AppRoles.User, "plaintarget", UserStatus.Active);
        var room = await SeedRoomAsync(plainTarget.Id, "Open Lounge");

        var adminOpenReport = await SeedReportAsync(reporter.Id, adminTarget.Id);
        var adminResolvedReport = await SeedReportAsync(reporter.Id, adminTarget.Id, statusCode: ReportStatus.Resolved);
        var staffOpenReport = await SeedReportAsync(reporter.Id, staffTarget.Id);
        var multiRoleStaffOpenReport = await SeedReportAsync(reporter.Id, multiRoleStaff.Id);
        var pendingOpenReport = await SeedReportAsync(reporter.Id, pendingTarget.Id);
        var rejectedOpenReport = await SeedReportAsync(reporter.Id, rejectedTarget.Id);
        var deletedOpenReport = await SeedReportAsync(reporter.Id, deletedTarget.Id);
        var plainOpenReport = await SeedReportAsync(reporter.Id, plainTarget.Id);
        var plainResolvedReport = await SeedReportAsync(reporter.Id, plainTarget.Id, statusCode: ReportStatus.Resolved);
        var roomOnlyOpenReport = await SeedReportAsync(reporter.Id, reportedUserId: null, reportedRoomId: room.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var queryResult = await service.GetFilteredReportsAsync(
                new ReportListQuery(null, null, null, false, 1, 50),
                callerIsAdmin: true);
            var legacyResult = await service.GetFilteredReportsAsync(null, null, 1, 50, callerIsAdmin: true);

            foreach (var page in new[] { queryResult, legacyResult })
            {
                Assert.True(page.Succeeded);
                var byId = page.Data!.ToDictionary(r => r.Id);

                AssertFlags(byId[adminOpenReport.Id], false, true, AdminDenialMessage, false);
                AssertFlags(byId[adminResolvedReport.Id], false, true, AlreadyHandledMessage, false);
                AssertFlags(byId[staffOpenReport.Id], true, true, null, true);
                AssertFlags(byId[multiRoleStaffOpenReport.Id], true, true, null, true);
                AssertFlags(byId[pendingOpenReport.Id], true, true, null, true);
                AssertFlags(byId[rejectedOpenReport.Id], true, true, null, true);
                AssertFlags(byId[deletedOpenReport.Id], true, true, null, false);
                AssertFlags(byId[plainOpenReport.Id], true, true, null, true);
                AssertFlags(byId[plainResolvedReport.Id], false, true, AlreadyHandledMessage, false);
                AssertFlags(byId[roomOnlyOpenReport.Id], true, true, null, false);
            }
        }
    }

    [Fact]
    public async Task ReportFlags_WhenReportedUserRowNoLongerExists_TreatAsNoTargetDenial()
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var moderator = await CreateUserWithRoleAsync(AppRoles.Moderator, "mod");
        var missingUserId = Guid.NewGuid();
        var openOrphanId = Guid.NewGuid();
        var resolvedOrphanId = Guid.NewGuid();

        using (var seedScope = _services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Temporarily bypass SQLite FK enforcement to reproduce a report whose ReportedUser row was removed.
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            try
            {
                db.Reports.AddRange(
                    new Report
                    {
                        Id = openOrphanId,
                        ReporterId = reporter.Id,
                        ReportedUserId = missingUserId,
                        Category = ReportCategory.Spam,
                        Description = "Open report with missing reported user",
                        Status = "Open",
                        StatusCode = ReportStatus.Open,
                        CreatedAt = DateTime.UtcNow
                    },
                    new Report
                    {
                        Id = resolvedOrphanId,
                        ReporterId = reporter.Id,
                        ReportedUserId = missingUserId,
                        Category = ReportCategory.Spam,
                        Description = "Resolved report with missing reported user",
                        Status = "Resolved",
                        StatusCode = ReportStatus.Resolved,
                        ResolvedAt = DateTime.UtcNow.AddMinutes(-5),
                        CreatedAt = DateTime.UtcNow.AddMinutes(-10)
                    });
                await db.SaveChangesAsync();
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
            }
        }

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var list = await service.GetFilteredReportsAsync(
                new ReportListQuery(null, null, null, false, 1, 20),
                callerIsAdmin: false);
            var byId = list.Data!.ToDictionary(r => r.Id);

            AssertFlags(byId[openOrphanId], true, true, null, false);
            AssertFlags(byId[resolvedOrphanId], false, true, AlreadyHandledMessage, false);

            var openDetail = await service.GetReportByIdAsync(openOrphanId, moderator.Id, callerIsAdmin: false);
            var resolvedDetail = await service.GetReportByIdAsync(resolvedOrphanId, moderator.Id, callerIsAdmin: false);

            Assert.True(openDetail.Succeeded);
            AssertFlags(openDetail.Data!, true, true, null, false);
            Assert.True(resolvedDetail.Succeeded);
            AssertFlags(resolvedDetail.Data!, false, true, AlreadyHandledMessage, false);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetReportByIdAsync_ReturnsIdenticalFlagsAsListForSameReportAndCaller(bool callerIsAdmin)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var caller = await CreateUserWithRoleAsync(callerIsAdmin ? AppRoles.Admin : AppRoles.Moderator, "caller");
        var plainActive = await CreateUserWithRoleAsync(AppRoles.User, "plain", UserStatus.Active);
        var modTarget = await CreateUserWithRoleAsync(AppRoles.Moderator, "modtarget", UserStatus.Active);
        var coachTarget = await CreateUserWithRoleAsync(AppRoles.Coach, "coachtarget", UserStatus.Active);
        var multiStaff = await CreateUserWithRolesAsync(new[] { AppRoles.Moderator, AppRoles.Coach }, "multistaff", UserStatus.Active);
        var pendingTarget = await CreateUserWithRoleAsync(AppRoles.User, "pending", UserStatus.Pending);
        var reRecordTarget = await CreateUserWithRoleAsync(AppRoles.User, "rerecord", UserStatus.ReRecord);
        var rejectedTarget = await CreateUserWithRoleAsync(AppRoles.User, "rejected", UserStatus.Rejected);
        var deletedTarget = await CreateUserWithRoleAsync(AppRoles.User, "deleted", UserStatus.Deleted);
        var adminTarget = await CreateUserWithRoleAsync(AppRoles.Admin, "admintarget", UserStatus.Active);
        var room = await SeedRoomAsync(plainActive.Id, "Session Room");

        var plainOpenReport = await SeedReportAsync(reporter.Id, plainActive.Id);
        var plainResolvedReport = await SeedReportAsync(reporter.Id, plainActive.Id, statusCode: ReportStatus.Resolved);
        await SeedReportAsync(reporter.Id, modTarget.Id);
        await SeedReportAsync(reporter.Id, coachTarget.Id);
        await SeedReportAsync(reporter.Id, multiStaff.Id);
        await SeedReportAsync(reporter.Id, pendingTarget.Id);
        await SeedReportAsync(reporter.Id, reRecordTarget.Id);
        var rejectedReport = await SeedReportAsync(reporter.Id, rejectedTarget.Id);
        var deletedReport = await SeedReportAsync(reporter.Id, deletedTarget.Id);
        var roomOnlyReport = await SeedReportAsync(reporter.Id, reportedUserId: null, reportedRoomId: room.Id);
        var adminReport = await SeedReportAsync(reporter.Id, adminTarget.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var list = await service.GetFilteredReportsAsync(
                new ReportListQuery(null, null, null, false, 1, 50),
                callerIsAdmin);

            Assert.True(list.Succeeded);
            var listItems = list.Data!.ToList();
            var detailsById = new Dictionary<Guid, ReportDetailsDto>();

            foreach (var listItem in listItems)
            {
                var detail = await service.GetReportByIdAsync(listItem.Id, caller.Id, callerIsAdmin);

                Assert.True(detail.Succeeded);
                Assert.NotNull(detail.Data);
                Assert.Equal(listItem.CanTakeAction, detail.Data!.CanTakeAction);
                Assert.Equal(listItem.CanChangeStatus, detail.Data.CanChangeStatus);
                Assert.Equal(listItem.CanSanctionUser, detail.Data.CanSanctionUser);
                Assert.Equal(listItem.ActionBlockedReason, detail.Data.ActionBlockedReason);
                detailsById[listItem.Id] = detail.Data;
            }

            AssertFlags(detailsById[plainOpenReport.Id], true, true, null, true);
            AssertFlags(detailsById[plainResolvedReport.Id], false, true, AlreadyHandledMessage, false);
            AssertFlags(detailsById[roomOnlyReport.Id], true, true, null, false);
            AssertFlags(detailsById[deletedReport.Id], true, true, null, false);

            if (callerIsAdmin)
            {
                AssertFlags(detailsById[rejectedReport.Id], true, true, null, true);
                var adminListItem = Assert.Single(listItems, r => r.Id == adminReport.Id);
                AssertFlags(adminListItem, false, true, AdminDenialMessage, false);
            }
            else
            {
                AssertFlags(detailsById[rejectedReport.Id], false, false, RejectedDenialMessage, false);
                Assert.DoesNotContain(listItems, r => r.Id == adminReport.Id);
                var hiddenDetail = await service.GetReportByIdAsync(adminReport.Id, caller.Id, callerIsAdmin: false);
                Assert.Equal(HttpStatusCode.NotFound, hiddenDetail.StatusCode);
            }
        }
    }

    public static IEnumerable<object[]> FlagsNeverLieMatrix()
    {
        var callers = new[] { true, false };
        var commonTargets = new[] { "PlainActive", "Moderator", "Coach", "Pending", "Rejected", "Deleted", "None" };
        var statuses = new[] { ReportStatus.Open, ReportStatus.Resolved };

        foreach (var callerIsAdmin in callers)
        {
            foreach (var targetKind in commonTargets)
            {
                foreach (var status in statuses)
                {
                    yield return new object[] { callerIsAdmin, targetKind, status };
                }
            }
        }

        foreach (var status in statuses)
        {
            yield return new object[] { true, "Admin", status };
        }
    }

    [Theory]
    [MemberData(nameof(FlagsNeverLieMatrix))]
    public async Task ReportFlags_NeverLieAboutTakeActionOrUpdateStatusOutcomes(
        bool callerIsAdmin,
        string targetKind,
        ReportStatus initialStatus)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var caller = await CreateUserWithRoleAsync(callerIsAdmin ? AppRoles.Admin : AppRoles.Moderator, "caller");

        Guid? reportedUserId = null;
        Guid? reportedRoomId = null;
        UserStatus? initialTargetStatus = null;
        if (targetKind == "None")
        {
            var host = await CreateUserWithRoleAsync(AppRoles.User, "roomhost");
            reportedRoomId = (await SeedRoomAsync(host.Id, "Matrix Room")).Id;
        }
        else
        {
            var target = targetKind switch
            {
                "PlainActive" => await CreateUserWithRoleAsync(AppRoles.User, "plain", UserStatus.Active),
                "Moderator" => await CreateUserWithRoleAsync(AppRoles.Moderator, "mod", UserStatus.Active),
                "Coach" => await CreateUserWithRoleAsync(AppRoles.Coach, "coach", UserStatus.Active),
                "Pending" => await CreateUserWithRoleAsync(AppRoles.User, "pending", UserStatus.Pending),
                "Rejected" => await CreateUserWithRoleAsync(AppRoles.User, "rejected", UserStatus.Rejected),
                "Deleted" => await CreateUserWithRoleAsync(AppRoles.User, "deleted", UserStatus.Deleted),
                "Admin" => await CreateUserWithRoleAsync(AppRoles.Admin, "admin", UserStatus.Active),
                _ => throw new ArgumentOutOfRangeException(nameof(targetKind))
            };
            reportedUserId = target.Id;
            initialTargetStatus = target.Status;
        }

        var reportForAction = await SeedReportAsync(reporter.Id, reportedUserId, statusCode: initialStatus, reportedRoomId: reportedRoomId);
        var reportForStatus = await SeedReportAsync(reporter.Id, reportedUserId, statusCode: initialStatus, reportedRoomId: reportedRoomId);
        var reportForSanction = await SeedReportAsync(reporter.Id, reportedUserId, statusCode: initialStatus, reportedRoomId: reportedRoomId);

        ReportDetailsDto listedFlags;
        var (readScope, readService, _, _) = CreateHarness();
        using (readScope)
        {
            var list = await readService.GetFilteredReportsAsync(
                new ReportListQuery(null, null, null, false, 1, 20),
                callerIsAdmin);
            listedFlags = Assert.Single(list.Data!, r => r.Id == reportForAction.Id);

            var detail = await readService.GetReportByIdAsync(reportForAction.Id, caller.Id, callerIsAdmin);
            Assert.True(detail.Succeeded);
            Assert.Equal(listedFlags.CanTakeAction, detail.Data!.CanTakeAction);
            Assert.Equal(listedFlags.CanChangeStatus, detail.Data.CanChangeStatus);
            Assert.Equal(listedFlags.CanSanctionUser, detail.Data.CanSanctionUser);
            Assert.Equal(listedFlags.ActionBlockedReason, detail.Data.ActionBlockedReason);

            if (listedFlags.CanTakeAction && listedFlags.CanChangeStatus)
                Assert.Null(listedFlags.ActionBlockedReason);
            else
                Assert.NotNull(listedFlags.ActionBlockedReason);
        }

        var (actionScope, actionService, _, _) = CreateHarness();
        using (actionScope)
        {
            var actionResult = await actionService.TakeActionOnReportAsync(
                reportForAction.Id,
                new TakeReportActionDto
                {
                    Action = AdminReportAction.RejectReport,
                    Reason = "Matrix dismiss verification"
                },
                caller.Id,
                callerIsAdmin);

            Assert.Equal(listedFlags.CanTakeAction, actionResult.Succeeded);
        }

        var persistedAfterAction = await ReadReportAsync(reportForAction.Id);
        Assert.Equal(
            listedFlags.CanTakeAction ? ReportStatus.Rejected : initialStatus,
            persistedAfterAction.StatusCode);

        var nextStatus = initialStatus == ReportStatus.Open ? ReportStatus.Resolved : ReportStatus.Open;
        var (statusScope, statusService, _, _) = CreateHarness();
        using (statusScope)
        {
            var statusResult = await statusService.UpdateReportStatusAsync(
                reportForStatus.Id,
                nextStatus.ToString(),
                "Matrix status verification",
                caller.Id,
                callerIsAdmin);

            Assert.Equal(listedFlags.CanChangeStatus, statusResult.Succeeded);
        }

        var persistedAfterStatus = await ReadReportAsync(reportForStatus.Id);
        Assert.Equal(
            listedFlags.CanChangeStatus ? nextStatus : initialStatus,
            persistedAfterStatus.StatusCode);

        var (sanctionScope, sanctionService, _, _) = CreateHarness();
        using (sanctionScope)
        {
            var sanctionResult = await sanctionService.TakeActionOnReportAsync(
                reportForSanction.Id,
                new TakeReportActionDto
                {
                    Action = AdminReportAction.BanUser,
                    Reason = "Matrix ban verification"
                },
                caller.Id,
                callerIsAdmin);

            Assert.Equal(listedFlags.CanSanctionUser, sanctionResult.Succeeded);
        }

        var persistedAfterSanction = await ReadReportAsync(reportForSanction.Id);
        Assert.Equal(
            listedFlags.CanSanctionUser ? ReportStatus.Resolved : initialStatus,
            persistedAfterSanction.StatusCode);

        if (reportedUserId.HasValue)
        {
            var persistedTarget = await ReadUserAsync(reportedUserId.Value);
            Assert.Equal(
                listedFlags.CanSanctionUser ? UserStatus.Banned : initialTargetStatus!.Value,
                persistedTarget.Status);
        }

        var audits = await ReadAuditLogsAsync();
        Assert.Equal(
            listedFlags.CanTakeAction ? 1 : 0,
            audits.Count(a => a.Action == AuditActions.ReportActionTaken && a.EntityId == reportForAction.Id.ToString()));
        Assert.Equal(
            listedFlags.CanChangeStatus ? 1 : 0,
            audits.Count(a => a.Action == AuditActions.ReportStatusChanged && a.EntityId == reportForStatus.Id.ToString()));
        Assert.Equal(
            listedFlags.CanSanctionUser ? 1 : 0,
            audits.Count(a => a.Action == AuditActions.ReportActionTaken && a.EntityId == reportForSanction.Id.ToString()));
    }

    public static TheoryData<string[], UserStatus, bool, string?> ReportTargetDenialReasonCases => new()
    {
        { new[] { AppRoles.Admin }, UserStatus.Active, true, AdminDenialMessage },
        { new[] { "admin" }, UserStatus.Active, true, AdminDenialMessage },
        { new[] { "ADMIN" }, UserStatus.Active, true, AdminDenialMessage },
        { new[] { AppRoles.Coach, "aDmIn" }, UserStatus.Active, true, AdminDenialMessage },
        { new[] { AppRoles.Moderator }, UserStatus.Active, true, null },
        { new[] { AppRoles.Coach }, UserStatus.Active, true, null },
        { new[] { AppRoles.RecordReviewer }, UserStatus.Active, true, null },
        { new[] { AppRoles.User }, UserStatus.Pending, true, null },
        { new[] { AppRoles.User }, UserStatus.ReRecord, true, null },
        { Array.Empty<string>(), UserStatus.Pending, true, null },
        { new[] { AppRoles.Moderator }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { "moderator" }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { "MODERATOR" }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { AppRoles.Coach }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { "coach" }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { AppRoles.RecordReviewer }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { "recordreviewer" }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { AppRoles.Admin }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { "admin" }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { "ADMIN" }, UserStatus.Active, false, StaffDenialMessage },
        { new[] { AppRoles.User, "coach" }, UserStatus.Pending, false, StaffDenialMessage },
        { new[] { AppRoles.User }, UserStatus.Pending, false, VoiceVerificationDenialMessage },
        { new[] { AppRoles.User }, UserStatus.ReRecord, false, VoiceVerificationDenialMessage },
        { Array.Empty<string>(), UserStatus.Pending, false, VoiceVerificationDenialMessage },
        { Array.Empty<string>(), UserStatus.ReRecord, false, VoiceVerificationDenialMessage },
        { new[] { AppRoles.User }, UserStatus.Active, false, null },
        { new[] { AppRoles.User }, UserStatus.Rejected, false, RejectedDenialMessage },
        { new[] { AppRoles.User }, UserStatus.Banned, false, null },
        { new[] { AppRoles.User }, UserStatus.Deleted, false, null },
        { Array.Empty<string>(), UserStatus.Active, false, null }
    };

    [Theory]
    [MemberData(nameof(ReportTargetDenialReasonCases))]
    public void ReportTargetDenialReason_MatchesRoleCaseInsensitivityAndStatusRules(
        string[] targetRoles,
        UserStatus targetStatus,
        bool callerIsAdmin,
        string? expectedDenial)
    {
        var actual = SupportService.ReportTargetDenialReason(targetRoles, targetStatus, callerIsAdmin);
        Assert.Equal(expectedDenial, actual);
    }

    [Fact]
    public async Task GetRoleNamesByUserIdsAsync_EmptyInput_ReturnsEmptyDictionaryEvenWhenUsersHaveRoles()
    {
        await CreateUserWithRoleAsync(AppRoles.Moderator, "seededmod");

        using var scope = _services.CreateScope();
        var repo = new SupportRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>());

        var result = await repo.GetRoleNamesByUserIdsAsync(Array.Empty<Guid>());

        Assert.Empty(result);
    }

    [Fact]
    public async Task GetRoleNamesByUserIdsAsync_ReturnsAllRoleNamesPerUserAndOmitsNoRoleUnknownAndUnrequestedUsers()
    {
        var dualRoleUser = await CreateUserWithRolesAsync(new[] { AppRoles.Moderator, AppRoles.Coach }, "dual");
        var singleRoleUser = await CreateUserWithRoleAsync(AppRoles.User, "single");
        var noRoleUser = await CreateUserWithRolesAsync(Array.Empty<string>(), "norole");
        var unrequestedUser = await CreateUserWithRoleAsync(AppRoles.Admin, "unrequested");
        var unknownUserId = Guid.NewGuid();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repo = new SupportRepository(db);

        var result = await repo.GetRoleNamesByUserIdsAsync(new[]
        {
            dualRoleUser.Id,
            singleRoleUser.Id,
            noRoleUser.Id,
            unknownUserId
        });

        Assert.Equal(2, result.Count);
        Assert.True(result.TryGetValue(dualRoleUser.Id, out var dualRoles));
        Assert.Equal(2, dualRoles!.Count);
        Assert.Contains(AppRoles.Moderator, dualRoles);
        Assert.Contains(AppRoles.Coach, dualRoles);

        Assert.True(result.TryGetValue(singleRoleUser.Id, out var singleRoles));
        Assert.Equal(AppRoles.User, Assert.Single(singleRoles!));

        Assert.False(result.ContainsKey(noRoleUser.Id));
        Assert.False(result.ContainsKey(unknownUserId));
        Assert.False(result.ContainsKey(unrequestedUser.Id));
    }

    [Fact]
    public async Task UpdateReportStatusAsync_TwoConcurrentModeratorCallsOnStaffTarget_BothReturnForbiddenWithoutExceptionOrMutation()
    {
        // File-backed WAL SQLite gives each concurrent scope its own SqliteConnection because
        // a shared in-memory SqliteConnection is not thread-safe.
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"cocorra-report-perm-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = tempDbPath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        ServiceProvider? concurrentServices = null;
        try
        {
            concurrentServices = BuildServiceProvider(options => options.UseSqlite(connectionString), enableWal: true);

            var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter", provider: concurrentServices);
            var staffTarget = await CreateUserWithRoleAsync(AppRoles.Moderator, "stafftarget", provider: concurrentServices);
            var caller = await CreateUserWithRoleAsync(AppRoles.Moderator, "caller", provider: concurrentServices);
            var report = await SeedReportAsync(reporter.Id, staffTarget.Id, provider: concurrentServices);

            var readyCount = 0;
            var startGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<Response<string>> RunConcurrentAttemptAsync(string reason)
            {
                var (scope, service, _, _) = CreateHarness(concurrentServices);
                using (scope)
                {
                    if (Interlocked.Increment(ref readyCount) == 2)
                        startGate.TrySetResult(true);

                    await startGate.Task;
                    return await service.UpdateReportStatusAsync(
                        report.Id,
                        "Resolved",
                        reason,
                        caller.Id,
                        callerIsAdmin: false);
                }
            }

            var results = await Task.WhenAll(
                Task.Run(() => RunConcurrentAttemptAsync("Concurrent attempt one")),
                Task.Run(() => RunConcurrentAttemptAsync("Concurrent attempt two")));

            Assert.Equal(2, results.Length);
            Assert.All(results, result =>
            {
                Assert.False(result.Succeeded);
                Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
                Assert.Equal(StaffDenialMessage, result.Message);
            });

            var persisted = await ReadReportAsync(report.Id, concurrentServices);
            Assert.Equal("Open", persisted.Status);
            Assert.Equal(ReportStatus.Open, persisted.StatusCode);
            Assert.Null(persisted.ResolvedAt);
            Assert.Null(persisted.UpdatedAt);
            Assert.Empty(await ReadAuditLogsAsync(concurrentServices));
        }
        finally
        {
            concurrentServices?.Dispose();
            foreach (var path in new[] { tempDbPath, tempDbPath + "-wal", tempDbPath + "-shm" })
            {
                try { File.Delete(path); }
                catch (IOException) { }
            }
        }
    }

    [Theory]
    [InlineData(AdminReportAction.WarnUser)]
    [InlineData(AdminReportAction.Mute24h)]
    [InlineData(AdminReportAction.BanUser)]
    [InlineData(AdminReportAction.RejectReport)]
    public async Task TakeActionOnReportAsync_ModeratorAgainstRejectedTarget_ReturnsForbiddenAndLeavesStateUntouched(
        AdminReportAction action)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var target = await CreateUserWithRoleAsync(AppRoles.User, "rejectedtarget", UserStatus.Rejected);
        var moderator = await CreateUserWithRoleAsync(AppRoles.Moderator, "mod");
        var report = await SeedReportAsync(reporter.Id, target.Id);
        var originalStamp = target.SecurityStamp;
        var originalLockoutEnabled = target.LockoutEnabled;
        var originalLockoutEnd = target.LockoutEnd;
        var originalRefreshToken = target.RefreshToken;
        var originalFcmToken = target.FcmToken;

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.TakeActionOnReportAsync(
                report.Id,
                new TakeReportActionDto
                {
                    Action = action,
                    Reason = "Moderator attempted action on rejected account"
                },
                moderator.Id,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Equal(RejectedDenialMessage, result.Message);
        }

        var persistedReport = await ReadReportAsync(report.Id);
        Assert.Equal("Open", persistedReport.Status);
        Assert.Equal(ReportStatus.Open, persistedReport.StatusCode);
        Assert.Null(persistedReport.ResolvedAt);
        Assert.Null(persistedReport.UpdatedAt);

        var persistedTarget = await ReadUserAsync(target.Id);
        Assert.Equal(UserStatus.Rejected, persistedTarget.Status);
        Assert.Equal(originalStamp, persistedTarget.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, persistedTarget.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, persistedTarget.LockoutEnd);
        Assert.Equal(originalRefreshToken, persistedTarget.RefreshToken);
        Assert.Equal(originalFcmToken, persistedTarget.FcmToken);

        Assert.Empty(await ReadNotificationsAsync(target.Id));
        Assert.Empty(await ReadAuditLogsAsync());
        _realTimeNotifierMock.Verify(
            n => n.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()),
            Times.Never);
        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task TakeActionOnReportAsync_AdminWarnAgainstRejectedTarget_SucceedsResolvesReportAndWritesNotificationAndAudit()
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var target = await CreateUserWithRoleAsync(AppRoles.User, "rejectedtarget", UserStatus.Rejected);
        var admin = await CreateUserWithRoleAsync(AppRoles.Admin, "admin");
        var report = await SeedReportAsync(reporter.Id, target.Id);

        var (scope, service, _, _) = CreateHarness();
        using (scope)
        {
            var result = await service.TakeActionOnReportAsync(
                report.Id,
                new TakeReportActionDto
                {
                    Action = AdminReportAction.WarnUser,
                    Reason = "  Admin warning on rejected account  ",
                    AdminNote = "Please follow community rules."
                },
                admin.Id,
                callerIsAdmin: true);

            Assert.True(result.Succeeded);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }

        var persistedReport = await ReadReportAsync(report.Id);
        Assert.Equal("Resolved", persistedReport.Status);
        Assert.Equal(ReportStatus.Resolved, persistedReport.StatusCode);
        Assert.NotNull(persistedReport.ResolvedAt);
        Assert.NotNull(persistedReport.UpdatedAt);

        var persistedTarget = await ReadUserAsync(target.Id);
        Assert.Equal(UserStatus.Rejected, persistedTarget.Status);

        var notification = Assert.Single(await ReadNotificationsAsync(target.Id));
        Assert.Equal(NotificationType.AdminWarning, notification.Type);
        Assert.Equal(report.Id, notification.ReferenceId);
        Assert.Equal("Please follow community rules.", notification.Message);

        var audit = Assert.Single(await ReadAuditLogsAsync());
        Assert.Equal(AuditActions.ReportActionTaken, audit.Action);
        Assert.Equal(admin.Id, audit.ActorUserId);
        Assert.Equal(target.Id, audit.TargetUserId);
        Assert.Equal(report.Id.ToString(), audit.EntityId);
        Assert.Equal("Open", audit.FromState);
        Assert.Equal(nameof(AdminReportAction.WarnUser), audit.ToState);
        Assert.Equal("Admin warning on rejected account", audit.Reason);
    }

    public static TheoryData<bool, AdminReportAction> DeletedTargetSanctionCases => new()
    {
        { true, AdminReportAction.WarnUser },
        { true, AdminReportAction.Mute24h },
        { true, AdminReportAction.BanUser },
        { false, AdminReportAction.WarnUser },
        { false, AdminReportAction.Mute24h },
        { false, AdminReportAction.BanUser }
    };

    [Theory]
    [MemberData(nameof(DeletedTargetSanctionCases))]
    public async Task TakeActionOnReportAsync_SanctionOnDeletedTarget_ReturnsConflictAndLeavesStateUntouchedThenAllowsDismiss(
        bool callerIsAdmin,
        AdminReportAction sanctionAction)
    {
        var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter");
        var deletedTarget = await CreateUserWithRoleAsync(AppRoles.User, "deletedtarget", UserStatus.Deleted);
        var caller = await CreateUserWithRoleAsync(callerIsAdmin ? AppRoles.Admin : AppRoles.Moderator, "caller");
        var report = await SeedReportAsync(reporter.Id, deletedTarget.Id);
        var originalStamp = deletedTarget.SecurityStamp;
        var originalLockoutEnabled = deletedTarget.LockoutEnabled;
        var originalLockoutEnd = deletedTarget.LockoutEnd;
        var originalRefreshToken = deletedTarget.RefreshToken;
        var originalFcmToken = deletedTarget.FcmToken;

        var (sanctionScope, sanctionService, _, _) = CreateHarness();
        using (sanctionScope)
        {
            var sanctionResult = await sanctionService.TakeActionOnReportAsync(
                report.Id,
                new TakeReportActionDto
                {
                    Action = sanctionAction,
                    Reason = "Attempted sanction against deleted account"
                },
                caller.Id,
                callerIsAdmin);

            Assert.False(sanctionResult.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, sanctionResult.StatusCode);
            Assert.Equal(AccountDeletedMessage, sanctionResult.Message);
        }

        var reportAfterSanction = await ReadReportAsync(report.Id);
        Assert.Equal("Open", reportAfterSanction.Status);
        Assert.Equal(ReportStatus.Open, reportAfterSanction.StatusCode);
        Assert.Null(reportAfterSanction.ResolvedAt);
        Assert.Null(reportAfterSanction.UpdatedAt);

        var userAfterSanction = await ReadUserAsync(deletedTarget.Id);
        Assert.Equal(UserStatus.Deleted, userAfterSanction.Status);
        Assert.Equal(originalStamp, userAfterSanction.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, userAfterSanction.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, userAfterSanction.LockoutEnd);
        Assert.Equal(originalRefreshToken, userAfterSanction.RefreshToken);
        Assert.Equal(originalFcmToken, userAfterSanction.FcmToken);

        Assert.Empty(await ReadNotificationsAsync(deletedTarget.Id));
        Assert.Empty(await ReadAuditLogsAsync());
        _realTimeNotifierMock.Verify(
            n => n.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()),
            Times.Never);
        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);

        var (dismissScope, dismissService, _, _) = CreateHarness();
        using (dismissScope)
        {
            var dismissResult = await dismissService.TakeActionOnReportAsync(
                report.Id,
                new TakeReportActionDto
                {
                    Action = AdminReportAction.RejectReport,
                    Reason = "  Account already deleted, dismissing report  "
                },
                caller.Id,
                callerIsAdmin);

            Assert.True(dismissResult.Succeeded);
            Assert.Equal(HttpStatusCode.OK, dismissResult.StatusCode);
        }

        var reportAfterDismiss = await ReadReportAsync(report.Id);
        Assert.Equal("Rejected", reportAfterDismiss.Status);
        Assert.Equal(ReportStatus.Rejected, reportAfterDismiss.StatusCode);
        Assert.NotNull(reportAfterDismiss.ResolvedAt);
        Assert.NotNull(reportAfterDismiss.UpdatedAt);

        var userAfterDismiss = await ReadUserAsync(deletedTarget.Id);
        Assert.Equal(UserStatus.Deleted, userAfterDismiss.Status);
        Assert.Equal(originalLockoutEnabled, userAfterDismiss.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, userAfterDismiss.LockoutEnd);

        Assert.Empty(await ReadNotificationsAsync(deletedTarget.Id));
        var audit = Assert.Single(await ReadAuditLogsAsync());
        Assert.Equal(AuditActions.ReportActionTaken, audit.Action);
        Assert.Equal(caller.Id, audit.ActorUserId);
        Assert.Equal(deletedTarget.Id, audit.TargetUserId);
        Assert.Equal(report.Id.ToString(), audit.EntityId);
        Assert.Equal("Open", audit.FromState);
        Assert.Equal(nameof(AdminReportAction.RejectReport), audit.ToState);
        Assert.Equal("Account already deleted, dismissing report", audit.Reason);
    }

    [Fact]
    public async Task TakeActionOnReportAsync_TwoConcurrentAdminBanCallsOnDeletedTarget_BothReturnConflictWithoutExceptionOrMutation()
    {
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"cocorra-report-deleted-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = tempDbPath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        ServiceProvider? concurrentServices = null;
        try
        {
            concurrentServices = BuildServiceProvider(options => options.UseSqlite(connectionString), enableWal: true);

            var reporter = await CreateUserWithRoleAsync(AppRoles.User, "reporter", provider: concurrentServices);
            var deletedTarget = await CreateUserWithRoleAsync(AppRoles.User, "deletedtarget", UserStatus.Deleted, provider: concurrentServices);
            var admin = await CreateUserWithRoleAsync(AppRoles.Admin, "admin", provider: concurrentServices);
            var report = await SeedReportAsync(reporter.Id, deletedTarget.Id, provider: concurrentServices);
            var originalStamp = deletedTarget.SecurityStamp;
            var originalLockoutEnabled = deletedTarget.LockoutEnabled;
            var originalLockoutEnd = deletedTarget.LockoutEnd;
            var originalRefreshToken = deletedTarget.RefreshToken;
            var originalFcmToken = deletedTarget.FcmToken;

            var readyCount = 0;
            var startGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<Response<string>> RunConcurrentBanAsync(string reason)
            {
                var (scope, service, _, _) = CreateHarness(concurrentServices);
                using (scope)
                {
                    if (Interlocked.Increment(ref readyCount) == 2)
                        startGate.TrySetResult(true);

                    await startGate.Task;
                    return await service.TakeActionOnReportAsync(
                        report.Id,
                        new TakeReportActionDto
                        {
                            Action = AdminReportAction.BanUser,
                            Reason = reason
                        },
                        admin.Id,
                        callerIsAdmin: true);
                }
            }

            var results = await Task.WhenAll(
                Task.Run(() => RunConcurrentBanAsync("Concurrent ban attempt one")),
                Task.Run(() => RunConcurrentBanAsync("Concurrent ban attempt two")));

            Assert.Equal(2, results.Length);
            Assert.All(results, result =>
            {
                Assert.False(result.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
                Assert.Equal(AccountDeletedMessage, result.Message);
            });

            var persistedUser = await ReadUserAsync(deletedTarget.Id, concurrentServices);
            Assert.Equal(UserStatus.Deleted, persistedUser.Status);
            Assert.Equal(originalStamp, persistedUser.SecurityStamp);
            Assert.Equal(originalLockoutEnabled, persistedUser.LockoutEnabled);
            Assert.Equal(originalLockoutEnd, persistedUser.LockoutEnd);
            Assert.Equal(originalRefreshToken, persistedUser.RefreshToken);
            Assert.Equal(originalFcmToken, persistedUser.FcmToken);

            var persistedReport = await ReadReportAsync(report.Id, concurrentServices);
            Assert.Equal("Open", persistedReport.Status);
            Assert.Equal(ReportStatus.Open, persistedReport.StatusCode);
            Assert.Null(persistedReport.ResolvedAt);
            Assert.Null(persistedReport.UpdatedAt);

            Assert.Empty(await ReadNotificationsAsync(deletedTarget.Id, concurrentServices));
            Assert.Empty(await ReadAuditLogsAsync(concurrentServices));
            _realTimeNotifierMock.Verify(
                n => n.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()),
                Times.Never);
            _pushServiceMock.Verify(
                p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
                Times.Never);
        }
        finally
        {
            concurrentServices?.Dispose();
            foreach (var path in new[] { tempDbPath, tempDbPath + "-wal", tempDbPath + "-shm" })
            {
                try { File.Delete(path); }
                catch (IOException) { }
            }
        }
    }

    private static void AssertFlags(
        ReportDetailsDto dto,
        bool expectedCanTakeAction,
        bool expectedCanChangeStatus,
        string? expectedBlockedReason,
        bool expectedCanSanctionUser)
    {
        Assert.Equal(expectedCanTakeAction, dto.CanTakeAction);
        Assert.Equal(expectedCanChangeStatus, dto.CanChangeStatus);
        Assert.Equal(expectedBlockedReason, dto.ActionBlockedReason);
        Assert.Equal(expectedCanSanctionUser, dto.CanSanctionUser);
    }
}
