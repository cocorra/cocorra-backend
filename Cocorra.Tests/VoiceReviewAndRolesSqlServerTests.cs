using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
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
using Cocorra.BLL.Services.RolesService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.SupportService;
using Cocorra.BLL.Services.Upload;
using Cocorra.BLL.Services.VoiceReviewService;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.DTOS.Role;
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
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public sealed class VoiceReviewAndRolesSqlServerTests
{
    private const string PreviousMigration = "20261228124858_AddRoomCategories";

    internal static IConfiguration CreateConfiguration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JWTSetting:securityKey"] = "TestSqlVoiceReviewSafetyKey_AtLeast32Chars_123456!",
                ["AppSettings:BaseUrl"] = "https://api.cocorra.test"
            })
            .Build();

    private static ServiceProvider BuildRetryingProvider(string connectionString, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options =>
        {
            options.UseSqlServer(connectionString, sql =>
            {
                sql.MigrationsAssembly("Cocorra.DAL");
                sql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(3), null);
            });
            if (interceptors.Length > 0)
                options.AddInterceptors(interceptors);
        });
        services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = true;
            options.Lockout.AllowedForNewUsers = false;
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

    [LocalDbFact]
    public async Task Migration_AddUserVoiceVerificationVersion_BackfillsAllowsLegacyInsertHasNoPendingChangesAndDropsOnDown()
    {
        var dbName = $"CocorraVoiceVerMigIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

        var legacyBeforeId = Guid.NewGuid();
        var legacyAfterId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            await using (var db = new AppDbContext(options))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(PreviousMigration);

                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [AspNetUsers]
                        ([Id], [AccessFailedCount], [Age], [CreateAt], [Email], [EmailConfirmed], [FirstName], [LastName],
                         [LockoutEnabled], [NormalizedEmail], [NormalizedUserName], [PhoneNumberConfirmed],
                         [RefreshTokenExpiryTime], [SecurityStamp], [Status], [TwoFactorEnabled], [UserName])
                    VALUES
                        ({legacyBeforeId}, 0, 27, {now}, {"before@mig.test"}, 1, {"Legacy"}, {"Before"},
                         0, {"BEFORE@MIG.TEST"}, {"BEFORE@MIG.TEST"}, 0,
                         {now}, {Guid.NewGuid().ToString()}, {(int)UserStatus.Pending}, 0, {"before@mig.test"});");

                await migrator.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var verifyDb = new AppDbContext(options))
            {
                var beforeUser = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == legacyBeforeId);
                Assert.Equal(0, beforeUser.VoiceVerificationVersion);
                Assert.Null(beforeUser.VoiceVerificationSubmittedAtUtc);

                await verifyDb.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [AspNetUsers]
                        ([Id], [AccessFailedCount], [Age], [CreateAt], [Email], [EmailConfirmed], [FirstName], [LastName],
                         [LockoutEnabled], [NormalizedEmail], [NormalizedUserName], [PhoneNumberConfirmed],
                         [RefreshTokenExpiryTime], [SecurityStamp], [Status], [TwoFactorEnabled], [UserName])
                    VALUES
                        ({legacyAfterId}, 0, 25, {now}, {"after@mig.test"}, 1, {"Legacy"}, {"After"},
                         0, {"AFTER@MIG.TEST"}, {"AFTER@MIG.TEST"}, 0,
                         {now}, {Guid.NewGuid().ToString()}, {(int)UserStatus.Pending}, 0, {"after@mig.test"});");
            }

            await using (var verifyAfterDb = new AppDbContext(options))
            {
                var afterUser = await verifyAfterDb.Users.AsNoTracking().SingleAsync(u => u.Id == legacyAfterId);
                Assert.Equal(0, afterUser.VoiceVerificationVersion);
                Assert.Null(afterUser.VoiceVerificationSubmittedAtUtc);
            }

            await using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT c.name, t.name, c.is_nullable, dc.definition
                    FROM sys.columns c
                    JOIN sys.types t ON c.user_type_id = t.user_type_id
                    LEFT JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
                    WHERE c.object_id = OBJECT_ID(N'[dbo].[AspNetUsers]')
                      AND c.name IN (N'VoiceVerificationVersion', N'VoiceVerificationSubmittedAtUtc')
                    ORDER BY c.name;";

                var columns = new Dictionary<string, (string TypeName, bool IsNullable, string? DefaultDef)>();
                await using (var reader = await cmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        columns[reader.GetString(0)] = (
                            reader.GetString(1),
                            reader.GetBoolean(2),
                            reader.IsDBNull(3) ? null : reader.GetString(3));
                    }
                }

                Assert.True(columns.TryGetValue("VoiceVerificationVersion", out var versionCol));
                Assert.Equal("int", versionCol.TypeName);
                Assert.False(versionCol.IsNullable);
                Assert.NotNull(versionCol.DefaultDef);
                Assert.Contains("0", versionCol.DefaultDef);

                Assert.True(columns.TryGetValue("VoiceVerificationSubmittedAtUtc", out var submittedCol));
                Assert.Equal("datetime2", submittedCol.TypeName);
                Assert.True(submittedCol.IsNullable);
            }

            await using (var downDb = new AppDbContext(options))
            {
                var migrator = downDb.GetService<IMigrator>();
                await migrator.MigrateAsync(PreviousMigration);
            }

            await using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT COUNT(*)
                    FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'[dbo].[AspNetUsers]')
                      AND name IN (N'VoiceVerificationVersion', N'VoiceVerificationSubmittedAtUtc');";

                Assert.Equal(0, (int)(await cmd.ExecuteScalarAsync())!);
            }
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task VoiceReview_WithSqlServerRetryStrategy_GuardsStaleReplacementAndConcurrentDecisionsAtomically()
    {
        var dbName = $"CocorraVoiceSafetyIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        await using var provider = BuildRetryingProvider(connectionString);
        var config = CreateConfiguration();
        var dpProvider = new EphemeralDataProtectionProvider();

        try
        {
            Guid applicantId;
            Guid banApplicantId;
            Guid deleteApplicantId;
            var baseTime = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "sql-applicant@cocorra.test",
                    Email = "sql-applicant@cocorra.test",
                    FirstName = "Sql",
                    LastName = "Applicant",
                    Age = 27,
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = "Uploads/Voices/sql-v1.m4a",
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = baseTime,
                    CreatedAt = baseTime
                };
                Assert.True((await um.CreateAsync(user, "Password123")).Succeeded);
                Assert.True((await um.AddToRoleAsync(user, AppRoles.User)).Succeeded);
                applicantId = user.Id;

                var newerUser = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "sql-newer@cocorra.test",
                    Email = "sql-newer@cocorra.test",
                    FirstName = "Sql",
                    LastName = "Newer",
                    Age = 28,
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = "Uploads/Voices/sql-newer.m4a",
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = null,
                    CreatedAt = baseTime.AddMinutes(30)
                };
                Assert.True((await um.CreateAsync(newerUser, "Password123")).Succeeded);
                Assert.True((await um.AddToRoleAsync(newerUser, AppRoles.User)).Succeeded);

                var banUser = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "sql-ban@cocorra.test",
                    Email = "sql-ban@cocorra.test",
                    FirstName = "Sql",
                    LastName = "Ban",
                    Age = 26,
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = "Uploads/Voices/sql-ban.m4a",
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = baseTime.AddMinutes(40),
                    CreatedAt = baseTime.AddMinutes(40)
                };
                Assert.True((await um.CreateAsync(banUser, "Password123")).Succeeded);
                Assert.True((await um.AddToRoleAsync(banUser, AppRoles.User)).Succeeded);
                banApplicantId = banUser.Id;

                var delUser = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "sql-del@cocorra.test",
                    Email = "sql-del@cocorra.test",
                    FirstName = "Sql",
                    LastName = "Delete",
                    Age = 26,
                    Status = UserStatus.Pending,
                    VoiceVerificationPath = "Uploads/Voices/sql-del.m4a",
                    VoiceVerificationVersion = 1,
                    VoiceVerificationSubmittedAtUtc = baseTime.AddMinutes(50),
                    CreatedAt = baseTime.AddMinutes(50)
                };
                Assert.True((await um.CreateAsync(delUser, "Password123")).Succeeded);
                Assert.True((await um.AddToRoleAsync(delUser, AppRoles.User)).Succeeded);
                deleteApplicantId = delUser.Id;
            }

            AdminService CreateAdminService(IServiceProvider sp, FakePrivateFileUrlIssuer fileUrls)
            {
                var db = sp.GetRequiredService<AppDbContext>();
                var um = sp.GetRequiredService<UserManager<ApplicationUser>>();
                var userRepo = new UserRepository(db);
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                return new AdminService(
                    um,
                    Mock.Of<IUploadVoice>(),
                    config,
                    Mock.Of<IEmailService>(),
                    userRepo,
                    Mock.Of<IPushNotificationService>(),
                    Mock.Of<IBlockedDevicesRepository>(),
                    Mock.Of<IEventTracker>(),
                    db,
                    Mock.Of<INotificationRepository>(),
                    fileUrls,
                    auditLog);
            }

            VoiceReviewService CreateVoiceService(IServiceProvider sp, FakePrivateFileUrlIssuer fileUrls)
            {
                var db = sp.GetRequiredService<AppDbContext>();
                var userRepo = new UserRepository(db);
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                var adminSvc = CreateAdminService(sp, fileUrls);
                return new VoiceReviewService(userRepo, adminSvc, fileUrls, auditLog, dpProvider, config);
            }

            string v1ReviewId;
            string banReviewId;
            string deleteReviewId;
            await using (var s1 = provider.CreateAsyncScope())
            {
                var svc = CreateVoiceService(s1.ServiceProvider, new FakePrivateFileUrlIssuer());
                var queueBefore = (await svc.GetPendingAsync()).Data!.ToList();
                Assert.Equal(4, queueBefore.Count);
                Assert.Equal(baseTime, queueBefore[0].SubmittedAtUtc);
                Assert.Equal(baseTime.AddMinutes(30), queueBefore[1].SubmittedAtUtc);
                v1ReviewId = queueBefore[0].ReviewId;
                banReviewId = queueBefore[2].ReviewId;
                deleteReviewId = queueBefore[3].ReviewId;

                var sentBack = await svc.DecideAsync(
                    v1ReviewId,
                    new VoiceReviewDecisionDto { Decision = UserStatus.ReRecord, Reason = "Too noisy" },
                    Guid.NewGuid());
                Assert.True(sentBack.Succeeded);
            }

            // Pre-issued ReviewIds become invalid on real SQL Server after ban and account deletion.
            await using (var banDelScope = provider.CreateAsyncScope())
            {
                var db = banDelScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var um = banDelScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var adminSvc = CreateAdminService(banDelScope.ServiceProvider, new FakePrivateFileUrlIssuer());
                Assert.True((await adminSvc.ChangeUserStatusAsync(banApplicantId, UserStatus.Banned, "Confirmed abuse", Guid.NewGuid(), callerIsAdmin: true)).Succeeded);

                var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = "test-only-otp-hmac-key-at-least-32-chars" }));
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                var deletionSvc = new AccountDeletionService(
                    um,
                    db,
                    Mock.Of<IRoomService>(),
                    Mock.Of<ILiveKitService>(),
                    Mock.Of<IUploadVoice>(),
                    Mock.Of<IUploadImage>(),
                    new InlineEmailQueue(Mock.Of<IEmailService>(), otpCodes),
                    auditLog,
                    Mock.Of<IEventTracker>(),
                    Mock.Of<IUserSessionTerminator>(),
                    config,
                    TimeProvider.System);
                Assert.True((await deletionSvc.DeleteOwnAccountAsync(deleteApplicantId)).Succeeded);
            }

            await using (var reUploadScope = provider.CreateAsyncScope())
            {
                var db = reUploadScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var um = reUploadScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var rm = reUploadScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                var uploadMock = new Mock<IUploadVoice>();
                uploadMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/sql-v2.m4a");
                var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = "test-only-otp-hmac-key-at-least-32-chars" }));
                var auth = new AuthServices(
                    um,
                    rm,
                    config,
                    uploadMock.Object,
                    new InlineEmailQueue(Mock.Of<IEmailService>(), otpCodes),
                    Mock.Of<IUploadImage>(),
                    db,
                    Mock.Of<IRoomRepository>(),
                    Mock.Of<IEventTracker>(),
                    Mock.Of<IBlockedDevicesService>(),
                    new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
                    otpCodes,
                    NullLogger<AuthServices>.Instance);

                Assert.True((await auth.ReRecordVoiceAsync("sql-applicant@cocorra.test", Mock.Of<IFormFile>())).Succeeded);
            }

            // Old v1 reviewId, banned reviewId, and deleted reviewId are rejected on both playback and decision.
            string v2ReviewId;
            await using (var s2 = provider.CreateAsyncScope())
            {
                var fileUrls = new FakePrivateFileUrlIssuer();
                var svc = CreateVoiceService(s2.ServiceProvider, fileUrls);

                var staleUrl = await svc.GetVoiceUrlAsync(v1ReviewId);
                Assert.False(staleUrl.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, staleUrl.StatusCode);

                var staleDecide = await svc.DecideAsync(
                    v1ReviewId,
                    new VoiceReviewDecisionDto { Decision = UserStatus.Active },
                    Guid.NewGuid());
                Assert.False(staleDecide.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, staleDecide.StatusCode);

                Assert.Equal(HttpStatusCode.Conflict, (await svc.GetVoiceUrlAsync(banReviewId)).StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, (await svc.DecideAsync(banReviewId, new VoiceReviewDecisionDto { Decision = UserStatus.Active }, Guid.NewGuid())).StatusCode);

                Assert.Equal(HttpStatusCode.NotFound, (await svc.GetVoiceUrlAsync(deleteReviewId)).StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, (await svc.DecideAsync(deleteReviewId, new VoiceReviewDecisionDto { Decision = UserStatus.Active }, Guid.NewGuid())).StatusCode);
                Assert.Empty(fileUrls.Calls);

                // Non-Admin name and ReRecord status filters denied; IncludeReRecord ignored; exact shortRef allowed.
                var denied = await svc.GetPendingAsync(1, 20, new AccountFilters { Search = "Sql" }, callerIsAdmin: false);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                var ignoredReRecord = await svc.GetPendingAsync(1, 20, new AccountFilters { IncludeReRecord = true }, callerIsAdmin: false);
                Assert.True(ignoredReRecord.Succeeded);
                Assert.Equal(2, ignoredReRecord.TotalCount);
                Assert.All(ignoredReRecord.Data!, i => Assert.Equal("Pending", i.Status));
                Assert.Equal(HttpStatusCode.Forbidden, (await svc.GetPendingAsync(1, 20, new AccountFilters { Status = UserStatus.ReRecord }, callerIsAdmin: false)).StatusCode);

                // FIFO order uses real VoiceVerificationSubmittedAtUtc (COALESCE to CreateAt for legacy null rows):
                // newerUser (fallback CreatedAt = baseTime + 30m) is now ahead of re-recorded applicant (re-submitted now).
                var queueAfter = (await svc.GetPendingAsync()).Data!.ToList();
                Assert.Equal(2, queueAfter.Count);
                Assert.Equal(baseTime.AddMinutes(30), queueAfter[0].SubmittedAtUtc);
                Assert.True(queueAfter[1].SubmittedAtUtc > baseTime.AddMinutes(30));

                var item = queueAfter[1];
                v2ReviewId = item.ReviewId;

                var byShortRef = await svc.GetPendingAsync(1, 20, new AccountFilters { Search = item.ShortRef }, callerIsAdmin: false);
                Assert.True(byShortRef.Succeeded);
                Assert.Equal(item.ShortRef, Assert.Single(byShortRef.Data!).ShortRef);

                var byDate = await svc.GetPendingAsync(1, 20, new AccountFilters { From = baseTime.AddHours(1) }, callerIsAdmin: false);
                Assert.Equal(item.ShortRef, Assert.Single(byDate.Data!).ShortRef);
            }

            // Concurrent double decision on v2ReviewId under SQL Server retry strategy: exactly one succeeds.
            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<VoiceReviewDecisionResponse> RaceDecideAsync(UserStatus decision, string? reason)
            {
                await using var runScope = provider.CreateAsyncScope();
                var svc = CreateVoiceService(runScope.ServiceProvider, new FakePrivateFileUrlIssuer());
                await startGate.Task;
                return await svc.DecideAsync(v2ReviewId, new VoiceReviewDecisionDto { Decision = decision, Reason = reason }, Guid.NewGuid());
            }

            var t1 = Task.Run(() => RaceDecideAsync(UserStatus.Active, null));
            var t2 = Task.Run(() => RaceDecideAsync(UserStatus.Rejected, "Conflicting decision"));
            startGate.SetResult();

            var raceResults = await Task.WhenAll(t1, t2);
            Assert.Equal(1, raceResults.Count(r => r.Succeeded));
            var loser = Assert.Single(raceResults, r => !r.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, loser.StatusCode);

            await using var verifyScope = provider.CreateAsyncScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var finalUser = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == applicantId);
            Assert.NotEqual(UserStatus.Pending, finalUser.Status);
            Assert.Null(finalUser.VoiceVerificationPath);
            Assert.Null(finalUser.VoiceVerificationSubmittedAtUtc);
            var bannedRow = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == banApplicantId);
            Assert.Equal(UserStatus.Banned, bannedRow.Status);
            Assert.Null(bannedRow.VoiceVerificationPath);
            Assert.Null(bannedRow.VoiceVerificationSubmittedAtUtc);
            var deletedRow = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == deleteApplicantId);
            Assert.Equal(UserStatus.Deleted, deletedRow.Status);
            Assert.Null(deletedRow.VoiceVerificationSubmittedAtUtc);
            Assert.Equal(2, await verifyDb.AuditLogs.CountAsync(a => a.Action == AuditActions.VoiceReviewDecision));
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            await cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task RolesService_WithSqlServerRetryStrategy_SerializesConcurrentExpectedRolesUpdatesWithoutDeadlock()
    {
        var dbName = $"CocorraRolesSafetyIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        await using var provider = BuildRetryingProvider(connectionString);
        try
        {
            Guid targetUserId;
            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "sql-roles-race@cocorra.test",
                    Email = "sql-roles-race@cocorra.test",
                    FirstName = "Sql",
                    LastName = "Roles",
                    Age = 29,
                    Status = UserStatus.Active
                };
                Assert.True((await um.CreateAsync(user, "Password123")).Succeeded);
                Assert.True((await um.AddToRoleAsync(user, AppRoles.User)).Succeeded);
                targetUserId = user.Id;
            }

            var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<Response<string>> RunUpdateAsync(List<string> targetRoles)
            {
                await using var runScope = provider.CreateAsyncScope();
                var db = runScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var rm = runScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                var um = runScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var auditLog = new AuditLogService(
                    new AuditLogRepository(db),
                    new Mock<IHttpContextAccessor>().Object,
                    NullLogger<AuditLogService>.Instance);
                var svc = new RolesService(rm, um, auditLog, db, new FakePrivateFileUrlIssuer());

                await startGate.Task;
                return await svc.ManageUserRolesAsync(
                    new ManageUserRolesDto
                    {
                        UserId = targetUserId,
                        Roles = targetRoles,
                        ExpectedRoles = new List<string> { AppRoles.User }
                    },
                    Guid.NewGuid());
            }

            var t1 = Task.Run(() => RunUpdateAsync(new List<string> { AppRoles.User, AppRoles.RecordReviewer }));
            var t2 = Task.Run(() => RunUpdateAsync(new List<string> { AppRoles.User, AppRoles.Moderator }));
            var t3 = Task.Run(() => RunUpdateAsync(new List<string> { AppRoles.User, AppRoles.Coach }));
            startGate.SetResult();

            var results = await Task.WhenAll(t1, t2, t3);

            Assert.Equal(1, results.Count(r => r.Succeeded));
            Assert.Equal(2, results.Count(r => !r.Succeeded && r.StatusCode == HttpStatusCode.Conflict));

            await using var verifyScope = provider.CreateAsyncScope();
            var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var finalUser = (await verifyUm.FindByIdAsync(targetUserId.ToString()))!;
            var finalRoles = (await verifyUm.GetRolesAsync(finalUser)).OrderBy(r => r).ToArray();
            Assert.Equal(2, finalRoles.Length);
            Assert.Contains(AppRoles.User, finalRoles);

            var audit = Assert.Single(await verifyDb.AuditLogs.AsNoTracking().ToListAsync());
            Assert.Equal(AuditActions.UserRolesChanged, audit.Action);
            Assert.Equal(targetUserId, audit.TargetUserId);
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            await cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task RolesService_WithSqlServerRetryStrategy_RollsBackRolesAndStampWhenChatReleaseFails()
    {
        var dbName = $"CocorraRolesRollbackIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        await using var provider = BuildRetryingProvider(connectionString);
        try
        {
            Guid modId;
            Guid chatId;
            string originalStamp;

            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var mod = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "sql-mod-rb@cocorra.test",
                    Email = "sql-mod-rb@cocorra.test",
                    FirstName = "Sql",
                    LastName = "Mod",
                    Age = 28,
                    Status = UserStatus.Active
                };
                Assert.True((await um.CreateAsync(mod, "Password123")).Succeeded);
                Assert.True((await um.AddToRolesAsync(mod, new[] { AppRoles.User, AppRoles.Moderator })).Succeeded);
                modId = mod.Id;
                originalStamp = (await um.FindByIdAsync(mod.Id.ToString()))!.SecurityStamp!;

                chatId = Guid.NewGuid();
                db.SupportChats.Add(new SupportChat
                {
                    Id = chatId,
                    UserId = Guid.NewGuid().ToString(),
                    AdminId = modId.ToString(),
                    Status = SupportChatStatus.Active,
                    CreatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();

                await db.Database.ExecuteSqlRawAsync(@"
                    CREATE TRIGGER TR_SqlFailChatRelease
                    ON [dbo].[SupportChats]
                    AFTER UPDATE
                    AS
                    BEGIN
                        THROW 50001, 'Simulated SQL Server chat release failure', 1;
                    END;");
            }

            var auditMock = new Mock<IAuditLogService>();
            await using (var runScope = provider.CreateAsyncScope())
            {
                var db = runScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var rm = runScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                var um = runScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var svc = new RolesService(rm, um, auditMock.Object, db, new FakePrivateFileUrlIssuer());

                await Assert.ThrowsAsync<DbUpdateException>(() => svc.ManageUserRolesAsync(
                    new ManageUserRolesDto
                    {
                        UserId = modId,
                        Roles = new List<string> { AppRoles.User, AppRoles.RecordReviewer },
                        ExpectedRoles = new List<string> { AppRoles.User, AppRoles.Moderator }
                    },
                    Guid.NewGuid()));
            }

            await using var verifyScope = provider.CreateAsyncScope();
            var verifyUm = verifyScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = (await verifyUm.FindByIdAsync(modId.ToString()))!;
            Assert.Equal(
                new[] { AppRoles.Moderator, AppRoles.User },
                (await verifyUm.GetRolesAsync(persisted)).OrderBy(r => r).ToArray());
            Assert.Equal(originalStamp, persisted.SecurityStamp);

            var chat = await verifyDb.SupportChats.AsNoTracking().SingleAsync(c => c.Id == chatId);
            Assert.Equal(SupportChatStatus.Active, chat.Status);
            Assert.Equal(modId.ToString(), chat.AdminId);

            auditMock.Verify(a => a.RecordAsync(It.IsAny<AuditEntry>()), Times.Never);
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            await cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task SecondaryBanPaths_WithSqlServerRetryStrategy_HandleConcurrencyConflictAndParallelRaceAtomically()
    {
        var dbName = $"CocorraBanSafetyIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        await using var provider = BuildRetryingProvider(connectionString);
        var config = CreateConfiguration();
        var baseTime = new DateTime(2026, 8, 20, 10, 0, 0, DateTimeKind.Utc);
        var submittedAt = baseTime.AddMinutes(5);

        try
        {
            Guid reporterId;
            Guid conflictBlockUserId;
            string conflictBlockStamp;
            Guid conflictBlockDeviceId;
            Guid conflictReportUserId;
            string conflictReportStamp;
            Guid conflictReportId;
            Guid raceUserId;
            string raceOriginalStamp;
            Guid raceReportId;
            Guid raceDeviceId;

            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();

                var rm = initScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in AppRoles.All)
                    await rm.CreateAsync(new IdentityRole<Guid>(role));

                var um = initScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                async Task<ApplicationUser> SeedPendingAsync(string email, string voicePath)
                {
                    var u = new ApplicationUser
                    {
                        Id = Guid.NewGuid(),
                        UserName = email,
                        Email = email,
                        FirstName = "Sql",
                        LastName = "Target",
                        Age = 27,
                        Status = UserStatus.Pending,
                        VoiceVerificationPath = voicePath,
                        VoiceVerificationVersion = 1,
                        VoiceVerificationSubmittedAtUtc = submittedAt,
                        RefreshToken = $"rt-{email}",
                        FcmToken = $"fcm-{email}",
                        CreatedAt = baseTime
                    };
                    Assert.True((await um.CreateAsync(u, "Password123")).Succeeded);
                    Assert.True((await um.AddToRoleAsync(u, AppRoles.User)).Succeeded);
                    return (await um.FindByIdAsync(u.Id.ToString()))!;
                }

                var reporter = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "sql-reporter@cocorra.test",
                    Email = "sql-reporter@cocorra.test",
                    FirstName = "Sql",
                    LastName = "Reporter",
                    Age = 29,
                    Status = UserStatus.Active,
                    CreatedAt = baseTime
                };
                Assert.True((await um.CreateAsync(reporter, "Password123")).Succeeded);
                Assert.True((await um.AddToRoleAsync(reporter, AppRoles.User)).Succeeded);
                reporterId = reporter.Id;

                var blockUser = await SeedPendingAsync("sql-block-conflict@cocorra.test", "Uploads/Voices/sql-block-conflict.m4a");
                conflictBlockUserId = blockUser.Id;
                conflictBlockStamp = blockUser.SecurityStamp!;
                var blockDevice = new BlockedDevices
                {
                    Id = Guid.NewGuid(),
                    ApplicationUserId = conflictBlockUserId,
                    DeviceId = "sql-dev-conflict",
                    IsBlocked = false,
                    LastSeenAt = baseTime
                };
                db.BlockedDevices.Add(blockDevice);
                conflictBlockDeviceId = blockDevice.Id;

                var reportUser = await SeedPendingAsync("sql-report-conflict@cocorra.test", "Uploads/Voices/sql-report-conflict.m4a");
                conflictReportUserId = reportUser.Id;
                conflictReportStamp = reportUser.SecurityStamp!;
                var conflictReport = new Report
                {
                    Id = Guid.NewGuid(),
                    ReporterId = reporterId,
                    ReportedUserId = conflictReportUserId,
                    Category = ReportCategory.Harassment,
                    Description = "SQL conflict report",
                    Status = "Open",
                    StatusCode = ReportStatus.Open,
                    CreatedAt = baseTime
                };
                db.Reports.Add(conflictReport);
                conflictReportId = conflictReport.Id;

                var raceUser = await SeedPendingAsync("sql-ban-race@cocorra.test", "Uploads/Voices/sql-ban-race.m4a");
                raceUserId = raceUser.Id;
                raceOriginalStamp = raceUser.SecurityStamp!;
                var raceDevice = new BlockedDevices
                {
                    Id = Guid.NewGuid(),
                    ApplicationUserId = raceUserId,
                    DeviceId = "sql-dev-race",
                    IsBlocked = false,
                    LastSeenAt = baseTime
                };
                db.BlockedDevices.Add(raceDevice);
                raceDeviceId = raceDevice.Id;
                var raceReport = new Report
                {
                    Id = Guid.NewGuid(),
                    ReporterId = reporterId,
                    ReportedUserId = raceUserId,
                    Category = ReportCategory.Harassment,
                    Description = "SQL race report",
                    Status = "Open",
                    StatusCode = ReportStatus.Open,
                    CreatedAt = baseTime
                };
                db.Reports.Add(raceReport);
                raceReportId = raceReport.Id;

                await db.SaveChangesAsync();
            }

            // 1) Deterministic concurrency conflict on BlockDeviceAndEmailAsync against real SQL Server.
            var blockConflictVoice = new Mock<IUploadVoice>();
            var blockConflictInterceptor = new SqlOneShotBeforeSaveInterceptor(async () =>
            {
                await using var racerScope = provider.CreateAsyncScope();
                var racerDb = racerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await racerDb.Users
                    .Where(u => u.Id == conflictBlockUserId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.RefreshToken, "sql-concurrent-rt")
                        .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));
            });
            await using (var blockConflictProvider = BuildRetryingProvider(connectionString, blockConflictInterceptor))
            await using (var scope = blockConflictProvider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var adminSvc = new AdminService(
                    scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    blockConflictVoice.Object,
                    config,
                    Mock.Of<IEmailService>(),
                    new UserRepository(db),
                    Mock.Of<IPushNotificationService>(),
                    new BlockedDevicesRepository(db),
                    Mock.Of<IEventTracker>(),
                    db,
                    new NotificationRepository(db),
                    new FakePrivateFileUrlIssuer(),
                    new AuditLogService(new AuditLogRepository(db), new Mock<IHttpContextAccessor>().Object, NullLogger<AuditLogService>.Instance));

                var res = await adminSvc.BlockDeviceAndEmailAsync(
                    new BlockDeviceAndEmailDto { Email = "sql-block-conflict@cocorra.test", Reason = "SQL conflict check" },
                    Guid.NewGuid());
                Assert.False(res.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            }

            blockConflictVoice.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);

            // 2) Deterministic concurrency conflict on SupportService BanUser against real SQL Server.
            var reportConflictVoice = new Mock<IUploadVoice>();
            var reportConflictRt = new Mock<IRealTimeNotifier>();
            var reportConflictPush = new Mock<IPushNotificationService>();
            var reportConflictInterceptor = new SqlOneShotBeforeSaveInterceptor(async () =>
            {
                await using var racerScope = provider.CreateAsyncScope();
                var racerDb = racerScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await racerDb.Users
                    .Where(u => u.Id == conflictReportUserId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(u => u.RefreshToken, "sql-report-concurrent-rt")
                        .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString()));
            });
            await using (var reportConflictProvider = BuildRetryingProvider(connectionString, reportConflictInterceptor))
            await using (var scope = reportConflictProvider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var supportSvc = new SupportService(
                    new SupportRepository(db),
                    Mock.Of<IUploadImage>(),
                    reportConflictVoice.Object,
                    scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    new NotificationRepository(db),
                    reportConflictRt.Object,
                    reportConflictPush.Object,
                    Mock.Of<IEventTracker>(),
                    NullLogger<SupportService>.Instance,
                    new FakePrivateFileUrlIssuer(),
                    config,
                    new AuditLogService(new AuditLogRepository(db), new Mock<IHttpContextAccessor>().Object, NullLogger<AuditLogService>.Instance));

                var res = await supportSvc.TakeActionOnReportAsync(
                    conflictReportId,
                    new TakeReportActionDto { Action = AdminReportAction.BanUser, Reason = "SQL report conflict" },
                    Guid.NewGuid(),
                    callerIsAdmin: true);
                Assert.False(res.Succeeded);
                Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
            }

            reportConflictVoice.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
            reportConflictRt.Verify(r => r.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()), Times.Never);
            reportConflictPush.Verify(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()), Times.Never);

            // 3) Parallel barrier race between BlockDeviceAndEmailAsync and SupportService BanUser on real SQL Server.
            var raceVoice = new Mock<IUploadVoice>();
            var raceRt = new Mock<IRealTimeNotifier>();
            var racePush = new Mock<IPushNotificationService>();
            var rendezvous = new SqlTwoPartyBeforeFirstSaveInterceptor();
            await using (var racingProvider = BuildRetryingProvider(connectionString, rendezvous))
            {
                var blockTask = Task.Run(async () =>
                {
                    await using var scope = racingProvider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var adminSvc = new AdminService(
                        scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                        raceVoice.Object,
                        config,
                        Mock.Of<IEmailService>(),
                        new UserRepository(db),
                        Mock.Of<IPushNotificationService>(),
                        new BlockedDevicesRepository(db),
                        Mock.Of<IEventTracker>(),
                        db,
                        new NotificationRepository(db),
                        new FakePrivateFileUrlIssuer(),
                        new AuditLogService(new AuditLogRepository(db), new Mock<IHttpContextAccessor>().Object, NullLogger<AuditLogService>.Instance));

                    return await adminSvc.BlockDeviceAndEmailAsync(
                        new BlockDeviceAndEmailDto { Email = "sql-ban-race@cocorra.test", Reason = "SQL parallel block" },
                        Guid.NewGuid());
                });

                var reportTask = Task.Run(async () =>
                {
                    await using var scope = racingProvider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var supportSvc = new SupportService(
                        new SupportRepository(db),
                        Mock.Of<IUploadImage>(),
                        raceVoice.Object,
                        scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                        new NotificationRepository(db),
                        raceRt.Object,
                        racePush.Object,
                        Mock.Of<IEventTracker>(),
                        NullLogger<SupportService>.Instance,
                        new FakePrivateFileUrlIssuer(),
                        config,
                        new AuditLogService(new AuditLogRepository(db), new Mock<IHttpContextAccessor>().Object, NullLogger<AuditLogService>.Instance));

                    return await supportSvc.TakeActionOnReportAsync(
                        raceReportId,
                        new TakeReportActionDto { Action = AdminReportAction.BanUser, Reason = "SQL parallel report ban" },
                        Guid.NewGuid(),
                        callerIsAdmin: true);
                });

                await Task.WhenAll(blockTask, reportTask);
                var blockRes = await blockTask;
                var reportRes = await reportTask;

                var outcomes = new (bool Succeeded, HttpStatusCode StatusCode)[]
                {
                    (blockRes.Succeeded, blockRes.StatusCode),
                    (reportRes.Succeeded, reportRes.StatusCode)
                };
                Assert.Equal(1, outcomes.Count(o => o.Succeeded));
                Assert.Equal(HttpStatusCode.Conflict, Assert.Single(outcomes, o => !o.Succeeded).StatusCode);

                await using var verifyScope = provider.CreateAsyncScope();
                var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();

                // Conflicted block user stayed coherent & unbanned.
                var persistedBlockConflict = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == conflictBlockUserId);
                Assert.Equal(UserStatus.Pending, persistedBlockConflict.Status);
                Assert.False(persistedBlockConflict.LockoutEnabled);
                Assert.Null(persistedBlockConflict.LockoutEnd);
                Assert.Equal("sql-concurrent-rt", persistedBlockConflict.RefreshToken);
                Assert.Equal("Uploads/Voices/sql-block-conflict.m4a", persistedBlockConflict.VoiceVerificationPath);
                Assert.Equal(submittedAt, persistedBlockConflict.VoiceVerificationSubmittedAtUtc);
                Assert.Equal(1, persistedBlockConflict.VoiceVerificationVersion);
                Assert.Equal(conflictBlockStamp, persistedBlockConflict.SecurityStamp);
                Assert.False((await verifyDb.BlockedDevices.AsNoTracking().SingleAsync(d => d.Id == conflictBlockDeviceId)).IsBlocked);

                // Conflicted report-ban user stayed coherent & report stayed open.
                var persistedReportConflict = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == conflictReportUserId);
                Assert.Equal(UserStatus.Pending, persistedReportConflict.Status);
                Assert.False(persistedReportConflict.LockoutEnabled);
                Assert.Null(persistedReportConflict.LockoutEnd);
                Assert.Equal("sql-report-concurrent-rt", persistedReportConflict.RefreshToken);
                Assert.Equal("Uploads/Voices/sql-report-conflict.m4a", persistedReportConflict.VoiceVerificationPath);
                Assert.Equal(submittedAt, persistedReportConflict.VoiceVerificationSubmittedAtUtc);
                Assert.Equal(1, persistedReportConflict.VoiceVerificationVersion);
                Assert.Equal(conflictReportStamp, persistedReportConflict.SecurityStamp);
                var openReport = await verifyDb.Reports.AsNoTracking().SingleAsync(r => r.Id == conflictReportId);
                Assert.Equal(ReportStatus.Open, openReport.StatusCode);
                Assert.Null(openReport.ResolvedAt);
                Assert.Equal(0, await verifyDb.Notifications.CountAsync(n => n.UserId == conflictReportUserId));

                // Parallel race user was banned once cleanly with VoiceVerificationSubmittedAtUtc cleared.
                var persistedRace = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == raceUserId);
                Assert.Equal(UserStatus.Banned, persistedRace.Status);
                Assert.True(persistedRace.LockoutEnabled);
                Assert.NotNull(persistedRace.LockoutEnd);
                Assert.Null(persistedRace.RefreshToken);
                Assert.Null(persistedRace.FcmToken);
                Assert.Null(persistedRace.VoiceVerificationPath);
                Assert.Null(persistedRace.VoiceVerificationSubmittedAtUtc);
                Assert.Equal(2, persistedRace.VoiceVerificationVersion);
                Assert.NotEqual(raceOriginalStamp, persistedRace.SecurityStamp);

                Assert.Equal(blockRes.Succeeded, (await verifyDb.BlockedDevices.AsNoTracking().SingleAsync(d => d.Id == raceDeviceId)).IsBlocked);
                Assert.Equal(reportRes.Succeeded ? ReportStatus.Resolved : ReportStatus.Open, (await verifyDb.Reports.AsNoTracking().SingleAsync(r => r.Id == raceReportId)).StatusCode);
                Assert.Equal(reportRes.Succeeded ? 1 : 0, await verifyDb.Notifications.CountAsync(n => n.UserId == raceUserId));
                raceVoice.Verify(v => v.DeleteVoiceAsync("Uploads/Voices/sql-ban-race.m4a", raceUserId, It.IsAny<string>()), Times.Once);
                raceRt.Verify(r => r.ForceLogoutAsync(raceUserId, It.IsAny<string>(), It.IsNotNull<DateTimeOffset?>()), reportRes.Succeeded ? Times.Once : Times.Never);

                var singleAudit = Assert.Single(await verifyDb.AuditLogs.AsNoTracking().ToListAsync());
                Assert.Equal(raceUserId, singleAudit.TargetUserId);
            }
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            await cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureDeletedAsync();
        }
    }

    private sealed class SqlOneShotBeforeSaveInterceptor : SaveChangesInterceptor
    {
        private readonly Func<Task> _beforeFirstSaveAsync;
        private int _fired;

        public SqlOneShotBeforeSaveInterceptor(Func<Task> beforeFirstSaveAsync)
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

    private sealed class SqlTwoPartyBeforeFirstSaveInterceptor : SaveChangesInterceptor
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
}
