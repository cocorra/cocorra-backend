using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AccountDeletion;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Storage;
using Cocorra.BLL.Services.SupportService;
using Cocorra.BLL.Services.Upload;
using Cocorra.BLL.Services.VoiceReviewService;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.DTOS.VoiceReviewDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Repository.SupportRepository;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class VoiceReviewServiceTests : IDisposable
{
    private const string LegacyV1ProtectorPurpose = "Cocorra.VoiceReview.Ref.v1";
    private const string CurrentProtectorPurpose = VoiceReviewService.ProtectorPurpose;

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;
    private readonly EphemeralDataProtectionProvider _dataProtectionProvider = new();
    private readonly IConfiguration _configuration;
    private readonly FakePrivateFileUrlIssuer _fileUrls = new();
    private readonly Mock<IUploadVoice> _uploadVoiceMock = new();
    private readonly Mock<IEmailService> _emailServiceMock = new();
    private readonly Mock<IPushNotificationService> _pushServiceMock = new();
    private readonly Mock<IBlockedDevicesRepository> _blockedDevicesRepoMock = new();
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly Mock<INotificationRepository> _notificationRepoMock = new();

    public VoiceReviewServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JWTSetting:securityKey"] = "TestVoiceReviewSigningKey_AtLeast32Chars_123456!",
                ["AppSettings:BaseUrl"] = "https://api.cocorra.test"
            })
            .Build();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        sc.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = false;
            options.Lockout.AllowedForNewUsers = false;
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
        string? voicePath,
        DateTime createdAtUtc,
        int age = 29,
        string? mbti = "INTJ",
        string? profilePicture = "avatars/secret.png",
        string? bio = "Private bio text",
        DateTime? voiceSubmittedAtUtc = null,
        string? refreshToken = null,
        string? fcmToken = null)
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
            ProfilePicturePath = profilePicture,
            Bio = bio,
            Status = status,
            VoiceVerificationPath = voicePath,
            VoiceVerificationSubmittedAtUtc = voiceSubmittedAtUtc,
            RefreshToken = refreshToken,
            FcmToken = fcmToken,
            CreatedAt = createdAtUtc
        };
        var created = await userManager.CreateAsync(user);
        Assert.True(created.Succeeded);
        var addedRole = await userManager.AddToRoleAsync(user, role);
        Assert.True(addedRole.Succeeded);
        return (await userManager.FindByIdAsync(user.Id.ToString()))!;
    }

    private (VoiceReviewService service, IServiceScope scope) CreateServiceScope(
        IDataProtectionProvider? providerOverride = null,
        FakePrivateFileUrlIssuer? fileUrlsOverride = null)
    {
        var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var userRepo = new UserRepository(db);
        var auditRepo = new AuditLogRepository(db);
        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        var auditLog = new AuditLogService(auditRepo, httpContextAccessor.Object, NullLogger<AuditLogService>.Instance);
        var fileUrls = fileUrlsOverride ?? _fileUrls;

        var adminService = new AdminService(
            userManager,
            _uploadVoiceMock.Object,
            _configuration,
            _emailServiceMock.Object,
            userRepo,
            _pushServiceMock.Object,
            _blockedDevicesRepoMock.Object,
            _eventTrackerMock.Object,
            db,
            _notificationRepoMock.Object,
            fileUrls,
            auditLog);

        var service = new VoiceReviewService(
            userRepo,
            adminService,
            fileUrls,
            auditLog,
            providerOverride ?? _dataProtectionProvider,
            _configuration);

        return (service, scope);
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
    public async Task GetPendingAsync_FiltersToPlainPendingWithVoiceOrdersOldestFirstClampsPagingAndLeaksNoPii()
    {
        var baseTime = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        var oldest = await SeedUserAsync(
            "SecretFirst",
            "SecretLast",
            "secret.applicant@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "voices/secret-oldest.m4a",
            baseTime,
            age: 37,
            mbti: "INFJ",
            profilePicture: "avatars/secret-avatar-88.jpg",
            bio: "Unique confidential applicant bio");

        var middle = await SeedUserAsync("Second", "User", "second@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/second.m4a", baseTime.AddMinutes(5));
        var newest = await SeedUserAsync("Third", "User", "third@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/third.m4a", baseTime.AddMinutes(10));

        await SeedUserAsync("Active", "User", "active@cocorra.test", UserStatus.Active, AppRoles.User, "voices/active.m4a", baseTime.AddMinutes(-5));
        await SeedUserAsync("ReRecord", "User", "rerecord@cocorra.test", UserStatus.ReRecord, AppRoles.User, "voices/rerecord.m4a", baseTime.AddMinutes(-4));
        await SeedUserAsync("Rejected", "User", "rejected@cocorra.test", UserStatus.Rejected, AppRoles.User, "voices/rejected.m4a", baseTime.AddMinutes(-3));
        await SeedUserAsync("NoVoice", "User", "novoice@cocorra.test", UserStatus.Pending, AppRoles.User, null, baseTime.AddMinutes(-2));
        await SeedUserAsync("ErrVoice", "User", "errvoice@cocorra.test", UserStatus.Pending, AppRoles.User, "Error:UploadFailed", baseTime.AddMinutes(-1));
        await SeedUserAsync("StaffMod", "User", "mod@cocorra.test", UserStatus.Pending, AppRoles.Moderator, "voices/mod.m4a", baseTime.AddMinutes(-6));
        await SeedUserAsync("StaffCoach", "User", "coach@cocorra.test", UserStatus.Pending, AppRoles.Coach, "voices/coach.m4a", baseTime.AddMinutes(-7));
        await SeedUserAsync("StaffRev", "User", "rev@cocorra.test", UserStatus.Pending, AppRoles.RecordReviewer, "voices/rev.m4a", baseTime.AddMinutes(-8));
        await SeedUserAsync("StaffAdmin", "User", "admin@cocorra.test", UserStatus.Pending, AppRoles.Admin, "voices/admin.m4a", baseTime.AddMinutes(-9));

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var clamped = await service.GetPendingAsync(pageNumber: 0, pageSize: 200);
            Assert.True(clamped.Succeeded);
            Assert.Equal(1, clamped.CurrentPage);
            Assert.Equal(50, clamped.PageSize);
            Assert.Equal(3, clamped.TotalCount);

            var items = clamped.Data!.ToList();
            Assert.Equal(3, items.Count);
            Assert.Equal(new[] { baseTime, baseTime.AddMinutes(5), baseTime.AddMinutes(10) }, items.Select(i => i.SubmittedAtUtc));
            Assert.All(items, i =>
            {
                Assert.Equal("Pending", i.Status);
                Assert.True(i.HasVoice);
                Assert.Matches(new Regex("^VR-[0-9A-F]{8}$"), i.ShortRef);
                Assert.False(Guid.TryParse(i.ReviewId, out _));
            });

            var firstJson = JsonSerializer.Serialize(items[0], new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var doc = JsonDocument.Parse(firstJson);
            var properties = doc.RootElement.EnumerateObject().ToList();
            var propertyNames = properties.Select(p => p.Name).OrderBy(n => n).ToArray();
            Assert.Equal(new[] { "hasVoice", "reviewId", "shortRef", "status", "submittedAtUtc" }, propertyNames);
            Assert.DoesNotContain(properties, p => p.Value.ValueKind == JsonValueKind.Number);
            Assert.DoesNotContain(properties, p =>
                p.Value.ValueKind == JsonValueKind.String
                && (string.Equals(p.Value.GetString(), "37", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Value.GetString(), "INFJ", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Value.GetString(), AppRoles.User, StringComparison.OrdinalIgnoreCase)));

            var forbiddenSubstrings = new[]
            {
                oldest.Id.ToString(),
                oldest.Id.ToString("N"),
                "SecretFirst",
                "SecretLast",
                "secret.applicant@cocorra.test",
                "secret-avatar-88",
                "Unique confidential applicant bio",
                "secret-oldest.m4a"
            };
            foreach (var secret in forbiddenSubstrings)
            {
                Assert.DoesNotContain(secret, firstJson, StringComparison.OrdinalIgnoreCase);
            }

            var page2 = await service.GetPendingAsync(pageNumber: 2, pageSize: 2);
            Assert.Equal(3, page2.TotalCount);
            var page2Item = Assert.Single(page2.Data!);
            Assert.Equal(newest.CreatedAt, page2Item.SubmittedAtUtc);
            Assert.Equal(items[2].ShortRef, page2Item.ShortRef);
            Assert.NotEqual(middle.Id.ToString(), page2Item.ReviewId);
        }
    }

    [Fact]
    public async Task ShortRef_IsStableAcrossCallsAndDataProtectorInstances()
    {
        await SeedUserAsync("Stable", "Ref", "stable@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/stable.m4a", DateTime.UtcNow);

        string shortRef1;
        string reviewId1;
        var (service1, scope1) = CreateServiceScope(new EphemeralDataProtectionProvider());
        using (scope1)
        {
            var item1 = Assert.Single((await service1.GetPendingAsync()).Data!);
            shortRef1 = item1.ShortRef;
            reviewId1 = item1.ReviewId;
        }

        string shortRef2;
        string reviewId2;
        var (service2, scope2) = CreateServiceScope(new EphemeralDataProtectionProvider());
        using (scope2)
        {
            var item2 = Assert.Single((await service2.GetPendingAsync()).Data!);
            shortRef2 = item2.ShortRef;
            reviewId2 = item2.ReviewId;
        }

        Assert.Matches(new Regex("^VR-[0-9A-F]{8}$"), shortRef1);
        Assert.Equal(shortRef1, shortRef2);
        Assert.NotEqual(reviewId1, reviewId2);
    }

    [Fact]
    public async Task InvalidTamperedWrongPurposeOrExpiredReviewId_Returns404OnVoiceUrlAndDecisionWithNoStateChange()
    {
        var user = await SeedUserAsync("Target", "Pending", "pending@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/p.m4a", DateTime.UtcNow);
        var originalStamp = user.SecurityStamp;

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var validReviewId = Assert.Single((await service.GetPendingAsync()).Data!).ReviewId;
            var tampered = validReviewId[..^1] + (validReviewId[^1] == 'A' ? 'B' : 'A');
            var fingerprint = VoiceReviewService.ComputeRecordingFingerprint(user.VoiceVerificationPath)!;
            var validPayload = VoiceReviewService.FormatReviewTokenPayload(user.Id, user.VoiceVerificationVersion, fingerprint);

            var expiredToken = _dataProtectionProvider
                .CreateProtector(CurrentProtectorPurpose)
                .ToTimeLimitedDataProtector()
                .Protect(validPayload, DateTimeOffset.UtcNow.AddMinutes(-5));

            var legacyV1Token = _dataProtectionProvider
                .CreateProtector(LegacyV1ProtectorPurpose)
                .ToTimeLimitedDataProtector()
                .Protect(user.Id.ToString("D"), TimeSpan.FromHours(1));

            var userOnlyV2Token = _dataProtectionProvider
                .CreateProtector(CurrentProtectorPurpose)
                .ToTimeLimitedDataProtector()
                .Protect(user.Id.ToString("D"), TimeSpan.FromHours(1));

            var malformedFingerprintToken = _dataProtectionProvider
                .CreateProtector(CurrentProtectorPurpose)
                .ToTimeLimitedDataProtector()
                .Protect($"{user.Id:D}|0|not-a-sha256-hex", TimeSpan.FromHours(1));

            var wrongPurposeToken = _dataProtectionProvider
                .CreateProtector("Cocorra.Different.Purpose")
                .ToTimeLimitedDataProtector()
                .Protect(validPayload, TimeSpan.FromHours(1));

            var invalidTokens = new[]
            {
                "",
                "   ",
                "garbage-not-base64",
                user.Id.ToString("D"),
                tampered,
                expiredToken,
                legacyV1Token,
                userOnlyV2Token,
                malformedFingerprintToken,
                wrongPurposeToken
            };

            foreach (var badToken in invalidTokens)
            {
                var urlResult = await service.GetVoiceUrlAsync(badToken);
                Assert.False(urlResult.Succeeded);
                Assert.Equal(HttpStatusCode.NotFound, urlResult.StatusCode);

                var decideResult = await service.DecideAsync(
                    badToken,
                    new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                    Guid.NewGuid());
                Assert.False(decideResult.Succeeded);
                Assert.Equal(HttpStatusCode.NotFound, decideResult.StatusCode);
            }
        }

        Assert.Empty(_fileUrls.Calls);
        var reloaded = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Pending, reloaded.Status);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Fact]
    public async Task GetVoiceUrlAsync_ValidPendingReviewId_IssuesPresignedUrl()
    {
        var user = await SeedUserAsync("Voice", "Owner", "voice@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/owner.m4a", DateTime.UtcNow);

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var item = Assert.Single((await service.GetPendingAsync()).Data!);
            var urlResult = await service.GetVoiceUrlAsync(item.ReviewId);

            Assert.True(urlResult.Succeeded);
            Assert.Equal(HttpStatusCode.OK, urlResult.StatusCode);
            Assert.Equal("signed:voices/owner.m4a", urlResult.Data!.Url);
            Assert.Equal(FakePrivateFileUrlIssuer.ExpiresAtUtc, urlResult.Data.ExpiresAtUtc);

            var call = Assert.Single(_fileUrls.Calls);
            Assert.Equal(PrivateFileKind.Voice, call.Kind);
            Assert.Equal("VoiceReview.VoiceUrl", call.Source);
            Assert.Equal(user.Id, Assert.Single(call.Files).TargetUserId);
        }
    }

    [Fact]
    public async Task DecideAsync_ActiveWithoutReason_ApprovesWithoutRotatingStampAndWritesSingleVoiceReviewAuditRow()
    {
        var reviewerId = Guid.NewGuid();
        var user = await SeedUserAsync("Approve", "Me", "approve@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/ok.m4a", DateTime.UtcNow);
        var originalStamp = user.SecurityStamp;

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var item = Assert.Single((await service.GetPendingAsync()).Data!);

            var overlongReason = await service.DecideAsync(
                item.ReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active, Reason = new string('a', 1001) },
                reviewerId);
            Assert.False(overlongReason.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, overlongReason.StatusCode);

            var result = await service.DecideAsync(
                item.ReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active, Reason = null },
                reviewerId);

            Assert.True(result.Succeeded);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Null(result.RevokedUserId);
        }

        var reloaded = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Active, reloaded.Status);
        Assert.Null(reloaded.VoiceVerificationPath);
        Assert.Equal(originalStamp, reloaded.SecurityStamp);

        var audits = await ReadAllAuditLogsAsync();
        var audit = Assert.Single(audits);
        Assert.Equal(AuditActions.VoiceReviewDecision, audit.Action);
        Assert.Equal(AuditCategories.VoiceReview, audit.Category);
        Assert.Equal(AuditEntityTypes.User, audit.EntityType);
        Assert.Equal(user.Id.ToString(), audit.EntityId);
        Assert.Equal(reviewerId, audit.ActorUserId);
        Assert.Equal(user.Id, audit.TargetUserId);
        Assert.Equal("Pending", audit.FromState);
        Assert.Equal("Active", audit.ToState);
        Assert.Null(audit.Reason);
    }

    [Theory]
    [InlineData(UserStatus.ReRecord, false)]
    [InlineData(UserStatus.Rejected, true)]
    public async Task DecideAsync_ReRecordOrRejected_ValidatesReasonWritesVoiceReviewAuditOnlyAndSetsRevokedIdForRejected(
        UserStatus decision,
        bool expectRevoked)
    {
        var reviewerId = Guid.NewGuid();
        var user = await SeedUserAsync("Target", decision.ToString(), $"{decision}@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/sample.m4a", DateTime.UtcNow);
        var originalStamp = user.SecurityStamp;

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var item = Assert.Single((await service.GetPendingAsync()).Data!);

            foreach (var badReason in new string?[] { null, "", "   ", "ab", new string('r', 1001) })
            {
                var bad = await service.DecideAsync(item.ReviewId, new VoiceReviewDecisionDto { Decision = decision, Reason = badReason }, reviewerId);
                Assert.False(bad.Succeeded);
                Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
                Assert.Null(bad.RevokedUserId);
            }

            Assert.Empty(await ReadAllAuditLogsAsync());
            Assert.Equal(UserStatus.Pending, (await ReloadUserAsync(user.Id)).Status);

            var ok = await service.DecideAsync(
                item.ReviewId,
                new VoiceReviewDecisionDto { Decision = decision, Reason = "  Background noise too loud  " },
                reviewerId);

            Assert.True(ok.Succeeded);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal(expectRevoked ? user.Id : (Guid?)null, ok.RevokedUserId);
        }

        var reloaded = await ReloadUserAsync(user.Id);
        Assert.Equal(decision, reloaded.Status);
        if (expectRevoked)
            Assert.NotEqual(originalStamp, reloaded.SecurityStamp);
        else
            Assert.Equal(originalStamp, reloaded.SecurityStamp);

        var audits = await ReadAllAuditLogsAsync();
        var audit = Assert.Single(audits);
        Assert.Equal(AuditActions.VoiceReviewDecision, audit.Action);
        Assert.Equal(AuditCategories.VoiceReview, audit.Category);
        Assert.Equal("Pending", audit.FromState);
        Assert.Equal(decision.ToString(), audit.ToState);
        Assert.Equal("Background noise too loud", audit.Reason);
    }

    [Theory]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.Banned)]
    public async Task DecideAsync_InvalidDecisionValue_Returns400AndWritesNothing(UserStatus invalidDecision)
    {
        var user = await SeedUserAsync("Bad", "Decision", "baddecision@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/b.m4a", DateTime.UtcNow);

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var item = Assert.Single((await service.GetPendingAsync()).Data!);
            var result = await service.DecideAsync(
                item.ReviewId,
                new VoiceReviewDecisionDto { Decision = invalidDecision, Reason = "Valid reason text" },
                Guid.NewGuid());

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        }

        Assert.Equal(UserStatus.Pending, (await ReloadUserAsync(user.Id)).Status);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Fact]
    public async Task DecideAsync_NonPendingTarget_Returns409ConflictAndWritesNoExtraAuditRow()
    {
        var user = await SeedUserAsync("Already", "Decided", "decided@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/d.m4a", DateTime.UtcNow);

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var item = Assert.Single((await service.GetPendingAsync()).Data!);

            var first = await service.DecideAsync(item.ReviewId, new VoiceReviewDecisionDto { Decision = UserStatus.Active }, Guid.NewGuid());
            Assert.True(first.Succeeded);

            var second = await service.DecideAsync(
                item.ReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Too late" },
                Guid.NewGuid());

            Assert.False(second.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
            Assert.Null(second.RevokedUserId);
        }

        Assert.Equal(UserStatus.Active, (await ReloadUserAsync(user.Id)).Status);
        var audit = Assert.Single(await ReadAllAuditLogsAsync());
        Assert.Equal("Active", audit.ToState);
    }

    [Theory]
    [InlineData("voice deletion")]
    [InlineData("in-app notification")]
    [InlineData("push")]
    public async Task DecideAsync_WhenAFollowUpStepFailsAfterTheDecisionIsSaved_StillAuditsRevokesAndRunsTheOtherSteps(string failingStep)
    {
        var user = await SeedUserAsync("Follow", "Up", "followup@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/followup.m4a", DateTime.UtcNow, fcmToken: "device-token");
        var failure = new InvalidOperationException($"{failingStep} is down");
        var deletion = _uploadVoiceMock.Setup(u => u.DeleteVoiceAsync("voices/followup.m4a", user.Id, It.IsAny<string>()));
        var notification = _notificationRepoMock.Setup(r => r.AddAsync(It.IsAny<Notification>()));
        var push = _pushServiceMock.Setup(p => p.SendPushNotificationAsync("device-token", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()));
        if (failingStep == "voice deletion") deletion.ThrowsAsync(failure); else deletion.Returns(Task.CompletedTask);
        if (failingStep == "in-app notification") notification.ThrowsAsync(failure); else notification.ReturnsAsync((Notification n) => n);
        if (failingStep == "push") push.ThrowsAsync(failure); else push.Returns(Task.CompletedTask);

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var item = Assert.Single((await service.GetPendingAsync()).Data!);
            var result = await service.DecideAsync(
                item.ReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Not a real voice" },
                Guid.NewGuid());

            Assert.True(result.Succeeded);
            Assert.Equal(user.Id, result.RevokedUserId);
        }

        Assert.Equal(UserStatus.Rejected, (await ReloadUserAsync(user.Id)).Status);
        Assert.Equal("Rejected", Assert.Single(await ReadAllAuditLogsAsync()).ToState);
        _uploadVoiceMock.Verify(u => u.DeleteVoiceAsync("voices/followup.m4a", user.Id, It.IsAny<string>()), Times.Once);
        _notificationRepoMock.Verify(r => r.AddAsync(It.IsAny<Notification>()), Times.Once);
        _pushServiceMock.Verify(p => p.SendPushNotificationAsync("device-token", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()), Times.Once);
    }

    [Fact]
    public async Task DecideAsync_WhenTheNotificationRowCannotBeSaved_TheAuditRowIsStillWritten()
    {
        var user = await SeedUserAsync("Broken", "Row", "brokenrow@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/brokenrow.m4a", DateTime.UtcNow);

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var realRepository = new NotificationRepository(db);
            _notificationRepoMock
                .Setup(r => r.AddAsync(It.IsAny<Notification>()))
                .Returns((Notification n) =>
                {
                    n.UserId = Guid.NewGuid();
                    return realRepository.AddAsync(n);
                });

            var item = Assert.Single((await service.GetPendingAsync()).Data!);
            var result = await service.DecideAsync(
                item.ReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());

            Assert.True(result.Succeeded);
        }

        Assert.Equal(UserStatus.Active, (await ReloadUserAsync(user.Id)).Status);
        Assert.Equal("Active", Assert.Single(await ReadAllAuditLogsAsync()).ToState);
    }

    [Fact]
    public async Task DecideAsync_TargetPromotedToStaffBeforeDecision_Returns403AndGetVoiceUrlReturns404()
    {
        var user = await SeedUserAsync("Promoted", "Staff", "promoted@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/staff.m4a", DateTime.UtcNow);

        string reviewId;
        var (service1, scope1) = CreateServiceScope();
        using (scope1)
        {
            reviewId = Assert.Single((await service1.GetPendingAsync()).Data!).ReviewId;
        }

        using (var roleScope = _services.CreateScope())
        {
            var um = roleScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var tracked = await um.FindByIdAsync(user.Id.ToString());
            await um.AddToRoleAsync(tracked!, AppRoles.Moderator);
        }

        var (service2, scope2) = CreateServiceScope();
        using (scope2)
        {
            var urlResult = await service2.GetVoiceUrlAsync(reviewId);
            Assert.False(urlResult.Succeeded);
            Assert.Equal(HttpStatusCode.NotFound, urlResult.StatusCode);

            var decideResult = await service2.DecideAsync(
                reviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Should be forbidden" },
                Guid.NewGuid());

            Assert.False(decideResult.Succeeded);
            Assert.Equal(HttpStatusCode.Forbidden, decideResult.StatusCode);
            Assert.Null(decideResult.RevokedUserId);
        }

        Assert.Equal(UserStatus.Pending, (await ReloadUserAsync(user.Id)).Status);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Fact]
    public async Task DecideAsync_ConcurrentDoubleDecisionOnSamePendingUser_ExactlyOneSucceedsAndWritesOneAuditRow()
    {
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"cocorra_vr_race_{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={tempDbPath}";

        try
        {
            var sc = new ServiceCollection();
            sc.AddLogging();
            sc.AddDbContext<AppDbContext>(options => options.UseSqlite(connectionString));
            sc.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
            {
                options.User.RequireUniqueEmail = false;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();

            await using var provider = sc.BuildServiceProvider();

            Guid targetUserId;
            using (var initScope = provider.CreateScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "race@cocorra.test",
                    Email = "race@cocorra.test",
                    FirstName = "Race",
                    LastName = "User",
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = "voices/race.m4a",
                    CreatedAt = DateTime.UtcNow
                };
                Assert.True((await um.CreateAsync(user)).Succeeded);
                Assert.True((await um.AddToRoleAsync(user, AppRoles.User)).Succeeded);
                targetUserId = user.Id;
            }

            var dpProvider = new EphemeralDataProtectionProvider();

            VoiceReviewService BuildService(IServiceScope scope)
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var userRepo = new UserRepository(db);
                var auditRepo = new AuditLogRepository(db);
                var auditLog = new AuditLogService(auditRepo, new Mock<IHttpContextAccessor>().Object, NullLogger<AuditLogService>.Instance);
                var fileUrls = new FakePrivateFileUrlIssuer();
                var adminService = new AdminService(
                    um,
                    new Mock<IUploadVoice>().Object,
                    _configuration,
                    new Mock<IEmailService>().Object,
                    userRepo,
                    new Mock<IPushNotificationService>().Object,
                    new Mock<IBlockedDevicesRepository>().Object,
                    new Mock<IEventTracker>().Object,
                    db,
                    new Mock<INotificationRepository>().Object,
                    fileUrls,
                    auditLog);
                return new VoiceReviewService(userRepo, adminService, fileUrls, auditLog, dpProvider, _configuration);
            }

            string reviewId;
            using (var qScope = provider.CreateScope())
            {
                var qSvc = BuildService(qScope);
                reviewId = Assert.Single((await qSvc.GetPendingAsync()).Data!).ReviewId;
            }

            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<VoiceReviewDecisionResponse> RunDecisionAsync(UserStatus decision, string? reason)
            {
                using var runScope = provider.CreateScope();
                var svc = BuildService(runScope);
                await startGate.Task;
                return await svc.DecideAsync(reviewId, new VoiceReviewDecisionDto { Decision = decision, Reason = reason }, Guid.NewGuid());
            }

            var task1 = Task.Run(() => RunDecisionAsync(UserStatus.ReRecord, "Unclear audio clip"));
            var task2 = Task.Run(() => RunDecisionAsync(UserStatus.Rejected, "Voice mismatch detected"));
            startGate.SetResult();

            var results = await Task.WhenAll(task1, task2);

            Assert.Equal(1, results.Count(r => r.Succeeded));
            var failed = Assert.Single(results, r => !r.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);

            using (var verifyScope = provider.CreateScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var finalUser = await db.Users.AsNoTracking().SingleAsync(u => u.Id == targetUserId);
                Assert.NotEqual(UserStatus.Pending, finalUser.Status);

                var auditRows = await db.AuditLogs.AsNoTracking().ToListAsync();
                var singleAudit = Assert.Single(auditRows);
                Assert.Equal(AuditActions.VoiceReviewDecision, singleAudit.Action);
                Assert.Equal(finalUser.Status.ToString(), singleAudit.ToState);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDbPath)) File.Delete(tempDbPath);
            if (File.Exists(tempDbPath + "-wal")) File.Delete(tempDbPath + "-wal");
            if (File.Exists(tempDbPath + "-shm")) File.Delete(tempDbPath + "-shm");
        }
    }

    [Theory]
    [InlineData(UserStatus.Active)]
    [InlineData(UserStatus.Rejected)]
    [InlineData(UserStatus.ReRecord)]
    public async Task DecideAsync_OptimisticConcurrencyFailure_Returns409AndDoesNotDeleteVoiceOrWriteAudit(
        UserStatus decision)
    {
        var user = await SeedUserAsync(
            "Concurrent",
            "Target",
            $"concurrent-{decision}@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/keep-me.m4a",
            DateTime.UtcNow);

        var uploadVoiceMock = new Mock<IUploadVoice>();
        var auditLogMock = new Mock<IAuditLogService>();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var userRepo = new UserRepository(db);

        var targetSnapshot = await userRepo.GetVoiceReviewTargetAsync(user.Id);
        Assert.NotNull(targetSnapshot);

        await using (var otherScope = _services.CreateAsyncScope())
        {
            var otherDb = otherScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await otherDb.Users
                .Where(u => u.Id == user.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));
        }

        var adminService = new AdminService(
            userManager,
            uploadVoiceMock.Object,
            _configuration,
            _emailServiceMock.Object,
            userRepo,
            _pushServiceMock.Object,
            _blockedDevicesRepoMock.Object,
            _eventTrackerMock.Object,
            db,
            _notificationRepoMock.Object,
            _fileUrls,
            auditLogMock.Object);

        var transition = await adminService.ApplyVoiceReviewTransitionAsync(targetSnapshot!, decision, Guid.NewGuid());

        Assert.False(transition.Succeeded);
        Assert.True(transition.IsConcurrencyConflict);
        uploadVoiceMock.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
        auditLogMock.Verify(a => a.RecordAsync(It.IsAny<AuditEntry>()), Times.Never);

        var reloaded = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Pending, reloaded.Status);
        Assert.Equal("Uploads/Voices/keep-me.m4a", reloaded.VoiceVerificationPath);
    }

    [Fact]
    public async Task StaleReviewId_AfterReRecordAndReplacementUpload_BlocksPlaybackAndDecisionsUntilReloaded()
    {
        var user = await SeedUserAsync(
            "Replaced",
            "Applicant",
            "replaced@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/version-1.m4a",
            DateTime.UtcNow);

        string oldReviewId;
        var (svc1, scope1) = CreateServiceScope();
        using (scope1)
        {
            var item = Assert.Single((await svc1.GetPendingAsync()).Data!);
            oldReviewId = item.ReviewId;

            var reRecordResult = await svc1.DecideAsync(
                oldReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.ReRecord, Reason = "Audio too quiet" },
                Guid.NewGuid());
            Assert.True(reRecordResult.Succeeded);

            var whileReRecordUrl = await svc1.GetVoiceUrlAsync(oldReviewId);
            Assert.False(whileReRecordUrl.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, whileReRecordUrl.StatusCode);
            Assert.Empty(_fileUrls.Calls);
        }

        var reUploadMock = new Mock<IUploadVoice>();
        reUploadMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/version-2.m4a");
        using (var reRecordScope = _services.CreateScope())
        {
            var authService = CreateAuthService(reRecordScope.ServiceProvider, reUploadMock.Object);
            var reUploadResult = await authService.ReRecordVoiceAsync(user.Email!, Mock.Of<IFormFile>());
            Assert.True(reUploadResult.Succeeded, reUploadResult.Message);
        }

        var afterReplacement = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Pending, afterReplacement.Status);
        Assert.Equal("Uploads/Voices/version-2.m4a", afterReplacement.VoiceVerificationPath);
        Assert.True(afterReplacement.VoiceVerificationVersion > user.VoiceVerificationVersion);

        var (svc2, scope2) = CreateServiceScope();
        using (scope2)
        {
            var staleUrl = await svc2.GetVoiceUrlAsync(oldReviewId);
            Assert.False(staleUrl.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleUrl.StatusCode);
            Assert.Equal(ErrorCodes.Conflict, staleUrl.ErrorCode);
            Assert.Empty(_fileUrls.Calls);

            var staleApprove = await svc2.DecideAsync(
                oldReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());
            Assert.False(staleApprove.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleApprove.StatusCode);
            Assert.Null(staleApprove.RevokedUserId);

            var staleReject = await svc2.DecideAsync(
                oldReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Stale rejection" },
                Guid.NewGuid());
            Assert.False(staleReject.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleReject.StatusCode);
            Assert.Null(staleReject.RevokedUserId);

            var stillPending = await ReloadUserAsync(user.Id);
            Assert.Equal(UserStatus.Pending, stillPending.Status);
            Assert.Equal("Uploads/Voices/version-2.m4a", stillPending.VoiceVerificationPath);
            Assert.Single(await ReadAllAuditLogsAsync());

            var refreshedItem = Assert.Single((await svc2.GetPendingAsync()).Data!);
            Assert.NotEqual(oldReviewId, refreshedItem.ReviewId);

            var freshUrl = await svc2.GetVoiceUrlAsync(refreshedItem.ReviewId);
            Assert.True(freshUrl.Succeeded);
            Assert.Equal("signed:Uploads/Voices/version-2.m4a", freshUrl.Data!.Url);

            var freshApprove = await svc2.DecideAsync(
                refreshedItem.ReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());
            Assert.True(freshApprove.Succeeded);
        }

        var approved = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Active, approved.Status);
        Assert.Null(approved.VoiceVerificationPath);
        Assert.Equal(2, (await ReadAllAuditLogsAsync()).Count);
    }

    [Fact]
    public async Task StaleReviewId_EvenWhenReRecordReusesExactSamePath_IsRejectedByVoiceVersionBump()
    {
        const string reusedPath = "Uploads/Voices/reused-key.m4a";
        var user = await SeedUserAsync(
            "SamePath",
            "User",
            "samepath@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            reusedPath,
            DateTime.UtcNow);

        string oldReviewId;
        var (svc1, scope1) = CreateServiceScope();
        using (scope1)
        {
            oldReviewId = Assert.Single((await svc1.GetPendingAsync()).Data!).ReviewId;
            var sentBack = await svc1.DecideAsync(
                oldReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.ReRecord, Reason = "Try again" },
                Guid.NewGuid());
            Assert.True(sentBack.Succeeded);
        }

        var samePathUploadMock = new Mock<IUploadVoice>();
        samePathUploadMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync(reusedPath);
        using (var reRecordScope = _services.CreateScope())
        {
            var authService = CreateAuthService(reRecordScope.ServiceProvider, samePathUploadMock.Object);
            Assert.True((await authService.ReRecordVoiceAsync(user.Email!, Mock.Of<IFormFile>())).Succeeded);
        }

        var (svc2, scope2) = CreateServiceScope();
        using (scope2)
        {
            var staleUrl = await svc2.GetVoiceUrlAsync(oldReviewId);
            Assert.False(staleUrl.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleUrl.StatusCode);
            Assert.Empty(_fileUrls.Calls);

            var staleDecision = await svc2.DecideAsync(
                oldReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());
            Assert.False(staleDecision.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleDecision.StatusCode);
        }

        var persisted = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Pending, persisted.Status);
        Assert.Equal(reusedPath, persisted.VoiceVerificationPath);
    }

    [Fact]
    public async Task InPlaceVoicePathReplacementWithoutBumpingVersionOrStamp_IsAtomicallyBlockedForPlaybackAndDecision()
    {
        var user = await SeedUserAsync(
            "InPlace",
            "Swap",
            "inplace@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/original.m4a",
            DateTime.UtcNow);

        string oldReviewId;
        VoiceReviewTarget staleTargetSnapshot;
        var (svc1, scope1) = CreateServiceScope();
        using (scope1)
        {
            oldReviewId = Assert.Single((await svc1.GetPendingAsync()).Data!).ReviewId;
            var repo = new UserRepository(scope1.ServiceProvider.GetRequiredService<AppDbContext>());
            staleTargetSnapshot = (await repo.GetVoiceReviewTargetAsync(user.Id))!;
        }

        using (var swapScope = _services.CreateScope())
        {
            var db = swapScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Users
                .Where(u => u.Id == user.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.VoiceVerificationPath, "Uploads/Voices/swapped.m4a"));
        }

        var (svc2, scope2) = CreateServiceScope();
        using (scope2)
        {
            var staleUrl = await svc2.GetVoiceUrlAsync(oldReviewId);
            Assert.False(staleUrl.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleUrl.StatusCode);
            Assert.Empty(_fileUrls.Calls);

            var staleDecision = await svc2.DecideAsync(
                oldReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());
            Assert.False(staleDecision.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleDecision.StatusCode);

            // Even if a request already read the target snapshot before the swap (TOCTOU race),
            // the atomic SQL WHERE predicate still rejects the transition with zero side effects.
            var db = scope2.ServiceProvider.GetRequiredService<AppDbContext>();
            var um = scope2.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var uploadMock = new Mock<IUploadVoice>();
            var adminSvc = new AdminService(
                um,
                uploadMock.Object,
                _configuration,
                _emailServiceMock.Object,
                new UserRepository(db),
                _pushServiceMock.Object,
                _blockedDevicesRepoMock.Object,
                _eventTrackerMock.Object,
                db,
                _notificationRepoMock.Object,
                _fileUrls);

            var raceOutcome = await adminSvc.ApplyVoiceReviewTransitionAsync(staleTargetSnapshot, UserStatus.Active, Guid.NewGuid());
            Assert.False(raceOutcome.Succeeded);
            Assert.True(raceOutcome.IsConcurrencyConflict);
            uploadMock.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
        }

        var persisted = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Pending, persisted.Status);
        Assert.Equal("Uploads/Voices/swapped.m4a", persisted.VoiceVerificationPath);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Fact]
    public async Task AtomicDecisionGuard_TargetPromotedToProtectedRoleBetweenReadAndWrite_Returns403WithZeroSideEffects()
    {
        var user = await SeedUserAsync(
            "Race",
            "Promoted",
            "racepromoted@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/race-promoted.m4a",
            DateTime.UtcNow);

        VoiceReviewTarget staleTargetSnapshot;
        using (var readScope = _services.CreateScope())
        {
            var repo = new UserRepository(readScope.ServiceProvider.GetRequiredService<AppDbContext>());
            staleTargetSnapshot = (await repo.GetVoiceReviewTargetAsync(user.Id))!;
        }

        // Insert Moderator role directly without changing ConcurrencyStamp to prove the SQL NOT EXISTS guard itself blocks it.
        using (var promoteScope = _services.CreateScope())
        {
            var db = promoteScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var modRoleId = await db.Roles.Where(r => r.Name == AppRoles.Moderator).Select(r => r.Id).SingleAsync();
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = modRoleId });
            await db.SaveChangesAsync();
        }

        using (var writeScope = _services.CreateScope())
        {
            var db = writeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var um = writeScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var uploadMock = new Mock<IUploadVoice>();
            var adminSvc = new AdminService(
                um,
                uploadMock.Object,
                _configuration,
                _emailServiceMock.Object,
                new UserRepository(db),
                _pushServiceMock.Object,
                _blockedDevicesRepoMock.Object,
                _eventTrackerMock.Object,
                db,
                _notificationRepoMock.Object,
                _fileUrls);

            var outcome = await adminSvc.ApplyVoiceReviewTransitionAsync(staleTargetSnapshot, UserStatus.Rejected, Guid.NewGuid());
            Assert.False(outcome.Succeeded);
            Assert.True(outcome.IsProtectedTarget);
            uploadMock.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
        }

        var persisted = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Pending, persisted.Status);
        Assert.Equal("Uploads/Voices/race-promoted.m4a", persisted.VoiceVerificationPath);
    }

    [Fact]
    public async Task ReRecordListingToken_WithoutVoice_CannotAuthorizePlaybackOrDecisionEvenAfterLaterReUpload()
    {
        var user = await SeedUserAsync(
            "NoVoice",
            "ReRecord",
            "novoice-rr@cocorra.test",
            UserStatus.ReRecord,
            AppRoles.User,
            voicePath: null,
            DateTime.UtcNow);

        string noVoiceReviewId;
        var (svc1, scope1) = CreateServiceScope();
        using (scope1)
        {
            var list = await svc1.GetPendingAsync(1, 20, new AccountFilters { IncludeReRecord = true }, callerIsAdmin: true);
            var item = Assert.Single(list.Data!);
            Assert.Equal("ReRecord", item.Status);
            Assert.False(item.HasVoice);
            noVoiceReviewId = item.ReviewId;

            var urlResult = await svc1.GetVoiceUrlAsync(noVoiceReviewId);
            Assert.False(urlResult.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, urlResult.StatusCode);
        }

        var uploadMock = new Mock<IUploadVoice>();
        uploadMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/fresh.m4a");
        using (var reRecordScope = _services.CreateScope())
        {
            var auth = CreateAuthService(reRecordScope.ServiceProvider, uploadMock.Object);
            Assert.True((await auth.ReRecordVoiceAsync(user.Email!, Mock.Of<IFormFile>())).Succeeded);
        }

        var (svc2, scope2) = CreateServiceScope();
        using (scope2)
        {
            var staleUrl = await svc2.GetVoiceUrlAsync(noVoiceReviewId);
            Assert.False(staleUrl.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleUrl.StatusCode);
            Assert.Empty(_fileUrls.Calls);

            var staleDecide = await svc2.DecideAsync(
                noVoiceReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());
            Assert.False(staleDecide.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, staleDecide.StatusCode);
        }

        var persisted = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Pending, persisted.Status);
        Assert.Equal("Uploads/Voices/fresh.m4a", persisted.VoiceVerificationPath);
    }

    [Fact]
    public async Task PendingUserTokenRefresh_DoesNotInvalidateReviewIdWhenRecordingIsUnchanged()
    {
        var user = await SeedUserAsync(
            "Session",
            "Refresh",
            "refresh@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/unchanged.m4a",
            DateTime.UtcNow);

        string reviewId;
        var (svc1, scope1) = CreateServiceScope();
        using (scope1)
        {
            reviewId = Assert.Single((await svc1.GetPendingAsync()).Data!).ReviewId;
        }

        using (var refreshScope = _services.CreateScope())
        {
            var um = refreshScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var tracked = (await um.FindByIdAsync(user.Id.ToString()))!;
            tracked.RefreshToken = "new-refresh-token";
            tracked.RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(30);
            Assert.True((await um.UpdateAsync(tracked)).Succeeded);
        }

        var (svc2, scope2) = CreateServiceScope();
        using (scope2)
        {
            var url = await svc2.GetVoiceUrlAsync(reviewId);
            Assert.True(url.Succeeded);
            Assert.Equal("signed:Uploads/Voices/unchanged.m4a", url.Data!.Url);

            var decide = await svc2.DecideAsync(
                reviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());
            Assert.True(decide.Succeeded);
        }

        Assert.Equal(UserStatus.Active, (await ReloadUserAsync(user.Id)).Status);
    }

    [Fact]
    public async Task DecideAsync_SelfReview_Returns400AndLeavesStateAndAuditUntouched()
    {
        var user = await SeedUserAsync(
            "Self",
            "Reviewer",
            "self@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/self.m4a",
            DateTime.UtcNow);

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var item = Assert.Single((await service.GetPendingAsync()).Data!);
            var result = await service.DecideAsync(
                item.ReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                actorUserId: user.Id);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Null(result.RevokedUserId);
        }

        Assert.Equal(UserStatus.Pending, (await ReloadUserAsync(user.Id)).Status);
        Assert.Empty(await ReadAllAuditLogsAsync());
    }

    [Fact]
    public async Task GetPendingAsync_NonAdminReviewer_DeniesIdentifyingNameEmailAndPartialFiltersAndAllowsExactShortRefOnly()
    {
        var baseTime = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        var first = await SeedUserAsync("First", "Applicant", "first.app@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/1.m4a", baseTime);
        var second = await SeedUserAsync("SecretName", "HiddenLast", "hidden.email@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/2.m4a", baseTime.AddMinutes(5));
        var protectedPending = await SeedUserAsync("Protected", "Mod", "protected.mod@cocorra.test", UserStatus.Pending, AppRoles.Moderator, "voices/mod.m4a", baseTime.AddMinutes(10));
        await SeedUserAsync("Already", "Active", "already.active@cocorra.test", UserStatus.Active, AppRoles.User, "voices/active.m4a", baseTime.AddMinutes(15));

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var all = await service.GetPendingAsync(pageNumber: 1, pageSize: 20, filters: null, callerIsAdmin: false);
            Assert.Equal(2, all.TotalCount);
            var secondShortRef = all.Data!.Last().ShortRef;

            var forbiddenQueries = new[]
            {
                "SecretName",
                "HiddenLast",
                "SecretName HiddenLast",
                "hidden.email@cocorra.test",
                "hidden",
                "a",
                "%",
                "_",
                secondShortRef[..7],
                secondShortRef + "A",
                secondShortRef[3..],
                "VR-ZZZZZZZZ",
                $"{secondShortRef} SecretName"
            };

            foreach (var badSearch in forbiddenQueries)
            {
                var denied = await service.GetPendingAsync(
                    pageNumber: 1,
                    pageSize: 20,
                    filters: new AccountFilters { Search = badSearch },
                    callerIsAdmin: false);

                Assert.False(denied.Succeeded, $"Expected non-Admin search '{badSearch}' to be denied.");
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Equal(ErrorCodes.Forbidden, denied.ErrorCode);
                Assert.Empty(denied.Data!);
                Assert.Equal(0, denied.TotalCount);
            }

            // Whitespace-only search is treated as unfiltered.
            var whitespace = await service.GetPendingAsync(
                pageNumber: 1,
                pageSize: 20,
                filters: new AccountFilters { Search = "   " },
                callerIsAdmin: false);
            Assert.True(whitespace.Succeeded);
            Assert.Equal(2, whitespace.TotalCount);

            // Exact shortRef match works case-insensitively and across pages (pageSize: 1 finds the 2nd item).
            var byShortRef = await service.GetPendingAsync(
                pageNumber: 1,
                pageSize: 1,
                filters: new AccountFilters { Search = $"  {secondShortRef.ToLowerInvariant()}  " },
                callerIsAdmin: false);
            Assert.True(byShortRef.Succeeded);
            Assert.Equal(1, byShortRef.TotalCount);
            var found = Assert.Single(byShortRef.Data!);
            Assert.Equal(secondShortRef, found.ShortRef);
            Assert.Equal(second.CreatedAt, found.SubmittedAtUtc);

            // Non-matching exact shortRef returns empty 200 without leaking protected or active accounts.
            var missingRef = await service.GetPendingAsync(
                pageNumber: 1,
                pageSize: 20,
                filters: new AccountFilters { Search = "VR-00000000" },
                callerIsAdmin: false);
            Assert.True(missingRef.Succeeded);
            Assert.Equal(0, missingRef.TotalCount);
            Assert.Empty(missingRef.Data!);

            // Admin retains web name/email search AND exact shortRef search.
            var adminByName = await service.GetPendingAsync(
                pageNumber: 1,
                pageSize: 20,
                filters: new AccountFilters { Search = "SecretName" },
                callerIsAdmin: true);
            Assert.True(adminByName.Succeeded);
            Assert.Equal(secondShortRef, Assert.Single(adminByName.Data!).ShortRef);

            var adminByEmail = await service.GetPendingAsync(
                pageNumber: 1,
                pageSize: 20,
                filters: new AccountFilters { Search = "hidden.email@cocorra.test" },
                callerIsAdmin: true);
            Assert.True(adminByEmail.Succeeded);
            Assert.Equal(secondShortRef, Assert.Single(adminByEmail.Data!).ShortRef);

            var adminByShortRef = await service.GetPendingAsync(
                pageNumber: 1,
                pageSize: 20,
                filters: new AccountFilters { Search = secondShortRef },
                callerIsAdmin: true);
            Assert.True(adminByShortRef.Succeeded);
            Assert.Equal(secondShortRef, Assert.Single(adminByShortRef.Data!).ShortRef);

            // Repository layer itself denies identifying name search when allowAdminFilters is false.
            var repo = new UserRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            var repoDenied = await repo.GetPendingVoiceReviewsAsync(1, 20, new AccountFilters { Search = "SecretName" }, allowAdminFilters: false);
            Assert.Equal(0, repoDenied.TotalCount);
            Assert.Empty(repoDenied.Items);

            // Admin search still never returns protected staff accounts.
            var adminProtectedSearch = await service.GetPendingAsync(
                pageNumber: 1,
                pageSize: 20,
                filters: new AccountFilters { Search = protectedPending.FirstName },
                callerIsAdmin: true);
            Assert.True(adminProtectedSearch.Succeeded);
            Assert.Equal(0, adminProtectedSearch.TotalCount);
            Assert.NotEqual(first.CreatedAt, found.SubmittedAtUtc);
        }
    }

    [Fact]
    public async Task GetPendingAsync_ShortRefSearch_ExecutesIdOnlySqlScanAndNarrowDetailProjection()
    {
        var sqlCapture = new SqlSelectCaptureInterceptor();
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(options => options.UseSqlite(conn).AddInterceptors(sqlCapture));
        sc.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options => options.User.RequireUniqueEmail = false)
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders();

        await using var provider = sc.BuildServiceProvider();
        var baseTime = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        Guid targetId;
        using (var initScope = provider.CreateScope())
        {
            var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureCreatedAsync();
            var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            foreach (var role in AppRoles.All)
                await rm.CreateAsync(new IdentityRole<Guid>(role));

            var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var seeded = new[]
            {
                ("Alpha", "One", "alpha@cocorra.test", "Uploads/Voices/alpha.m4a", baseTime),
                ("Target", "Secret", "target.secret@cocorra.test", "Uploads/Voices/target.m4a", baseTime.AddMinutes(1)),
                ("Gamma", "Three", "gamma@cocorra.test", "Uploads/Voices/gamma.m4a", baseTime.AddMinutes(2))
            };
            targetId = Guid.Empty;
            foreach (var (first, last, email, voicePath, submittedAt) in seeded)
            {
                var u = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = email,
                    Email = email,
                    FirstName = first,
                    LastName = last,
                    Bio = "Sensitive bio",
                    ProfilePicturePath = "avatars/private.png",
                    RefreshToken = "secret-rt",
                    FcmToken = "secret-fcm",
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = voicePath,
                    VoiceVerificationVersion = 2,
                    VoiceVerificationSubmittedAtUtc = submittedAt,
                    CreatedAt = submittedAt
                };
                Assert.True((await um.CreateAsync(u, "Password123!")).Succeeded);
                Assert.True((await um.AddToRoleAsync(u, AppRoles.User)).Succeeded);
                if (email == "target.secret@cocorra.test")
                    targetId = u.Id;
            }
        }

        VoiceReviewService BuildService(IServiceScope scope)
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userRepo = new UserRepository(db);
            return new VoiceReviewService(
                userRepo,
                Mock.Of<IAdminService>(),
                _fileUrls,
                Mock.Of<IAuditLogService>(),
                _dataProtectionProvider,
                _configuration);
        }

        string targetShortRef;
        using (var listScope = provider.CreateScope())
        {
            var listed = (await BuildService(listScope).GetPendingAsync(1, 20)).Data!.ToList();
            Assert.Equal(3, listed.Count);
            targetShortRef = listed[1].ShortRef;
        }

        var wideOrPiiColumns = new[]
        {
            "FirstName", "LastName", "Email", "Bio", "PasswordHash",
            "ProfilePicturePath", "RefreshToken", "FcmToken"
        };

        using (var matchScope = provider.CreateScope())
        {
            sqlCapture.Clear();
            var matchResult = await BuildService(matchScope).GetPendingAsync(
                1,
                20,
                new AccountFilters { Search = targetShortRef },
                callerIsAdmin: false);

            Assert.True(matchResult.Succeeded);
            Assert.Equal(1, matchResult.TotalCount);
            Assert.Equal(targetShortRef, Assert.Single(matchResult.Data!).ShortRef);

            var userSelects = sqlCapture.GetAspNetUsersSelectClauses();
            Assert.Equal(2, userSelects.Count);

            // First query scans only Id so HMAC matching avoids materializing full user rows.
            Assert.Contains("\"Id\"", userSelects[0], StringComparison.Ordinal);
            foreach (var forbiddenCol in wideOrPiiColumns.Concat(new[] { "VoiceVerificationPath", "VoiceVerificationSubmittedAtUtc", "VoiceVerificationVersion" }))
            {
                Assert.DoesNotContain(forbiddenCol, userSelects[0], StringComparison.OrdinalIgnoreCase);
            }

            // Second query loads narrow review columns only for the matched Id, never PII columns.
            Assert.Contains("VoiceVerificationPath", userSelects[1], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("VoiceVerificationVersion", userSelects[1], StringComparison.OrdinalIgnoreCase);
            foreach (var piiCol in wideOrPiiColumns)
            {
                Assert.DoesNotContain(piiCol, userSelects[1], StringComparison.OrdinalIgnoreCase);
            }
            Assert.Contains(targetId.ToString(), sqlCapture.GetAspNetUsersCommands()[1].ParameterValues, StringComparer.OrdinalIgnoreCase);
        }

        using (var missScope = provider.CreateScope())
        {
            sqlCapture.Clear();
            var missNonAdmin = await BuildService(missScope).GetPendingAsync(
                1,
                20,
                new AccountFilters { Search = "VR-00000000" },
                callerIsAdmin: false);

            Assert.True(missNonAdmin.Succeeded);
            Assert.Equal(0, missNonAdmin.TotalCount);
            Assert.Empty(missNonAdmin.Data!);

            var missSelects = sqlCapture.GetAspNetUsersSelectClauses();
            var singleIdScan = Assert.Single(missSelects);
            Assert.Contains("\"Id\"", singleIdScan, StringComparison.Ordinal);
            Assert.DoesNotContain("VoiceVerificationPath", singleIdScan, StringComparison.OrdinalIgnoreCase);
        }

        using (var adminMissScope = provider.CreateScope())
        {
            sqlCapture.Clear();
            var missAdmin = await BuildService(adminMissScope).GetPendingAsync(
                1,
                20,
                new AccountFilters { Search = "VR-00000000" },
                callerIsAdmin: true);

            Assert.True(missAdmin.Succeeded);
            Assert.Equal(0, missAdmin.TotalCount);
            Assert.Empty(missAdmin.Data!);

            var adminSelects = sqlCapture.GetAspNetUsersSelectClauses();
            Assert.True(adminSelects.Count >= 2);
            Assert.Contains("\"Id\"", adminSelects[0], StringComparison.Ordinal);
            Assert.DoesNotContain("Email", adminSelects[0], StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task GetPendingAsync_NonAdminReviewer_NeverSeesReRecordOrNonPendingAccountsAtServiceAndRepositoryLayers()
    {
        var baseTime = new DateTime(2026, 6, 15, 8, 0, 0, DateTimeKind.Utc);
        var zPending = await SeedUserAsync("Zara", "Oldest", "zara@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/zara.m4a", baseTime, voiceSubmittedAtUtc: baseTime);
        await SeedUserAsync("Aaron", "Newest", "aaron@cocorra.test", UserStatus.Pending, AppRoles.User, "voices/aaron.m4a", baseTime.AddMinutes(5), voiceSubmittedAtUtc: baseTime.AddMinutes(5));
        var reRecord = await SeedUserAsync("ReRec", "Hidden", "rerec@cocorra.test", UserStatus.ReRecord, AppRoles.User, null, baseTime.AddMinutes(1), voiceSubmittedAtUtc: baseTime.AddMinutes(1));

        var (service, scope) = CreateServiceScope();
        using (scope)
        {
            var adminAll = await service.GetPendingAsync(1, 20, new AccountFilters { IncludeReRecord = true }, callerIsAdmin: true);
            Assert.True(adminAll.Succeeded);
            Assert.Equal(3, adminAll.TotalCount);
            var reRecordShortRef = Assert.Single(adminAll.Data!, i => i.Status == "ReRecord").ShortRef;

            var forbiddenFilters = new[]
            {
                new AccountFilters { Status = UserStatus.ReRecord },
                new AccountFilters { Status = UserStatus.ReRecord, IncludeReRecord = true },
                new AccountFilters { Status = UserStatus.ReRecord, Search = reRecordShortRef },
                new AccountFilters { Status = UserStatus.Active },
                new AccountFilters { Status = UserStatus.Banned },
                new AccountFilters { Status = UserStatus.Rejected },
                new AccountFilters { Status = UserStatus.Deleted },
                new AccountFilters { Status = (UserStatus)99 }
            };

            foreach (var badFilter in forbiddenFilters)
            {
                var denied = await service.GetPendingAsync(1, 20, badFilter, callerIsAdmin: false);
                Assert.False(denied.Succeeded);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Equal(ErrorCodes.Forbidden, denied.ErrorCode);
                Assert.Empty(denied.Data!);
                Assert.Equal(0, denied.TotalCount);
            }

            var ignoredReRecord = await service.GetPendingAsync(1, 20, new AccountFilters { IncludeReRecord = true }, callerIsAdmin: false);
            Assert.True(ignoredReRecord.Succeeded);
            Assert.Equal(2, ignoredReRecord.TotalCount);
            Assert.All(ignoredReRecord.Data!, i => Assert.Equal("Pending", i.Status));

            var hiddenByShortRef = await service.GetPendingAsync(1, 20, new AccountFilters { IncludeReRecord = true, Search = reRecordShortRef }, callerIsAdmin: false);
            Assert.True(hiddenByShortRef.Succeeded);
            Assert.Equal(0, hiddenByShortRef.TotalCount);
            Assert.Empty(hiddenByShortRef.Data!);

            // Explicit Pending status filter remains allowed for non-Admin and returns only Pending.
            var explicitPending = await service.GetPendingAsync(1, 20, new AccountFilters { Status = UserStatus.Pending }, callerIsAdmin: false);
            Assert.True(explicitPending.Succeeded);
            Assert.Equal(2, explicitPending.TotalCount);
            Assert.All(explicitPending.Data!, i => Assert.Equal("Pending", i.Status));

            // SortBy="name" is ignored so non-Admin cannot infer alphabetical name order.
            var sortByNameAttempt = await service.GetPendingAsync(1, 20, new AccountFilters { SortBy = "name", SortDir = SortDirection.Asc }, callerIsAdmin: false);
            Assert.True(sortByNameAttempt.Succeeded);
            Assert.Equal(new[] { baseTime, baseTime.AddMinutes(5) }, sortByNameAttempt.Data!.Select(i => i.SubmittedAtUtc));

            var repo = new UserRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            Assert.DoesNotContain((await repo.GetPendingVoiceReviewsAsync(1, 20, new AccountFilters { IncludeReRecord = true }, allowAdminFilters: false)).Items, r => r.UserId == reRecord.Id);
            Assert.Equal(0, (await repo.GetPendingVoiceReviewsAsync(1, 20, new AccountFilters { Status = UserStatus.ReRecord }, allowAdminFilters: false)).TotalCount);
            Assert.DoesNotContain(reRecord.Id, await repo.GetPendingVoiceReviewCandidateIdsAsync(new AccountFilters { IncludeReRecord = true }, allowAdminFilters: false));
            Assert.Empty(await repo.GetPendingVoiceReviewCandidateIdsAsync(new AccountFilters { Status = UserStatus.ReRecord }, allowAdminFilters: false));
            Assert.Equal(zPending.Id, Assert.Single(await repo.GetPendingVoiceReviewsByIdsAsync(new[] { reRecord.Id, zPending.Id }, new AccountFilters { IncludeReRecord = true }, allowAdminFilters: false)).UserId);

            var adminOnlyReRecord = await service.GetPendingAsync(1, 20, new AccountFilters { Status = UserStatus.ReRecord }, callerIsAdmin: true);
            Assert.True(adminOnlyReRecord.Succeeded);
            Assert.Equal(reRecordShortRef, Assert.Single(adminOnlyReRecord.Data!).ShortRef);

            var adminReRecordByShortRef = await service.GetPendingAsync(
                1,
                20,
                new AccountFilters { IncludeReRecord = true, Search = reRecordShortRef },
                callerIsAdmin: true);
            Assert.True(adminReRecordByShortRef.Succeeded);
            Assert.Equal(reRecordShortRef, Assert.Single(adminReRecordByShortRef.Data!).ShortRef);
        }
    }

    [Fact]
    public async Task GetPendingAsync_UsesRealSubmissionTimestampOnRegisterReRecordOrderingDateFiltersAndLegacyFallback()
    {
        var baseTime = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);
        await SeedUserAsync(
            "Legacy",
            "NullTimestamp",
            "legacy-ts@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/legacy.m4a",
            createdAtUtc: baseTime,
            voiceSubmittedAtUtc: null);

        var olderAccountToReRecord = await SeedUserAsync(
            "Older",
            "ReRecorder",
            "older-rr@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/older-v1.m4a",
            createdAtUtc: baseTime.AddMinutes(10),
            voiceSubmittedAtUtc: baseTime.AddMinutes(10));

        await SeedUserAsync(
            "Newer",
            "FirstTime",
            "newer-ft@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/newer.m4a",
            createdAtUtc: baseTime.AddMinutes(20),
            voiceSubmittedAtUtc: baseTime.AddMinutes(20));

        var regVoiceMock = new Mock<IUploadVoice>();
        regVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/registered.m4a");
        var regImgMock = new Mock<IUploadImage>();
        regImgMock.Setup(i => i.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>())).ReturnsAsync("Uploads/img/reg.jpg");

        DateTime registeredSubmittedAtUtc;
        using (var regScope = _services.CreateScope())
        {
            var db = regScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var auth = CreateAuthService(regScope.ServiceProvider, regVoiceMock.Object, regImgMock.Object);
            var regResult = await auth.RegisterAsync(new RegisterDto
            {
                FirstName = "Fresh",
                LastName = "Signup",
                Age = 26,
                Email = "fresh-signup@cocorra.test",
                Password = "Password123!",
                ConfirmPassword = "Password123!",
                VoiceVerification = Mock.Of<IFormFile>(),
                ProfilePicture = Mock.Of<IFormFile>()
            });
            Assert.True(regResult.Succeeded, regResult.Message);

            var regUser = await db.Users.AsNoTracking().SingleAsync(u => u.Email == "fresh-signup@cocorra.test");
            Assert.NotNull(regUser.VoiceVerificationSubmittedAtUtc);
            Assert.Equal(DateTimeKind.Utc, regUser.VoiceVerificationSubmittedAtUtc!.Value.Kind);
            Assert.Equal(regUser.CreatedAt, regUser.VoiceVerificationSubmittedAtUtc.Value);
            registeredSubmittedAtUtc = regUser.VoiceVerificationSubmittedAtUtc.Value;
        }

        string olderReviewId;
        string legacyShortRef;
        string olderShortRef;
        string newerShortRef;
        string registeredShortRef;
        var (svc1, scope1) = CreateServiceScope();
        using (scope1)
        {
            var before = (await svc1.GetPendingAsync(1, 20)).Data!.ToList();
            Assert.Equal(4, before.Count);
            Assert.Equal(baseTime, before[0].SubmittedAtUtc);
            Assert.Equal(baseTime.AddMinutes(10), before[1].SubmittedAtUtc);
            Assert.Equal(baseTime.AddMinutes(20), before[2].SubmittedAtUtc);
            Assert.Equal(registeredSubmittedAtUtc, before[3].SubmittedAtUtc);

            legacyShortRef = before[0].ShortRef;
            olderShortRef = before[1].ShortRef;
            newerShortRef = before[2].ShortRef;
            registeredShortRef = before[3].ShortRef;
            olderReviewId = before[1].ReviewId;

            var sendBack = await svc1.DecideAsync(
                olderReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.ReRecord, Reason = "Audio clipped" },
                Guid.NewGuid());
            Assert.True(sendBack.Succeeded);
        }

        // Ensure the re-record instant exceeds coarse OS clock ticks after initial registration.
        await Task.Delay(30);

        var reUploadMock = new Mock<IUploadVoice>();
        reUploadMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/older-v2.m4a");
        using (var reRecordScope = _services.CreateScope())
        {
            var auth = CreateAuthService(reRecordScope.ServiceProvider, reUploadMock.Object);
            var reUpload = await auth.ReRecordVoiceAsync(olderAccountToReRecord.Email!, Mock.Of<IFormFile>());
            Assert.True(reUpload.Succeeded, reUpload.Message);
        }

        var reloadedOlder = await ReloadUserAsync(olderAccountToReRecord.Id);
        Assert.Equal(baseTime.AddMinutes(10), reloadedOlder.CreatedAt);
        Assert.NotNull(reloadedOlder.VoiceVerificationSubmittedAtUtc);
        Assert.True(reloadedOlder.VoiceVerificationSubmittedAtUtc!.Value > registeredSubmittedAtUtc);

        var (svc2, scope2) = CreateServiceScope();
        using (scope2)
        {
            var asc = (await svc2.GetPendingAsync(1, 20, new AccountFilters { SortDir = SortDirection.Asc })).Data!.ToList();
            Assert.Equal(
                new[] { legacyShortRef, newerShortRef, registeredShortRef, olderShortRef },
                asc.Select(i => i.ShortRef).ToArray());
            Assert.Equal(reloadedOlder.VoiceVerificationSubmittedAtUtc.Value, asc[3].SubmittedAtUtc);
            Assert.Equal(baseTime, asc[0].SubmittedAtUtc);

            var desc = (await svc2.GetPendingAsync(1, 20, new AccountFilters { SortDir = SortDirection.Desc })).Data!.ToList();
            Assert.Equal(
                new[] { olderShortRef, registeredShortRef, newerShortRef, legacyShortRef },
                desc.Select(i => i.ShortRef).ToArray());

            var recentWindow = await svc2.GetPendingAsync(
                1,
                20,
                new AccountFilters { From = registeredSubmittedAtUtc.AddTicks(1) });
            Assert.Equal(olderShortRef, Assert.Single(recentWindow.Data!).ShortRef);

            var oldCreationWindow = await svc2.GetPendingAsync(
                1,
                20,
                new AccountFilters { From = baseTime.AddMinutes(5), To = baseTime.AddMinutes(15) });
            Assert.Empty(oldCreationWindow.Data!);

            var legacyWindow = await svc2.GetPendingAsync(
                1,
                20,
                new AccountFilters { From = baseTime, To = baseTime.AddMinutes(1) });
            Assert.Equal(legacyShortRef, Assert.Single(legacyWindow.Data!).ShortRef);
        }
    }

    [Fact]
    public async Task PreIssuedReviewId_AfterBanAcrossAllBanPaths_InvalidatesPlaybackAndDecision()
    {
        var baseTime = new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc);
        var statusBanUser = await SeedUserAsync("Status", "Ban", "status-ban@cocorra.test", UserStatus.Pending, AppRoles.User, "Uploads/Voices/status-ban.m4a", baseTime, voiceSubmittedAtUtc: baseTime, refreshToken: "rt-status", fcmToken: "fcm-status");
        var deviceBanUser = await SeedUserAsync("Device", "Ban", "device-ban@cocorra.test", UserStatus.Pending, AppRoles.User, "Uploads/Voices/device-ban.m4a", baseTime.AddMinutes(1), voiceSubmittedAtUtc: baseTime.AddMinutes(1), refreshToken: "rt-device", fcmToken: "fcm-device");
        var reportBanUser = await SeedUserAsync("Report", "Ban", "report-ban@cocorra.test", UserStatus.Pending, AppRoles.User, "Uploads/Voices/report-ban.m4a", baseTime.AddMinutes(2), voiceSubmittedAtUtc: baseTime.AddMinutes(2), refreshToken: "rt-report", fcmToken: "fcm-report");
        var reporter = await SeedUserAsync("Rep", "Orter", "reporter@cocorra.test", UserStatus.Active, AppRoles.User, null, baseTime.AddMinutes(-5));

        string statusBanReviewId;
        string deviceBanReviewId;
        string reportBanReviewId;
        var (issueSvc, issueScope) = CreateServiceScope();
        using (issueScope)
        {
            var queued = (await issueSvc.GetPendingAsync(1, 20)).Data!.ToList();
            Assert.Equal(3, queued.Count);
            statusBanReviewId = queued[0].ReviewId;
            deviceBanReviewId = queued[1].ReviewId;
            reportBanReviewId = queued[2].ReviewId;
        }

        using (var banScope = _services.CreateScope())
        {
            var adminSvc = CreateAdminService(banScope.ServiceProvider);
            var banned = await adminSvc.ChangeUserStatusAsync(statusBanUser.Id, UserStatus.Banned, "Policy violation", Guid.NewGuid(), callerIsAdmin: true);
            Assert.True(banned.Succeeded, banned.Message);
        }

        using (var blockScope = _services.CreateScope())
        {
            var adminSvc = CreateAdminService(blockScope.ServiceProvider);
            var blocked = await adminSvc.BlockDeviceAndEmailAsync(
                new BlockDeviceAndEmailDto { Email = deviceBanUser.Email!, Reason = "Severe abuse" },
                Guid.NewGuid());
            Assert.True(blocked.Succeeded, blocked.Message);
        }

        using (var reportScope = _services.CreateScope())
        {
            var db = reportScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var report = new Report
            {
                Id = Guid.NewGuid(),
                ReporterId = reporter.Id,
                ReportedUserId = reportBanUser.Id,
                Category = ReportCategory.Harassment,
                Description = "Confirmed harassment",
                Status = "Open",
                StatusCode = ReportStatus.Open
            };
            db.Reports.Add(report);
            await db.SaveChangesAsync();

            var supportSvc = new SupportService(
                new SupportRepository(db),
                Mock.Of<IUploadImage>(),
                _uploadVoiceMock.Object,
                reportScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                new NotificationRepository(db),
                Mock.Of<IRealTimeNotifier>(),
                _pushServiceMock.Object,
                _eventTrackerMock.Object,
                NullLogger<SupportService>.Instance,
                _fileUrls,
                _configuration);

            var action = await supportSvc.TakeActionOnReportAsync(
                report.Id,
                new TakeReportActionDto { Action = AdminReportAction.BanUser, Reason = "Confirmed harassment" },
                Guid.NewGuid(),
                callerIsAdmin: true);
            Assert.True(action.Succeeded, action.Message);
        }

        var (verifySvc, verifyScope) = CreateServiceScope();
        using (verifyScope)
        {
            foreach (var (user, preIssuedReviewId) in new[]
            {
                (statusBanUser, statusBanReviewId),
                (deviceBanUser, deviceBanReviewId),
                (reportBanUser, reportBanReviewId)
            })
            {
                var persisted = await ReloadUserAsync(user.Id);
                Assert.Equal(UserStatus.Banned, persisted.Status);
                Assert.True(persisted.LockoutEnabled);
                Assert.NotNull(persisted.LockoutEnd);
                Assert.Null(persisted.RefreshToken);
                Assert.Null(persisted.FcmToken);
                Assert.Null(persisted.VoiceVerificationPath);
                Assert.Null(persisted.VoiceVerificationSubmittedAtUtc);
                Assert.True(persisted.VoiceVerificationVersion > user.VoiceVerificationVersion);
                Assert.NotEqual(user.SecurityStamp, persisted.SecurityStamp);

                var urlResult = await verifySvc.GetVoiceUrlAsync(preIssuedReviewId);
                Assert.False(urlResult.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, urlResult.StatusCode);

                var approveResult = await verifySvc.DecideAsync(
                    preIssuedReviewId,
                    new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                    Guid.NewGuid());
                Assert.False(approveResult.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, approveResult.StatusCode);
                Assert.Null(approveResult.RevokedUserId);

                var rejectResult = await verifySvc.DecideAsync(
                    preIssuedReviewId,
                    new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Stale review after ban" },
                    Guid.NewGuid());
                Assert.False(rejectResult.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, rejectResult.StatusCode);

                Assert.Equal(UserStatus.Banned, (await ReloadUserAsync(user.Id)).Status);
            }

            // Even if status and original path are restored to Pending without changing version again,
            // the bumped VoiceVerificationVersion keeps the pre-issued ReviewId permanently invalid.
            using (var restoreScope = _services.CreateScope())
            {
                var db = restoreScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Users
                    .Where(u => u.Id == statusBanUser.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.Status, UserStatus.Pending)
                        .SetProperty(u => u.VoiceVerificationPath, statusBanUser.VoiceVerificationPath));
            }

            var restoredUrl = await verifySvc.GetVoiceUrlAsync(statusBanReviewId);
            Assert.False(restoredUrl.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, restoredUrl.StatusCode);

            var restoredDecide = await verifySvc.DecideAsync(
                statusBanReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());
            Assert.False(restoredDecide.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, restoredDecide.StatusCode);
        }

        Assert.Empty(_fileUrls.Calls);
        Assert.DoesNotContain(await ReadAllAuditLogsAsync(), a => a.Action == AuditActions.VoiceReviewDecision);
    }

    [Fact]
    public async Task PreIssuedReviewId_AfterAccountDeletion_InvalidatesPlaybackAndDecision()
    {
        var baseTime = new DateTime(2026, 8, 2, 10, 0, 0, DateTimeKind.Utc);
        var user = await SeedUserAsync(
            "Delete",
            "Pending",
            "delete-pending@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            "Uploads/Voices/delete-pending.m4a",
            baseTime,
            voiceSubmittedAtUtc: baseTime);

        string preIssuedReviewId;
        var (svc1, scope1) = CreateServiceScope();
        using (scope1)
        {
            preIssuedReviewId = Assert.Single((await svc1.GetPendingAsync()).Data!).ReviewId;
        }

        using (var delScope = _services.CreateScope())
        {
            var db = delScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var um = delScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var auditLog = new AuditLogService(
                new AuditLogRepository(db),
                new Mock<IHttpContextAccessor>().Object,
                NullLogger<AuditLogService>.Instance);
            var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = "test-only-otp-hmac-key-at-least-32-chars" }));

            var deletionService = new AccountDeletionService(
                um,
                db,
                Mock.Of<IRoomService>(),
                Mock.Of<ILiveKitService>(),
                _uploadVoiceMock.Object,
                Mock.Of<IUploadImage>(),
                new InlineEmailQueue(_emailServiceMock.Object, otpCodes),
                auditLog,
                _eventTrackerMock.Object,
                Mock.Of<IUserSessionTerminator>(),
                _configuration,
                TimeProvider.System);

            var deleted = await deletionService.DeleteOwnAccountAsync(user.Id);
            Assert.True(deleted.Succeeded, deleted.Message);
        }

        var tombstone = await ReloadUserAsync(user.Id);
        Assert.Equal(UserStatus.Deleted, tombstone.Status);
        Assert.Null(tombstone.VoiceVerificationPath);
        Assert.Null(tombstone.VoiceVerificationSubmittedAtUtc);
        Assert.True(tombstone.VoiceVerificationVersion > user.VoiceVerificationVersion);

        var (svc2, scope2) = CreateServiceScope();
        using (scope2)
        {
            var urlResult = await svc2.GetVoiceUrlAsync(preIssuedReviewId);
            Assert.False(urlResult.Succeeded);
            Assert.Equal(HttpStatusCode.NotFound, urlResult.StatusCode);

            var approveResult = await svc2.DecideAsync(
                preIssuedReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                Guid.NewGuid());
            Assert.False(approveResult.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, approveResult.StatusCode);
            Assert.Null(approveResult.RevokedUserId);

            var rejectResult = await svc2.DecideAsync(
                preIssuedReviewId,
                new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Stale review after deletion" },
                Guid.NewGuid());
            Assert.False(rejectResult.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, rejectResult.StatusCode);
        }

        Assert.Empty(_fileUrls.Calls);
        Assert.Equal(UserStatus.Deleted, (await ReloadUserAsync(user.Id)).Status);
        Assert.DoesNotContain(await ReadAllAuditLogsAsync(), a => a.Action == AuditActions.VoiceReviewDecision);
    }

    [Theory]
    [InlineData(UserStatus.Active, true)]
    [InlineData(UserStatus.Rejected, true)]
    [InlineData(UserStatus.ReRecord, false)]
    public async Task VoiceVerificationSubmittedAtUtc_VoiceReviewAndStatusTransitions_ClearOnTerminalAndPreserveOnReRecord(
        UserStatus targetStatus,
        bool shouldClearSubmittedAt)
    {
        var baseTime = new DateTime(2026, 8, 5, 9, 0, 0, DateTimeKind.Utc);
        var viaReviewUser = await SeedUserAsync(
            "Review",
            targetStatus.ToString(),
            $"review-{targetStatus}@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            $"Uploads/Voices/review-{targetStatus}.m4a",
            baseTime,
            voiceSubmittedAtUtc: baseTime.AddMinutes(5),
            refreshToken: "rt-review",
            fcmToken: "fcm-review");
        var viaAdminUser = await SeedUserAsync(
            "Admin",
            targetStatus.ToString(),
            $"admin-{targetStatus}@cocorra.test",
            UserStatus.Pending,
            AppRoles.User,
            $"Uploads/Voices/admin-{targetStatus}.m4a",
            baseTime,
            voiceSubmittedAtUtc: baseTime.AddMinutes(10),
            refreshToken: "rt-admin",
            fcmToken: "fcm-admin");

        var (svc, reviewScope) = CreateServiceScope();
        using (reviewScope)
        {
            var items = (await svc.GetPendingAsync(1, 20)).Data!.ToList();
            var reviewItem = items.Single(i => i.SubmittedAtUtc == baseTime.AddMinutes(5));
            var decision = await svc.DecideAsync(
                reviewItem.ReviewId,
                new VoiceReviewDecisionDto
                {
                    Decision = targetStatus,
                    Reason = targetStatus == UserStatus.Active ? null : "Audit transition verification"
                },
                Guid.NewGuid());
            Assert.True(decision.Succeeded, decision.Message);
        }

        using (var adminScope = _services.CreateScope())
        {
            var adminSvc = CreateAdminService(adminScope.ServiceProvider);
            var changed = await adminSvc.ChangeUserStatusAsync(
                viaAdminUser.Id,
                targetStatus,
                "Admin status transition verification",
                Guid.NewGuid(),
                callerIsAdmin: true);
            Assert.True(changed.Succeeded, changed.Message);
        }

        var persistedReview = await ReloadUserAsync(viaReviewUser.Id);
        var persistedAdmin = await ReloadUserAsync(viaAdminUser.Id);

        foreach (var (original, persisted, expectedSubmittedAt) in new[]
        {
            (viaReviewUser, persistedReview, baseTime.AddMinutes(5)),
            (viaAdminUser, persistedAdmin, baseTime.AddMinutes(10))
        })
        {
            Assert.Equal(targetStatus, persisted.Status);
            Assert.Null(persisted.VoiceVerificationPath);
            Assert.Equal(original.VoiceVerificationVersion + 1, persisted.VoiceVerificationVersion);
            if (shouldClearSubmittedAt)
            {
                Assert.Null(persisted.VoiceVerificationSubmittedAtUtc);
            }
            else
            {
                Assert.Equal(expectedSubmittedAt, persisted.VoiceVerificationSubmittedAtUtc);
            }

            if (targetStatus == UserStatus.Rejected)
            {
                Assert.Null(persisted.RefreshToken);
                Assert.Null(persisted.FcmToken);
                Assert.NotEqual(original.SecurityStamp, persisted.SecurityStamp);
            }
        }

        if (!shouldClearSubmittedAt)
        {
            // Admin IncludeReRecord queue preserves submission timestamp ordering until replacement upload.
            var (adminQueueSvc, queueScope) = CreateServiceScope();
            using (queueScope)
            {
                var queued = (await adminQueueSvc.GetPendingAsync(
                    1,
                    20,
                    new AccountFilters { IncludeReRecord = true, SortDir = SortDirection.Asc },
                    callerIsAdmin: true)).Data!.ToList();
                Assert.Equal(2, queued.Count);
                Assert.Equal(baseTime.AddMinutes(5), queued[0].SubmittedAtUtc);
                Assert.Equal(baseTime.AddMinutes(10), queued[1].SubmittedAtUtc);
            }
        }
    }

    [Fact]
    public async Task BlockDeviceAndEmailAsync_OnConcurrentUserUpdate_Returns409LeavesCoherentStateAndRunsNoSideEffects()
    {
        var baseTime = new DateTime(2026, 8, 10, 10, 0, 0, DateTimeKind.Utc);
        var submittedAt = baseTime.AddMinutes(15);
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"cocorra_block_conflict_{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={tempDbPath}";

        try
        {
            await using var baseProvider = BuildFileSqliteProvider(connectionString);
            Guid userId;
            string originalStamp;
            string originalVoicePath = "Uploads/Voices/block-conflict.m4a";
            Guid chatId;
            Guid deviceRowId;

            using (var initScope = baseProvider.CreateScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "block-conflict@cocorra.test",
                    Email = "block-conflict@cocorra.test",
                    FirstName = "Block",
                    LastName = "Conflict",
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = originalVoicePath,
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = submittedAt,
                    RefreshToken = "initial-rt",
                    FcmToken = "initial-fcm",
                    CreatedAt = baseTime
                };
                Assert.True((await um.CreateAsync(user)).Succeeded);
                Assert.True((await um.AddToRoleAsync(user, AppRoles.User)).Succeeded);
                var loaded = (await um.FindByIdAsync(user.Id.ToString()))!;
                userId = loaded.Id;
                originalStamp = loaded.SecurityStamp!;

                var device = new BlockedDevices
                {
                    Id = Guid.NewGuid(),
                    ApplicationUserId = userId,
                    DeviceId = "device-block-conflict-1",
                    IsBlocked = false,
                    LastSeenAt = baseTime
                };
                db.BlockedDevices.Add(device);
                deviceRowId = device.Id;

                await db.SaveChangesAsync();
                chatId = await SeedSqliteSupportChatAsync(db, userId.ToString(), SupportChatStatus.Active, baseTime);
            }

            var dpProvider = new EphemeralDataProtectionProvider();
            string preIssuedReviewId;
            using (var issueScope = baseProvider.CreateScope())
            {
                var db = issueScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var vr = new VoiceReviewService(
                    new UserRepository(db),
                    Mock.Of<IAdminService>(),
                    new FakePrivateFileUrlIssuer(),
                    Mock.Of<IAuditLogService>(),
                    dpProvider,
                    _configuration);
                preIssuedReviewId = Assert.Single((await vr.GetPendingAsync()).Data!).ReviewId;
            }

            // Inject an out-of-band concurrent token refresh right before the ban SaveChangesAsync executes.
            var conflictInterceptor = new OneShotBeforeSaveInterceptor(async () =>
            {
                using var racerScope = baseProvider.CreateScope();
                var racerDb = racerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await racerDb.Users
                    .Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.RefreshToken, "concurrent-rt")
                        .SetProperty(u => u.FcmToken, "concurrent-fcm")
                        .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));
            });

            var uploadVoiceMock = new Mock<IUploadVoice>();
            var eventTrackerMock = new Mock<IEventTracker>();
            await using var conflictedProvider = BuildFileSqliteProvider(connectionString, conflictInterceptor);
            using (var banScope = conflictedProvider.CreateScope())
            {
                var db = banScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var um = banScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                var adminSvc = new AdminService(
                    um,
                    uploadVoiceMock.Object,
                    _configuration,
                    Mock.Of<IEmailService>(),
                    new UserRepository(db),
                    Mock.Of<IPushNotificationService>(),
                    new BlockedDevicesRepository(db),
                    eventTrackerMock.Object,
                    db,
                    new NotificationRepository(db),
                    new FakePrivateFileUrlIssuer(),
                    auditLog);

                var result = await adminSvc.BlockDeviceAndEmailAsync(
                    new BlockDeviceAndEmailDto { Email = "block-conflict@cocorra.test", Reason = "Abuse investigation" },
                    Guid.NewGuid());

                Assert.False(result.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
            }

            uploadVoiceMock.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
            eventTrackerMock.Verify(e => e.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);

            using (var verifyScope = baseProvider.CreateScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
                Assert.Equal(UserStatus.Pending, persisted.Status);
                Assert.False(persisted.LockoutEnabled);
                Assert.Null(persisted.LockoutEnd);
                Assert.Equal("concurrent-rt", persisted.RefreshToken);
                Assert.Equal("concurrent-fcm", persisted.FcmToken);
                Assert.Equal(originalVoicePath, persisted.VoiceVerificationPath);
                Assert.Equal(submittedAt, persisted.VoiceVerificationSubmittedAtUtc);
                Assert.Equal(1, persisted.VoiceVerificationVersion);
                Assert.Equal(originalStamp, persisted.SecurityStamp);

                var device = await db.BlockedDevices.AsNoTracking().SingleAsync(d => d.Id == deviceRowId);
                Assert.False(device.IsBlocked);

                var chat = await db.SupportChats.AsNoTracking().SingleAsync(c => c.Id == chatId);
                Assert.Equal(SupportChatStatus.Active, chat.Status);
                Assert.Equal(userId.ToString(), chat.AdminId);

                Assert.Empty(await db.AuditLogs.AsNoTracking().ToListAsync());

                // Pre-issued ReviewId remains valid because the conflicted ban never touched storage or voice version.
                var vr = new VoiceReviewService(
                    new UserRepository(db),
                    Mock.Of<IAdminService>(),
                    new FakePrivateFileUrlIssuer(),
                    Mock.Of<IAuditLogService>(),
                    dpProvider,
                    _configuration);
                var playback = await vr.GetVoiceUrlAsync(preIssuedReviewId);
                Assert.True(playback.Succeeded);
                Assert.Equal($"signed:{originalVoicePath}", playback.Data!.Url);
            }
        }
        finally
        {
            CleanupSqliteFiles(tempDbPath);
        }
    }

    [Fact]
    public async Task SupportServiceBan_OnConcurrentUserUpdate_Returns409LeavesCoherentStateReportOpenAndRunsNoSideEffects()
    {
        var baseTime = new DateTime(2026, 8, 11, 10, 0, 0, DateTimeKind.Utc);
        var submittedAt = baseTime.AddMinutes(15);
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"cocorra_report_ban_conflict_{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={tempDbPath}";

        try
        {
            await using var baseProvider = BuildFileSqliteProvider(connectionString);
            Guid userId;
            Guid reportId;
            Guid chatId;
            string originalStamp;
            string originalVoicePath = "Uploads/Voices/report-ban-conflict.m4a";

            using (var initScope = baseProvider.CreateScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var reporter = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "reporter-conflict@cocorra.test",
                    Email = "reporter-conflict@cocorra.test",
                    FirstName = "Rep",
                    LastName = "Orter",
                    Status = UserStatus.Active,
                    CreatedAt = baseTime
                };
                Assert.True((await um.CreateAsync(reporter)).Succeeded);
                Assert.True((await um.AddToRoleAsync(reporter, AppRoles.User)).Succeeded);

                var target = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "report-conflict@cocorra.test",
                    Email = "report-conflict@cocorra.test",
                    FirstName = "Report",
                    LastName = "Conflict",
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = originalVoicePath,
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = submittedAt,
                    RefreshToken = "initial-rt",
                    FcmToken = "initial-fcm",
                    CreatedAt = baseTime
                };
                Assert.True((await um.CreateAsync(target)).Succeeded);
                Assert.True((await um.AddToRoleAsync(target, AppRoles.User)).Succeeded);
                var loaded = (await um.FindByIdAsync(target.Id.ToString()))!;
                userId = loaded.Id;
                originalStamp = loaded.SecurityStamp!;

                var report = new Report
                {
                    Id = Guid.NewGuid(),
                    ReporterId = reporter.Id,
                    ReportedUserId = userId,
                    Category = ReportCategory.Harassment,
                    Description = "Harassment report",
                    Status = "Open",
                    StatusCode = ReportStatus.Open,
                    CreatedAt = baseTime
                };
                db.Reports.Add(report);
                reportId = report.Id;

                await db.SaveChangesAsync();
                chatId = await SeedSqliteSupportChatAsync(db, userId.ToString(), SupportChatStatus.Active, baseTime);
            }

            var dpProvider = new EphemeralDataProtectionProvider();
            string preIssuedReviewId;
            using (var issueScope = baseProvider.CreateScope())
            {
                var db = issueScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var vr = new VoiceReviewService(
                    new UserRepository(db),
                    Mock.Of<IAdminService>(),
                    new FakePrivateFileUrlIssuer(),
                    Mock.Of<IAuditLogService>(),
                    dpProvider,
                    _configuration);
                preIssuedReviewId = Assert.Single((await vr.GetPendingAsync()).Data!).ReviewId;
            }

            var conflictInterceptor = new OneShotBeforeSaveInterceptor(async () =>
            {
                using var racerScope = baseProvider.CreateScope();
                var racerDb = racerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await racerDb.Users
                    .Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.RefreshToken, "concurrent-rt")
                        .SetProperty(u => u.FcmToken, "concurrent-fcm")
                        .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));
            });

            var uploadVoiceMock = new Mock<IUploadVoice>();
            var realTimeMock = new Mock<IRealTimeNotifier>();
            var pushMock = new Mock<IPushNotificationService>();
            var eventTrackerMock = new Mock<IEventTracker>();
            eventTrackerMock.Setup(e => e.NewEventEmissionEnabled).Returns(true);

            await using var conflictedProvider = BuildFileSqliteProvider(connectionString, conflictInterceptor);
            using (var banScope = conflictedProvider.CreateScope())
            {
                var db = banScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var um = banScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                var supportSvc = new SupportService(
                    new SupportRepository(db),
                    Mock.Of<IUploadImage>(),
                    uploadVoiceMock.Object,
                    um,
                    new NotificationRepository(db),
                    realTimeMock.Object,
                    pushMock.Object,
                    eventTrackerMock.Object,
                    NullLogger<SupportService>.Instance,
                    new FakePrivateFileUrlIssuer(),
                    _configuration,
                    auditLog);

                var result = await supportSvc.TakeActionOnReportAsync(
                    reportId,
                    new TakeReportActionDto { Action = AdminReportAction.BanUser, Reason = "Confirmed abuse" },
                    Guid.NewGuid(),
                    callerIsAdmin: true);

                Assert.False(result.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
            }

            uploadVoiceMock.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
            realTimeMock.Verify(r => r.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()), Times.Never);
            pushMock.Verify(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()), Times.Never);
            eventTrackerMock.Verify(e => e.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);

            using (var verifyScope = baseProvider.CreateScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
                Assert.Equal(UserStatus.Pending, persisted.Status);
                Assert.False(persisted.LockoutEnabled);
                Assert.Null(persisted.LockoutEnd);
                Assert.Equal("concurrent-rt", persisted.RefreshToken);
                Assert.Equal("concurrent-fcm", persisted.FcmToken);
                Assert.Equal(originalVoicePath, persisted.VoiceVerificationPath);
                Assert.Equal(submittedAt, persisted.VoiceVerificationSubmittedAtUtc);
                Assert.Equal(1, persisted.VoiceVerificationVersion);
                Assert.Equal(originalStamp, persisted.SecurityStamp);

                var report = await db.Reports.AsNoTracking().SingleAsync(r => r.Id == reportId);
                Assert.Equal("Open", report.Status);
                Assert.Equal(ReportStatus.Open, report.StatusCode);
                Assert.Null(report.ResolvedAt);

                var chat = await db.SupportChats.AsNoTracking().SingleAsync(c => c.Id == chatId);
                Assert.Equal(SupportChatStatus.Active, chat.Status);
                Assert.Equal(userId.ToString(), chat.AdminId);

                Assert.Empty(await db.Notifications.AsNoTracking().ToListAsync());
                Assert.Empty(await db.AuditLogs.AsNoTracking().ToListAsync());

                var vr = new VoiceReviewService(
                    new UserRepository(db),
                    Mock.Of<IAdminService>(),
                    new FakePrivateFileUrlIssuer(),
                    Mock.Of<IAuditLogService>(),
                    dpProvider,
                    _configuration);
                var playback = await vr.GetVoiceUrlAsync(preIssuedReviewId);
                Assert.True(playback.Succeeded);
                Assert.Equal($"signed:{originalVoicePath}", playback.Data!.Url);
            }
        }
        finally
        {
            CleanupSqliteFiles(tempDbPath);
        }
    }

    [Fact]
    public async Task BulkChangeUserStatusAsync_WhenFirstUserHitsBanConcurrencyConflict_LeavesFirstCoherentAndStillBansSecondUser()
    {
        var baseTime = new DateTime(2026, 8, 12, 10, 0, 0, DateTimeKind.Utc);
        var submittedAt = baseTime.AddMinutes(5);
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"cocorra_bulk_ban_conflict_{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={tempDbPath}";

        try
        {
            await using var baseProvider = BuildFileSqliteProvider(connectionString);
            Guid firstId;
            Guid secondId;
            string firstStamp;
            string secondStamp;

            using (var initScope = baseProvider.CreateScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var u1 = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "bulk-u1@cocorra.test",
                    Email = "bulk-u1@cocorra.test",
                    FirstName = "Bulk",
                    LastName = "One",
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = "Uploads/Voices/bulk-1.m4a",
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = submittedAt,
                    RefreshToken = "rt-1",
                    FcmToken = "fcm-1",
                    CreatedAt = baseTime
                };
                var u2 = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "bulk-u2@cocorra.test",
                    Email = "bulk-u2@cocorra.test",
                    FirstName = "Bulk",
                    LastName = "Two",
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = "Uploads/Voices/bulk-2.m4a",
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = submittedAt,
                    RefreshToken = "rt-2",
                    FcmToken = "fcm-2",
                    CreatedAt = baseTime
                };
                Assert.True((await um.CreateAsync(u1)).Succeeded);
                Assert.True((await um.AddToRoleAsync(u1, AppRoles.User)).Succeeded);
                Assert.True((await um.CreateAsync(u2)).Succeeded);
                Assert.True((await um.AddToRoleAsync(u2, AppRoles.User)).Succeeded);
                firstId = u1.Id;
                secondId = u2.Id;
                firstStamp = (await um.FindByIdAsync(firstId.ToString()))!.SecurityStamp!;
                secondStamp = (await um.FindByIdAsync(secondId.ToString()))!.SecurityStamp!;
            }

            var conflictInterceptor = new OneShotBeforeSaveInterceptor(async () =>
            {
                using var racerScope = baseProvider.CreateScope();
                var racerDb = racerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await racerDb.Users
                    .Where(u => u.Id == firstId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.RefreshToken, "concurrent-rt-1")
                        .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));
            });

            var uploadVoiceMock = new Mock<IUploadVoice>();
            var pushMock = new Mock<IPushNotificationService>();
            await using var conflictedProvider = BuildFileSqliteProvider(connectionString, conflictInterceptor);
            using (var scope = conflictedProvider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                var adminSvc = new AdminService(
                    um,
                    uploadVoiceMock.Object,
                    _configuration,
                    Mock.Of<IEmailService>(),
                    new UserRepository(db),
                    pushMock.Object,
                    new BlockedDevicesRepository(db),
                    Mock.Of<IEventTracker>(),
                    db,
                    new NotificationRepository(db),
                    new FakePrivateFileUrlIssuer(),
                    auditLog);

                var bulk = await adminSvc.BulkChangeUserStatusAsync(
                    new BulkChangeStatusDto
                    {
                        UserIds = new List<Guid> { firstId, secondId },
                        NewStatus = UserStatus.Banned,
                        Reason = "Bulk ban concurrency test"
                    },
                    Guid.NewGuid());

                Assert.True(bulk.Succeeded);
                Assert.Equal(1, bulk.Data!.FailedCount);
                Assert.Equal(1, bulk.Data.SucceededCount);
                Assert.False(bulk.Data.Results.Single(r => r.UserId == firstId).Succeeded);
                Assert.True(bulk.Data.Results.Single(r => r.UserId == secondId).Succeeded);
            }

            uploadVoiceMock.Verify(v => v.DeleteVoiceAsync("Uploads/Voices/bulk-1.m4a", firstId, It.IsAny<string>()), Times.Never);
            uploadVoiceMock.Verify(v => v.DeleteVoiceAsync("Uploads/Voices/bulk-2.m4a", secondId, "StatusChange:Banned"), Times.Once);
            pushMock.Verify(p => p.SendPushNotificationAsync("fcm-1", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()), Times.Never);
            pushMock.Verify(p => p.SendPushNotificationAsync("fcm-2", "", "", It.Is<Dictionary<string, string>>(d => d["type"] == "account_locked")), Times.Once);

            using (var verifyScope = baseProvider.CreateScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var persistedFirst = await db.Users.AsNoTracking().SingleAsync(u => u.Id == firstId);
                Assert.Equal(UserStatus.Pending, persistedFirst.Status);
                Assert.False(persistedFirst.LockoutEnabled);
                Assert.Null(persistedFirst.LockoutEnd);
                Assert.Equal("concurrent-rt-1", persistedFirst.RefreshToken);
                Assert.Equal("fcm-1", persistedFirst.FcmToken);
                Assert.Equal("Uploads/Voices/bulk-1.m4a", persistedFirst.VoiceVerificationPath);
                Assert.Equal(submittedAt, persistedFirst.VoiceVerificationSubmittedAtUtc);
                Assert.Equal(1, persistedFirst.VoiceVerificationVersion);
                Assert.Equal(firstStamp, persistedFirst.SecurityStamp);

                var persistedSecond = await db.Users.AsNoTracking().SingleAsync(u => u.Id == secondId);
                Assert.Equal(UserStatus.Banned, persistedSecond.Status);
                Assert.True(persistedSecond.LockoutEnabled);
                Assert.Equal(DateTimeOffset.MaxValue, persistedSecond.LockoutEnd);
                Assert.Null(persistedSecond.RefreshToken);
                Assert.Null(persistedSecond.FcmToken);
                Assert.Null(persistedSecond.VoiceVerificationPath);
                Assert.Null(persistedSecond.VoiceVerificationSubmittedAtUtc);
                Assert.Equal(2, persistedSecond.VoiceVerificationVersion);
                Assert.NotEqual(secondStamp, persistedSecond.SecurityStamp);

                var singleAudit = Assert.Single(await db.AuditLogs.AsNoTracking().ToListAsync());
                Assert.Equal(secondId, singleAudit.TargetUserId);
            }
        }
        finally
        {
            CleanupSqliteFiles(tempDbPath);
        }
    }

    [Theory]
    [InlineData(true, HttpStatusCode.Conflict)]
    [InlineData(false, HttpStatusCode.BadRequest)]
    public async Task SecondaryBanPaths_WhenUpdateThrowsConcurrencyOrReturnsNonConcurrencyError_FailWithZeroSideEffects(
        bool throwConcurrencyException,
        HttpStatusCode expectedStatus)
    {
        var userId = Guid.NewGuid();
        var reportId = Guid.NewGuid();
        var submittedAt = new DateTime(2026, 8, 12, 12, 0, 0, DateTimeKind.Utc);

        ApplicationUser MakeUser() => new()
        {
            Id = userId,
            Email = "err-ban@cocorra.test",
            Status = UserStatus.Pending,
            VoiceVerificationPath = "Uploads/Voices/err-ban.m4a",
            VoiceVerificationSubmittedAtUtc = submittedAt,
            VoiceVerificationVersion = 1,
            RefreshToken = "rt-err",
            FcmToken = "fcm-err",
            SecurityStamp = "stamp-err"
        };

        void SetupFailingUpdate(Mock<UserManager<ApplicationUser>> umMock, ApplicationUser user)
        {
            if (throwConcurrencyException)
            {
                umMock.Setup(m => m.UpdateAsync(user)).ThrowsAsync(new DbUpdateConcurrencyException("Race"));
            }
            else
            {
                umMock.Setup(m => m.UpdateAsync(user))
                    .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "DatabaseError", Description = "Write failed" }));
            }
        }

        // 1) BlockDeviceAndEmailAsync
        var blockUser = MakeUser();
        var blockUm = TestIdentityHelper.CreateMockUserManager();
        blockUm.Setup(m => m.FindByEmailAsync(blockUser.Email!)).ReturnsAsync(blockUser);
        blockUm.Setup(m => m.IsInRoleAsync(blockUser, AppRoles.Admin)).ReturnsAsync(false);
        SetupFailingUpdate(blockUm, blockUser);

        var blockVoice = new Mock<IUploadVoice>();
        var blockDevices = new Mock<IBlockedDevicesRepository>();
        var blockAudit = new Mock<IAuditLogService>();
        var blockEvents = new Mock<IEventTracker>();
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var adminSvc = new AdminService(
                blockUm.Object,
                blockVoice.Object,
                _configuration,
                Mock.Of<IEmailService>(),
                new UserRepository(db),
                Mock.Of<IPushNotificationService>(),
                blockDevices.Object,
                blockEvents.Object,
                db,
                Mock.Of<INotificationRepository>(),
                new FakePrivateFileUrlIssuer(),
                blockAudit.Object);

            var blockResult = await adminSvc.BlockDeviceAndEmailAsync(
                new BlockDeviceAndEmailDto { Email = blockUser.Email!, Reason = "Ban test" },
                Guid.NewGuid());

            Assert.False(blockResult.Succeeded);
            Assert.Equal(expectedStatus, blockResult.StatusCode);
        }

        blockVoice.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
        blockDevices.Verify(b => b.BlockAllDevicesForUserAsync(It.IsAny<Guid>()), Times.Never);
        blockAudit.Verify(a => a.RecordAsync(It.IsAny<AuditEntry>()), Times.Never);
        blockEvents.Verify(e => e.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);

        // 2) SupportService.TakeActionOnReportAsync(BanUser)
        var reportUser = MakeUser();
        var report = new Report
        {
            Id = reportId,
            ReporterId = Guid.NewGuid(),
            ReportedUserId = userId,
            Category = ReportCategory.Harassment,
            Status = "Open",
            StatusCode = ReportStatus.Open
        };
        var supportRepo = new Mock<ISupportRepository>();
        supportRepo.Setup(r => r.GetReportByIdAsync(reportId)).ReturnsAsync(report);

        var reportUm = TestIdentityHelper.CreateMockUserManager();
        reportUm.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(reportUser);
        reportUm.Setup(m => m.GetRolesAsync(reportUser)).ReturnsAsync(new List<string> { AppRoles.User });
        SetupFailingUpdate(reportUm, reportUser);

        var reportVoice = new Mock<IUploadVoice>();
        var reportNotif = new Mock<INotificationRepository>();
        var reportRt = new Mock<IRealTimeNotifier>();
        var reportPush = new Mock<IPushNotificationService>();
        var reportAudit = new Mock<IAuditLogService>();
        var reportEvents = new Mock<IEventTracker>();
        reportEvents.Setup(e => e.NewEventEmissionEnabled).Returns(true);

        var supportSvc = new SupportService(
            supportRepo.Object,
            Mock.Of<IUploadImage>(),
            reportVoice.Object,
            reportUm.Object,
            reportNotif.Object,
            reportRt.Object,
            reportPush.Object,
            reportEvents.Object,
            NullLogger<SupportService>.Instance,
            new FakePrivateFileUrlIssuer(),
            _configuration,
            reportAudit.Object);

        var reportResult = await supportSvc.TakeActionOnReportAsync(
            reportId,
            new TakeReportActionDto { Action = AdminReportAction.BanUser, Reason = "Ban test" },
            Guid.NewGuid(),
            callerIsAdmin: true);

        Assert.False(reportResult.Succeeded);
        Assert.Equal(expectedStatus, reportResult.StatusCode);
        Assert.Equal(ReportStatus.Open, report.StatusCode);
        Assert.Null(report.ResolvedAt);
        reportVoice.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
        supportRepo.Verify(r => r.ReleaseActiveChatsForStaffAsync(It.IsAny<string>()), Times.Never);
        supportRepo.Verify(r => r.UpdateReportAsync(It.IsAny<Report>()), Times.Never);
        reportNotif.Verify(n => n.AddAsync(It.IsAny<Notification>()), Times.Never);
        reportRt.Verify(r => r.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()), Times.Never);
        reportPush.Verify(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()), Times.Never);
        reportAudit.Verify(a => a.RecordAsync(It.IsAny<AuditEntry>()), Times.Never);
        reportEvents.Verify(e => e.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);
    }

    [Fact]
    public async Task ConcurrentSecondaryBanPaths_OnSamePendingUser_ExactlyOneWinsWithCoherentPersistedStateAndSingleSideEffects()
    {
        var baseTime = new DateTime(2026, 8, 13, 10, 0, 0, DateTimeKind.Utc);
        var submittedAt = baseTime.AddMinutes(10);
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"cocorra_ban_race_{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={tempDbPath}";

        try
        {
            await using var provider = BuildFileSqliteProvider(connectionString);
            Guid userId;
            Guid reportId;
            Guid deviceRowId;
            string originalStamp;

            using (var initScope = provider.CreateScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var reporter = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "race-reporter@cocorra.test",
                    Email = "race-reporter@cocorra.test",
                    FirstName = "Race",
                    LastName = "Reporter",
                    Status = UserStatus.Active,
                    CreatedAt = baseTime
                };
                Assert.True((await um.CreateAsync(reporter)).Succeeded);
                Assert.True((await um.AddToRoleAsync(reporter, AppRoles.User)).Succeeded);

                var target = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "race-ban@cocorra.test",
                    Email = "race-ban@cocorra.test",
                    FirstName = "Race",
                    LastName = "Ban",
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = "Uploads/Voices/race-ban.m4a",
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = submittedAt,
                    RefreshToken = "race-rt",
                    FcmToken = "race-fcm",
                    CreatedAt = baseTime
                };
                Assert.True((await um.CreateAsync(target)).Succeeded);
                Assert.True((await um.AddToRoleAsync(target, AppRoles.User)).Succeeded);
                var loaded = (await um.FindByIdAsync(target.Id.ToString()))!;
                userId = loaded.Id;
                originalStamp = loaded.SecurityStamp!;

                var device = new BlockedDevices
                {
                    Id = Guid.NewGuid(),
                    ApplicationUserId = userId,
                    DeviceId = "race-device-1",
                    IsBlocked = false,
                    LastSeenAt = baseTime
                };
                db.BlockedDevices.Add(device);
                deviceRowId = device.Id;

                var report = new Report
                {
                    Id = Guid.NewGuid(),
                    ReporterId = reporter.Id,
                    ReportedUserId = userId,
                    Category = ReportCategory.Harassment,
                    Description = "Concurrent ban race",
                    Status = "Open",
                    StatusCode = ReportStatus.Open,
                    CreatedAt = baseTime
                };
                db.Reports.Add(report);
                reportId = report.Id;
                await db.SaveChangesAsync();
            }

            var uploadVoiceMock = new Mock<IUploadVoice>();
            var realTimeMock = new Mock<IRealTimeNotifier>();
            var pushMock = new Mock<IPushNotificationService>();
            var rendezvousInterceptor = new TwoPartyBeforeFirstSaveInterceptor();
            await using var racingProvider = BuildFileSqliteProvider(connectionString, rendezvousInterceptor);

            var blockTask = Task.Run(async () =>
            {
                using var scope = racingProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                var adminSvc = new AdminService(
                    um,
                    uploadVoiceMock.Object,
                    _configuration,
                    Mock.Of<IEmailService>(),
                    new UserRepository(db),
                    Mock.Of<IPushNotificationService>(),
                    new BlockedDevicesRepository(db),
                    Mock.Of<IEventTracker>(),
                    db,
                    new NotificationRepository(db),
                    new FakePrivateFileUrlIssuer(),
                    auditLog);
                return await adminSvc.BlockDeviceAndEmailAsync(
                    new BlockDeviceAndEmailDto { Email = "race-ban@cocorra.test", Reason = "Concurrent device block" },
                    Guid.NewGuid());
            });

            var reportTask = Task.Run(async () =>
            {
                using var scope = racingProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                var supportSvc = new SupportService(
                    new SupportRepository(db),
                    Mock.Of<IUploadImage>(),
                    uploadVoiceMock.Object,
                    um,
                    new NotificationRepository(db),
                    realTimeMock.Object,
                    pushMock.Object,
                    Mock.Of<IEventTracker>(),
                    NullLogger<SupportService>.Instance,
                    new FakePrivateFileUrlIssuer(),
                    _configuration,
                    auditLog);
                return await supportSvc.TakeActionOnReportAsync(
                    reportId,
                    new TakeReportActionDto { Action = AdminReportAction.BanUser, Reason = "Concurrent report ban" },
                    Guid.NewGuid(),
                    callerIsAdmin: true);
            });

            await Task.WhenAll(blockTask, reportTask);

            var blockResult = await blockTask;
            var reportResult = await reportTask;
            var outcomes = new (bool Succeeded, HttpStatusCode StatusCode)[]
            {
                (blockResult.Succeeded, blockResult.StatusCode),
                (reportResult.Succeeded, reportResult.StatusCode)
            };

            Assert.Equal(1, outcomes.Count(o => o.Succeeded));
            var loser = Assert.Single(outcomes, o => !o.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, loser.StatusCode);

            using var verifyScope = provider.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
            Assert.Equal(UserStatus.Banned, persisted.Status);
            Assert.True(persisted.LockoutEnabled);
            Assert.NotNull(persisted.LockoutEnd);
            Assert.Null(persisted.RefreshToken);
            Assert.Null(persisted.FcmToken);
            Assert.Null(persisted.VoiceVerificationPath);
            Assert.Null(persisted.VoiceVerificationSubmittedAtUtc);
            Assert.Equal(2, persisted.VoiceVerificationVersion);
            Assert.NotEqual(originalStamp, persisted.SecurityStamp);

            Assert.Single(await verifyDb.AuditLogs.AsNoTracking().ToListAsync());
            uploadVoiceMock.Verify(
                v => v.DeleteVoiceAsync("Uploads/Voices/race-ban.m4a", userId, It.IsAny<string>()),
                Times.Once);

            var persistedReport = await verifyDb.Reports.AsNoTracking().SingleAsync(r => r.Id == reportId);
            var persistedDevice = await verifyDb.BlockedDevices.AsNoTracking().SingleAsync(d => d.Id == deviceRowId);
            Assert.Equal(blockResult.Succeeded, persistedDevice.IsBlocked);
            Assert.Equal(reportResult.Succeeded ? ReportStatus.Resolved : ReportStatus.Open, persistedReport.StatusCode);
            Assert.Equal(reportResult.Succeeded ? 1 : 0, await verifyDb.Notifications.CountAsync(n => n.UserId == userId));
            realTimeMock.Verify(
                r => r.ForceLogoutAsync(userId, It.IsAny<string>(), It.IsNotNull<DateTimeOffset?>()),
                reportResult.Succeeded ? Times.Once : Times.Never);
            pushMock.Verify(
                p => p.SendPushNotificationAsync("race-fcm", "", "", It.Is<Dictionary<string, string>>(d => d["type"] == "account_locked")),
                reportResult.Succeeded ? Times.Once : Times.Never);
        }
        finally
        {
            CleanupSqliteFiles(tempDbPath);
        }
    }

    private static async Task<Guid> SeedSqliteSupportChatAsync(
        AppDbContext db,
        string adminId,
        SupportChatStatus status,
        DateTime createdAtUtc)
    {
        var chatId = Guid.NewGuid();
        var chatIdUpper = chatId.ToString().ToUpperInvariant();
        var customerId = Guid.NewGuid().ToString();
        var statusInt = (int)status;

        await db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO SupportChats (Id, UserId, AdminId, Status, CreatedAt, ClosedAt, RowVersion)
            VALUES ({chatIdUpper}, {customerId}, {adminId}, {statusInt}, {createdAtUtc}, {(DateTime?)null}, X'0000000000000001')");

        return chatId;
    }

    private static ServiceProvider BuildFileSqliteProvider(string connectionString, params IInterceptor[] interceptors)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(options =>
        {
            options.UseSqlite(connectionString);
            if (interceptors.Length > 0)
                options.AddInterceptors(interceptors);
        });
        sc.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = false;
            options.Lockout.AllowedForNewUsers = false;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        return sc.BuildServiceProvider();
    }

    private static void CleanupSqliteFiles(string tempDbPath)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(tempDbPath)) File.Delete(tempDbPath);
        if (File.Exists(tempDbPath + "-wal")) File.Delete(tempDbPath + "-wal");
        if (File.Exists(tempDbPath + "-shm")) File.Delete(tempDbPath + "-shm");
    }

    private sealed class TwoPartyBeforeFirstSaveInterceptor : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _bothArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivedCount;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var arrival = Interlocked.Increment(ref _arrivedCount);
            if (arrival == 1)
            {
                await _bothArrived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            else if (arrival == 2)
            {
                _bothArrived.TrySetResult();
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class OneShotBeforeSaveInterceptor : SaveChangesInterceptor
    {
        private readonly Func<Task> _beforeFirstSaveAsync;
        private int _fired;

        public OneShotBeforeSaveInterceptor(Func<Task> beforeFirstSaveAsync)
        {
            _beforeFirstSaveAsync = beforeFirstSaveAsync;
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 0)
            {
                await _beforeFirstSaveAsync();
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class SqlSelectCaptureInterceptor : DbCommandInterceptor
    {
        private readonly List<(string CommandText, List<string> ParameterValues)> _commands = new();

        public void Clear() => _commands.Clear();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        private void Record(DbCommand command)
        {
            var parameters = new List<string>();
            foreach (DbParameter p in command.Parameters)
            {
                if (p.Value != null)
                    parameters.Add(p.Value.ToString() ?? string.Empty);
            }
            _commands.Add((command.CommandText, parameters));
        }

        public List<(string CommandText, List<string> ParameterValues)> GetAspNetUsersCommands() =>
            _commands
                .Where(c => c.CommandText.Contains("\"AspNetUsers\"", StringComparison.OrdinalIgnoreCase)
                    && c.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                .ToList();

        public List<string> GetAspNetUsersSelectClauses() =>
            GetAspNetUsersCommands()
                .Select(c =>
                {
                    var fromIdx = c.CommandText.IndexOf("FROM", StringComparison.OrdinalIgnoreCase);
                    return fromIdx > 0 ? c.CommandText[..fromIdx] : c.CommandText;
                })
                .ToList();
    }

    private AdminService CreateAdminService(IServiceProvider scopedServices)
    {
        var db = scopedServices.GetRequiredService<AppDbContext>();
        var um = scopedServices.GetRequiredService<UserManager<ApplicationUser>>();
        var auditLog = new AuditLogService(
            new AuditLogRepository(db),
            new Mock<IHttpContextAccessor>().Object,
            NullLogger<AuditLogService>.Instance);

        return new AdminService(
            um,
            _uploadVoiceMock.Object,
            _configuration,
            _emailServiceMock.Object,
            new UserRepository(db),
            _pushServiceMock.Object,
            _blockedDevicesRepoMock.Object,
            _eventTrackerMock.Object,
            db,
            _notificationRepoMock.Object,
            _fileUrls,
            auditLog);
    }

    private AuthServices CreateAuthService(
        IServiceProvider scopedServices,
        IUploadVoice uploadVoice,
        IUploadImage? uploadImage = null)
    {
        var db = scopedServices.GetRequiredService<AppDbContext>();
        var userMgr = scopedServices.GetRequiredService<UserManager<ApplicationUser>>();
        var roleMgr = scopedServices.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = "test-only-otp-hmac-key-at-least-32-chars" }));

        return new AuthServices(
            userMgr,
            roleMgr,
            _configuration,
            uploadVoice,
            new InlineEmailQueue(_emailServiceMock.Object, otpCodes),
            uploadImage ?? Mock.Of<IUploadImage>(),
            db,
            Mock.Of<IRoomRepository>(),
            _eventTrackerMock.Object,
            Mock.Of<IBlockedDevicesService>(),
            new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
            otpCodes,
            NullLogger<AuthServices>.Instance);
    }
}
