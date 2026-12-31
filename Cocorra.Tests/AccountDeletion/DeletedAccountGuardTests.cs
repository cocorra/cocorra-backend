using System.Net;
using System.Security.Claims;
using Cocorra.API.Authorization;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.FriendService;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.DTOS.Auth;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.DAL.Repository.MessageRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.UserBlockRepository;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.Helpers;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Cocorra.Tests.AccountDeletion;

/// <summary>
/// The tombstone row stays in AspNetUsers, so every path that resolves a user must treat
/// Status=Deleted as "no such user". The partial tombstones here (Status flipped, credentials
/// intact) prove the status check alone holds even if the scrub missed a column.
/// </summary>
public sealed class DeletedAccountGuardTests : IDisposable
{
    private const string InvalidLogin = "Invalid Email or Password";
    private const string InvalidRefresh = "Invalid or expired refresh token.";

    private readonly SqliteIdentityHarness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task MarkDeletedKeepingCredentialsAsync(Guid userId)
    {
        await using var db = _h.NewContext();
        await db.Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.Deleted));
    }

    [Fact]
    public async Task Login_AfterRealDeletion_RejectedWithGenericMessage()
    {
        var user = await _h.CreateUserAsync("login");
        await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        var login = await _h.CreateAuthServices().LoginAsync(new LoginDto { Email = user.Email, Password = SqliteIdentityHarness.Password });

        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.Equal(InvalidLogin, login.Message);
        Assert.Null(login.Data);
    }

    [Fact]
    public async Task Login_StatusDeletedWithCredentialsIntact_RejectedAndNoRefreshTokenIssued()
    {
        var user = await _h.CreateUserAsync("partial");
        await MarkDeletedKeepingCredentialsAsync(user.Id);

        var login = await _h.CreateAuthServices().LoginAsync(new LoginDto { Email = user.Email, Password = SqliteIdentityHarness.Password });

        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.Equal(InvalidLogin, login.Message);
        Assert.Null(login.Data);
        Assert.Equal("refresh-partial", (await _h.ReloadAsync(user.Id)).RefreshToken);
    }

    [Fact]
    public async Task Login_ActiveUser_StillSucceeds()
    {
        var user = await _h.CreateUserAsync("active");

        var login = await _h.CreateAuthServices().LoginAsync(new LoginDto { Email = user.Email, Password = SqliteIdentityHarness.Password });

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.NotNull(login.Data);
    }

    [Fact]
    public async Task Refresh_StatusDeletedWithLiveRefreshToken_RejectedAndTokenNotRotated()
    {
        var user = await _h.CreateUserAsync("refresh");
        await MarkDeletedKeepingCredentialsAsync(user.Id);

        var refresh = await _h.CreateAuthServices().RefreshTokenAsync(new RefreshTokenDto { RefreshToken = "refresh-refresh" });

        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
        Assert.Equal(InvalidRefresh, refresh.Message);
        Assert.Null(refresh.Data);
        Assert.Equal("refresh-refresh", (await _h.ReloadAsync(user.Id)).RefreshToken);
    }

    [Fact]
    public async Task Refresh_TokenHeldBeforeRealDeletion_Rejected()
    {
        var user = await _h.CreateUserAsync("stolen");
        await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        var refresh = await _h.CreateAuthServices().RefreshTokenAsync(new RefreshTokenDto { RefreshToken = "refresh-stolen" });

        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
        Assert.Null(refresh.Data);
    }

    [Fact]
    public async Task Refresh_ActiveUser_StillRotates()
    {
        var user = await _h.CreateUserAsync("rotates");

        var refresh = await _h.CreateAuthServices().RefreshTokenAsync(new RefreshTokenDto { RefreshToken = "refresh-rotates" });

        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        Assert.False(string.IsNullOrEmpty(refresh.Data?.Token));
        Assert.NotEqual("refresh-rotates", (await _h.ReloadAsync(user.Id)).RefreshToken);
    }

    [Fact]
    public async Task TokenValidator_JwtIssuedBeforeDeletion_RejectedAfterward()
    {
        var user = await _h.CreateUserAsync("jwt");
        var principal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);
        Assert.Null(await TokenSessionValidator.GetRejectionReasonAsync(_h.NewUserManager(), principal));

        await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(_h.NewUserManager(), principal));
    }

    [Fact]
    public async Task TokenValidator_StatusDeletedWithStampUnchanged_StillRejected()
    {
        var user = await _h.CreateUserAsync("stamp");
        var principal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);
        await MarkDeletedKeepingCredentialsAsync(user.Id);

        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(_h.NewUserManager(), principal));
    }

    [Fact]
    public async Task TokenValidator_StampRotatedByPasswordReset_Rejected()
    {
        var user = await _h.CreateUserAsync("rotated");
        var principal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);
        await _h.ChangeUserAsync(user.Id, (um, u) => um.UpdateSecurityStampAsync(u));

        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(_h.NewUserManager(), principal));
    }

    [Fact]
    public async Task TokenValidator_LockedOutWithMatchingStamp_Rejected()
    {
        var user = await _h.CreateUserAsync("lockedjwt");
        var principal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);
        await _h.ChangeUserAsync(user.Id, (um, u) => um.SetLockoutEndDateAsync(u, DateTimeOffset.MaxValue));

        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(_h.NewUserManager(), principal));
    }

    [Fact]
    public async Task TokenValidator_BannedWithoutLockout_Rejected()
    {
        var user = await _h.CreateUserAsync("bannednolock", UserStatus.Banned);
        var principal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);

        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(_h.NewUserManager(), principal));
    }

    [Fact]
    public async Task TokenValidator_UserRowMissing_Rejected()
    {
        var principal = SqliteIdentityHarness.PrincipalFor(Guid.NewGuid(), "any");

        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(_h.NewUserManager(), principal));
    }

    [Fact]
    public async Task TokenValidator_PrincipalWithoutUserId_LeftToTheAuthorizationLayer()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());

        Assert.Null(await TokenSessionValidator.GetRejectionReasonAsync(_h.NewUserManager(), anonymous));
    }

    [Fact]
    public async Task AdminChangeStatus_CannotResurrectOrHandSetDeleted()
    {
        using var host = new SqliteTestHost();
        var userManager = TestIdentityHelper.CreateMockUserManager();
        var tombstone = new ApplicationUser { Id = Guid.NewGuid(), Status = UserStatus.Deleted };
        var active = new ApplicationUser { Id = Guid.NewGuid(), Status = UserStatus.Active };
        userManager.Setup(m => m.FindByIdAsync(tombstone.Id.ToString())).ReturnsAsync(tombstone);
        userManager.Setup(m => m.FindByIdAsync(active.Id.ToString())).ReturnsAsync(active);
        var service = CreateAdminService(host, userManager, out _);

        var resurrect = await service.ChangeUserStatusAsync(tombstone.Id, UserStatus.Active, "Restoring the account", Guid.NewGuid(), callerIsAdmin: true);
        var handSet = await service.ChangeUserStatusAsync(active.Id, UserStatus.Deleted, "Deleting by hand", Guid.NewGuid(), callerIsAdmin: true);
        var bulk = await service.BulkChangeUserStatusAsync(
            new BulkChangeStatusDto { UserIds = new List<Guid> { active.Id }, NewStatus = UserStatus.Deleted, Reason = "Deleting by hand" }, Guid.NewGuid());

        Assert.Equal(HttpStatusCode.Conflict, resurrect.StatusCode);
        Assert.Equal("User account has already been deleted.", resurrect.Message);
        Assert.Equal(HttpStatusCode.BadRequest, handSet.StatusCode);
        Assert.Equal("Invalid status value.", handSet.Message);
        Assert.Equal(HttpStatusCode.BadRequest, bulk.StatusCode);
        Assert.Equal(UserStatus.Deleted, tombstone.Status);
        Assert.Equal(UserStatus.Active, active.Status);
        userManager.Verify(m => m.UpdateAsync(It.IsAny<ApplicationUser>()), Times.Never);
    }

    [Fact]
    public async Task AdminDashboardAndBroadcast_IgnoreTombstones()
    {
        using var host = new SqliteTestHost();
        var service = CreateAdminService(host, TestIdentityHelper.CreateMockUserManager(), out var notifications);
        var deletedId = Guid.NewGuid();
        using (var scope = host.CreateScope())
        {
            var db = (AppDbContext)scope.ServiceProvider.GetService(typeof(AppDbContext))!;
            db.Users.AddRange(
                new ApplicationUser { Id = Guid.NewGuid(), UserName = "a", Status = UserStatus.Active },
                new ApplicationUser { Id = Guid.NewGuid(), UserName = "p", Status = UserStatus.Pending },
                new ApplicationUser { Id = deletedId, UserName = "d", Status = UserStatus.Deleted });
            await db.SaveChangesAsync();
        }
        List<Notification>? broadcastTo = null;
        notifications.Setup(n => n.AddRangeAsync(It.IsAny<ICollection<Notification>>()))
            .Callback<ICollection<Notification>>(n => broadcastTo = n.ToList())
            .Returns(Task.CompletedTask);

        var stats = await service.GetDashboardStatsAsync(callerIsAdmin: true);
        await service.BroadcastNotificationAsync(new SendBroadcastNotificationDto { Title = "Hi", Body = "All" }, Guid.NewGuid());

        Assert.Equal(2, stats.Data!.TotalUsers);
        Assert.NotNull(broadcastTo);
        Assert.Equal(2, broadcastTo!.Count);
        Assert.DoesNotContain(broadcastTo, n => n.UserId == deletedId);
    }

    [Fact]
    public async Task UserRepository_AdminUserList_HidesOnlyTombstones()
    {
        using var host = new SqliteTestHost();
        using var scope = host.CreateScope();
        var db = (AppDbContext)scope.ServiceProvider.GetService(typeof(AppDbContext))!;
        var visibleStatuses = Enum.GetValues<UserStatus>().Where(s => s != UserStatus.Deleted).ToList();
        foreach (var status in visibleStatuses)
            db.Users.Add(new ApplicationUser { Id = Guid.NewGuid(), UserName = status.ToString(), Email = $"{status}@x.test", Status = status });
        db.Users.Add(new ApplicationUser { Id = Guid.NewGuid(), UserName = "gone", Email = DeletedAccount.EmailFor(Guid.NewGuid()), Status = UserStatus.Deleted });
        await db.SaveChangesAsync();

        var (total, users) = await new UserRepository(db).GetPaginatedUsersWithRolesAsync(search: null, pageNumber: 1, pageSize: 50);

        Assert.Equal(visibleStatuses.Count, total);
        Assert.Equal(visibleStatuses.Select(s => s.ToString()).OrderBy(s => s), users.Select(u => u.Status).OrderBy(s => s));
    }

    [Fact]
    public async Task FriendRequest_ToTombstone_NotFoundAndNothingWritten()
    {
        var friendRepo = new Mock<IFriendRepository>();
        var userManager = TestIdentityHelper.CreateMockUserManager();
        var target = new ApplicationUser { Id = Guid.NewGuid(), Status = UserStatus.Deleted };
        userManager.Setup(m => m.FindByIdAsync(target.Id.ToString())).ReturnsAsync(target);
        var service = new FriendService(friendRepo.Object, new Mock<INotificationRepository>().Object, userManager.Object,
            new Mock<IPushNotificationService>().Object, new Mock<IEventTracker>().Object, NullLogger<FriendService>.Instance);

        var result = await service.SendFriendRequestAsync(Guid.NewGuid(), target.Id);

        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Equal("Target user not found.", result.Message);
        friendRepo.Verify(r => r.AddAsync(It.IsAny<FriendRequest>()), Times.Never);
        friendRepo.Verify(
            r => r.ExecuteInTransactionAsync(It.IsAny<Func<Task<(bool Commit, It.IsAnyType Result)>>>()),
            Times.Never);
    }

    [Fact]
    public async Task ChatMessage_ToTombstone_RejectedWithoutPersistOrPush()
    {
        var messages = new Mock<IMessageRepository>();
        var push = new Mock<IPushNotificationService>();
        var userManager = TestIdentityHelper.CreateMockUserManager();
        var receiver = new ApplicationUser { Id = Guid.NewGuid(), Status = UserStatus.Deleted, FcmToken = "stale-token" };
        userManager.Setup(m => m.FindByIdAsync(receiver.Id.ToString())).ReturnsAsync(receiver);
        var service = new ChatService(new Mock<IUserBlockRepository>().Object, messages.Object, push.Object, userManager.Object,
            new Mock<IMediator>().Object, new Mock<IEventTracker>().Object, NullLogger<ChatService>.Instance);

        var result = await service.SaveMessageAsync(Guid.NewGuid(), receiver.Id, "are you there?");

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(ChatService.DeletedReceiverMessage, result.Message);
        messages.Verify(m => m.AddAsync(It.IsAny<Message>()), Times.Never);
        push.VerifyNoOtherCalls();
    }

    private static AdminService CreateAdminService(
        SqliteTestHost host,
        Mock<UserManager<ApplicationUser>> userManager,
        out Mock<INotificationRepository> notifications)
    {
        var db = (AppDbContext)host.CreateScope().ServiceProvider.GetService(typeof(AppDbContext))!;
        notifications = new Mock<INotificationRepository>();
        return new AdminService(
            userManager.Object,
            new Mock<IUploadVoice>().Object,
            new Mock<IConfiguration>().Object,
            new Mock<IEmailService>().Object,
            new Mock<IUserRepository>().Object,
            new Mock<IPushNotificationService>().Object,
            new Mock<IBlockedDevicesRepository>().Object,
            new Mock<IEventTracker>().Object,
            db,
            notifications.Object,
            new FakePrivateFileUrlIssuer());
    }
}
