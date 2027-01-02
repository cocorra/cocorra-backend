using System.Net;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.SupportService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.SupportRepository;
using Cocorra.DAL.Repository.UserRepository;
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

/// <summary>
/// A ban or suspension is saved before its follow-up steps run, so a failing step must not hide it
/// from the audit trail, leave its report open or keep the user connected. Database failures are produced by SQLite triggers,
/// so the rows a failed step leaves behind in the shared context are the real ones.
/// </summary>
public sealed class BanFollowUpFailureTests : IDisposable
{
    private const string FailNotificationInsert =
        "CREATE TRIGGER fail_step BEFORE INSERT ON Notifications BEGIN SELECT RAISE(ABORT, 'step failed'); END;";
    private const string FailChatRelease =
        "CREATE TRIGGER fail_step BEFORE UPDATE ON SupportChats BEGIN SELECT RAISE(ABORT, 'step failed'); END;";
    private const string FailDeviceBlock =
        "CREATE TRIGGER fail_step BEFORE UPDATE ON BlockedDevices BEGIN SELECT RAISE(ABORT, 'step failed'); END;";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ServiceProvider _services;
    private readonly IConfiguration _configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["AppSettings:BaseUrl"] = "https://api.cocorra.test" })
        .Build();
    private readonly Mock<IUploadVoice> _voiceStorage = new();
    private readonly Mock<IPushNotificationService> _push = new();
    private readonly Mock<IRealTimeNotifier> _realTime = new();

    public BanFollowUpFailureTests()
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        services.AddIdentity<ApplicationUser, IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in AppRoles.All)
            roles.CreateAsync(new IdentityRole<Guid>(role)).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }

    public static TheoryData<string> DatabaseFailures => new() { FailNotificationInsert, FailChatRelease };

    [Theory]
    [MemberData(nameof(DatabaseFailures))]
    public async Task StatusBan_WhenAFollowUpSaveFails_StillAuditsRevokesAndPushes(string failure)
    {
        var user = await SeedMemberAsync();
        await ExecuteSqlAsync(failure);

        var result = await BanByStatusAsync(user.Id);

        Assert.True(result.Succeeded);
        Assert.True(result.SessionRevoked);
        Assert.Equal(UserStatus.Banned, (await ReloadAsync(user.Id)).Status);
        var audit = Assert.Single(await ReadAuditAsync());
        Assert.Equal(AuditActions.UserStatusChanged, audit.Action);
        Assert.Equal(user.Id, audit.TargetUserId);
        VerifyPushedOnceTo(user);
    }

    [Fact]
    public async Task StatusBan_WhenVoiceStorageAndPushAreDown_StillAuditsRevokesAndNotifies()
    {
        var user = await SeedMemberAsync();
        FailVoiceStorageAndPush();

        var result = await BanByStatusAsync(user.Id);

        Assert.True(result.Succeeded);
        Assert.True(result.SessionRevoked);
        Assert.Equal("Banned", Assert.Single(await ReadAuditAsync()).ToState);
        Assert.Equal(1, await CountNotificationsAsync(user.Id));
        Assert.Equal(SupportChatStatus.Pending, await ReadChatStatusAsync());
    }

    [Fact]
    public async Task BulkBan_WhenAFollowUpSaveFailsForEveryUser_StillBansAuditsAndReportsAllOfThem()
    {
        var first = await SeedMemberAsync();
        var second = await SeedMemberAsync();
        await ExecuteSqlAsync(FailNotificationInsert);

        using var scope = _services.CreateScope();
        var result = await CreateAdminService(scope).BulkChangeUserStatusAsync(
            new BulkChangeStatusDto { UserIds = [first.Id, second.Id], NewStatus = UserStatus.Banned, Reason = "Spam ring" },
            Guid.NewGuid());

        Assert.Equal(2, result.Data!.SucceededCount);
        Assert.All(result.Data.Results, item => Assert.True(item.SessionRevoked));
        Assert.Equal(UserStatus.Banned, (await ReloadAsync(first.Id)).Status);
        Assert.Equal(UserStatus.Banned, (await ReloadAsync(second.Id)).Status);
        Assert.Equal(
            new Guid?[] { first.Id, second.Id }.Order(),
            (await ReadAuditAsync()).Select(a => a.TargetUserId).Order());
    }

    [Fact]
    public async Task DeviceBlock_WhenReleasingSupportChatsFails_StillBlocksTheDevicesAndAudits()
    {
        var user = await SeedMemberAsync();
        await ExecuteSqlAsync(FailChatRelease);

        var result = await BlockDeviceAsync(user.Email!);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.Data!.DevicesBlocked);
        Assert.True(await IsDeviceBlockedAsync(user.Id));
        Assert.Equal(AuditActions.UserDeviceAndEmailBlocked, Assert.Single(await ReadAuditAsync()).Action);
    }

    [Fact]
    public async Task DeviceBlock_WhenTheDevicesCannotBeBlocked_ReportsItAuditsOnlyTheBanAndCanBeRetried()
    {
        var user = await SeedMemberAsync();
        await ExecuteSqlAsync(FailDeviceBlock);

        var failed = await BlockDeviceAsync(user.Email!);

        Assert.False(failed.Succeeded);
        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        Assert.Contains("could not be blocked", failed.Message);
        Assert.True(failed.Data!.AccountBanned);
        Assert.Equal(user.Id, failed.Data.UserId);
        Assert.Equal(UserStatus.Banned, (await ReloadAsync(user.Id)).Status);
        Assert.Equal(AuditActions.UserStatusChanged, Assert.Single(await ReadAuditAsync()).Action);

        await ExecuteSqlAsync("DROP TRIGGER fail_step;");
        var retried = await BlockDeviceAsync(user.Email!);

        Assert.True(retried.Succeeded);
        Assert.True(await IsDeviceBlockedAsync(user.Id));
    }

    [Theory]
    [MemberData(nameof(DatabaseFailures))]
    public async Task ReportBan_WhenAFollowUpSaveFails_StillResolvesAuditsDisconnectsAndPushes(string failure)
    {
        var user = await SeedMemberAsync();
        var reportId = await SeedReportAsync(user.Id);
        await ExecuteSqlAsync(failure);

        var result = await TakeReportActionAsync(reportId, AdminReportAction.BanUser);

        Assert.True(result.Succeeded);
        Assert.Equal(UserStatus.Banned, (await ReloadAsync(user.Id)).Status);
        await AssertReportClosedAndUserDisconnectedAsync(user, reportId);
        VerifyPushedOnceTo(user);
    }

    [Fact]
    public async Task ReportBan_WhenVoiceStorageAndPushAreDown_StillResolvesAuditsAndNotifies()
    {
        var user = await SeedMemberAsync();
        var reportId = await SeedReportAsync(user.Id);
        FailVoiceStorageAndPush();

        var result = await TakeReportActionAsync(reportId, AdminReportAction.BanUser);

        Assert.True(result.Succeeded);
        Assert.Equal(UserStatus.Banned, (await ReloadAsync(user.Id)).Status);
        await AssertReportClosedAndUserDisconnectedAsync(user, reportId);
        Assert.Equal(1, await CountNotificationsAsync(user.Id));
        Assert.Equal(SupportChatStatus.Pending, await ReadChatStatusAsync());
    }

    [Fact]
    public async Task ReportSuspension_WhenTheNotificationCannotBeSaved_StillResolvesAuditsDisconnectsAndPushes()
    {
        var user = await SeedMemberAsync();
        var reportId = await SeedReportAsync(user.Id);
        await ExecuteSqlAsync(FailNotificationInsert);

        var result = await TakeReportActionAsync(reportId, AdminReportAction.Mute24h);

        Assert.True(result.Succeeded);
        await AssertSuspendedForADayAsync(user.Id);
        await AssertReportClosedAndUserDisconnectedAsync(user, reportId);
        VerifyPushedOnceTo(user);
    }

    [Fact]
    public async Task ReportSuspension_WhenPushIsDown_StillResolvesAuditsAndNotifies()
    {
        var user = await SeedMemberAsync();
        var reportId = await SeedReportAsync(user.Id);
        FailVoiceStorageAndPush();

        var result = await TakeReportActionAsync(reportId, AdminReportAction.Mute24h);

        Assert.True(result.Succeeded);
        await AssertSuspendedForADayAsync(user.Id);
        await AssertReportClosedAndUserDisconnectedAsync(user, reportId);
        Assert.Equal(1, await CountNotificationsAsync(user.Id));
    }

    private async Task AssertSuspendedForADayAsync(Guid userId)
    {
        var user = await ReloadAsync(userId);
        Assert.Equal(UserStatus.Active, user.Status);
        Assert.True(user.LockoutEnabled);
        Assert.InRange(user.LockoutEnd!.Value, DateTimeOffset.UtcNow.AddHours(23), DateTimeOffset.UtcNow.AddHours(24));
    }

    private async Task AssertReportClosedAndUserDisconnectedAsync(ApplicationUser user, Guid reportId)
    {
        using var scope = _services.CreateScope();
        var report = await Db(scope).Reports.AsNoTracking().SingleAsync(r => r.Id == reportId);
        Assert.Equal(ReportStatus.Resolved, report.StatusCode);
        Assert.NotNull(report.ResolvedAt);
        Assert.Equal(AuditActions.ReportActionTaken, Assert.Single(await ReadAuditAsync()).Action);
        _realTime.Verify(r => r.ForceLogoutAsync(user.Id, It.IsAny<string>(), It.IsAny<DateTimeOffset?>()), Times.Once);
    }

    private async Task<StatusChangeResponse> BanByStatusAsync(Guid userId)
    {
        using var scope = _services.CreateScope();
        return await CreateAdminService(scope).ChangeUserStatusAsync(
            userId, UserStatus.Banned, "Harassment", Guid.NewGuid(), callerIsAdmin: true);
    }

    private async Task<Response<BlockDeviceAndEmailResultDto>> BlockDeviceAsync(string email)
    {
        using var scope = _services.CreateScope();
        return await CreateAdminService(scope).BlockDeviceAndEmailAsync(
            new BlockDeviceAndEmailDto { Email = email, Reason = "Ban evasion" }, Guid.NewGuid());
    }

    private async Task<Response<string>> TakeReportActionAsync(Guid reportId, AdminReportAction action)
    {
        using var scope = _services.CreateScope();
        return await CreateSupportService(scope).TakeActionOnReportAsync(
            reportId,
            new TakeReportActionDto { Action = action, Reason = "Confirmed harassment" },
            Guid.NewGuid(),
            callerIsAdmin: true);
    }

    private AdminService CreateAdminService(IServiceScope scope)
    {
        var db = Db(scope);
        return new AdminService(
            Users(scope),
            _voiceStorage.Object,
            _configuration,
            Mock.Of<IEmailService>(),
            new UserRepository(db),
            _push.Object,
            new BlockedDevicesRepository(db),
            Mock.Of<IEventTracker>(),
            db,
            new NotificationRepository(db),
            new FakePrivateFileUrlIssuer(),
            CreateAuditLog(db));
    }

    private SupportService CreateSupportService(IServiceScope scope)
    {
        var db = Db(scope);
        return new SupportService(
            new SupportRepository(db),
            Mock.Of<IUploadImage>(),
            _voiceStorage.Object,
            Users(scope),
            new NotificationRepository(db),
            _realTime.Object,
            _push.Object,
            Mock.Of<IEventTracker>(),
            NullLogger<SupportService>.Instance,
            new FakePrivateFileUrlIssuer(),
            _configuration,
            CreateAuditLog(db));
    }

    private static AuditLogService CreateAuditLog(AppDbContext db) =>
        new(new AuditLogRepository(db), Mock.Of<IHttpContextAccessor>(), NullLogger<AuditLogService>.Instance);

    private void FailVoiceStorageAndPush()
    {
        _voiceStorage
            .Setup(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()))
            .ThrowsAsync(new IOException("storage is down"));
        _push
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ThrowsAsync(new HttpRequestException("push is down"));
    }

    private void VerifyPushedOnceTo(ApplicationUser user) =>
        _push.Verify(
            p => p.SendPushNotificationAsync(user.FcmToken!, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Once);

    private async Task<ApplicationUser> SeedMemberAsync()
    {
        using var scope = _services.CreateScope();
        var id = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = id,
            UserName = $"member-{id:N}",
            Email = $"member-{id:N}@cocorra.test",
            FirstName = "Member",
            LastName = "Account",
            Status = UserStatus.Active,
            VoiceVerificationPath = $"voices/{id:N}.m4a",
            FcmToken = $"fcm-{id:N}"
        };
        Assert.True((await Users(scope).CreateAsync(user)).Succeeded);
        Assert.True((await Users(scope).AddToRoleAsync(user, AppRoles.User)).Succeeded);

        var db = Db(scope);
        db.BlockedDevices.Add(new BlockedDevices { ApplicationUserId = id, DeviceId = $"device-{id:N}", LastSeenAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        // SQLite does not generate the row version, so the chat cannot be added through the context.
        await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO SupportChats (Id, UserId, AdminId, Status, CreatedAt, RowVersion)
            VALUES ({Guid.NewGuid().ToString().ToUpperInvariant()}, {Guid.NewGuid().ToString()}, {id.ToString()}, {(int)SupportChatStatus.Active}, {DateTime.UtcNow}, X'0000000000000001')");
        return await ReloadAsync(id);
    }

    private async Task<Guid> SeedReportAsync(Guid reportedUserId)
    {
        var reporter = await SeedReporterAsync();
        using var scope = _services.CreateScope();
        var report = new Report
        {
            Id = Guid.NewGuid(),
            ReporterId = reporter,
            ReportedUserId = reportedUserId,
            Category = ReportCategory.Harassment,
            Description = "Reported behavior",
            Status = "Open",
            StatusCode = ReportStatus.Open,
            CreatedAt = DateTime.UtcNow
        };
        Db(scope).Reports.Add(report);
        await Db(scope).SaveChangesAsync();
        return report.Id;
    }

    private async Task<Guid> SeedReporterAsync()
    {
        using var scope = _services.CreateScope();
        var reporter = new ApplicationUser { Id = Guid.NewGuid(), UserName = "reporter", Email = "reporter@cocorra.test", FirstName = "Reporter", LastName = "Account" };
        Assert.True((await Users(scope).CreateAsync(reporter)).Succeeded);
        return reporter.Id;
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<ApplicationUser> ReloadAsync(Guid userId)
    {
        using var scope = _services.CreateScope();
        return await Db(scope).Users.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private async Task<List<AuditLog>> ReadAuditAsync()
    {
        using var scope = _services.CreateScope();
        return await Db(scope).AuditLogs.AsNoTracking().ToListAsync();
    }

    private async Task<int> CountNotificationsAsync(Guid userId)
    {
        using var scope = _services.CreateScope();
        return await Db(scope).Notifications.CountAsync(n => n.UserId == userId);
    }

    private async Task<SupportChatStatus> ReadChatStatusAsync()
    {
        using var scope = _services.CreateScope();
        return (await Db(scope).SupportChats.AsNoTracking().SingleAsync()).Status;
    }

    private async Task<bool> IsDeviceBlockedAsync(Guid userId)
    {
        using var scope = _services.CreateScope();
        return (await Db(scope).BlockedDevices.AsNoTracking().SingleAsync(d => d.ApplicationUserId == userId)).IsBlocked;
    }

    private static AppDbContext Db(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AppDbContext>();

    private static UserManager<ApplicationUser> Users(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
}
