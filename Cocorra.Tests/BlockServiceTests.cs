using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.BlockService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.Auth;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Repository.UserBlockRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class BlockServiceTests
{
    private readonly Mock<IUserBlockRepository> _blockRepoMock = new();
    private readonly Mock<UserManager<ApplicationUser>> _userManagerMock = TestIdentityHelper.CreateMockUserManager();
    private readonly Mock<IBlockedDevicesService> _blockedDevicesServiceMock = new();
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly BlockService _service;

    public BlockServiceTests()
    {
        _service = new BlockService(
            _blockRepoMock.Object,
            _userManagerMock.Object,
            _blockedDevicesServiceMock.Object,
            _eventTrackerMock.Object
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlockUserAsync_WhitespaceTarget_ReturnsBadRequest(string? target)
    {
        var result = await _service.BlockUserAsync(Guid.NewGuid(), target!);
        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("Target identifier is required.", result.Message);
    }

    [Fact]
    public async Task BlockUserAsync_SelfBlockByGuid_ReturnsBadRequest()
    {
        var userId = Guid.NewGuid();
        var result = await _service.BlockUserAsync(userId, userId.ToString());

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("You cannot block yourself.", result.Message);
    }

    [Fact]
    public async Task BlockUserAsync_SelfBlockByEmail_ReturnsBadRequest()
    {
        var userId = Guid.NewGuid();
        var email = "self@cocorra.com";
        var selfUser = new ApplicationUser { Id = userId, Email = email };
        _userManagerMock.Setup(m => m.FindByEmailAsync(email)).ReturnsAsync(selfUser);

        var result = await _service.BlockUserAsync(userId, email);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("You cannot block yourself.", result.Message);
    }

    [Fact]
    public async Task BlockUserAsync_TargetUserNotFound_ReturnsNotFound()
    {
        var userId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(targetId.ToString())).ReturnsAsync((ApplicationUser?)null);

        var result = await _service.BlockUserAsync(userId, targetId.ToString());

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Equal("Target user not found.", result.Message);
    }

    [Fact]
    public async Task BlockUserAsync_ValidTargetGuid_BlocksUserTracksEventAndPreservesRefreshToken()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var originalExpiry = new DateTime(2027, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        var targetUser = new ApplicationUser
        {
            Id = targetUserId,
            RefreshToken = "active_token",
            RefreshTokenExpiryTime = originalExpiry,
            SecurityStamp = "original_stamp",
            FcmToken = "fcm_token"
        };

        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync(targetUser);

        var result = await _service.BlockUserAsync(currentUserId, targetUserId.ToString());

        Assert.True(result.Succeeded);
        Assert.Equal("User blocked successfully.", result.Data);
        _blockRepoMock.Verify(r => r.BlockUserAsync(currentUserId, targetUserId), Times.Once);
        _eventTrackerMock.Verify(t => t.Track(
            EventTypes.UserBlocked,
            currentUserId,
            It.IsAny<object>()), Times.Once);

        Assert.Equal("active_token", targetUser.RefreshToken);
        Assert.Equal(originalExpiry, targetUser.RefreshTokenExpiryTime);
        Assert.Equal("original_stamp", targetUser.SecurityStamp);
        Assert.Equal("fcm_token", targetUser.FcmToken);
        _userManagerMock.Verify(m => m.UpdateAsync(It.IsAny<ApplicationUser>()), Times.Never);
    }

    [Fact]
    public async Task BlockUserAsync_ValidTargetEmail_BlocksUserAndPreservesRefreshToken()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var targetEmail = "friend@cocorra.com";
        var originalExpiry = new DateTime(2027, 2, 1, 8, 30, 0, DateTimeKind.Utc);
        var targetUser = new ApplicationUser
        {
            Id = targetUserId,
            Email = targetEmail,
            RefreshToken = "token",
            RefreshTokenExpiryTime = originalExpiry
        };

        _userManagerMock.Setup(m => m.FindByEmailAsync(targetEmail)).ReturnsAsync(targetUser);

        var result = await _service.BlockUserAsync(currentUserId, targetEmail);

        Assert.True(result.Succeeded);
        _blockRepoMock.Verify(r => r.BlockUserAsync(currentUserId, targetUserId), Times.Once);
        Assert.Equal("token", targetUser.RefreshToken);
        Assert.Equal(originalExpiry, targetUser.RefreshTokenExpiryTime);
        _userManagerMock.Verify(m => m.UpdateAsync(It.IsAny<ApplicationUser>()), Times.Never);
    }

    [Fact]
    public async Task BlockUserAsync_WhenBlockRepositoryThrows_PropagatesWithoutTrackingOrUpdatingTarget()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var originalExpiry = new DateTime(2027, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var targetUser = new ApplicationUser
        {
            Id = targetUserId,
            RefreshToken = "active_token",
            RefreshTokenExpiryTime = originalExpiry
        };

        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync(targetUser);
        _blockRepoMock
            .Setup(r => r.BlockUserAsync(currentUserId, targetUserId))
            .ThrowsAsync(new InvalidOperationException("Database unavailable"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.BlockUserAsync(currentUserId, targetUserId.ToString()));

        Assert.Equal("active_token", targetUser.RefreshToken);
        Assert.Equal(originalExpiry, targetUser.RefreshTokenExpiryTime);
        _eventTrackerMock.Verify(t => t.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);
        _userManagerMock.Verify(m => m.UpdateAsync(It.IsAny<ApplicationUser>()), Times.Never);
    }

    [Fact]
    public async Task BlockUserAsync_PersistedInDatabase_LeavesBlockedUserRefreshTokenIntactAndUsable()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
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

        using var provider = serviceCollection.BuildServiceProvider();
        using (var initScope = provider.CreateScope())
        {
            var initDb = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
            initDb.Database.EnsureCreated();
        }

        var originalExpiry = DateTime.UtcNow.AddDays(25);
        Guid blockerId;
        Guid blockedId;
        string originalStamp;
        const string refreshToken = "blocked-user-valid-refresh-token";

        using (var seedScope = provider.CreateScope())
        {
            var userManager = seedScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var blocker = new ApplicationUser
            {
                UserName = "blocker@cocorra.test",
                Email = "blocker@cocorra.test",
                EmailConfirmed = true,
                Status = UserStatus.Active
            };
            var blocked = new ApplicationUser
            {
                UserName = "blocked@cocorra.test",
                Email = "blocked@cocorra.test",
                EmailConfirmed = true,
                Status = UserStatus.Active,
                RefreshToken = refreshToken,
                RefreshTokenExpiryTime = originalExpiry,
                FcmToken = "blocked-fcm"
            };

            Assert.True((await userManager.CreateAsync(blocker, "Password1")).Succeeded);
            Assert.True((await userManager.CreateAsync(blocked, "Password1")).Succeeded);
            blockerId = blocker.Id;
            blockedId = blocked.Id;
            originalStamp = blocked.SecurityStamp!;
        }

        using (var blockScope = provider.CreateScope())
        {
            var db = blockScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userManager = blockScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var blockService = new BlockService(
                new UserBlockRepository(db),
                userManager,
                _blockedDevicesServiceMock.Object,
                _eventTrackerMock.Object);

            var first = await blockService.BlockUserAsync(blockerId, blockedId.ToString());
            var repeated = await blockService.BlockUserAsync(blockerId, blockedId.ToString());

            Assert.True(first.Succeeded);
            Assert.True(repeated.Succeeded);
        }

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var blockRows = await db.UserBlocks
                .AsNoTracking()
                .Where(ub => ub.BlockerId == blockerId && ub.BlockedId == blockedId)
                .ToListAsync();
            Assert.Single(blockRows);

            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == blockedId);
            Assert.Equal(refreshToken, persisted.RefreshToken);
            Assert.Equal(originalExpiry, persisted.RefreshTokenExpiryTime);
            Assert.Equal(originalStamp, persisted.SecurityStamp);
            Assert.Equal("blocked-fcm", persisted.FcmToken);
            Assert.Equal(UserStatus.Active, persisted.Status);
            Assert.Null(persisted.LockoutEnd);

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JWTSetting:securityKey"] = "VeryLongSecretKeyForTestingJwtTokens12345!#@$",
                    ["JWTSetting:ValidIssuer"] = "CocorraTestIssuer",
                    ["JWTSetting:ValidAudience"] = "CocorraTestAudience",
                    ["AppSettings:BaseUrl"] = "https://api.cocorra.test"
                })
                .Build();
            var otpCodes = new OtpCodeService(
                db,
                Options.Create(new OtpOptions { HmacKey = "test-only-otp-hmac-key-at-least-32-chars" }));
            var authServices = new AuthServices(
                verifyScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                verifyScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                config,
                Mock.Of<IUploadVoice>(),
                new InlineEmailQueue(Mock.Of<IEmailService>(), otpCodes),
                Mock.Of<IUploadImage>(),
                db,
                Mock.Of<IRoomRepository>(),
                Mock.Of<IEventTracker>(),
                Mock.Of<IBlockedDevicesService>(),
                new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
                otpCodes);

            var refreshResult = await authServices.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = refreshToken });
            Assert.True(refreshResult.Succeeded);
            Assert.Equal(HttpStatusCode.OK, refreshResult.StatusCode);
            Assert.NotNull(refreshResult.Data?.Token);
            Assert.NotNull(refreshResult.Data?.RefreshToken);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task UnblockUserAsync_WhitespaceTarget_ReturnsBadRequest(string? target)
    {
        var result = await _service.UnblockUserAsync(Guid.NewGuid(), target!);
        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task UnblockUserAsync_TargetNotFound_ReturnsNotFound()
    {
        var currentUserId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(targetId.ToString())).ReturnsAsync((ApplicationUser?)null);

        var result = await _service.UnblockUserAsync(currentUserId, targetId.ToString());

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
    }

    [Fact]
    public async Task UnblockUserAsync_ValidTarget_UnblocksSuccessfully()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var targetUser = new ApplicationUser { Id = targetUserId };
        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync(targetUser);

        var result = await _service.UnblockUserAsync(currentUserId, targetUserId.ToString());

        Assert.True(result.Succeeded);
        Assert.Equal("User unblocked successfully.", result.Data);
        _blockRepoMock.Verify(r => r.UnblockUserAsync(currentUserId, targetUserId), Times.Once);
    }
}
