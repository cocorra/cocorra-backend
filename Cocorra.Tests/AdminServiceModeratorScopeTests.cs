using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.NotificationRepository;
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

public class AdminServiceModeratorScopeTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;
    private readonly IConfiguration _configuration;
    private readonly Mock<IUploadVoice> _uploadVoiceMock = new();
    private readonly Mock<IEmailService> _emailServiceMock = new();
    private readonly Mock<IPushNotificationService> _pushServiceMock = new();
    private readonly Mock<IBlockedDevicesRepository> _blockedDevicesRepoMock = new();
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly Mock<INotificationRepository> _notificationRepoMock = new();

    public AdminServiceModeratorScopeTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppSettings:BaseUrl"] = "https://api.cocorra.test"
            })
            .Build();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        sc.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = false;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        _services = sc.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in AppRoles.All)
        {
            roleManager.CreateAsync(new IdentityRole<Guid>(role)).GetAwaiter().GetResult();
        }
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }

    private async Task<ApplicationUser> SeedUserAsync(
        string firstName,
        string lastName,
        string email,
        UserStatus status,
        string role,
        int age = 26,
        string? mbti = "ENFP",
        string? fcmToken = null,
        DateTimeOffset? lockoutEnd = null) =>
        await SeedUserWithRolesAsync(firstName, lastName, email, status, new[] { role }, age, mbti, fcmToken, lockoutEnd);

    private async Task<ApplicationUser> SeedUserWithRolesAsync(
        string firstName,
        string lastName,
        string email,
        UserStatus status,
        IEnumerable<string> roles,
        int age = 26,
        string? mbti = "ENFP",
        string? fcmToken = null,
        DateTimeOffset? lockoutEnd = null)
    {
        using var scope = _services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            Email = email,
            FirstName = firstName,
            LastName = lastName,
            Age = age,
            MBTI = mbti,
            Status = status,
            FcmToken = fcmToken,
            CreatedAt = DateTime.UtcNow
        };
        var created = await userManager.CreateAsync(user);
        Assert.True(created.Succeeded);
        foreach (var role in roles)
        {
            var addedRole = await userManager.AddToRoleAsync(user, role);
            Assert.True(addedRole.Succeeded);
        }

        if (lockoutEnd.HasValue)
        {
            var lockoutEnabled = await userManager.SetLockoutEnabledAsync(user, true);
            Assert.True(lockoutEnabled.Succeeded);
            var lockoutSet = await userManager.SetLockoutEndDateAsync(user, lockoutEnd);
            Assert.True(lockoutSet.Succeeded);
        }

        return (await userManager.FindByIdAsync(user.Id.ToString()))!;
    }

    private (AdminService service, AppDbContext db, IServiceScope scope) CreateServiceScope()
    {
        var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var userRepository = new UserRepository(db);
        var auditLogRepo = new AuditLogRepository(db);
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        var auditLogService = new AuditLogService(auditLogRepo, httpContextAccessor.Object, NullLogger<AuditLogService>.Instance);

        var service = new AdminService(
            userManager,
            _uploadVoiceMock.Object,
            _configuration,
            _emailServiceMock.Object,
            userRepository,
            _pushServiceMock.Object,
            _blockedDevicesRepoMock.Object,
            _eventTrackerMock.Object,
            db,
            _notificationRepoMock.Object,
            new FakePrivateFileUrlIssuer(),
            auditLogService);

        return (service, db, scope);
    }

    private async Task<ApplicationUser> ReloadUserAsync(Guid userId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private async Task<List<AuditLog>> ReadAllAuditLogsAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AuditLogs.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
    }

    [Fact]
    public async Task GetAllUsersAsync_AsModerator_ExcludesAdminsFromRowsAndTotalCountAndMasksEmailButShowsAgeAndMbti()
    {
        var admin = await SeedUserAsync("Alice", "Admin", "admin@cocorra.test", UserStatus.Active, AppRoles.Admin, age: 35, mbti: "ENTJ");
        var plain = await SeedUserAsync("Bob", "Member", "bob@cocorra.test", UserStatus.Active, AppRoles.User, age: 27, mbti: "INFP");
        var coach = await SeedUserAsync("Cara", "Coach", "cara@cocorra.test", UserStatus.Active, AppRoles.Coach, age: 31, mbti: "ENFJ");

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modResult = await service.GetAllUsersAsync(search: null, page: 1, pageSize: 10, callerIsAdmin: false);
            var modUsers = modResult.Data!.ToList();

            Assert.True(modResult.Succeeded);
            Assert.Equal(2, modResult.TotalCount);
            Assert.Equal(2, modUsers.Count);
            Assert.DoesNotContain(modUsers, u => u.Id == admin.Id.ToString());
            Assert.All(modUsers, u => Assert.Null(u.Email));

            var bobForMod = modUsers.Single(u => u.Id == plain.Id.ToString());
            Assert.Null(bobForMod.Email);
            Assert.Equal(27, bobForMod.Age);
            Assert.Equal("INFP", bobForMod.MBTI);

            var caraForMod = modUsers.Single(u => u.Id == coach.Id.ToString());
            Assert.Null(caraForMod.Email);
            Assert.Equal(31, caraForMod.Age);
            Assert.Equal("ENFJ", caraForMod.MBTI);

            var adminResult = await service.GetAllUsersAsync(search: null, page: 1, pageSize: 10, callerIsAdmin: true);
            var adminUsers = adminResult.Data!.ToList();

            Assert.Equal(3, adminResult.TotalCount);
            Assert.Equal(3, adminUsers.Count);
            var bobForAdmin = adminUsers.Single(u => u.Id == plain.Id.ToString());
            Assert.Equal("bob@cocorra.test", bobForAdmin.Email);
            Assert.Equal(27, bobForAdmin.Age);
            Assert.Equal("INFP", bobForAdmin.MBTI);
        }
    }

    [Fact]
    public async Task GetAllUsersAsync_AsModerator_CannotSearchByEmailButCanSearchByName()
    {
        await SeedUserAsync("Nadia", "Kamel", "unique_oracle_email@cocorra.test", UserStatus.Active, AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modEmailSearch = await service.GetAllUsersAsync("unique_oracle_email", 1, 10, callerIsAdmin: false);
            Assert.Equal(0, modEmailSearch.TotalCount);
            Assert.Empty(modEmailSearch.Data!);

            var modNameSearch = await service.GetAllUsersAsync("Nadia", 1, 10, callerIsAdmin: false);
            Assert.Equal(1, modNameSearch.TotalCount);
            Assert.Single(modNameSearch.Data!);

            var adminEmailSearch = await service.GetAllUsersAsync("unique_oracle_email", 1, 10, callerIsAdmin: true);
            Assert.Equal(1, adminEmailSearch.TotalCount);
            Assert.Single(adminEmailSearch.Data!);
        }
    }

    [Theory]
    [InlineData("Nadia", "Hassan", "Nadia Hassan", false)]
    [InlineData("Nadia", "Hassan", "Nadia Hassan", true)]
    [InlineData("Rufi", "26", "Rufi 26", false)]
    [InlineData("Rufi", "26", "Rufi 26", true)]
    [InlineData("شيماء", "محمد", "شيماء محمد", false)]
    [InlineData("شيماء", "محمد", "شيماء محمد", true)]
    public async Task GetAllUsersAsync_FullNameSearch_ReturnsExactMatchingUser(
        string firstName, string lastName, string search, bool callerIsAdmin)
    {
        var target = await SeedUserAsync(firstName, lastName, "target@cocorra.test", UserStatus.Active, AppRoles.User);
        await SeedUserAsync(firstName, "OtherLast", "same_first@cocorra.test", UserStatus.Active, AppRoles.User);
        await SeedUserAsync("OtherFirst", lastName, "same_last@cocorra.test", UserStatus.Active, AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.GetAllUsersAsync(search, 1, 10, callerIsAdmin: callerIsAdmin);

            Assert.True(result.Succeeded);
            Assert.Equal(1, result.TotalCount);
            var matched = Assert.Single(result.Data!);
            Assert.Equal(target.Id.ToString(), matched.Id);
        }
    }

    [Theory]
    [InlineData("Nadia", false, true)]
    [InlineData("Hassan", false, true)]
    [InlineData("dia Has", false, true)]
    [InlineData("Hassan Nadia", false, false)]
    [InlineData("Nadia", true, true)]
    [InlineData("Hassan", true, true)]
    [InlineData("dia Has", true, true)]
    [InlineData("Hassan Nadia", true, false)]
    public async Task GetAllUsersAsync_NameSubstringAndOrderQueries_MatchesContiguousFullNameOnly(
        string search, bool callerIsAdmin, bool shouldMatch)
    {
        var target = await SeedUserAsync("Nadia", "Hassan", "member_one@cocorra.test", UserStatus.Active, AppRoles.User);
        await SeedUserAsync("Tariq", "Salem", "member_two@cocorra.test", UserStatus.Active, AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.GetAllUsersAsync(search, 1, 10, callerIsAdmin: callerIsAdmin);

            Assert.True(result.Succeeded);
            if (shouldMatch)
            {
                Assert.Equal(1, result.TotalCount);
                var matched = Assert.Single(result.Data!);
                Assert.Equal(target.Id.ToString(), matched.Id);
            }
            else
            {
                Assert.Equal(0, result.TotalCount);
                Assert.Empty(result.Data!);
            }
        }
    }

    [Theory]
    [InlineData("oracle_lookup@cocorra.test")]
    [InlineData("oracle_lookup")]
    public async Task GetAllUsersAsync_SearchByEmail_ReturnsEmptyForModeratorAndMatchesForAdmin(string search)
    {
        var target = await SeedUserAsync("Nadia", "Hassan", "oracle_lookup@cocorra.test", UserStatus.Active, AppRoles.User);
        await SeedUserAsync("Tariq", "Salem", "other_member@cocorra.test", UserStatus.Active, AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modResult = await service.GetAllUsersAsync(search, 1, 10, callerIsAdmin: false);
            Assert.True(modResult.Succeeded);
            Assert.Equal(0, modResult.TotalCount);
            Assert.Empty(modResult.Data!);

            var adminResult = await service.GetAllUsersAsync(search, 1, 10, callerIsAdmin: true);
            Assert.True(adminResult.Succeeded);
            Assert.Equal(1, adminResult.TotalCount);
            var matched = Assert.Single(adminResult.Data!);
            Assert.Equal(target.Id.ToString(), matched.Id);
        }
    }

    [Fact]
    public async Task GetAllUsersAsync_FullNameMatchingAdminAccount_ExcludedForModeratorAndReturnedForAdmin()
    {
        var admin = await SeedUserAsync("Salma", "Director", "account_admin@cocorra.test", UserStatus.Active, AppRoles.Admin);
        await SeedUserAsync("Nadia", "Hassan", "account_member@cocorra.test", UserStatus.Active, AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modResult = await service.GetAllUsersAsync("Salma Director", 1, 10, callerIsAdmin: false);
            Assert.True(modResult.Succeeded);
            Assert.Equal(0, modResult.TotalCount);
            Assert.Empty(modResult.Data!);

            var adminResult = await service.GetAllUsersAsync("Salma Director", 1, 10, callerIsAdmin: true);
            Assert.True(adminResult.Succeeded);
            Assert.Equal(1, adminResult.TotalCount);
            var matched = Assert.Single(adminResult.Data!);
            Assert.Equal(admin.Id.ToString(), matched.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAllUsersAsync_FullNameMatchingDeletedUser_ExcludesDeletedUser(bool callerIsAdmin)
    {
        await SeedUserAsync("Layla", "Mansour", "deleted_member@cocorra.test", UserStatus.Deleted, AppRoles.User);
        var active = await SeedUserAsync("Layla", "Mansour", "active_member@cocorra.test", UserStatus.Active, AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.GetAllUsersAsync("Layla Mansour", 1, 10, callerIsAdmin: callerIsAdmin);

            Assert.True(result.Succeeded);
            Assert.Equal(1, result.TotalCount);
            var matched = Assert.Single(result.Data!);
            Assert.Equal(active.Id.ToString(), matched.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAllUsersAsync_SearchWithPagination_ReturnsAccurateTotalCountAndNonOverlappingPages(bool callerIsAdmin)
    {
        var first = await SeedUserAsync("Amina", "Farouk", "member1@cocorra.test", UserStatus.Active, AppRoles.User);
        var second = await SeedUserAsync("Basmala", "Farouk", "member2@cocorra.test", UserStatus.Active, AppRoles.User);
        var third = await SeedUserAsync("Dina", "Farouk", "member3@cocorra.test", UserStatus.Active, AppRoles.User);
        await SeedUserAsync("Nadia", "Salem", "member4@cocorra.test", UserStatus.Active, AppRoles.User);

        var expectedIds = new HashSet<string>
        {
            first.Id.ToString(),
            second.Id.ToString(),
            third.Id.ToString()
        };

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var page1 = await service.GetAllUsersAsync("Farouk", page: 1, pageSize: 2, callerIsAdmin: callerIsAdmin);
            var page2 = await service.GetAllUsersAsync("Farouk", page: 2, pageSize: 2, callerIsAdmin: callerIsAdmin);

            Assert.True(page1.Succeeded);
            Assert.Equal(3, page1.TotalCount);
            var page1Ids = page1.Data!.Select(u => u.Id).ToList();
            Assert.Equal(2, page1Ids.Count);

            Assert.True(page2.Succeeded);
            Assert.Equal(3, page2.TotalCount);
            var page2Ids = page2.Data!.Select(u => u.Id).ToList();
            Assert.Single(page2Ids);

            var combinedIds = page1Ids.Concat(page2Ids).ToList();
            Assert.Equal(3, combinedIds.Distinct().Count());
            Assert.Equal(expectedIds, combinedIds.ToHashSet());
        }
    }

    [Fact]
    public async Task GetUserByIdAsync_AdminTargetAndPlainTarget_EnforcesVisibilityAndMasking()
    {
        var admin = await SeedUserAsync("Root", "Admin", "root@cocorra.test", UserStatus.Active, AppRoles.Admin, age: 40, mbti: "INTJ");
        var plain = await SeedUserAsync("Omar", "User", "omar@cocorra.test", UserStatus.Active, AppRoles.User, age: 24, mbti: "ISTP");

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modAdminDetail = await service.GetUserByIdAsync(admin.Id, callerIsAdmin: false);
            Assert.False(modAdminDetail.Succeeded);
            Assert.Equal(HttpStatusCode.NotFound, modAdminDetail.StatusCode);

            var modPlainDetail = await service.GetUserByIdAsync(plain.Id, callerIsAdmin: false);
            Assert.True(modPlainDetail.Succeeded);
            Assert.Null(modPlainDetail.Data!.Email);
            Assert.Equal(24, modPlainDetail.Data.Age);
            Assert.Equal("ISTP", modPlainDetail.Data.MBTI);

            var adminSelfDetail = await service.GetUserByIdAsync(admin.Id, callerIsAdmin: true);
            Assert.True(adminSelfDetail.Succeeded);
            Assert.Equal("root@cocorra.test", adminSelfDetail.Data!.Email);
            Assert.Equal(40, adminSelfDetail.Data.Age);
            Assert.Equal("INTJ", adminSelfDetail.Data.MBTI);
        }
    }

    [Fact]
    public async Task GetUserByIdAsync_AsModerator_UserWithNullMbtiReturnsFallbackMbtiAndAge()
    {
        var plain = await SeedUserAsync("Lina", "Member", "lina@cocorra.test", UserStatus.Active, AppRoles.User, age: 29, mbti: null);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modDetail = await service.GetUserByIdAsync(plain.Id, callerIsAdmin: false);
            Assert.True(modDetail.Succeeded);
            Assert.Null(modDetail.Data!.Email);
            Assert.Equal(29, modDetail.Data.Age);
            Assert.Equal("N/A", modDetail.Data.MBTI);

            var adminDetail = await service.GetUserByIdAsync(plain.Id, callerIsAdmin: true);
            Assert.True(adminDetail.Succeeded);
            Assert.Equal("lina@cocorra.test", adminDetail.Data!.Email);
            Assert.Equal(29, adminDetail.Data.Age);
            Assert.Equal("N/A", adminDetail.Data.MBTI);
        }
    }

    [Theory]
    [InlineData(AppRoles.Moderator)]
    [InlineData(AppRoles.RecordReviewer)]
    [InlineData(AppRoles.Coach)]
    public async Task ChangeUserStatusAsync_AsModeratorTargetingStaffRole_Returns403AndLeavesStateAndAuditUntouched(string targetRole)
    {
        var actorId = Guid.NewGuid();
        var target = await SeedUserAsync(
            "Staff",
            targetRole,
            $"{targetRole.ToLowerInvariant()}@cocorra.test",
            UserStatus.Active,
            targetRole,
            fcmToken: "staff-fcm");
        var originalStamp = target.SecurityStamp;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(target.Id, UserStatus.Banned, "Attempted sanction", actorId, callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Equal("Moderators cannot change the status of staff or admin accounts.", result.Message);
            Assert.False(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(UserStatus.Active, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Empty(await ReadAllAuditLogsAsync());
        _emailServiceMock.Verify(
            e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Theory]
    [InlineData(UserStatus.Active, UserStatus.Banned)]
    [InlineData(UserStatus.Banned, UserStatus.Active)]
    [InlineData(UserStatus.Active, UserStatus.Active)]
    [InlineData(UserStatus.Banned, UserStatus.Banned)]
    public async Task ChangeUserStatusAsync_AsModeratorTargetingAdmin_IndistinguishableFromMissingUserAndLeavesStateUntouched(
        UserStatus initialStatus, UserStatus newStatus)
    {
        var actorId = Guid.NewGuid();
        var initialLockoutEnd = initialStatus == UserStatus.Banned
            ? new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero)
            : (DateTimeOffset?)null;
        var admin = await SeedUserAsync(
            "Hidden",
            "Admin",
            $"admin_{initialStatus}_{newStatus}@cocorra.test",
            initialStatus,
            AppRoles.Admin,
            fcmToken: "admin-fcm",
            lockoutEnd: initialLockoutEnd);
        var originalStamp = admin.SecurityStamp;
        var originalLockoutEnabled = admin.LockoutEnabled;
        var originalLockoutEnd = admin.LockoutEnd;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var adminResult = await service.ChangeUserStatusAsync(admin.Id, newStatus, "Attempt on admin", actorId, callerIsAdmin: false);
            var missingResult = await service.ChangeUserStatusAsync(Guid.NewGuid(), newStatus, "Attempt on missing user", actorId, callerIsAdmin: false);

            Assert.False(adminResult.Succeeded);
            Assert.False(missingResult.Succeeded);
            Assert.Equal(HttpStatusCode.NotFound, adminResult.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, missingResult.StatusCode);
            Assert.Equal("User not found", adminResult.Message);
            Assert.Equal(missingResult.Message, adminResult.Message);
            Assert.False(adminResult.SessionRevoked);
            Assert.False(missingResult.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(admin.Id);
        Assert.Equal(initialStatus, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, reloaded.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, reloaded.LockoutEnd);
        Assert.Empty(await ReadAllAuditLogsAsync());
        _emailServiceMock.Verify(
            e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task ChangeUserStatusAsync_AsModeratorTargetingAdminAndModeratorMultiRole_ReturnsNotFoundOverForbidden()
    {
        var actorId = Guid.NewGuid();
        var target = await SeedUserWithRolesAsync(
            "Dual",
            "AdminMod",
            "dual_admin_mod@cocorra.test",
            UserStatus.Active,
            new[] { AppRoles.Moderator, AppRoles.Admin },
            fcmToken: "dual-fcm");
        var originalStamp = target.SecurityStamp;
        var originalLockoutEnabled = target.LockoutEnabled;
        var originalLockoutEnd = target.LockoutEnd;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(target.Id, UserStatus.Banned, "Attempt on dual-role admin", actorId, callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
            Assert.Equal("User not found", result.Message);
            Assert.False(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(UserStatus.Active, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, reloaded.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, reloaded.LockoutEnd);
        Assert.Empty(await ReadAllAuditLogsAsync());
        _emailServiceMock.Verify(
            e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task ChangeUserStatusAsync_AsAdminTargetingAdmin_ReturnsBadRequestAndLeavesStateUntouched()
    {
        var actingAdminId = Guid.NewGuid();
        var targetAdmin = await SeedUserAsync(
            "Peer",
            "Admin",
            "peer_admin@cocorra.test",
            UserStatus.Active,
            AppRoles.Admin,
            fcmToken: "peer-admin-fcm");
        var originalStamp = targetAdmin.SecurityStamp;
        var originalLockoutEnabled = targetAdmin.LockoutEnabled;
        var originalLockoutEnd = targetAdmin.LockoutEnd;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(targetAdmin.Id, UserStatus.Banned, "Admin peer attempt", actingAdminId, callerIsAdmin: true);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal("Cannot perform actions on an Admin account.", result.Message);
            Assert.False(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(targetAdmin.Id);
        Assert.Equal(UserStatus.Active, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, reloaded.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, reloaded.LockoutEnd);
        Assert.Empty(await ReadAllAuditLogsAsync());
        _emailServiceMock.Verify(
            e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task GetDashboardStatsAsync_MixedPopulation_ExcludesAdminsForModeratorAndMatchesUserList()
    {
        await SeedUserAsync("Admin", "Active1", "admin_a1@cocorra.test", UserStatus.Active, AppRoles.Admin);
        await SeedUserAsync("Admin", "Active2", "admin_a2@cocorra.test", UserStatus.Active, AppRoles.Admin);
        await SeedUserAsync("Admin", "Pending", "admin_p@cocorra.test", UserStatus.Pending, AppRoles.Admin);
        await SeedUserAsync("Admin", "Banned", "admin_b@cocorra.test", UserStatus.Banned, AppRoles.Admin);
        await SeedUserAsync("Admin", "Rejected", "admin_r@cocorra.test", UserStatus.Rejected, AppRoles.Admin);
        await SeedUserAsync("Admin", "ReRecord", "admin_rr@cocorra.test", UserStatus.ReRecord, AppRoles.Admin);

        await SeedUserAsync("Plain", "Active", "u_a@cocorra.test", UserStatus.Active, AppRoles.User);
        await SeedUserAsync("Mod", "Active", "m_a@cocorra.test", UserStatus.Active, AppRoles.Moderator);
        await SeedUserAsync("Coach", "Active", "c_a@cocorra.test", UserStatus.Active, AppRoles.Coach);
        await SeedUserAsync("Reviewer", "Active", "rev_a@cocorra.test", UserStatus.Active, AppRoles.RecordReviewer);
        await SeedUserAsync("Plain", "Pending1", "u_p1@cocorra.test", UserStatus.Pending, AppRoles.User);
        await SeedUserAsync("Plain", "Pending2", "u_p2@cocorra.test", UserStatus.Pending, AppRoles.User);
        await SeedUserAsync("Plain", "Banned", "u_b@cocorra.test", UserStatus.Banned, AppRoles.User);
        await SeedUserAsync("Coach", "Banned", "c_b@cocorra.test", UserStatus.Banned, AppRoles.Coach);
        await SeedUserAsync("Plain", "Rejected", "u_r@cocorra.test", UserStatus.Rejected, AppRoles.User);
        await SeedUserAsync("Plain", "ReRecord", "u_rr@cocorra.test", UserStatus.ReRecord, AppRoles.User);
        await SeedUserAsync("Reviewer", "ReRecord", "rev_rr@cocorra.test", UserStatus.ReRecord, AppRoles.RecordReviewer);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modStats = await service.GetDashboardStatsAsync(callerIsAdmin: false);
            var adminStats = await service.GetDashboardStatsAsync(callerIsAdmin: true);
            var modList = await service.GetAllUsersAsync(null, 1, 100, callerIsAdmin: false);
            var adminList = await service.GetAllUsersAsync(null, 1, 100, callerIsAdmin: true);

            Assert.True(modStats.Succeeded);
            Assert.Equal(HttpStatusCode.OK, modStats.StatusCode);
            Assert.NotNull(modStats.Data);
            Assert.Equal(11, modStats.Data!.TotalUsers);
            Assert.Equal(4, modStats.Data.ActiveUsers);
            Assert.Equal(2, modStats.Data.PendingUsers);
            Assert.Equal(2, modStats.Data.BannedUsers);
            Assert.Equal(1, modStats.Data.RejectedUsers);
            Assert.Equal(2, modStats.Data.ReRecordUsers);
            Assert.Equal(modList.TotalCount, modStats.Data.TotalUsers);

            Assert.True(adminStats.Succeeded);
            Assert.Equal(HttpStatusCode.OK, adminStats.StatusCode);
            Assert.NotNull(adminStats.Data);
            Assert.Equal(17, adminStats.Data!.TotalUsers);
            Assert.Equal(6, adminStats.Data.ActiveUsers);
            Assert.Equal(3, adminStats.Data.PendingUsers);
            Assert.Equal(3, adminStats.Data.BannedUsers);
            Assert.Equal(2, adminStats.Data.RejectedUsers);
            Assert.Equal(3, adminStats.Data.ReRecordUsers);
            Assert.Equal(adminList.TotalCount, adminStats.Data.TotalUsers);
        }
    }

    [Fact]
    public async Task GetDashboardStatsAsync_MultiRoleAdminAndCoach_ExcludedForModerator()
    {
        await SeedUserWithRolesAsync(
            "Dual",
            "AdminCoach",
            "admin_coach@cocorra.test",
            UserStatus.Active,
            new[] { AppRoles.Admin, AppRoles.Coach });
        await SeedUserAsync("Pure", "Coach", "pure_coach@cocorra.test", UserStatus.Active, AppRoles.Coach);
        await SeedUserAsync("Plain", "Pending", "plain_pending@cocorra.test", UserStatus.Pending, AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modStats = await service.GetDashboardStatsAsync(callerIsAdmin: false);
            var adminStats = await service.GetDashboardStatsAsync(callerIsAdmin: true);
            var modList = await service.GetAllUsersAsync(null, 1, 100, callerIsAdmin: false);

            Assert.True(modStats.Succeeded);
            Assert.Equal(2, modStats.Data!.TotalUsers);
            Assert.Equal(1, modStats.Data.ActiveUsers);
            Assert.Equal(1, modStats.Data.PendingUsers);
            Assert.Equal(0, modStats.Data.BannedUsers);
            Assert.Equal(0, modStats.Data.RejectedUsers);
            Assert.Equal(0, modStats.Data.ReRecordUsers);
            Assert.Equal(modList.TotalCount, modStats.Data.TotalUsers);

            Assert.True(adminStats.Succeeded);
            Assert.Equal(3, adminStats.Data!.TotalUsers);
            Assert.Equal(2, adminStats.Data.ActiveUsers);
            Assert.Equal(1, adminStats.Data.PendingUsers);
            Assert.Equal(0, adminStats.Data.BannedUsers);
            Assert.Equal(0, adminStats.Data.RejectedUsers);
            Assert.Equal(0, adminStats.Data.ReRecordUsers);
        }
    }

    [Fact]
    public async Task GetDashboardStatsAsync_ZeroAdmins_ReturnsIdenticalCountsForModeratorAndAdmin()
    {
        await SeedUserAsync("Plain", "Active", "u_active@cocorra.test", UserStatus.Active, AppRoles.User);
        await SeedUserAsync("Coach", "Active", "c_active@cocorra.test", UserStatus.Active, AppRoles.Coach);
        await SeedUserAsync("Plain", "Pending", "u_pending@cocorra.test", UserStatus.Pending, AppRoles.User);
        await SeedUserAsync("Plain", "Banned", "u_banned@cocorra.test", UserStatus.Banned, AppRoles.User);
        await SeedUserAsync("Plain", "Rejected", "u_rejected@cocorra.test", UserStatus.Rejected, AppRoles.User);
        await SeedUserAsync("Mod", "ReRecord", "m_rerecord@cocorra.test", UserStatus.ReRecord, AppRoles.Moderator);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var modStats = await service.GetDashboardStatsAsync(callerIsAdmin: false);
            var adminStats = await service.GetDashboardStatsAsync(callerIsAdmin: true);

            Assert.True(modStats.Succeeded);
            Assert.True(adminStats.Succeeded);

            Assert.Equal(6, modStats.Data!.TotalUsers);
            Assert.Equal(2, modStats.Data.ActiveUsers);
            Assert.Equal(1, modStats.Data.PendingUsers);
            Assert.Equal(1, modStats.Data.BannedUsers);
            Assert.Equal(1, modStats.Data.RejectedUsers);
            Assert.Equal(1, modStats.Data.ReRecordUsers);

            Assert.Equal(modStats.Data.TotalUsers, adminStats.Data!.TotalUsers);
            Assert.Equal(modStats.Data.ActiveUsers, adminStats.Data.ActiveUsers);
            Assert.Equal(modStats.Data.PendingUsers, adminStats.Data.PendingUsers);
            Assert.Equal(modStats.Data.BannedUsers, adminStats.Data.BannedUsers);
            Assert.Equal(modStats.Data.RejectedUsers, adminStats.Data.RejectedUsers);
            Assert.Equal(modStats.Data.ReRecordUsers, adminStats.Data.ReRecordUsers);
        }
    }

    [Theory]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.ReRecord)]
    public async Task ChangeUserStatusAsync_AsModeratorTargetingVoiceVerificationUser_Returns403AndLeavesStateUntouched(UserStatus initialStatus)
    {
        var actorId = Guid.NewGuid();
        var target = await SeedUserAsync("Applicant", "One", "applicant@cocorra.test", initialStatus, AppRoles.User);
        var originalStamp = target.SecurityStamp;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(target.Id, UserStatus.Active, "Approving early", actorId, callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(initialStatus, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Theory]
    [InlineData(UserStatus.Rejected)]
    [InlineData(UserStatus.ReRecord)]
    [InlineData(UserStatus.Pending)]
    public async Task ChangeUserStatusAsync_AsModeratorSettingDisallowedStatus_Returns403AndLeavesStateUntouched(UserStatus disallowedStatus)
    {
        var actorId = Guid.NewGuid();
        var target = await SeedUserAsync("Plain", "Member", "plain@cocorra.test", UserStatus.Active, AppRoles.User);
        var originalStamp = target.SecurityStamp;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(target.Id, disallowedStatus, "Disallowed transition", actorId, callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(UserStatus.Active, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Fact]
    public async Task ChangeUserStatusAsync_AsModeratorBanningPlainActiveUser_PersistsBanRotatesStampAndWritesAuditRow()
    {
        var moderatorId = Guid.NewGuid();
        var target = await SeedUserAsync("Plain", "Offender", "offender@cocorra.test", UserStatus.Active, AppRoles.User);
        var originalStamp = target.SecurityStamp;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(
                target.Id,
                UserStatus.Banned,
                "  Confirmed harassment in voice room  ",
                moderatorId,
                callerIsAdmin: false);

            Assert.True(result.Succeeded);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.True(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(UserStatus.Banned, reloaded.Status);
        Assert.True(reloaded.LockoutEnabled);
        Assert.NotEqual(originalStamp, reloaded.SecurityStamp);

        var auditRow = Assert.Single(await ReadAllAuditLogsAsync());
        Assert.Equal(AuditActions.UserStatusChanged, auditRow.Action);
        Assert.Equal(moderatorId, auditRow.ActorUserId);
        Assert.Equal(target.Id, auditRow.TargetUserId);
        Assert.Equal(AuditCategories.UserModeration, auditRow.Category);
        Assert.Equal(AuditEntityTypes.User, auditRow.EntityType);
        Assert.Equal(target.Id.ToString(), auditRow.EntityId);
        Assert.Equal("Active", auditRow.FromState);
        Assert.Equal("Banned", auditRow.ToState);
        Assert.Equal("Confirmed harassment in voice room", auditRow.Reason);

        var (unbanService, _, unbanScope) = CreateServiceScope();
        using (unbanScope)
        {
            var unbanResult = await unbanService.ChangeUserStatusAsync(
                target.Id,
                UserStatus.Active,
                "Appeal accepted after review",
                moderatorId,
                callerIsAdmin: false);

            Assert.True(unbanResult.Succeeded);
            Assert.Equal(HttpStatusCode.OK, unbanResult.StatusCode);
            Assert.False(unbanResult.SessionRevoked);
        }

        Assert.Equal(UserStatus.Active, (await ReloadUserAsync(target.Id)).Status);
        var allAudits = await ReadAllAuditLogsAsync();
        Assert.Equal(2, allAudits.Count);
        Assert.Equal("Banned", allAudits[1].FromState);
        Assert.Equal("Active", allAudits[1].ToState);
        Assert.Equal("Appeal accepted after review", allAudits[1].Reason);
    }

    [Fact]
    public async Task ChangeUserStatusAsync_AsAdmin_RotatesStampForStaffAndBansAndRejectionsButNotPlainApprovals()
    {
        var adminId = Guid.NewGuid();
        var plainPending = await SeedUserAsync("Plain", "Approve", "approve@cocorra.test", UserStatus.Pending, AppRoles.User);
        var plainReject = await SeedUserAsync("Plain", "Reject", "reject@cocorra.test", UserStatus.Pending, AppRoles.User);
        var plainBan = await SeedUserAsync("Plain", "Ban", "ban@cocorra.test", UserStatus.Active, AppRoles.User);
        var modTarget = await SeedUserAsync("Mod", "Staff", "modstaff@cocorra.test", UserStatus.Banned, AppRoles.Moderator);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var approveRes = await service.ChangeUserStatusAsync(plainPending.Id, UserStatus.Active, "Clear recording", adminId, callerIsAdmin: true);
            Assert.True(approveRes.Succeeded);
            Assert.False(approveRes.SessionRevoked);

            var rejectRes = await service.ChangeUserStatusAsync(plainReject.Id, UserStatus.Rejected, "Fake recording", adminId, callerIsAdmin: true);
            Assert.True(rejectRes.Succeeded);
            Assert.True(rejectRes.SessionRevoked);

            var banRes = await service.ChangeUserStatusAsync(plainBan.Id, UserStatus.Banned, "Repeated spam", adminId, callerIsAdmin: true);
            Assert.True(banRes.Succeeded);
            Assert.True(banRes.SessionRevoked);

            var staffRes = await service.ChangeUserStatusAsync(modTarget.Id, UserStatus.Active, "Reinstated moderator", adminId, callerIsAdmin: true);
            Assert.True(staffRes.Succeeded);
            Assert.True(staffRes.SessionRevoked);
        }

        Assert.Equal(plainPending.SecurityStamp, (await ReloadUserAsync(plainPending.Id)).SecurityStamp);
        Assert.NotEqual(plainReject.SecurityStamp, (await ReloadUserAsync(plainReject.Id)).SecurityStamp);
        Assert.NotEqual(plainBan.SecurityStamp, (await ReloadUserAsync(plainBan.Id)).SecurityStamp);
        Assert.NotEqual(modTarget.SecurityStamp, (await ReloadUserAsync(modTarget.Id)).SecurityStamp);
    }

    public static TheoryData<string?, bool> ReasonBoundaryCases => new()
    {
        { null, false },
        { "", false },
        { "   ", false },
        { "ab", false },
        { "  ab  ", false },
        { new string('x', 1001), false },
        { "abc", true },
        { "  abc  ", true },
        { new string('x', 1000), true }
    };

    [Theory]
    [MemberData(nameof(ReasonBoundaryCases))]
    public async Task ChangeUserStatusAsync_ReasonBoundaries_EnforcesTrimmed3To1000Characters(string? reason, bool shouldSucceed)
    {
        var adminId = Guid.NewGuid();
        var target = await SeedUserAsync("Boundary", "User", $"b_{Guid.NewGuid():N}@cocorra.test", UserStatus.Active, AppRoles.User);
        var originalStamp = target.SecurityStamp;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(target.Id, UserStatus.Banned, reason, adminId, callerIsAdmin: true);

            Assert.Equal(shouldSucceed, result.Succeeded);
            Assert.Equal(shouldSucceed ? HttpStatusCode.OK : HttpStatusCode.BadRequest, result.StatusCode);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        var audits = await ReadAllAuditLogsAsync();

        if (shouldSucceed)
        {
            Assert.Equal(UserStatus.Banned, reloaded.Status);
            var row = Assert.Single(audits);
            Assert.Equal(reason!.Trim(), row.Reason);
        }
        else
        {
            Assert.Equal(UserStatus.Active, reloaded.Status);
            Assert.Equal(originalStamp, reloaded.SecurityStamp);
            Assert.Empty(audits);
        }
    }

    [Fact]
    public async Task ChangeUserStatusAsync_SelfChange_RefusedAndPersistsNothing()
    {
        var actor = await SeedUserAsync("Self", "Admin", "self@cocorra.test", UserStatus.Active, AppRoles.Admin);
        var originalStamp = actor.SecurityStamp;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(actor.Id, UserStatus.Banned, "Self ban test", actor.Id, callerIsAdmin: true);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        }

        var reloaded = await ReloadUserAsync(actor.Id);
        Assert.Equal(UserStatus.Active, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Theory]
    [InlineData(UserStatus.ReRecord)]
    [InlineData(UserStatus.Pending)]
    public async Task ChangeUserStatusAsync_PlainUserDemotedFromActive_RotatesSecurityStampAndFlagsSessionRevoked(UserStatus demotedStatus)
    {
        var adminId = Guid.NewGuid();
        var plainActive = await SeedUserAsync("Plain", "Active", $"demote_{demotedStatus}@cocorra.test", UserStatus.Active, AppRoles.User);
        var originalStamp = plainActive.SecurityStamp;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(plainActive.Id, demotedStatus, "Re-verification requested", adminId, callerIsAdmin: true);

            Assert.True(result.Succeeded);
            Assert.True(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(plainActive.Id);
        Assert.Equal(demotedStatus, reloaded.Status);
        Assert.NotEqual(originalStamp, reloaded.SecurityStamp);

        var audit = Assert.Single(await ReadAllAuditLogsAsync());
        Assert.Equal(AuditActions.UserStatusChanged, audit.Action);
        Assert.Equal("Active", audit.FromState);
        Assert.Equal(demotedStatus.ToString(), audit.ToState);
    }

    [Theory]
    [InlineData(UserStatus.Banned)]
    [InlineData(UserStatus.Rejected)]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.ReRecord)]
    public async Task ChangeUserStatusAsync_ModeratorDemotedOrBanned_ReleasesActiveClaimedSupportChats(UserStatus nonActiveStatus)
    {
        var adminId = Guid.NewGuid();
        var mod = await SeedUserAsync("Staff", "Mod", $"mod_{nonActiveStatus}@cocorra.test", UserStatus.Active, AppRoles.Moderator);
        var otherMod = await SeedUserAsync("Other", "Mod", $"other_{nonActiveStatus}@cocorra.test", UserStatus.Active, AppRoles.Moderator);

        Guid activeChatId;
        Guid closedChatId;
        Guid otherChatId;
        using (var seedScope = _services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            activeChatId = await SeedSupportChatAsync(seedDb, mod.Id.ToString(), SupportChatStatus.Active);
            closedChatId = await SeedSupportChatAsync(seedDb, mod.Id.ToString(), SupportChatStatus.Closed, closedAt: DateTime.UtcNow);
            otherChatId = await SeedSupportChatAsync(seedDb, otherMod.Id.ToString(), SupportChatStatus.Active);
        }

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(mod.Id, nonActiveStatus, "Staff status suspended", adminId, callerIsAdmin: true);
            Assert.True(result.Succeeded);
        }

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();

        var releasedChat = await verifyDb.SupportChats.AsNoTracking().SingleAsync(c => c.Id == activeChatId);
        Assert.Equal(SupportChatStatus.Pending, releasedChat.Status);
        Assert.Null(releasedChat.AdminId);

        var closedChat = await verifyDb.SupportChats.AsNoTracking().SingleAsync(c => c.Id == closedChatId);
        Assert.Equal(SupportChatStatus.Closed, closedChat.Status);
        Assert.Equal(mod.Id.ToString(), closedChat.AdminId);

        var otherChat = await verifyDb.SupportChats.AsNoTracking().SingleAsync(c => c.Id == otherChatId);
        Assert.Equal(SupportChatStatus.Active, otherChat.Status);
        Assert.Equal(otherMod.Id.ToString(), otherChat.AdminId);
    }

    [Theory]
    [InlineData(0, -1, 1, 1)]
    [InlineData(-3, 0, 1, 1)]
    [InlineData(1, 10000, 1, 100)]
    public async Task GetAllUsersAsync_OutOfRangePaging_ClampsPageAndPageSizeWithoutException(
        int requestedPage, int requestedPageSize, int expectedPage, int expectedPageSize)
    {
        await SeedUserAsync("User", "One", "u1@cocorra.test", UserStatus.Active, AppRoles.User);
        await SeedUserAsync("User", "Two", "u2@cocorra.test", UserStatus.Active, AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.GetAllUsersAsync(null, requestedPage, requestedPageSize, callerIsAdmin: true);

            Assert.True(result.Succeeded);
            Assert.Equal(expectedPage, result.CurrentPage);
            Assert.Equal(expectedPageSize, result.PageSize);
            Assert.Equal(2, result.TotalCount);
            Assert.Equal(Math.Min(2, expectedPageSize), result.Data!.Count());
        }
    }

    [Theory]
    [InlineData(UserStatus.Active)]
    [InlineData(UserStatus.Banned)]
    [InlineData(UserStatus.ReRecord)]
    public async Task ChangeUserStatusAsync_AsModeratorTargetingRejectedUser_Returns403AndLeavesStateAndAuditUntouched(
        UserStatus newStatus)
    {
        var actorId = Guid.NewGuid();
        var target = await SeedUserAsync(
            "Rejected",
            "Applicant",
            $"rejected_{newStatus}@cocorra.test",
            UserStatus.Rejected,
            AppRoles.User,
            fcmToken: "rejected-fcm");
        var originalStamp = target.SecurityStamp;
        var originalLockoutEnabled = target.LockoutEnabled;
        var originalLockoutEnd = target.LockoutEnd;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(
                target.Id,
                newStatus,
                "Moderator attempted status change on rejected account",
                actorId,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Equal("Only an Admin can change the status of a rejected account.", result.Message);
            Assert.False(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(UserStatus.Rejected, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, reloaded.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, reloaded.LockoutEnd);
        Assert.Empty(await ReadAllAuditLogsAsync());
        _emailServiceMock.Verify(
            e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task ChangeUserStatusAsync_AsAdminActivatingRejectedUser_SucceedsPersistsActiveAndWritesAuditRow()
    {
        var adminId = Guid.NewGuid();
        var target = await SeedUserAsync(
            "Rejected",
            "Appeal",
            "rejected_appeal@cocorra.test",
            UserStatus.Rejected,
            AppRoles.User);

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(
                target.Id,
                UserStatus.Active,
                "  Approved after manual review  ",
                adminId,
                callerIsAdmin: true);

            Assert.True(result.Succeeded);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.False(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(UserStatus.Active, reloaded.Status);
        Assert.False(reloaded.LockoutEnabled);
        Assert.Null(reloaded.LockoutEnd);

        var auditRow = Assert.Single(await ReadAllAuditLogsAsync());
        Assert.Equal(AuditActions.UserStatusChanged, auditRow.Action);
        Assert.Equal(adminId, auditRow.ActorUserId);
        Assert.Equal(target.Id, auditRow.TargetUserId);
        Assert.Equal(AuditCategories.UserModeration, auditRow.Category);
        Assert.Equal(AuditEntityTypes.User, auditRow.EntityType);
        Assert.Equal(target.Id.ToString(), auditRow.EntityId);
        Assert.Equal("Rejected", auditRow.FromState);
        Assert.Equal("Active", auditRow.ToState);
        Assert.Equal("Approved after manual review", auditRow.Reason);
    }

    [Fact]
    public async Task ChangeUserStatusAsync_AsModeratorWithInvalidReasonAgainstRejectedUser_ReturnsBadRequestBeforeRejectedCheck()
    {
        var actorId = Guid.NewGuid();
        var target = await SeedUserAsync(
            "Rejected",
            "InvalidReason",
            "rejected_short_reason@cocorra.test",
            UserStatus.Rejected,
            AppRoles.User);
        var originalStamp = target.SecurityStamp;
        var originalLockoutEnabled = target.LockoutEnabled;
        var originalLockoutEnd = target.LockoutEnd;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(
                target.Id,
                UserStatus.Active,
                "ab",
                actorId,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal("Reason is required and must be between 3 and 1000 characters.", result.Message);
            Assert.False(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(UserStatus.Rejected, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, reloaded.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, reloaded.LockoutEnd);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Theory]
    [InlineData(AppRoles.Moderator)]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.RecordReviewer)]
    public async Task ChangeUserStatusAsync_AsModeratorTargetingRejectedStaffUser_ReturnsStaffForbiddenBeforeRejectedCheck(
        string staffRole)
    {
        var actorId = Guid.NewGuid();
        var target = await SeedUserAsync(
            "Rejected",
            staffRole,
            $"rejected_{staffRole.ToLowerInvariant()}@cocorra.test",
            UserStatus.Rejected,
            staffRole);
        var originalStamp = target.SecurityStamp;
        var originalLockoutEnabled = target.LockoutEnabled;
        var originalLockoutEnd = target.LockoutEnd;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.ChangeUserStatusAsync(
                target.Id,
                UserStatus.Active,
                "Valid moderation reason",
                actorId,
                callerIsAdmin: false);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
            Assert.Equal("Moderators cannot change the status of staff or admin accounts.", result.Message);
            Assert.False(result.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(target.Id);
        Assert.Equal(UserStatus.Rejected, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, reloaded.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, reloaded.LockoutEnd);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangeUserStatusAsync_TargetingDeletedUser_ReturnsConflictWhileMissingUserReturnsNotFound(
        bool callerIsAdmin)
    {
        var actorId = Guid.NewGuid();
        var deletedUser = await SeedUserAsync(
            "Deleted",
            "Account",
            $"deleted_{callerIsAdmin}@cocorra.test",
            UserStatus.Deleted,
            AppRoles.User,
            fcmToken: "deleted-fcm");
        var originalStamp = deletedUser.SecurityStamp;
        var originalLockoutEnabled = deletedUser.LockoutEnabled;
        var originalLockoutEnd = deletedUser.LockoutEnd;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var deletedResult = await service.ChangeUserStatusAsync(
                deletedUser.Id,
                UserStatus.Banned,
                "Attempting ban on deleted user",
                actorId,
                callerIsAdmin: callerIsAdmin);
            var missingResult = await service.ChangeUserStatusAsync(
                Guid.NewGuid(),
                UserStatus.Banned,
                "Attempting ban on missing user",
                actorId,
                callerIsAdmin: callerIsAdmin);

            Assert.False(deletedResult.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, deletedResult.StatusCode);
            Assert.Equal("User account has already been deleted.", deletedResult.Message);
            Assert.False(deletedResult.SessionRevoked);

            Assert.False(missingResult.Succeeded);
            Assert.Equal(HttpStatusCode.NotFound, missingResult.StatusCode);
            Assert.Equal("User not found", missingResult.Message);
            Assert.False(missingResult.SessionRevoked);
        }

        var reloaded = await ReloadUserAsync(deletedUser.Id);
        Assert.Equal(UserStatus.Deleted, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, reloaded.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, reloaded.LockoutEnd);
        Assert.Empty(await ReadAllAuditLogsAsync());
        _emailServiceMock.Verify(
            e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task BlockDeviceAndEmailAsync_TargetingDeletedUser_ReturnsConflictAndLeavesStateDevicesAndAuditUntouched()
    {
        var adminId = Guid.NewGuid();
        var deletedUser = await SeedUserAsync(
            "Deleted",
            "DeviceTarget",
            "deleted_device_block@cocorra.test",
            UserStatus.Deleted,
            AppRoles.User,
            fcmToken: "deleted-fcm",
            lockoutEnd: new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var originalStamp = deletedUser.SecurityStamp;
        var originalLockoutEnabled = deletedUser.LockoutEnabled;
        var originalLockoutEnd = deletedUser.LockoutEnd;

        var (service, _, scope) = CreateServiceScope();
        using (scope)
        {
            var result = await service.BlockDeviceAndEmailAsync(
                new BlockDeviceAndEmailDto
                {
                    Email = deletedUser.Email!,
                    Reason = "Attempt to block devices of deleted account"
                },
                adminId);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
            Assert.Equal("User account has already been deleted.", result.Message);
            Assert.Null(result.Data);
        }

        var reloaded = await ReloadUserAsync(deletedUser.Id);
        Assert.Equal(UserStatus.Deleted, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Equal(originalLockoutEnabled, reloaded.LockoutEnabled);
        Assert.Equal(originalLockoutEnd, reloaded.LockoutEnd);
        Assert.Equal("deleted-fcm", reloaded.FcmToken);
        _blockedDevicesRepoMock.Verify(
            r => r.BlockAllDevicesForUserAsync(It.IsAny<Guid>()),
            Times.Never);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    private static async Task<Guid> SeedSupportChatAsync(
        AppDbContext db,
        string? adminId,
        SupportChatStatus status,
        DateTime? closedAt = null)
    {
        var chatId = Guid.NewGuid();
        var chatIdUpper = chatId.ToString().ToUpperInvariant();
        var userId = Guid.NewGuid().ToString();
        var created = DateTime.UtcNow;
        var statusInt = (int)status;

        await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO SupportChats (Id, UserId, AdminId, Status, CreatedAt, ClosedAt, RowVersion)
            VALUES ({chatIdUpper}, {userId}, {adminId}, {statusInt}, {created}, {closedAt}, X'0000000000000001')");

        return chatId;
    }
}
