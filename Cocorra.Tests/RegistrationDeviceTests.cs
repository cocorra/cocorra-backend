using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Extensions;
using Cocorra.API.Middleware;
using Cocorra.BLL.Base;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.Auth;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class RegistrationDeviceTests : IDisposable
{
    private const string TestOtpHmacKey = "test-only-otp-hmac-key-at-least-32-chars";

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;
    private readonly IConfiguration _config;

    public RegistrationDeviceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _services = BuildSqliteServiceProvider(_connection);

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        _config = CreateTestConfig();
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private static IConfiguration CreateTestConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JWTSetting:securityKey"] = "VeryLongSecretKeyForTestingJwtTokens12345!#@$",
                ["JWTSetting:ValidIssuer"] = "CocorraTestIssuer",
                ["JWTSetting:ValidAudience"] = "CocorraTestAudience",
                ["AppSettings:BaseUrl"] = "https://api.cocorra.com"
            })
            .Build();

    private static ServiceProvider BuildSqliteServiceProvider(
        SqliteConnection connection,
        Action<DbContextOptionsBuilder>? configureDb = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(options =>
        {
            if (configureDb != null)
                configureDb(options);
            else
                options.UseSqlite(connection);
        });
        ConfigureIdentity(sc);
        return sc.BuildServiceProvider();
    }

    private static void ConfigureIdentity(IServiceCollection services)
    {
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
    }

    private static Mock<IUploadVoice> CreateVoiceUploadMock(string saveResult = "Uploads/Voices/voice.m4a")
    {
        var mock = new Mock<IUploadVoice>();
        mock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync(saveResult);
        return mock;
    }

    private static Mock<IUploadImage> CreateImageUploadMock(string saveResult = "https://cdn.cocorra.test/avatar.jpg")
    {
        var mock = new Mock<IUploadImage>();
        mock.Setup(i => i.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>())).ReturnsAsync(saveResult);
        return mock;
    }

    private static RegisterDto CreateValidRegisterDto(
        string? email = null,
        int age = 24,
        string? preferredLanguage = "en",
        string password = "Password123",
        DateOnly? birthDate = null) => new()
        {
            FirstName = "Sara",
            LastName = "Ali",
            Age = age,
            BirthDate = birthDate,
            Email = email ?? $"reg-{Guid.NewGuid():N}@cocorra.test",
            Password = password,
            ConfirmPassword = password,
            VoiceVerification = Mock.Of<IFormFile>(),
            ProfilePicture = Mock.Of<IFormFile>(),
            PreferredLanguage = preferredLanguage
        };

    private static DeviceInfoDto CreateDevice(
        string id = "dev-reg-001",
        string? name = "Sara's Pixel",
        string? model = "Pixel 8",
        string? type = "Android",
        string? os = "15") => new()
        {
            DeviceId = id,
            DeviceName = name,
            DeviceModel = model,
            DeviceType = type,
            DeviceOs = os
        };

    private AuthServices CreateAuthService(
        IServiceProvider scopedProvider,
        IUploadVoice? uploadVoice = null,
        IUploadImage? uploadImage = null,
        IBlockedDevicesService? blockedDevicesService = null,
        IEmailQueue? emailQueue = null,
        UserManager<ApplicationUser>? userManager = null)
    {
        var db = scopedProvider.GetRequiredService<AppDbContext>();
        var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));
        var devices = blockedDevicesService ?? new BlockedDevicesService(
            new BlockedDevicesRepository(db),
            NullLogger<BlockedDevicesService>.Instance);

        return new AuthServices(
            userManager ?? scopedProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            scopedProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
            _config,
            uploadVoice ?? CreateVoiceUploadMock().Object,
            emailQueue ?? new InlineEmailQueue(Mock.Of<IEmailService>(), otpCodes),
            uploadImage ?? CreateImageUploadMock().Object,
            db,
            Mock.Of<IRoomRepository>(),
            Mock.Of<IEventTracker>(),
            devices,
            new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
            otpCodes);
    }

    [Fact]
    public async Task RegisterAsync_WithBirthDate_StoresTheDateAndItsAgeInsteadOfTheSentAge()
    {
        var birthDate = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-31).AddMonths(-6);

        using (var scope = _services.CreateScope())
        {
            var response = await CreateAuthService(scope.ServiceProvider)
                .RegisterAsync(CreateValidRegisterDto(age: 24, birthDate: birthDate));
            Assert.True(response.Succeeded, response.Message);
        }

        using var verifyScope = _services.CreateScope();
        var user = await verifyScope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Users.AsNoTracking().SingleAsync();
        Assert.Equal(birthDate, user.BirthDate);
        Assert.Equal(31, user.Age);
    }

    [Fact]
    public async Task RegisterAsync_OlderAppWithoutBirthDate_StoresTheSentAge()
    {
        using (var scope = _services.CreateScope())
        {
            var response = await CreateAuthService(scope.ServiceProvider)
                .RegisterAsync(CreateValidRegisterDto(age: 24));
            Assert.True(response.Succeeded, response.Message);
        }

        using var verifyScope = _services.CreateScope();
        var user = await verifyScope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Users.AsNoTracking().SingleAsync();
        Assert.Null(user.BirthDate);
        Assert.Equal(24, user.Age);
    }

    [Fact]
    public async Task RegisterAsync_WithDevice_StoresOneUnblockedDeviceRowWithMetadata()
    {
        var dto = CreateValidRegisterDto();
        var device = CreateDevice();
        var before = DateTime.UtcNow;

        using (var scope = _services.CreateScope())
        {
            var authService = CreateAuthService(scope.ServiceProvider);
            var response = await authService.RegisterAsync(dto, device);

            Assert.True(response.Succeeded, response.Message);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var after = DateTime.UtcNow;

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Email == dto.Email);
        var rows = await verifyDb.BlockedDevices.AsNoTracking().ToListAsync();

        var row = Assert.Single(rows);
        Assert.Equal(user.Id, row.ApplicationUserId);
        Assert.Equal(device.DeviceId, row.DeviceId);
        Assert.Equal(device.DeviceName, row.DeviceName);
        Assert.Equal(device.DeviceModel, row.DeviceModel);
        Assert.Equal(device.DeviceType, row.DeviceType);
        Assert.Equal(device.DeviceOs, row.DeviceOs);
        Assert.False(row.IsBlocked);
        Assert.Null(row.BlockedAt);
        Assert.NotNull(row.LastSeenAt);
        Assert.InRange(row.LastSeenAt!.Value, before.AddSeconds(-1), after.AddSeconds(1));
    }

    [Fact]
    public async Task RegisterAsync_ThenBlockAllDevices_MiddlewareBlocksRegisteredDeviceAndAllowsOtherDevice()
    {
        // Regression test: new accounts received a restricted session from Register without
        // logging in, so banning an account after a bad voice sample blocked 0 devices.
        var dto = CreateValidRegisterDto();
        var device = CreateDevice(id: "bad-voice-phone");

        using (var regScope = _services.CreateScope())
        {
            var authService = CreateAuthService(regScope.ServiceProvider);
            var response = await authService.RegisterAsync(dto, device);
            Assert.True(response.Succeeded, response.Message);
        }

        Guid userId;
        using (var lookupScope = _services.CreateScope())
        {
            var db = lookupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            userId = (await db.Users.AsNoTracking().SingleAsync(u => u.Email == dto.Email)).Id;
        }

        using (var blockScope = _services.CreateScope())
        {
            var repo = new BlockedDevicesRepository(blockScope.ServiceProvider.GetRequiredService<AppDbContext>());
            var blockedCount = await repo.BlockAllDevicesForUserAsync(userId);
            Assert.Equal(1, blockedCount);
        }

        using var middlewareScope = _services.CreateScope();
        var blockedDevicesService = new BlockedDevicesService(
            new BlockedDevicesRepository(middlewareScope.ServiceProvider.GetRequiredService<AppDbContext>()),
            NullLogger<BlockedDevicesService>.Instance);

        var blockedNextCalled = false;
        var blockedMiddleware = new DeviceBlockingMiddleware(_ =>
        {
            blockedNextCalled = true;
            return Task.CompletedTask;
        });
        var blockedContext = new DefaultHttpContext();
        blockedContext.Request.Headers[DeviceHeaderExtensions.DeviceIdHeader] = device.DeviceId;
        blockedContext.Response.Body = new MemoryStream();

        await blockedMiddleware.InvokeAsync(blockedContext, blockedDevicesService);

        Assert.False(blockedNextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, blockedContext.Response.StatusCode);
        blockedContext.Response.Body.Position = 0;
        using (var doc = await JsonDocument.ParseAsync(blockedContext.Response.Body))
        {
            Assert.Equal(ErrorCodes.DeviceBlocked, doc.RootElement.GetProperty("errorCode").GetString());
        }

        var allowedNextCalled = false;
        var allowedMiddleware = new DeviceBlockingMiddleware(_ =>
        {
            allowedNextCalled = true;
            return Task.CompletedTask;
        });
        var allowedContext = new DefaultHttpContext();
        allowedContext.Request.Headers[DeviceHeaderExtensions.DeviceIdHeader] = "other-phone";

        await allowedMiddleware.InvokeAsync(allowedContext, blockedDevicesService);

        Assert.True(allowedNextCalled);
        Assert.Equal(StatusCodes.Status200OK, allowedContext.Response.StatusCode);
    }

    public static TheoryData<DeviceInfoDto?> MissingOrBlankDevices => new()
    {
        null,
        new DeviceInfoDto { DeviceId = "", DeviceName = "Phone", DeviceModel = "Pixel 8" },
        new DeviceInfoDto { DeviceId = "   ", DeviceName = "Phone", DeviceModel = "Pixel 8" }
    };

    [Theory]
    [MemberData(nameof(MissingOrBlankDevices))]
    public async Task RegisterAsync_NullOrBlankDeviceId_SucceedsWithoutRecordingDevice(DeviceInfoDto? device)
    {
        var dto = CreateValidRegisterDto();

        using (var scope = _services.CreateScope())
        {
            var authService = CreateAuthService(scope.ServiceProvider);
            var response = await authService.RegisterAsync(dto, device);
            Assert.True(response.Succeeded, response.Message);
        }

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await verifyDb.Users.AsNoTracking().AnyAsync(u => u.Email == dto.Email));
        Assert.Empty(await verifyDb.BlockedDevices.AsNoTracking().ToListAsync());
    }

    public enum RefusedRegistrationCase
    {
        UnderAge17,
        BirthDateOfMinorWithAdultAge,
        BirthDateOver120Years,
        BirthDateInTheFuture,
        UnsupportedLanguage,
        VoiceUploadError,
        ImageUploadError,
        PasswordRejectedByIdentity
    }

    [Theory]
    [InlineData(RefusedRegistrationCase.UnderAge17, ErrorCodes.AgeNotAllowed)]
    [InlineData(RefusedRegistrationCase.BirthDateOfMinorWithAdultAge, ErrorCodes.AgeNotAllowed)]
    [InlineData(RefusedRegistrationCase.BirthDateOver120Years, ErrorCodes.AgeNotAllowed)]
    [InlineData(RefusedRegistrationCase.BirthDateInTheFuture, ErrorCodes.AgeNotAllowed)]
    [InlineData(RefusedRegistrationCase.UnsupportedLanguage, ErrorCodes.UnsupportedLanguage)]
    [InlineData(RefusedRegistrationCase.VoiceUploadError, ErrorCodes.FileTypeNotSupported)]
    [InlineData(RefusedRegistrationCase.ImageUploadError, ErrorCodes.FileTypeNotSupported)]
    [InlineData(RefusedRegistrationCase.PasswordRejectedByIdentity, ErrorCodes.PasswordRejected)]
    public async Task RegisterAsync_RefusedPaths_CreateNoUserAndRecordNoDevice(
        RefusedRegistrationCase scenario,
        string expectedErrorCode)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var dto = scenario switch
        {
            RefusedRegistrationCase.UnderAge17 => CreateValidRegisterDto(age: 17),
            RefusedRegistrationCase.BirthDateOfMinorWithAdultAge =>
                CreateValidRegisterDto(age: 24, birthDate: today.AddYears(-18).AddDays(5)),
            RefusedRegistrationCase.BirthDateOver120Years =>
                CreateValidRegisterDto(birthDate: today.AddYears(-122)),
            RefusedRegistrationCase.BirthDateInTheFuture =>
                CreateValidRegisterDto(birthDate: today.AddYears(1)),
            RefusedRegistrationCase.UnsupportedLanguage => CreateValidRegisterDto(preferredLanguage: "fr"),
            RefusedRegistrationCase.PasswordRejectedByIdentity => CreateValidRegisterDto(password: "short"),
            _ => CreateValidRegisterDto()
        };

        var voiceMock = scenario == RefusedRegistrationCase.VoiceUploadError
            ? CreateVoiceUploadMock("Error:FakeVoice")
            : CreateVoiceUploadMock();
        var imageMock = scenario == RefusedRegistrationCase.ImageUploadError
            ? CreateImageUploadMock("Error:FakeImage")
            : CreateImageUploadMock();

        using (var scope = _services.CreateScope())
        {
            var authService = CreateAuthService(scope.ServiceProvider, voiceMock.Object, imageMock.Object);
            var response = await authService.RegisterAsync(dto, CreateDevice(id: "refused-phone"));

            Assert.False(response.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(expectedErrorCode, response.ErrorCode);
        }

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Empty(await verifyDb.Users.AsNoTracking().ToListAsync());
        Assert.Empty(await verifyDb.BlockedDevices.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RegisterAsync_DuplicateEmail_LeavesFirstOwnersUserAndDeviceRowsUnchanged()
    {
        var email = "owner@cocorra.test";
        var ownerDevice = CreateDevice(id: "owner-phone", model: "iPhone 15");

        using (var seedScope = _services.CreateScope())
        {
            var userManager = seedScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var owner = new ApplicationUser
            {
                UserName = email,
                Email = email,
                FirstName = "Owner",
                LastName = "User",
                Age = 28
            };
            var createResult = await userManager.CreateAsync(owner, "Password123");
            Assert.True(createResult.Succeeded, string.Join(", ", createResult.Errors.Select(e => e.Description)));

            var repo = new BlockedDevicesRepository(seedScope.ServiceProvider.GetRequiredService<AppDbContext>());
            Assert.True(await repo.RegisterDeviceAsync(owner.Id, ownerDevice));
        }

        BlockedDevices originalRow;
        using (var snapshotScope = _services.CreateScope())
        {
            var db = snapshotScope.ServiceProvider.GetRequiredService<AppDbContext>();
            originalRow = await db.BlockedDevices.AsNoTracking().SingleAsync();
        }

        using (var duplicateScope = _services.CreateScope())
        {
            var authService = CreateAuthService(duplicateScope.ServiceProvider);
            var duplicateResponse = await authService.RegisterAsync(
                CreateValidRegisterDto(email: email),
                CreateDevice(id: "other-phone", model: "Galaxy S24"));

            Assert.False(duplicateResponse.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, duplicateResponse.StatusCode);
            Assert.Equal(ErrorCodes.EmailAlreadyRegistered, duplicateResponse.ErrorCode);
        }

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = await verifyDb.Users.AsNoTracking().ToListAsync();
        var devices = await verifyDb.BlockedDevices.AsNoTracking().ToListAsync();

        var onlyUser = Assert.Single(users);
        Assert.Equal(originalRow.ApplicationUserId, onlyUser.Id);

        var onlyDevice = Assert.Single(devices);
        Assert.Equal(originalRow.Id, onlyDevice.Id);
        Assert.Equal(originalRow.DeviceId, onlyDevice.DeviceId);
        Assert.Equal(originalRow.DeviceModel, onlyDevice.DeviceModel);
        Assert.Equal(originalRow.LastSeenAt, onlyDevice.LastSeenAt);
        Assert.Equal(originalRow.IsBlocked, onlyDevice.IsBlocked);
    }

    [Fact]
    public async Task RegisterAsync_RoleAssignmentFailsAfterUserCreated_RollsBackUserAndRecordsNoDevice()
    {
        var dto = CreateValidRegisterDto();
        var userExistedBeforeRollback = false;
        var deviceLogger = new RecordingLogger<BlockedDevicesService>();

        using (var scope = _services.CreateScope())
        {
            var failingUserManager = new FailingAddToRoleUserManager(
                scope.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>(),
                scope.ServiceProvider.GetRequiredService<IOptions<IdentityOptions>>(),
                scope.ServiceProvider.GetRequiredService<IPasswordHasher<ApplicationUser>>(),
                scope.ServiceProvider.GetServices<IUserValidator<ApplicationUser>>(),
                scope.ServiceProvider.GetServices<IPasswordValidator<ApplicationUser>>(),
                scope.ServiceProvider.GetRequiredService<ILookupNormalizer>(),
                scope.ServiceProvider.GetRequiredService<IdentityErrorDescriber>(),
                scope.ServiceProvider,
                scope.ServiceProvider.GetRequiredService<ILogger<UserManager<ApplicationUser>>>(),
                existsInTransaction => userExistedBeforeRollback = existsInTransaction);

            var authService = CreateAuthService(
                scope.ServiceProvider,
                blockedDevicesService: new BlockedDevicesService(
                    new BlockedDevicesRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>()),
                    deviceLogger),
                userManager: failingUserManager);
            var response = await authService.RegisterAsync(dto, CreateDevice(id: "rollback-phone"));

            Assert.False(response.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.True(userExistedBeforeRollback);
        // The foreign key alone keeps the table empty; an attempted write would still log a warning.
        Assert.Empty(deviceLogger.Entries);

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Empty(await verifyDb.Users.AsNoTracking().ToListAsync());
        Assert.Empty(await verifyDb.BlockedDevices.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RegisterAsync_DeviceWriteThrowsDbUpdateException_StillSucceedsKeepsFilesAndQueuesEmail()
    {
        var dto = CreateValidRegisterDto();
        var voiceMock = CreateVoiceUploadMock();
        var imageMock = CreateImageUploadMock();
        var emailServiceMock = new Mock<IEmailService>();

        var failingRepoMock = new Mock<IBlockedDevicesRepository>();
        failingRepoMock
            .Setup(r => r.RegisterDeviceAsync(It.IsAny<Guid>(), It.IsAny<DeviceInfoDto>()))
            .ThrowsAsync(new DbUpdateException("Simulated device insert failure"));

        var deviceLogger = new RecordingLogger<BlockedDevicesService>();
        var blockedDevicesService = new BlockedDevicesService(
            failingRepoMock.Object,
            deviceLogger);

        InlineEmailQueue emailQueue;
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));
            emailQueue = new InlineEmailQueue(emailServiceMock.Object, otpCodes);

            var authService = CreateAuthService(
                scope.ServiceProvider,
                uploadVoice: voiceMock.Object,
                uploadImage: imageMock.Object,
                blockedDevicesService: blockedDevicesService,
                emailQueue: emailQueue);

            var response = await authService.RegisterAsync(dto, CreateDevice(id: "failing-phone"));

            Assert.True(response.Succeeded, response.Message);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        Assert.Equal(1, emailQueue.EnqueuedCount);
        var warning = Assert.Single(deviceLogger.Entries, e => e.Level == LogLevel.Warning);
        Assert.IsType<DbUpdateException>(warning.Exception);
        voiceMock.Verify(
            v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()),
            Times.Never);
        imageMock.Verify(i => i.DeleteImage(It.IsAny<string?>()), Times.Never);

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Email == dto.Email);
        Assert.True(await verifyDb.OtpCodes.AsNoTracking().AnyAsync(o => o.UserId == user.Id));
        Assert.Empty(await verifyDb.BlockedDevices.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task RegisterAsync_MultipleAccountsOnSamePhone_StoresOneRowPerAccountAndPreservesBlock()
    {
        var sharedDevice = CreateDevice(id: "shared-phone");
        var firstDto = CreateValidRegisterDto(email: "first@cocorra.test");
        var secondDto = CreateValidRegisterDto(email: "second@cocorra.test");
        var thirdDto = CreateValidRegisterDto(email: "third@cocorra.test");

        using (var firstScope = _services.CreateScope())
        {
            var firstResp = await CreateAuthService(firstScope.ServiceProvider).RegisterAsync(firstDto, sharedDevice);
            Assert.True(firstResp.Succeeded, firstResp.Message);
        }

        using (var secondScope = _services.CreateScope())
        {
            var secondResp = await CreateAuthService(secondScope.ServiceProvider).RegisterAsync(secondDto, sharedDevice);
            Assert.True(secondResp.Succeeded, secondResp.Message);
        }

        Guid firstUserId;
        Guid secondUserId;
        using (var twoRowScope = _services.CreateScope())
        {
            var db = twoRowScope.ServiceProvider.GetRequiredService<AppDbContext>();
            firstUserId = (await db.Users.AsNoTracking().SingleAsync(u => u.Email == firstDto.Email)).Id;
            secondUserId = (await db.Users.AsNoTracking().SingleAsync(u => u.Email == secondDto.Email)).Id;

            var rows = await db.BlockedDevices.AsNoTracking().Where(d => d.DeviceId == sharedDevice.DeviceId).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal(new HashSet<Guid> { firstUserId, secondUserId }, rows.Select(r => r.ApplicationUserId).ToHashSet());
            Assert.All(rows, r => Assert.False(r.IsBlocked));
        }

        using (var blockScope = _services.CreateScope())
        {
            var repo = new BlockedDevicesRepository(blockScope.ServiceProvider.GetRequiredService<AppDbContext>());
            Assert.Equal(1, await repo.BlockAllDevicesForUserAsync(firstUserId));
        }

        using (var thirdScope = _services.CreateScope())
        {
            var thirdResp = await CreateAuthService(thirdScope.ServiceProvider).RegisterAsync(thirdDto, sharedDevice);
            Assert.True(thirdResp.Succeeded, thirdResp.Message);
        }

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var verifyService = new BlockedDevicesService(
            new BlockedDevicesRepository(verifyDb),
            NullLogger<BlockedDevicesService>.Instance);

        Assert.True(await verifyService.IsDeviceBlockedAsync(sharedDevice.DeviceId));

        var firstUserDevice = await verifyDb.BlockedDevices.AsNoTracking()
            .SingleAsync(d => d.ApplicationUserId == firstUserId && d.DeviceId == sharedDevice.DeviceId);
        Assert.True(firstUserDevice.IsBlocked);
        Assert.NotNull(firstUserDevice.BlockedAt);
    }

    [Fact]
    public async Task RegisterAsync_TransientFailureOnDeviceInsert_RetriesAfterStrategyReturnsAndPersistsRow()
    {
        using var retryConnection = new SqliteConnection("DataSource=:memory:");
        retryConnection.Open();

        var interceptor = new FailFirstBlockedDevicesInsertInterceptor();
        using var provider = BuildSqliteServiceProvider(retryConnection, options =>
            options
                .UseSqlite(retryConnection, sqlite =>
                    sqlite.ExecutionStrategy(deps => new TestRetryingExecutionStrategy(deps)))
                .AddInterceptors(interceptor));

        using (var initScope = provider.CreateScope())
        {
            initScope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        }

        var dto = CreateValidRegisterDto();
        var device = CreateDevice(id: "transient-retry-phone");

        using (var scope = provider.CreateScope())
        {
            var authService = CreateAuthService(scope.ServiceProvider);
            var response = await authService.RegisterAsync(dto, device);
            Assert.True(response.Succeeded, response.Message);
        }

        Assert.Equal(2, interceptor.InsertAttempts);

        using var verifyScope = provider.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Email == dto.Email);
        var row = await verifyDb.BlockedDevices.AsNoTracking().SingleAsync();

        Assert.Equal(user.Id, row.ApplicationUserId);
        Assert.Equal(device.DeviceId, row.DeviceId);
        Assert.False(row.IsBlocked);
    }

    [LocalDbFact]
    public async Task RegisterAsync_SqlServerWithEnableRetryOnFailure_PersistsUserAndDeviceRow()
    {
        var dbName = $"CocorraRegDeviceIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
            {
                sql.MigrationsAssembly("Cocorra.DAL");
                sql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(3), null);
            }));
        ConfigureIdentity(services);

        await using var provider = services.BuildServiceProvider();
        try
        {
            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
            }

            var dto = CreateValidRegisterDto(email: "sql-reg@cocorra.test");
            var device = CreateDevice(id: "sql-retry-phone", model: "Pixel 9");

            await using (var regScope = provider.CreateAsyncScope())
            {
                var authService = CreateAuthService(regScope.ServiceProvider);
                var response = await authService.RegisterAsync(dto, device);

                Assert.True(response.Succeeded, response.Message);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }

            await using var verifyScope = provider.CreateAsyncScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Email == dto.Email);
            var row = await verifyDb.BlockedDevices.AsNoTracking().SingleAsync();

            Assert.Equal(user.Id, row.ApplicationUserId);
            Assert.Equal(device.DeviceId, row.DeviceId);
            Assert.Equal(device.DeviceModel, row.DeviceModel);
            Assert.False(row.IsBlocked);
            Assert.Null(row.BlockedAt);
            Assert.NotNull(row.LastSeenAt);
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            var db = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class SimulatedTransientException : Exception
    {
        public SimulatedTransientException() : base("Simulated transient failure on BlockedDevices insert") { }
    }

    private sealed class TestRetryingExecutionStrategy : ExecutionStrategy
    {
        public TestRetryingExecutionStrategy(ExecutionStrategyDependencies dependencies)
            : base(dependencies, maxRetryCount: 3, maxRetryDelay: TimeSpan.Zero)
        {
        }

        protected override bool ShouldRetryOn(Exception exception) => exception is SimulatedTransientException;

        protected override TimeSpan? GetNextDelay(Exception lastException) =>
            base.GetNextDelay(lastException).HasValue ? TimeSpan.Zero : null;
    }

    private sealed class FailFirstBlockedDevicesInsertInterceptor : DbCommandInterceptor
    {
        public int InsertAttempts { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowOnFirstBlockedDevicesInsert(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowOnFirstBlockedDevicesInsert(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void ThrowOnFirstBlockedDevicesInsert(DbCommand command)
        {
            if (command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("BlockedDevices", StringComparison.OrdinalIgnoreCase))
            {
                InsertAttempts++;
                if (InsertAttempts == 1)
                    throw new SimulatedTransientException();
            }
        }
    }

    private sealed class FailingAddToRoleUserManager : UserManager<ApplicationUser>
    {
        private readonly Action<bool> _onAddToRole;

        public FailingAddToRoleUserManager(
            IUserStore<ApplicationUser> store,
            IOptions<IdentityOptions> optionsAccessor,
            IPasswordHasher<ApplicationUser> passwordHasher,
            IEnumerable<IUserValidator<ApplicationUser>> userValidators,
            IEnumerable<IPasswordValidator<ApplicationUser>> passwordValidators,
            ILookupNormalizer keyNormalizer,
            IdentityErrorDescriber errors,
            IServiceProvider services,
            ILogger<UserManager<ApplicationUser>> logger,
            Action<bool> onAddToRole)
            : base(store, optionsAccessor, passwordHasher, userValidators, passwordValidators, keyNormalizer, errors, services, logger)
        {
            _onAddToRole = onAddToRole;
        }

        public override async Task<IdentityResult> AddToRoleAsync(ApplicationUser user, string role)
        {
            _onAddToRole(await FindByIdAsync(user.Id.ToString()) != null);
            return IdentityResult.Failed(new IdentityError { Description = "Simulated role assignment failure" });
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, exception));
        }
    }
}
