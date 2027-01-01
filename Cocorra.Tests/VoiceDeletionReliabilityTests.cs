using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Amazon.S3.Model;
using Cocorra.BLL.Base;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.SupportService;
using Cocorra.BLL.Services.Upload;
using Cocorra.BLL.Services.UploadService;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Repository.SupportRepository;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class VoiceDeletionReliabilityTests : IDisposable
{
    private const string BucketName = "cocorra-bucket";
    private readonly string _tempRoot;
    private readonly string _webRoot;
    private readonly Mock<IWebHostEnvironment> _envMock = new();
    private readonly Mock<IAmazonS3> _s3Mock = new();
    private readonly CapturingLogger<UploadVoice> _logger = new();
    private readonly MinioSettings _settings = new()
    {
        BucketName = BucketName,
        PublicUrl = "https://s3.cocorra.com"
    };

    public VoiceDeletionReliabilityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cocorra-voice-del-{Guid.NewGuid():N}");
        _webRoot = Path.Combine(_tempRoot, "wwwroot");
        Directory.CreateDirectory(_webRoot);
        _envMock.Setup(e => e.WebRootPath).Returns(_webRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private UploadVoice CreateFastUploadVoice(TimeSpan? attemptTimeout = null, TimeSpan[]? retryDelays = null) =>
        new(_envMock.Object, _s3Mock.Object, Options.Create(_settings), _logger)
        {
            DeleteAttemptTimeout = attemptTimeout ?? TimeSpan.FromSeconds(1),
            RetryDelays = retryDelays ?? new[] { TimeSpan.Zero, TimeSpan.Zero }
        };

    // =========================================================================
    // UploadVoice retry, timeout, degraded scope, logging and local fallback
    // =========================================================================

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(1, 2, 1)]
    [InlineData(2, 3, 2)]
    public async Task DeleteVoiceAsync_SucceedsWithinRetryBudget_UsesExactAttemptsAndLogsNoError(
        int failuresBeforeSuccess,
        int expectedAttempts,
        int expectedWarnings)
    {
        var attempts = 0;
        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .Returns((DeleteObjectRequest _, CancellationToken _) =>
            {
                attempts++;
                if (attempts <= failuresBeforeSuccess)
                {
                    return Task.FromException<DeleteObjectResponse>(new AmazonS3Exception($"Transient error #{attempts}"));
                }

                return Task.FromResult(new DeleteObjectResponse());
            });

        var service = CreateFastUploadVoice();
        var userId = Guid.NewGuid();

        await service.DeleteVoiceAsync("Uploads/Voices/clip.m4a", userId, "StatusChange:Active");

        Assert.Equal(expectedAttempts, attempts);
        Assert.Equal(expectedWarnings, _logger.Entries.Count(e => e.Level == LogLevel.Warning));
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task DeleteVoiceAsync_AllAttemptsFail_DoesNotThrowAndLogsSingleStructuredError()
    {
        var attempts = 0;
        var rootCause = new AmazonS3Exception("MinIO unreachable");
        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .Returns((DeleteObjectRequest _, CancellationToken _) =>
            {
                attempts++;
                return Task.FromException<DeleteObjectResponse>(rootCause);
            });

        var service = CreateFastUploadVoice();
        var userId = Guid.NewGuid();

        await service.DeleteVoiceAsync("Uploads/Voices/orphaned.m4a", userId, "StatusChange:Banned");

        Assert.Equal(3, attempts);
        Assert.Equal(2, _logger.Entries.Count(e => e.Level == LogLevel.Warning));

        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Same(rootCause, error.Exception);
        Assert.Contains("only remaining record", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Uploads/Voices/orphaned.m4a", error.State["ObjectKey"]);
        Assert.Equal(BucketName, error.State["Bucket"]);
        Assert.Equal(userId, error.State["UserId"]);
        Assert.Equal("StatusChange:Banned", error.State["Reason"]);
        Assert.Equal(3, error.State["Attempts"]);
    }

    [Fact]
    public async Task DeleteVoiceAsync_HungAttempt_CancelledByPerAttemptTimeoutAndRetriedWithFreshToken()
    {
        var observedAttempts = 0;
        var firstTokenCancelled = false;

        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (DeleteObjectRequest _, CancellationToken ct) =>
            {
                observedAttempts++;
                Assert.True(ct.CanBeCanceled);
                Assert.False(ct.IsCancellationRequested);

                if (observedAttempts == 1)
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        firstTokenCancelled = ct.IsCancellationRequested;
                        throw;
                    }
                }

                return new DeleteObjectResponse();
            });

        var service = CreateFastUploadVoice(attemptTimeout: TimeSpan.FromMilliseconds(80));
        await service.DeleteVoiceAsync("Uploads/Voices/hung.m4a", Guid.NewGuid(), "StatusChange:Active");

        Assert.True(firstTokenCancelled);
        Assert.Equal(2, observedAttempts);
        Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task DeleteVoiceAsync_DegradedScope_MakesSingleAttemptWithoutBackoffAndRecoversAfterSuccess()
    {
        var shouldFail = true;
        var callCount = 0;
        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .Returns((DeleteObjectRequest _, CancellationToken _) =>
            {
                callCount++;
                return shouldFail
                    ? Task.FromException<DeleteObjectResponse>(new AmazonS3Exception("Outage"))
                    : Task.FromResult(new DeleteObjectResponse());
            });

        // Non-zero backoff to prove the degraded call pays zero retry delay.
        var service = CreateFastUploadVoice(retryDelays: new[] { TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5) });

        // First deletion exhausts full budget (3 attempts) and marks scope degraded.
        await service.DeleteVoiceAsync("Uploads/Voices/u1.m4a", Guid.NewGuid(), "StatusChange:Banned");
        Assert.Equal(3, callCount);

        // Second deletion in same scope makes only 1 attempt with no warning/retry.
        _logger.Entries.Clear();
        callCount = 0;
        await service.DeleteVoiceAsync("Uploads/Voices/u2.m4a", Guid.NewGuid(), "StatusChange:Banned");
        Assert.Equal(1, callCount);
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Warning);
        var degradedError = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(1, degradedError.State["Attempts"]);

        // Third deletion succeeds and clears degraded state.
        shouldFail = false;
        _logger.Entries.Clear();
        callCount = 0;
        await service.DeleteVoiceAsync("Uploads/Voices/u3.m4a", Guid.NewGuid(), "StatusChange:Active");
        Assert.Equal(1, callCount);
        Assert.Empty(_logger.Entries);

        // Fourth deletion fails again and gets the full 3-attempt budget back.
        shouldFail = true;
        _logger.Entries.Clear();
        callCount = 0;
        await service.DeleteVoiceAsync("Uploads/Voices/u4.m4a", Guid.NewGuid(), "StatusChange:Rejected");
        Assert.Equal(3, callCount);
        Assert.Equal(2, _logger.Entries.Count(e => e.Level == LogLevel.Warning));
        var recoveredError = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(3, recoveredError.State["Attempts"]);
    }

    [Fact]
    public async Task DeleteVoiceAsync_DegradedScopeHungAttempt_UsesDegradedTimeoutAndLogsSingleAttemptError()
    {
        var firstCallCount = 0;
        var secondCallCount = 0;
        var secondTokenCancelled = false;
        var failFast = true;

        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (DeleteObjectRequest _, CancellationToken ct) =>
            {
                if (failFast)
                {
                    firstCallCount++;
                    throw new AmazonS3Exception("Outage");
                }

                secondCallCount++;
                Assert.True(ct.CanBeCanceled);
                Assert.False(ct.IsCancellationRequested);

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    secondTokenCancelled = ct.IsCancellationRequested;
                    throw;
                }

                return new DeleteObjectResponse();
            });

        var service = new UploadVoice(_envMock.Object, _s3Mock.Object, Options.Create(_settings), _logger)
        {
            DeleteAttemptTimeout = TimeSpan.FromSeconds(30),
            DegradedAttemptTimeout = TimeSpan.FromMilliseconds(100),
            RetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero }
        };

        await service.DeleteVoiceAsync("Uploads/Voices/degraded-trigger.m4a", Guid.NewGuid(), "StatusChange:Banned");
        Assert.Equal(3, firstCallCount);

        _logger.Entries.Clear();
        failFast = false;
        var userId = Guid.NewGuid();

        await service
            .DeleteVoiceAsync("Uploads/Voices/degraded-hung.m4a", userId, "StatusChange:Banned")
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(secondTokenCancelled);
        Assert.Equal(1, secondCallCount);
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Warning);

        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal("Uploads/Voices/degraded-hung.m4a", error.State["ObjectKey"]);
        Assert.Equal(BucketName, error.State["Bucket"]);
        Assert.Equal(userId, error.State["UserId"]);
        Assert.Equal("StatusChange:Banned", error.State["Reason"]);
        Assert.Equal(1, error.State["Attempts"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Error:NoFile")]
    [InlineData("Error:ServerException")]
    [InlineData("  error:FakeVoice  ")]
    public async Task DeleteVoiceAsync_BlankOrErrorMarker_IsNoOp(string? voicePath)
    {
        var service = CreateFastUploadVoice();

        await service.DeleteVoiceAsync(voicePath, Guid.NewGuid(), "RegistrationRollback");

        _s3Mock.Verify(
            s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(_logger.Entries);
    }

    [Fact]
    public async Task DeleteVoiceAsync_ForeignBucketPresignedUrl_LogsErrorWithoutKeyOrQueryString()
    {
        const string secretQuery = "X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Signature=supersecretvalue999";
        var url = $"https://s3.cocorra.com/foreign-bucket/Uploads/Voices/legacy.m4a?{secretQuery}";
        var userId = Guid.NewGuid();
        var service = CreateFastUploadVoice();

        await service.DeleteVoiceAsync(url, userId, "StatusChange:Active");

        _s3Mock.Verify(
            s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.False(error.State.ContainsKey("ObjectKey"));
        Assert.Equal(BucketName, error.State["Bucket"]);
        Assert.Equal(userId, error.State["UserId"]);
        Assert.Equal("StatusChange:Active", error.State["Reason"]);
        Assert.Equal(0, error.State["Attempts"]);
        Assert.Contains("https://s3.cocorra.com/foreign-bucket/Uploads/Voices/legacy.m4a", error.Message);
        Assert.DoesNotContain("supersecretvalue999", error.Message);
        Assert.DoesNotContain("X-Amz-Signature", error.Message);
        Assert.All(error.State.Values, v =>
        {
            if (v is string s)
            {
                Assert.DoesNotContain("supersecretvalue999", s);
                Assert.DoesNotContain("X-Amz-Signature", s);
            }
        });
    }

    [Theory]
    [InlineData("Uploads/Voices/unix-style.mp3")]
    [InlineData(@"Uploads\Voices\win-style.mp3")]
    [InlineData("/Uploads/Voices/leading-slash.mp3")]
    public async Task DeleteVoiceAsync_LegacyFileInsideWebRoot_DeletesForBothSeparatorStyles(string storedPath)
    {
        var voicesDir = Path.Combine(_webRoot, "Uploads", "Voices");
        Directory.CreateDirectory(voicesDir);
        var fileName = Path.GetFileName(storedPath.Replace('\\', '/'));
        var localFile = Path.Combine(voicesDir, fileName);
        await File.WriteAllTextAsync(localFile, "legacy-audio");

        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        await CreateFastUploadVoice().DeleteVoiceAsync(storedPath, Guid.NewGuid(), "AccountDeletion");

        Assert.False(File.Exists(localFile));
    }

    [Fact]
    public async Task DeleteVoiceAsync_TraversalSiblingPrefixAndRootedPaths_NeverDeleteOutsideWebRoot()
    {
        var outsideFile = Path.Combine(_tempRoot, "outside.mp3");
        await File.WriteAllTextAsync(outsideFile, "must-survive");

        var siblingDir = Path.Combine(_tempRoot, "wwwroot-evil");
        Directory.CreateDirectory(siblingDir);
        var siblingFile = Path.Combine(siblingDir, "secret.mp3");
        await File.WriteAllTextAsync(siblingFile, "must-survive");

        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        var service = CreateFastUploadVoice();
        var dangerousPaths = new[]
        {
            "../outside.mp3",
            @"..\outside.mp3",
            "Uploads/../../outside.mp3",
            "../wwwroot-evil/secret.mp3",
            outsideFile
        };

        foreach (var path in dangerousPaths)
        {
            await service.DeleteVoiceAsync(path, Guid.NewGuid(), "StatusChange:Banned");
        }

        Assert.True(File.Exists(outsideFile));
        Assert.True(File.Exists(siblingFile));
    }

    [Fact]
    public async Task DeleteVoiceAsync_S3Fails_LegacyLocalCleanupStillRuns()
    {
        var voicesDir = Path.Combine(_webRoot, "Uploads", "Voices");
        Directory.CreateDirectory(voicesDir);
        var localFile = Path.Combine(voicesDir, "fallback.mp3");
        await File.WriteAllTextAsync(localFile, "legacy-audio");

        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonS3Exception("MinIO down"));

        await CreateFastUploadVoice().DeleteVoiceAsync("Uploads/Voices/fallback.mp3", Guid.NewGuid(), "StatusChange:Active");

        Assert.False(File.Exists(localFile));
        Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task DeleteVoiceAsync_LocalDeleteFails_LogsErrorWithoutThrowingOrRetrying()
    {
        _s3Mock
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteObjectResponse());

        if (OperatingSystem.IsWindows())
        {
            var voicesDir = Path.Combine(_webRoot, "Uploads", "Voices");
            Directory.CreateDirectory(voicesDir);
            var lockedFile = Path.Combine(voicesDir, "locked.mp3");
            await File.WriteAllTextAsync(lockedFile, "locked-audio");

            using var lockHandle = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            await CreateFastUploadVoice().DeleteVoiceAsync("Uploads/Voices/locked.mp3", Guid.NewGuid(), "AccountDeletion");

            Assert.True(File.Exists(lockedFile));
            var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
            Assert.IsType<IOException>(error.Exception);
            Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Warning);
        }
        else
        {
            await CreateFastUploadVoice().DeleteVoiceAsync("Uploads/Voices/bad\0name.mp3", Guid.NewGuid(), "AccountDeletion");

            var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
            Assert.NotNull(error.Exception);
            Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Warning);
        }
    }

    // =========================================================================
    // Caller tests: Admin status transitions, DeviceBlock, ReportBan, Register
    // =========================================================================

    [Theory]
    [InlineData(UserStatus.Active)]
    [InlineData(UserStatus.Rejected)]
    [InlineData(UserStatus.Banned)]
    [InlineData(UserStatus.ReRecord)]
    public async Task AdminStatusTransition_WhenS3Fails_CommitsStatusNullsVoicePathAndLogsError(UserStatus decision)
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        var services = BuildIdentityServiceProvider(conn);
        using var provider = services;
        var user = await SeedUserAsync(provider, UserStatus.Pending, "Uploads/Voices/review-sample.m4a");

        var failingS3 = new Mock<IAmazonS3>();
        failingS3
            .Setup(s => s.DeleteObjectAsync(It.IsAny<DeleteObjectRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonS3Exception("MinIO outage"));

        var voiceLogger = new CapturingLogger<UploadVoice>();
        var uploadVoice = new UploadVoice(_envMock.Object, failingS3.Object, Options.Create(_settings), voiceLogger)
        {
            RetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero }
        };

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var adminService = CreateAdminService(db, um, uploadVoice);

            var response = await adminService.ChangeUserStatusAsync(
                user.Id, decision, "Verified review decision", Guid.NewGuid(), callerIsAdmin: true);

            Assert.True(response.Succeeded);
        }

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.Equal(decision, persisted.Status);
            Assert.Null(persisted.VoiceVerificationPath);
        }

        var error = Assert.Single(voiceLogger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal("Uploads/Voices/review-sample.m4a", error.State["ObjectKey"]);
        Assert.Equal(BucketName, error.State["Bucket"]);
        Assert.Equal(user.Id, error.State["UserId"]);
        Assert.Equal($"StatusChange:{decision}", error.State["Reason"]);
        Assert.Equal(3, error.State["Attempts"]);
    }

    [Fact]
    public async Task BlockDeviceAndEmailAsync_Success_NullsPersistedVoicePathAndDeletesRecording()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        using var provider = BuildIdentityServiceProvider(conn);
        var user = await SeedUserAsync(provider, UserStatus.Pending, "Uploads/Voices/device-block.m4a");

        var uploadVoiceMock = new Mock<IUploadVoice>();
        var blockedDevicesMock = new Mock<IBlockedDevicesRepository>();
        blockedDevicesMock.Setup(b => b.BlockAllDevicesForUserAsync(user.Id)).ReturnsAsync(1);

        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var adminService = CreateAdminService(db, um, uploadVoiceMock.Object, blockedDevicesMock.Object);

            var result = await adminService.BlockDeviceAndEmailAsync(
                new BlockDeviceAndEmailDto { Email = user.Email!, Reason = "Severe abuse" },
                Guid.NewGuid());

            Assert.True(result.Succeeded);
        }

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.Equal(UserStatus.Banned, persisted.Status);
            Assert.Null(persisted.VoiceVerificationPath);
        }

        uploadVoiceMock.Verify(
            v => v.DeleteVoiceAsync("Uploads/Voices/device-block.m4a", user.Id, "DeviceBlock"),
            Times.Once);
    }

    [Fact]
    public async Task BlockDeviceAndEmailAsync_WhenUserUpdateFails_DoesNotDeleteVoiceRecording()
    {
        using var host = new SqliteTestHost();
        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            Email = "fail-block@cocorra.test",
            Status = UserStatus.Pending,
            VoiceVerificationPath = "Uploads/Voices/keep-on-fail.m4a"
        };

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByEmailAsync(user.Email)).ReturnsAsync(user);
        userManagerMock.Setup(m => m.IsInRoleAsync(user, AppRoles.Admin)).ReturnsAsync(false);
        userManagerMock.Setup(m => m.UpdateAsync(user))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "ConcurrencyFailure", Description = "Conflict" }));

        var uploadVoiceMock = new Mock<IUploadVoice>();
        var blockedDevicesMock = new Mock<IBlockedDevicesRepository>();
        var adminService = CreateAdminService(db, userManagerMock.Object, uploadVoiceMock.Object, blockedDevicesMock.Object);

        var result = await adminService.BlockDeviceAndEmailAsync(
            new BlockDeviceAndEmailDto { Email = user.Email, Reason = "Severe abuse" },
            Guid.NewGuid());

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        uploadVoiceMock.Verify(
            v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()),
            Times.Never);
        blockedDevicesMock.Verify(b => b.BlockAllDevicesForUserAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task ReportBan_Success_NullsPersistedVoicePathAndDeletesRecording()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        using var provider = BuildIdentityServiceProvider(conn);
        var reporter = await SeedUserAsync(provider, UserStatus.Active, null, "reporter@cocorra.test");
        var target = await SeedUserAsync(provider, UserStatus.Active, "Uploads/Voices/report-ban.m4a", "target@cocorra.test");

        Guid reportId;
        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var report = new Report
            {
                Id = Guid.NewGuid(),
                ReporterId = reporter.Id,
                ReportedUserId = target.Id,
                Category = ReportCategory.Harassment,
                Description = "Abusive conduct",
                Status = "Open",
                StatusCode = ReportStatus.Open
            };
            db.Reports.Add(report);
            await db.SaveChangesAsync();
            reportId = report.Id;
        }

        var uploadVoiceMock = new Mock<IUploadVoice>();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var supportService = CreateSupportService(db, um, uploadVoiceMock.Object);

            var result = await supportService.TakeActionOnReportAsync(
                reportId,
                new TakeReportActionDto { Action = AdminReportAction.BanUser, Reason = "Confirmed violation" },
                Guid.NewGuid(),
                callerIsAdmin: true);

            Assert.True(result.Succeeded);
        }

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == target.Id);
            Assert.Equal(UserStatus.Banned, persisted.Status);
            Assert.Null(persisted.VoiceVerificationPath);
        }

        uploadVoiceMock.Verify(
            v => v.DeleteVoiceAsync("Uploads/Voices/report-ban.m4a", target.Id, "ReportBan"),
            Times.Once);
    }

    [Fact]
    public async Task ReportBan_WhenUserUpdateFails_DoesNotDeleteVoiceRecording()
    {
        var reportedUserId = Guid.NewGuid();
        var reportedUser = new ApplicationUser
        {
            Id = reportedUserId,
            Email = "target-fail@cocorra.test",
            Status = UserStatus.Active,
            VoiceVerificationPath = "Uploads/Voices/report-keep.m4a"
        };
        var report = new Report
        {
            Id = Guid.NewGuid(),
            ReporterId = Guid.NewGuid(),
            ReportedUserId = reportedUserId,
            Category = ReportCategory.Harassment,
            Status = "Open",
            StatusCode = ReportStatus.Open
        };

        var supportRepoMock = new Mock<ISupportRepository>();
        supportRepoMock.Setup(r => r.GetReportByIdAsync(report.Id)).ReturnsAsync(report);

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(reportedUserId.ToString())).ReturnsAsync(reportedUser);
        userManagerMock.Setup(m => m.GetRolesAsync(reportedUser)).ReturnsAsync(new List<string> { AppRoles.User });
        userManagerMock.Setup(m => m.UpdateAsync(reportedUser))
            .ReturnsAsync(IdentityResult.Failed(new IdentityError { Code = "ConcurrencyFailure", Description = "Conflict" }));

        var uploadVoiceMock = new Mock<IUploadVoice>();
        var notificationRepoMock = new Mock<INotificationRepository>();
        var realTimeMock = new Mock<IRealTimeNotifier>();
        var pushMock = new Mock<IPushNotificationService>();
        var supportService = new SupportService(
            supportRepoMock.Object,
            Mock.Of<IUploadImage>(),
            uploadVoiceMock.Object,
            userManagerMock.Object,
            notificationRepoMock.Object,
            realTimeMock.Object,
            pushMock.Object,
            Mock.Of<IEventTracker>(),
            NullLogger<SupportService>.Instance,
            new FakePrivateFileUrlIssuer(),
            new ConfigurationBuilder().Build());

        var result = await supportService.TakeActionOnReportAsync(
            report.Id,
            new TakeReportActionDto { Action = AdminReportAction.BanUser, Reason = "Confirmed violation" },
            Guid.NewGuid(),
            callerIsAdmin: true);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.Equal(ReportStatus.Open, report.StatusCode);
        uploadVoiceMock.Verify(
            v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()),
            Times.Never);
        supportRepoMock.Verify(r => r.UpdateReportAsync(It.IsAny<Report>()), Times.Never);
        notificationRepoMock.Verify(n => n.AddAsync(It.IsAny<Notification>()), Times.Never);
        realTimeMock.Verify(r => r.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()), Times.Never);
        pushMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task RegisterAsync_WhenRollbackThrowsOnBrokenConnection_StillDeletesVoiceAndProfilePicture()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        using var provider = BuildIdentityServiceProvider(conn);
        var uploadVoiceMock = new Mock<IUploadVoice>();
        uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/reg-voice.m4a");
        var uploadImageMock = new Mock<IUploadImage>();
        uploadImageMock.Setup(i => i.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>()))
            .ReturnsAsync("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/reg-pic.jpg");

        var authLogger = new CapturingLogger<AuthServices>();

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleMgrMock = TestIdentityHelper.CreateMockRoleManager();
        roleMgrMock.Setup(r => r.RoleExistsAsync("User")).ReturnsAsync(() =>
        {
            // Close the underlying connection before throwing so transaction.RollbackAsync() fails.
            conn.Close();
            throw new InvalidOperationException("Simulated downstream failure");
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JWTSetting:securityKey"] = "VeryLongSecretKeyForTestingJwtTokens12345!#@$",
                ["JWTSetting:ValidIssuer"] = "CocorraTestIssuer",
                ["JWTSetting:ValidAudience"] = "CocorraTestAudience"
            })
            .Build();

        var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = "test-only-otp-hmac-key-at-least-32-chars" }));
        var authService = new AuthServices(
            userMgr,
            roleMgrMock.Object,
            config,
            uploadVoiceMock.Object,
            new InlineEmailQueue(Mock.Of<IEmailService>(), otpCodes),
            uploadImageMock.Object,
            db,
            Mock.Of<IRoomRepository>(),
            Mock.Of<IEventTracker>(),
            Mock.Of<IBlockedDevicesService>(),
            new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
            otpCodes,
            authLogger);

        var result = await authService.RegisterAsync(new RegisterDto
        {
            FirstName = "Test",
            LastName = "User",
            Age = 24,
            Email = "rollback-fail@cocorra.test",
            Password = "Password123!",
            ConfirmPassword = "Password123!",
            VoiceVerification = Mock.Of<IFormFile>(),
            ProfilePicture = Mock.Of<IFormFile>()
        });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("Registration failed. Please try again.", result.Message);

        uploadVoiceMock.Verify(
            v => v.DeleteVoiceAsync("Uploads/Voices/reg-voice.m4a", null, "RegistrationRollback"),
            Times.Once);
        uploadImageMock.Verify(
            i => i.DeleteImage("https://s3.cocorra.com/cocorra-bucket/Uploads/img/Profiles/reg-pic.jpg"),
            Times.Once);
        Assert.Contains(authLogger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("roll back", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(authLogger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Registration failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReRecordVoiceAsync_SaveVoiceRefused_ReturnsFileTooLargeKeepsOldRecordingAndLeavesUserUnchanged()
    {
        const string oldVoicePath = "Uploads/Voices/old-voice.m4a";
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        using var provider = BuildIdentityServiceProvider(conn);
        var user = await SeedUserAsync(provider, UserStatus.ReRecord, oldVoicePath);

        var uploadVoiceMock = new Mock<IUploadVoice>();
        uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Error:FileTooLarge");
        var eventTrackerMock = new Mock<IEventTracker>();

        using (var scope = provider.CreateScope())
        {
            var authService = CreateAuthService(scope.ServiceProvider, uploadVoiceMock.Object, eventTrackerMock.Object);

            var result = await authService.ReRecordVoiceAsync(user.Email!, Mock.Of<IFormFile>());

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(ErrorCodes.FileTooLarge, result.ErrorCode);
        }

        uploadVoiceMock.Verify(
            v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()),
            Times.Never);
        eventTrackerMock.Verify(
            t => t.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()),
            Times.Never);

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.Equal(oldVoicePath, persisted.VoiceVerificationPath);
            Assert.Equal(UserStatus.ReRecord, persisted.Status);
        }
    }

    [Fact]
    public async Task ReRecordVoiceAsync_UserUpdateFails_DeletesOnlyNewRecordingAndLeavesUserUnchanged()
    {
        const string oldVoicePath = "Uploads/Voices/old-voice.m4a";
        const string newVoicePath = "Uploads/Voices/new-voice.m4a";
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        using var provider = BuildIdentityServiceProvider(conn);
        var user = await SeedUserAsync(provider, UserStatus.ReRecord, oldVoicePath);

        var uploadVoiceMock = new Mock<IUploadVoice>();
        uploadVoiceMock
            .Setup(v => v.SaveVoice(It.IsAny<IFormFile>()))
            .Returns(async (IFormFile _) =>
            {
                using var raceScope = provider.CreateScope();
                var raceDb = raceScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await raceDb.Users
                    .Where(u => u.Id == user.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));
                return newVoicePath;
            });
        var eventTrackerMock = new Mock<IEventTracker>();

        using (var scope = provider.CreateScope())
        {
            var authService = CreateAuthService(scope.ServiceProvider, uploadVoiceMock.Object, eventTrackerMock.Object);

            var result = await authService.ReRecordVoiceAsync(user.Email!, Mock.Of<IFormFile>());

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal("Failed to update voice verification.", result.Message);
        }

        uploadVoiceMock.Verify(
            v => v.DeleteVoiceAsync(newVoicePath, user.Id, "ReRecordUpdateFailed"),
            Times.Once);
        uploadVoiceMock.Verify(
            v => v.DeleteVoiceAsync(oldVoicePath, It.IsAny<Guid?>(), It.IsAny<string>()),
            Times.Never);
        eventTrackerMock.Verify(
            t => t.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()),
            Times.Never);

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.Equal(oldVoicePath, persisted.VoiceVerificationPath);
            Assert.Equal(UserStatus.ReRecord, persisted.Status);
        }
    }

    [Fact]
    public async Task ReRecordVoiceAsync_Success_PersistsNewPathAndDeletesOldOnlyAfterSave()
    {
        const string oldVoicePath = "Uploads/Voices/old-voice.m4a";
        const string newVoicePath = "Uploads/Voices/new-voice.m4a";
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();

        using var provider = BuildIdentityServiceProvider(conn);
        var user = await SeedUserAsync(provider, UserStatus.ReRecord, oldVoicePath);

        var deletedCalls = new List<(string? Path, Guid? UserId, string Reason, string? PersistedPath, UserStatus PersistedStatus)>();
        var uploadVoiceMock = new Mock<IUploadVoice>();
        uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync(newVoicePath);
        uploadVoiceMock
            .Setup(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()))
            .Returns(async (string? path, Guid? userId, string reason) =>
            {
                using var checkScope = provider.CreateScope();
                var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var snapshot = await checkDb.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
                deletedCalls.Add((path, userId, reason, snapshot.VoiceVerificationPath, snapshot.Status));
            });
        var eventTrackerMock = new Mock<IEventTracker>();

        using (var scope = provider.CreateScope())
        {
            var authService = CreateAuthService(scope.ServiceProvider, uploadVoiceMock.Object, eventTrackerMock.Object);

            var result = await authService.ReRecordVoiceAsync(user.Email!, Mock.Of<IFormFile>());

            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        }

        var deleteCall = Assert.Single(deletedCalls);
        Assert.Equal((oldVoicePath, (Guid?)user.Id, "ReRecordUpload", newVoicePath, UserStatus.Pending), deleteCall);
        eventTrackerMock.Verify(
            t => t.Track(EventTypes.VoiceVerificationSubmitted, user.Id, null),
            Times.Once);

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.Equal(newVoicePath, persisted.VoiceVerificationPath);
            Assert.Equal(UserStatus.Pending, persisted.Status);
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static ServiceProvider BuildIdentityServiceProvider(SqliteConnection conn)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(options => options.UseSqlite(conn));
        sc.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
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

        var provider = sc.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var roleMgr = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in AppRoles.All)
        {
            roleMgr.CreateAsync(new IdentityRole<Guid>(role)).GetAwaiter().GetResult();
        }

        return provider;
    }

    private static async Task<ApplicationUser> SeedUserAsync(
        ServiceProvider provider,
        UserStatus status,
        string? voicePath,
        string? email = null)
    {
        using var scope = provider.CreateScope();
        var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var resolvedEmail = email ?? $"user-{Guid.NewGuid():N}@cocorra.test";
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = resolvedEmail,
            Email = resolvedEmail,
            FirstName = "Voice",
            LastName = "Tester",
            Status = status,
            VoiceVerificationPath = voicePath,
            CreatedAt = DateTime.UtcNow
        };
        Assert.True((await um.CreateAsync(user, "Password123")).Succeeded);
        Assert.True((await um.AddToRoleAsync(user, AppRoles.User)).Succeeded);
        return user;
    }

    private static AdminService CreateAdminService(
        AppDbContext db,
        UserManager<ApplicationUser> userManager,
        IUploadVoice uploadVoice,
        IBlockedDevicesRepository? blockedDevicesRepo = null) =>
        new(
            userManager,
            uploadVoice,
            new ConfigurationBuilder().Build(),
            Mock.Of<IEmailService>(),
            new UserRepository(db),
            Mock.Of<IPushNotificationService>(),
            blockedDevicesRepo ?? Mock.Of<IBlockedDevicesRepository>(),
            Mock.Of<IEventTracker>(),
            db,
            Mock.Of<INotificationRepository>(),
            new FakePrivateFileUrlIssuer());

    private static SupportService CreateSupportService(
        AppDbContext db,
        UserManager<ApplicationUser> userManager,
        IUploadVoice uploadVoice) =>
        new(
            new SupportRepository(db),
            Mock.Of<IUploadImage>(),
            uploadVoice,
            userManager,
            new NotificationRepository(db),
            Mock.Of<IRealTimeNotifier>(),
            Mock.Of<IPushNotificationService>(),
            Mock.Of<IEventTracker>(),
            NullLogger<SupportService>.Instance,
            new FakePrivateFileUrlIssuer(),
            new ConfigurationBuilder().Build());

    private static AuthServices CreateAuthService(
        IServiceProvider scopedServices,
        IUploadVoice uploadVoice,
        IEventTracker eventTracker)
    {
        var db = scopedServices.GetRequiredService<AppDbContext>();
        var userMgr = scopedServices.GetRequiredService<UserManager<ApplicationUser>>();
        var roleMgr = scopedServices.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JWTSetting:securityKey"] = "VeryLongSecretKeyForTestingJwtTokens12345!#@$",
                ["JWTSetting:ValidIssuer"] = "CocorraTestIssuer",
                ["JWTSetting:ValidAudience"] = "CocorraTestAudience"
            })
            .Build();
        var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = "test-only-otp-hmac-key-at-least-32-chars" }));

        return new AuthServices(
            userMgr,
            roleMgr,
            config,
            uploadVoice,
            new InlineEmailQueue(Mock.Of<IEmailService>(), otpCodes),
            Mock.Of<IUploadImage>(),
            db,
            Mock.Of<IRoomRepository>(),
            eventTracker,
            Mock.Of<IBlockedDevicesService>(),
            new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
            otpCodes,
            NullLogger<AuthServices>.Instance);
    }

    private sealed record CapturedLogEntry(
        LogLevel Level,
        Exception? Exception,
        string Message,
        IReadOnlyDictionary<string, object?> State);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<CapturedLogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var props = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> kvps)
            {
                foreach (var kvp in kvps)
                {
                    props[kvp.Key] = kvp.Value;
                }
            }

            Entries.Add(new CapturedLogEntry(logLevel, exception, formatter(state, exception), props));
        }
    }
}
