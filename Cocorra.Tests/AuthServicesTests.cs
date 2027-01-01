using Microsoft.Extensions.Options;
using Cocorra.Tests.Helpers;
using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.Auth;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class AuthServicesTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;
    private readonly Mock<IConfiguration> _configMock = new();
    private readonly Mock<IUploadVoice> _uploadVoiceMock = new();
    private readonly Mock<IEmailService> _emailServiceMock = new();
    private readonly Mock<IUploadImage> _uploadImageMock = new();
    private readonly Mock<IRoomRepository> _roomRepoMock = new();
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly Mock<IBlockedDevicesService> _blockedDevicesServiceMock = new();
    private readonly IOtpAttemptLimiter _otpAttemptLimiter = new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions()));
    private const string TestOtpHmacKey = "test-only-otp-hmac-key-at-least-32-chars";
    private OtpCodeService _otpCodes = null!;

    public AuthServicesTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        serviceCollection.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = true;
            options.Password.RequireDigit = false;
            options.Password.RequiredLength = 6;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireLowercase = false;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        _services = serviceCollection.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        _configMock.Setup(c => c["JWTSetting:securityKey"]).Returns("VeryLongSecretKeyForTestingJwtTokens12345!#@$");
        _configMock.Setup(c => c["JWTSetting:ValidIssuer"]).Returns("CocorraTestIssuer");
        _configMock.Setup(c => c["JWTSetting:ValidAudience"]).Returns("CocorraTestAudience");
        _configMock.Setup(c => c["AppSettings:BaseUrl"]).Returns("https://api.cocorra.com");
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }

    private (AuthServices service, UserManager<ApplicationUser> userMgr, RoleManager<IdentityRole<Guid>> roleMgr, AppDbContext db) CreateService()
    {
        var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleMgr = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        _otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));

        var service = new AuthServices(
            userMgr,
            roleMgr,
            _configMock.Object,
            _uploadVoiceMock.Object,
            new InlineEmailQueue(_emailServiceMock.Object, _otpCodes),
            _uploadImageMock.Object,
            db,
            _roomRepoMock.Object,
            _eventTrackerMock.Object,
            _blockedDevicesServiceMock.Object,
            _otpAttemptLimiter,
            _otpCodes
        );

        return (service, userMgr, roleMgr, db);
    }

    [Fact]
    public async Task LoginAsync_UserNotFound_ReturnsBadRequest()
    {
        var (service, _, _, _) = CreateService();
        var result = await service.LoginAsync(new LoginDto { Email = "missing@cocorra.com", Password = "Pass" });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("Invalid Email or Password", result.Message);
    }

    [Fact]
    public async Task LoginAsync_InvalidPassword_ReturnsBadRequest()
    {
        var (service, userMgr, _, _) = CreateService();
        var user = new ApplicationUser
        {
            UserName = "user@cocorra.com",
            Email = "user@cocorra.com",
            EmailConfirmed = true,
            Status = UserStatus.Active
        };
        await userMgr.CreateAsync(user, "Password123");

        var result = await service.LoginAsync(new LoginDto { Email = "user@cocorra.com", Password = "WrongPassword" });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("Invalid Email or Password", result.Message);
    }

    [Fact]
    public async Task LoginAsync_UnconfirmedEmail_ReturnsBadRequest()
    {
        var (service, userMgr, _, _) = CreateService();
        var user = new ApplicationUser
        {
            UserName = "unconfirmed@cocorra.com",
            Email = "unconfirmed@cocorra.com",
            EmailConfirmed = false,
            Status = UserStatus.Active
        };
        await userMgr.CreateAsync(user, "Password123");

        var result = await service.LoginAsync(new LoginDto { Email = "unconfirmed@cocorra.com", Password = "Password123" });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Contains("confirm your email", result.Message);
    }

    [Theory]
    [InlineData(UserStatus.Banned, "banned")]
    [InlineData(UserStatus.Rejected, "rejected")]
    public async Task LoginAsync_BannedOrRejectedUser_ReturnsBadRequest(UserStatus status, string expectedMessageFragment)
    {
        var (service, userMgr, _, _) = CreateService();
        var email = $"status_{status}@cocorra.com";
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            Status = status
        };
        await userMgr.CreateAsync(user, "Password123");

        var result = await service.LoginAsync(new LoginDto { Email = email, Password = "Password123" });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Contains(expectedMessageFragment, result.Message);
    }

    [Fact]
    public async Task LoginAsync_ActiveUser_GeneratesTokensAndReturnsAuthModel()
    {
        var (service, userMgr, roleMgr, _) = CreateService();
        await roleMgr.CreateAsync(new IdentityRole<Guid>("User"));

        var user = new ApplicationUser
        {
            UserName = "active@cocorra.com",
            Email = "active@cocorra.com",
            EmailConfirmed = true,
            Status = UserStatus.Active,
            FirstName = "Active",
            LastName = "User"
        };
        await userMgr.CreateAsync(user, "Password123");
        await userMgr.AddToRoleAsync(user, "User");

        var result = await service.LoginAsync(new LoginDto { Email = "active@cocorra.com", Password = "Password123" });

        Assert.True(result.Succeeded);
        var auth = Assert.IsType<AuthModel>(result.Data);
        Assert.NotNull(auth.Token);
        Assert.NotNull(auth.RefreshToken);
        Assert.Equal("active@cocorra.com", auth.Email);
    }

    [Fact]
    public async Task ForgotPasswordAsync_UserNotFound_ReturnsGenericSuccess()
    {
        var (service, _, _, _) = CreateService();
        var result = await service.ForgotPasswordAsync(new ForgotPasswordDto { Email = "missing@cocorra.com" });

        Assert.True(result.Succeeded);
        Assert.Contains("receive a password reset code shortly", result.Data);
        _emailServiceMock.Verify(e => e.SendPasswordResetEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ForgotPasswordAsync_ExistingUser_GeneratesOtpAndSendsEmail()
    {
        var (service, userMgr, _, _) = CreateService();
        var user = new ApplicationUser
        {
            UserName = "reset@cocorra.com",
            Email = "reset@cocorra.com",
            FirstName = "Karim"
        };
        await userMgr.CreateAsync(user, "Password123");

        var result = await service.ForgotPasswordAsync(new ForgotPasswordDto { Email = "reset@cocorra.com" });

        Assert.True(result.Succeeded);
        _emailServiceMock.Verify(e => e.SendPasswordResetEmailAsync(
            "reset@cocorra.com",
            "Karim",
            "reset@cocorra.com",
            It.Is<string>(code => !string.IsNullOrWhiteSpace(code)),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()
        ), Times.Once);
    }

    [Fact]
    public async Task UpdateFcmTokenAsync_UserNotFound_ReturnsBadRequest()
    {
        var (service, _, _, _) = CreateService();
        var result = await service.UpdateFcmTokenAsync(Guid.NewGuid(), "token_123");

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("User not found.", result.Message);
    }

    [Fact]
    public async Task UpdateFcmTokenAsync_ValidUser_UpdatesTokenAndClearsStaleTokens()
    {
        var (service, userMgr, _, _) = CreateService();
        var user1 = new ApplicationUser { UserName = "u1@test.com", Email = "u1@test.com", FcmToken = "shared_token" };
        var user2 = new ApplicationUser { UserName = "u2@test.com", Email = "u2@test.com" };
        await userMgr.CreateAsync(user1, "Password123");
        await userMgr.CreateAsync(user2, "Password123");

        var result = await service.UpdateFcmTokenAsync(user2.Id, "shared_token");

        Assert.True(result.Succeeded);
        Assert.Equal("FCM Token updated successfully.", result.Data);

        var updatedUser2 = await userMgr.FindByIdAsync(user2.Id.ToString());
        Assert.Equal("shared_token", updatedUser2!.FcmToken);

        var updatedUser1 = await userMgr.FindByIdAsync(user1.Id.ToString());
        Assert.Null(updatedUser1!.FcmToken); // Stale token cleared from old device
    }

    [Fact]
    public async Task UpdatePasswordAsync_UserNotFound_ReturnsBadRequest()
    {
        var (service, _, _, _) = CreateService();
        var result = await service.UpdatePasswordAsync(Guid.NewGuid(), "old", "new");

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("User not found.", result.Message);
    }

    [Fact]
    public async Task UpdatePasswordAsync_InvalidOldPassword_ReturnsBadRequest()
    {
        var (service, userMgr, _, _) = CreateService();
        var user = new ApplicationUser { UserName = "change_pass@test.com", Email = "change_pass@test.com" };
        await userMgr.CreateAsync(user, "Original123");

        var result = await service.UpdatePasswordAsync(user.Id, "WrongOldPass", "NewPass123");

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task UpdatePasswordAsync_ValidPassword_ReturnsSuccess()
    {
        var (service, userMgr, _, _) = CreateService();
        var user = new ApplicationUser { UserName = "change_pass2@test.com", Email = "change_pass2@test.com" };
        await userMgr.CreateAsync(user, "Original123");

        var result = await service.UpdatePasswordAsync(user.Id, "Original123", "NewPass123");

        Assert.True(result.Succeeded);
        Assert.Equal("Password updated successfully.", result.Data);
    }

    // ── Session revocation after password reset / change ─────────────────────

    private async Task<(ApplicationUser user, AuthModel auth)> CreateLoggedInUserAsync(
        AuthServices service, UserManager<ApplicationUser> userMgr, RoleManager<IdentityRole<Guid>> roleMgr, string email)
    {
        if (!await roleMgr.RoleExistsAsync("User"))
            await roleMgr.CreateAsync(new IdentityRole<Guid>("User"));
        var user = new ApplicationUser
        {
            UserName = email, Email = email, EmailConfirmed = true, Status = UserStatus.Active,
            FirstName = "Session", LastName = "User"
        };
        await userMgr.CreateAsync(user, "Password123");
        await userMgr.AddToRoleAsync(user, "User");
        var login = await service.LoginAsync(new LoginDto { Email = email, Password = "Password123" });
        var auth = Assert.IsType<AuthModel>(login.Data);
        var stored = (await userMgr.FindByEmailAsync(email))!;
        stored.FcmToken = "device_fcm_token";
        await userMgr.UpdateAsync(stored);
        return (stored, auth);
    }

    private static string StampClaimOf(AuthModel auth) =>
        new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(auth.Token)
            .Claims.Single(c => c.Type == SecurityStampClaim.Type).Value;

    [Fact]
    public async Task LoginAsync_TokenCarriesTheCurrentSecurityStamp()
    {
        var (service, userMgr, roleMgr, _) = CreateService();
        var (user, auth) = await CreateLoggedInUserAsync(service, userMgr, roleMgr, "stamp@cocorra.com");

        Assert.True(SecurityStampClaim.Matches(user.SecurityStamp, StampClaimOf(auth)));
        Assert.DoesNotContain(user.SecurityStamp!, auth.Token);
    }

    [Fact]
    public async Task ResetPasswordAsync_RevokesExistingSessions()
    {
        var (service, userMgr, roleMgr, _) = CreateService();
        var (user, auth) = await CreateLoggedInUserAsync(service, userMgr, roleMgr, "reset-sessions@cocorra.com");
        var code = await _otpCodes.IssueAsync(user.Id, OtpPurposes.PasswordReset);

        var result = await service.ResetPasswordAsync(new ResetPasswordDto { Email = user.Email!, OtpCode = code, NewPassword = "NewPassword123" });

        Assert.True(result.Succeeded, result.Message);
        var fresh = (await userMgr.FindByEmailAsync(user.Email!))!;
        Assert.Null(fresh.RefreshToken);
        Assert.Null(fresh.FcmToken);
        Assert.False(SecurityStampClaim.Matches(fresh.SecurityStamp, StampClaimOf(auth)));
        var refresh = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = auth.RefreshToken! });
        Assert.False(refresh.Succeeded);
    }

    [Fact]
    public async Task UpdatePasswordAsync_RevokesExistingSessions()
    {
        var (service, userMgr, roleMgr, _) = CreateService();
        var (user, auth) = await CreateLoggedInUserAsync(service, userMgr, roleMgr, "change-sessions@cocorra.com");

        var result = await service.UpdatePasswordAsync(user.Id, "Password123", "NewPassword123");

        Assert.True(result.Succeeded, result.Message);
        var fresh = (await userMgr.FindByEmailAsync(user.Email!))!;
        Assert.Null(fresh.RefreshToken);
        Assert.Null(fresh.FcmToken);
        Assert.False(SecurityStampClaim.Matches(fresh.SecurityStamp, StampClaimOf(auth)));
        var refresh = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = auth.RefreshToken! });
        Assert.False(refresh.Succeeded);
    }

    [Fact]
    public async Task UpdatePasswordAsync_WrongCurrentPassword_KeepsSessions()
    {
        var (service, userMgr, roleMgr, _) = CreateService();
        var (user, auth) = await CreateLoggedInUserAsync(service, userMgr, roleMgr, "keep-sessions@cocorra.com");

        var result = await service.UpdatePasswordAsync(user.Id, "WrongPassword", "NewPassword123");

        Assert.False(result.Succeeded);
        var fresh = (await userMgr.FindByEmailAsync(user.Email!))!;
        Assert.Equal(auth.RefreshToken, fresh.RefreshToken);
        Assert.True(SecurityStampClaim.Matches(fresh.SecurityStamp, StampClaimOf(auth)));
    }

    [Fact]
    public async Task RevokeTokenAsync_UserNotFound_ReturnsBadRequest()
    {
        var (service, _, _, _) = CreateService();
        var result = await service.RevokeTokenAsync(Guid.NewGuid());

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("Invalid user", result.Message);
    }

    [Fact]
    public async Task RevokeTokenAsync_ValidUser_ClearsBothRefreshTokenAndFcmToken()
    {
        var (service, userMgr, _, _) = CreateService();
        var user = new ApplicationUser
        {
            UserName = "revoke@test.com",
            Email = "revoke@test.com",
            RefreshToken = "existing_refresh_token",
            FcmToken = "fcm_token_device"
        };
        await userMgr.CreateAsync(user, "Password123");

        var result = await service.RevokeTokenAsync(user.Id);

        Assert.True(result.Succeeded);
        Assert.Equal("Token revoked successfully.", result.Data);

        var updated = await userMgr.FindByIdAsync(user.Id.ToString());
        Assert.Null(updated!.RefreshToken);
        Assert.Null(updated.FcmToken);
    }

    [Fact]
    public async Task LoginAsync_LockedOutUserWrongPassword_ReturnsSameErrorAsUnknownEmail()
    {
        var (service, userMgr, _, _) = CreateService();
        var user = new ApplicationUser { UserName = "locked@cocorra.com", Email = "locked@cocorra.com", EmailConfirmed = true, Status = UserStatus.Banned };
        await userMgr.CreateAsync(user, "Password123");
        await userMgr.SetLockoutEnabledAsync(user, true);
        await userMgr.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue);

        var lockedResult = await service.LoginAsync(new LoginDto { Email = "locked@cocorra.com", Password = "WrongPassword" });
        var unknownResult = await service.LoginAsync(new LoginDto { Email = "nobody@cocorra.com", Password = "WrongPassword" });

        Assert.Equal(HttpStatusCode.BadRequest, lockedResult.StatusCode);
        Assert.Equal(unknownResult.StatusCode, lockedResult.StatusCode);
        Assert.Equal(unknownResult.Message, lockedResult.Message);
        Assert.Null(lockedResult.Data);
    }

    [Fact]
    public async Task LoginAsync_LockedOutUserCorrectPassword_ReturnsForbidden()
    {
        var (service, userMgr, _, _) = CreateService();
        var user = new ApplicationUser { UserName = "locked2@cocorra.com", Email = "locked2@cocorra.com", EmailConfirmed = true, Status = UserStatus.Banned };
        await userMgr.CreateAsync(user, "Password123");
        await userMgr.SetLockoutEnabledAsync(user, true);
        await userMgr.SetLockoutEndDateAsync(user, DateTimeOffset.MaxValue);

        var result = await service.LoginAsync(new LoginDto { Email = "locked2@cocorra.com", Password = "Password123" });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public async Task RegisterAsync_UnderAge_ReturnsBadRequestWithoutUploadingOrCreatingUser(int age)
    {
        var (service, userMgr, _, _) = CreateService();

        var result = await service.RegisterAsync(new RegisterDto
        {
            FirstName = "Young",
            LastName = "User",
            Age = age,
            Email = "minor@cocorra.com",
            Password = "Password123",
            ConfirmPassword = "Password123"
        });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(Cocorra.DAL.AppMetaData.AgePolicy.RangeErrorMessage, result.Message);
        _uploadVoiceMock.Verify(u => u.SaveVoice(It.IsAny<Microsoft.AspNetCore.Http.IFormFile>()), Times.Never);
        Assert.Null(await userMgr.FindByEmailAsync("minor@cocorra.com"));
    }

    [Fact]
    public async Task RefreshTokenAsync_ActiveUserDuring24hSuspension_RefusesWithoutTokenPreservesRefreshTokenAndResumesAfterExpiry()
    {
        var (service, userMgr, roleMgr, db) = CreateService();
        var (user, auth) = await CreateLoggedInUserAsync(service, userMgr, roleMgr, "muted-24h@cocorra.com");
        var originalRefreshToken = auth.RefreshToken!;
        var lockoutEnd = DateTimeOffset.UtcNow.AddHours(24);

        await userMgr.SetLockoutEnabledAsync(user, true);
        await userMgr.SetLockoutEndDateAsync(user, lockoutEnd);

        var firstBlocked = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = originalRefreshToken });
        var secondBlocked = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = originalRefreshToken });

        foreach (var blocked in new[] { firstBlocked, secondBlocked })
        {
            Assert.False(blocked.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
            Assert.Equal(Cocorra.BLL.Base.ErrorCodes.AccountLocked, blocked.ErrorCode);
            Assert.Null(blocked.Data);
            Assert.NotNull(blocked.Meta);
            using var metaDoc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(blocked.Meta));
            var returnedEnd = metaDoc.RootElement.GetProperty("lockoutEnd").GetDateTimeOffset();
            Assert.Equal(lockoutEnd, returnedEnd);
        }

        var stillLockedUser = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Equal(originalRefreshToken, stillLockedUser.RefreshToken);

        var loadedForUnlock = (await userMgr.FindByIdAsync(user.Id.ToString()))!;
        await userMgr.SetLockoutEndDateAsync(loadedForUnlock, DateTimeOffset.UtcNow.AddSeconds(-1));

        var resumed = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = originalRefreshToken });

        Assert.True(resumed.Succeeded);
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.NotNull(resumed.Data);
        Assert.False(string.IsNullOrWhiteSpace(resumed.Data!.Token));
        Assert.False(string.IsNullOrWhiteSpace(resumed.Data.RefreshToken));
        Assert.NotEqual(originalRefreshToken, resumed.Data.RefreshToken);

        var resumedUser = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Equal(resumed.Data.RefreshToken, resumedUser.RefreshToken);
    }

    [Theory]
    [InlineData(UserStatus.Banned, "none", Cocorra.BLL.Base.ErrorCodes.AccountBanned)]
    [InlineData(UserStatus.Banned, "expired", Cocorra.BLL.Base.ErrorCodes.AccountBanned)]
    [InlineData(UserStatus.Banned, "active", Cocorra.BLL.Base.ErrorCodes.AccountBanned)]
    [InlineData(UserStatus.Rejected, "none", Cocorra.BLL.Base.ErrorCodes.AccountRejected)]
    [InlineData(UserStatus.Rejected, "expired", Cocorra.BLL.Base.ErrorCodes.AccountRejected)]
    public async Task RefreshTokenAsync_BannedOrRejectedUser_Returns403DeletesTokenAndSubsequentRefreshReturnsInvalid(
        UserStatus status,
        string lockoutState,
        string expectedErrorCode)
    {
        var (service, userMgr, _, db) = CreateService();
        var email = $"refused-{status}-{lockoutState}-{Guid.NewGuid():N}@cocorra.com";
        var token = $"rt-{Guid.NewGuid():N}";
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            Status = status,
            RefreshToken = token,
            RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(30)
        };
        Assert.True((await userMgr.CreateAsync(user, "Password123")).Succeeded);
        if (lockoutState == "expired")
        {
            await userMgr.SetLockoutEnabledAsync(user, true);
            await userMgr.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddMinutes(-5));
        }
        else if (lockoutState == "active")
        {
            await userMgr.SetLockoutEnabledAsync(user, true);
            await userMgr.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(100));
        }

        var device = new DeviceInfoDto { DeviceId = "dev-banned-or-rejected" };
        var first = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = token }, device);

        Assert.False(first.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
        Assert.Equal(expectedErrorCode, first.ErrorCode);
        Assert.Null(first.Data);
        Assert.NotNull(first.Meta);
        Assert.Null((await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).RefreshToken);
        _blockedDevicesServiceMock.Verify(
            d => d.RegisterDeviceAsync(user.Id, It.IsAny<DeviceInfoDto?>()),
            Times.Never);

        var second = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = token }, device);
        Assert.False(second.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(Cocorra.BLL.Base.ErrorCodes.InvalidRefreshToken, second.ErrorCode);
    }

    [Theory]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.ReRecord)]
    public async Task RefreshTokenAsync_UnlockedPendingOrReRecordUser_KeepsWorkingAndRotatesToken(UserStatus status)
    {
        var (service, userMgr, _, db) = CreateService();
        var email = $"verifying-{status}-{Guid.NewGuid():N}@cocorra.com";
        var originalToken = $"rt-{Guid.NewGuid():N}";
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            Status = status,
            RefreshToken = originalToken,
            RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(30)
        };
        Assert.True((await userMgr.CreateAsync(user, "Password123")).Succeeded);

        var result = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = originalToken });

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Data);
        Assert.Equal(status.ToString(), result.Data!.UserStatus);
        Assert.NotEqual(originalToken, result.Data.RefreshToken);
        var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(result.Data.Token);
        Assert.Equal(status.ToString(), jwt.Claims.Single(c => c.Type == "VerificationStatus").Value);
        Assert.Equal(result.Data.RefreshToken, (await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).RefreshToken);
    }

    [Fact]
    public async Task RefreshTokenAsync_LockedUserWithExpiredRefreshToken_ReturnsInvalidRefreshTokenWithoutMutatingUser()
    {
        var (service, userMgr, _, db) = CreateService();
        var token = $"rt-expired-{Guid.NewGuid():N}";
        var user = new ApplicationUser
        {
            UserName = "expired-locked@cocorra.com",
            Email = "expired-locked@cocorra.com",
            EmailConfirmed = true,
            Status = UserStatus.Banned,
            RefreshToken = token,
            RefreshTokenExpiryTime = DateTime.UtcNow.AddMinutes(-1)
        };
        Assert.True((await userMgr.CreateAsync(user, "Password123")).Succeeded);
        await userMgr.SetLockoutEnabledAsync(user, true);
        await userMgr.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(24));

        var result = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = token });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(Cocorra.BLL.Base.ErrorCodes.InvalidRefreshToken, result.ErrorCode);
        Assert.Null(result.Data);
        Assert.Equal(token, (await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).RefreshToken);
    }

    [Fact]
    public async Task RefreshTokenAsync_TwoConcurrentCallsDuring24hSuspension_BothReturn403WithoutTokenAndPreserveRefreshToken()
    {
        var tempDbPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cocorra-refresh-concurrent-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = tempDbPath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        ServiceProvider? provider = null;
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(connectionString));
            services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.Password.RequireDigit = false;
                options.Password.RequiredLength = 6;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireLowercase = false;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();

            provider = services.BuildServiceProvider();
            using (var initScope = provider.CreateScope())
            {
                var initDb = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                initDb.Database.EnsureCreated();
                await initDb.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
            }

            const string token = "concurrent-suspended-token";
            var lockoutEnd = DateTimeOffset.UtcNow.AddHours(24);
            Guid userId;
            using (var seedScope = provider.CreateScope())
            {
                var userMgr = seedScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = new ApplicationUser
                {
                    UserName = "concurrent-mute@cocorra.com",
                    Email = "concurrent-mute@cocorra.com",
                    EmailConfirmed = true,
                    Status = UserStatus.Active,
                    RefreshToken = token,
                    RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(30)
                };
                Assert.True((await userMgr.CreateAsync(user, "Password123")).Succeeded);
                await userMgr.SetLockoutEnabledAsync(user, true);
                await userMgr.SetLockoutEndDateAsync(user, lockoutEnd);
                userId = user.Id;
            }

            var ready = 0;
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<Cocorra.BLL.Base.Response<AuthModel>> RunRefreshAsync()
            {
                using var scope = provider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));
                var authService = new AuthServices(
                    scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                    _configMock.Object,
                    _uploadVoiceMock.Object,
                    new InlineEmailQueue(_emailServiceMock.Object, otpCodes),
                    _uploadImageMock.Object,
                    db,
                    _roomRepoMock.Object,
                    _eventTrackerMock.Object,
                    _blockedDevicesServiceMock.Object,
                    _otpAttemptLimiter,
                    otpCodes);

                if (Interlocked.Increment(ref ready) == 2)
                    gate.TrySetResult(true);
                await gate.Task;
                return await authService.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = token });
            }

            var results = await Task.WhenAll(Task.Run(RunRefreshAsync), Task.Run(RunRefreshAsync));

            Assert.All(results, r =>
            {
                Assert.False(r.Succeeded);
                Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
                Assert.Equal(Cocorra.BLL.Base.ErrorCodes.AccountLocked, r.ErrorCode);
                Assert.Null(r.Data);
            });

            using (var checkScope = provider.CreateScope())
            {
                var db = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
                Assert.Equal(token, persisted.RefreshToken);
            }
        }
        finally
        {
            provider?.Dispose();
            foreach (var path in new[] { tempDbPath, tempDbPath + "-wal", tempDbPath + "-shm" })
            {
                try { System.IO.File.Delete(path); }
                catch (System.IO.IOException) { }
            }
        }
    }

    [Theory]
    [InlineData("suspension")]
    [InlineData("ban")]
    [InlineData("other_refresh")]
    public async Task RefreshTokenAsync_RacingConcurrentMutation_NeverReturnsUnsavedTokensOrRegistersDeviceAndKeepsWinnerToken(
        string competingMutation)
    {
        var tempDbPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cocorra-refresh-race-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = tempDbPath,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        ServiceProvider? winnerProvider = null;
        ServiceProvider? loserProvider = null;
        try
        {
            ServiceProvider BuildProvider(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContext<AppDbContext>(options =>
                {
                    options.UseSqlite(connectionString);
                    if (interceptor != null)
                        options.AddInterceptors(interceptor);
                });
                services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
                {
                    options.User.RequireUniqueEmail = true;
                    options.Password.RequireDigit = false;
                    options.Password.RequiredLength = 6;
                    options.Password.RequireNonAlphanumeric = false;
                    options.Password.RequireUppercase = false;
                    options.Password.RequireLowercase = false;
                })
                .AddEntityFrameworkStores<AppDbContext>()
                .AddDefaultTokenProviders();
                return services.BuildServiceProvider();
            }

            AuthServices CreateAuthForScope(IServiceScope scope, IBlockedDevicesService blockedDevices)
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));
                return new AuthServices(
                    scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                    _configMock.Object,
                    _uploadVoiceMock.Object,
                    new InlineEmailQueue(_emailServiceMock.Object, otpCodes),
                    _uploadImageMock.Object,
                    db,
                    _roomRepoMock.Object,
                    _eventTrackerMock.Object,
                    blockedDevices,
                    _otpAttemptLimiter,
                    otpCodes);
            }

            winnerProvider = BuildProvider();
            using (var initScope = winnerProvider.CreateScope())
            {
                var initDb = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                initDb.Database.EnsureCreated();
                await initDb.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
            }

            const string initialToken = "initial-refresh-token";
            Guid userId;
            using (var seedScope = winnerProvider.CreateScope())
            {
                var userMgr = seedScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = new ApplicationUser
                {
                    UserName = "race@cocorra.com",
                    Email = "race@cocorra.com",
                    EmailConfirmed = true,
                    Status = UserStatus.Active,
                    RefreshToken = initialToken,
                    RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(30)
                };
                Assert.True((await userMgr.CreateAsync(user, "Password123")).Succeeded);
                userId = user.Id;
            }

            var suspensionEnd = DateTimeOffset.UtcNow.AddHours(24);
            string? winnerRefreshToken = null;
            var winnerDeviceMock = new Mock<IBlockedDevicesService>();
            var loserDeviceMock = new Mock<IBlockedDevicesService>();

            var interceptor = new OneShotBeforeSaveInterceptor(async () =>
            {
                using var scope = winnerProvider.CreateScope();
                var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                switch (competingMutation)
                {
                    case "suspension":
                    {
                        var target = (await userMgr.FindByIdAsync(userId.ToString()))!;
                        target.LockoutEnabled = true;
                        target.LockoutEnd = suspensionEnd;
                        Assert.True((await userMgr.UpdateAsync(target)).Succeeded);
                        break;
                    }
                    case "ban":
                    {
                        var target = (await userMgr.FindByIdAsync(userId.ToString()))!;
                        target.Status = UserStatus.Banned;
                        target.LockoutEnabled = true;
                        target.LockoutEnd = DateTimeOffset.MaxValue;
                        target.RefreshToken = null;
                        Assert.True((await userMgr.UpdateAsync(target)).Succeeded);
                        break;
                    }
                    case "other_refresh":
                    {
                        var winnerAuth = CreateAuthForScope(scope, winnerDeviceMock.Object);
                        var winnerResponse = await winnerAuth.RefreshTokenAsync(
                            new RefreshTokenDto { RefreshToken = initialToken },
                            new DeviceInfoDto { DeviceId = "winner-dev" });
                        Assert.True(winnerResponse.Succeeded);
                        winnerRefreshToken = winnerResponse.Data!.RefreshToken;
                        break;
                    }
                }
            });

            loserProvider = BuildProvider(interceptor);
            Cocorra.BLL.Base.Response<AuthModel> loserResult;
            using (var loserScope = loserProvider.CreateScope())
            {
                var loserAuth = CreateAuthForScope(loserScope, loserDeviceMock.Object);
                loserResult = await loserAuth.RefreshTokenAsync(
                    new RefreshTokenDto { RefreshToken = initialToken },
                    new DeviceInfoDto { DeviceId = "loser-dev" });
            }

            Assert.False(loserResult.Succeeded);
            Assert.Null(loserResult.Data);
            loserDeviceMock.Verify(
                d => d.RegisterDeviceAsync(It.IsAny<Guid>(), It.IsAny<DeviceInfoDto?>()),
                Times.Never);

            using (var verifyScope = winnerProvider.CreateScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);

                switch (competingMutation)
                {
                    case "suspension":
                        Assert.Equal(HttpStatusCode.Forbidden, loserResult.StatusCode);
                        Assert.Equal(Cocorra.BLL.Base.ErrorCodes.AccountLocked, loserResult.ErrorCode);
                        Assert.Equal(initialToken, persisted.RefreshToken);

                        var userMgr = verifyScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                        var locked = (await userMgr.FindByIdAsync(userId.ToString()))!;
                        locked.LockoutEnd = DateTimeOffset.UtcNow.AddSeconds(-1);
                        Assert.True((await userMgr.UpdateAsync(locked)).Succeeded);

                        using (var resumeScope = winnerProvider.CreateScope())
                        {
                            var resumeAuth = CreateAuthForScope(resumeScope, new Mock<IBlockedDevicesService>().Object);
                            var resumed = await resumeAuth.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = initialToken });
                            Assert.True(resumed.Succeeded);
                            Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
                            Assert.NotEqual(initialToken, resumed.Data!.RefreshToken);
                        }
                        break;

                    case "ban":
                        Assert.Equal(HttpStatusCode.Forbidden, loserResult.StatusCode);
                        Assert.Equal(Cocorra.BLL.Base.ErrorCodes.AccountBanned, loserResult.ErrorCode);
                        Assert.Equal(UserStatus.Banned, persisted.Status);
                        Assert.Null(persisted.RefreshToken);
                        break;

                    case "other_refresh":
                        Assert.Equal(HttpStatusCode.Conflict, loserResult.StatusCode);
                        Assert.NotNull(winnerRefreshToken);
                        Assert.Equal(winnerRefreshToken, persisted.RefreshToken);
                        break;
                }
            }
        }
        finally
        {
            loserProvider?.Dispose();
            winnerProvider?.Dispose();
            foreach (var path in new[] { tempDbPath, tempDbPath + "-wal", tempDbPath + "-shm" })
            {
                try { System.IO.File.Delete(path); }
                catch (System.IO.IOException) { }
            }
        }
    }

    private sealed class OneShotBeforeSaveInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private readonly Func<Task> _action;
        private int _fired;

        public OneShotBeforeSaveInterceptor(Func<Task> action) => _action = action;

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
                await _action();

            return result;
        }
    }
}
