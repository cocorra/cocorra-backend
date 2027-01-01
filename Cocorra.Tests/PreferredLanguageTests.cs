using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.API.Controllers;
using Cocorra.BLL.Base;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.ProfileService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.ProfileDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.AccountDeletion;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class PreferredLanguageTests : IDisposable
{
    private const string TestOtpHmacKey = "test-only-otp-hmac-key-at-least-32-chars";

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;
    private readonly IConfiguration _config;

    public PreferredLanguageTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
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
        sc.AddAuthorization(AuthPolicies.Register);

        _services = sc.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JWTSetting:securityKey"] = "VeryLongSecretKeyForTestingJwtTokens12345!#@$",
                ["JWTSetting:ValidIssuer"] = "CocorraTestIssuer",
                ["JWTSetting:ValidAudience"] = "CocorraTestAudience",
                ["AppSettings:BaseUrl"] = "https://api.cocorra.com"
            })
            .Build();
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
    }

    private static JsonSerializerOptions CreateApiJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new UtcDateTimeJsonConverter());
        return options;
    }

    private async Task<ApplicationUser> SeedUserAsync(
        UserStatus status = UserStatus.Active,
        string preferredLanguage = SupportedLanguages.Default)
    {
        using var scope = _services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var id = Guid.NewGuid();
        var email = $"lang-{id:N}@cocorra.test";
        var user = new ApplicationUser
        {
            Id = id,
            UserName = email,
            Email = email,
            FirstName = "Nadia",
            LastName = "Hassan",
            Age = 26,
            Bio = "Bio text",
            MBTI = "INFJ",
            ProfilePicturePath = "https://cdn.cocorra.test/avatar.png",
            Status = status,
            EmailConfirmed = true,
            PreferredLanguage = preferredLanguage
        };
        var result = await userManager.CreateAsync(user, "Password123");
        Assert.True(result.Succeeded, string.Join(", ", result.Errors.Select(e => e.Description)));
        return user;
    }

    private async Task<ApplicationUser> ReloadUserAsync(Guid userId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private static LanguagePreferenceController CreateController(
        ILanguagePreferenceService service,
        Guid? userId,
        string? acceptLanguageHeader = null)
    {
        var httpContext = new DefaultHttpContext();
        if (!string.IsNullOrEmpty(acceptLanguageHeader))
            httpContext.Request.Headers.AcceptLanguage = acceptLanguageHeader;

        if (userId.HasValue)
        {
            var identity = new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()) },
                "TestAuth");
            httpContext.User = new ClaimsPrincipal(identity);
        }

        return new LanguagePreferenceController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    [Theory]
    [InlineData("ar", true, "ar")]
    [InlineData("en", true, "en")]
    [InlineData("AR", true, "ar")]
    [InlineData("EN", true, "en")]
    [InlineData("  ar  ", true, "ar")]
    [InlineData("  En  ", true, "en")]
    [InlineData("ar-EG", true, "ar")]
    [InlineData("en_US", true, "en")]
    [InlineData("en-US", true, "en")]
    [InlineData("ar-Arab-EG", true, "ar")]
    [InlineData("AR_SA", true, "ar")]
    [InlineData(null, false, "")]
    [InlineData("", false, "")]
    [InlineData("   ", false, "")]
    [InlineData("fr", false, "")]
    [InlineData("fr-FR", false, "")]
    [InlineData("arabic", false, "")]
    [InlineData("english", false, "")]
    [InlineData("e", false, "")]
    [InlineData("a", false, "")]
    [InlineData("-ar", false, "")]
    [InlineData("_en", false, "")]
    [InlineData("-", false, "")]
    [InlineData("ar -EG", false, "")]
    public void SupportedLanguages_TryNormalizeAndOrDefault_HandleBoundaries(
        string? input,
        bool expectedValid,
        string expectedNormalized)
    {
        var ok = SupportedLanguages.TryNormalize(input, out var normalized);

        Assert.Equal(expectedValid, ok);
        Assert.Equal(expectedNormalized, normalized);
        Assert.Equal(expectedValid ? expectedNormalized : SupportedLanguages.Arabic, SupportedLanguages.OrDefault(input));
    }

    [Theory]
    [InlineData(UserStatus.Active)]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.ReRecord)]
    public async Task LanguagePreferenceService_AllowedStatuses_GetAndUpdatePersistNormalizedLanguage(UserStatus status)
    {
        var user = await SeedUserAsync(status: status, preferredLanguage: SupportedLanguages.Arabic);

        using (var scope = _services.CreateScope())
        {
            var service = new LanguagePreferenceService(new UserRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>()));

            var initial = await service.GetPreferredLanguageAsync(user.Id);
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
            Assert.Equal("ar", initial.Data!.PreferredLanguage);

            var updated = await service.UpdatePreferredLanguageAsync(user.Id, new UpdatePreferredLanguageDto { Language = "  en-US  " });
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            Assert.Equal("en", updated.Data!.PreferredLanguage);
        }

        var persisted = await ReloadUserAsync(user.Id);
        Assert.Equal("en", persisted.PreferredLanguage);
        Assert.Equal(user.ConcurrencyStamp, persisted.ConcurrencyStamp);
        Assert.Equal(user.SecurityStamp, persisted.SecurityStamp);
    }

    [Theory]
    [InlineData(UserStatus.Banned)]
    [InlineData(UserStatus.Rejected)]
    [InlineData(UserStatus.Deleted)]
    public async Task LanguagePreferenceService_DisallowedStatuses_ReturnUserNotFoundAndLeaveStoredValueUnchanged(UserStatus status)
    {
        var user = await SeedUserAsync(status: status, preferredLanguage: SupportedLanguages.Arabic);

        using var scope = _services.CreateScope();
        var service = new LanguagePreferenceService(new UserRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>()));

        var getResult = await service.GetPreferredLanguageAsync(user.Id);
        Assert.Equal(HttpStatusCode.NotFound, getResult.StatusCode);
        Assert.Equal(ErrorCodes.UserNotFound, getResult.ErrorCode);

        var putResult = await service.UpdatePreferredLanguageAsync(user.Id, new UpdatePreferredLanguageDto { Language = "en" });
        Assert.Equal(HttpStatusCode.NotFound, putResult.StatusCode);
        Assert.Equal(ErrorCodes.UserNotFound, putResult.ErrorCode);

        var persisted = await ReloadUserAsync(user.Id);
        Assert.Equal("ar", persisted.PreferredLanguage);
    }

    [Fact]
    public async Task LanguagePreferenceService_UnknownUser_ReturnsUserNotFound()
    {
        using var scope = _services.CreateScope();
        var service = new LanguagePreferenceService(new UserRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>()));
        var missingId = Guid.NewGuid();

        var getResult = await service.GetPreferredLanguageAsync(missingId);
        var putResult = await service.UpdatePreferredLanguageAsync(missingId, new UpdatePreferredLanguageDto { Language = "en" });

        Assert.Equal(HttpStatusCode.NotFound, getResult.StatusCode);
        Assert.Equal(ErrorCodes.UserNotFound, getResult.ErrorCode);
        Assert.Equal(HttpStatusCode.NotFound, putResult.StatusCode);
        Assert.Equal(ErrorCodes.UserNotFound, putResult.ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("fr")]
    [InlineData("arabic")]
    [InlineData("e")]
    [InlineData("-ar")]
    public async Task LanguagePreferenceService_InvalidLanguage_ReturnsUnsupportedLanguageAndLeavesStoredValueUnchanged(string? invalidLanguage)
    {
        var user = await SeedUserAsync(status: UserStatus.Active, preferredLanguage: SupportedLanguages.English);

        using var scope = _services.CreateScope();
        var service = new LanguagePreferenceService(new UserRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>()));

        var result = await service.UpdatePreferredLanguageAsync(user.Id, new UpdatePreferredLanguageDto { Language = invalidLanguage });

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(LanguagePreferenceService.UnsupportedLanguageMessage, result.Message);
        Assert.Equal(ErrorCodes.UnsupportedLanguage, result.ErrorCode);

        var persisted = await ReloadUserAsync(user.Id);
        Assert.Equal("en", persisted.PreferredLanguage);
    }

    [Fact]
    public async Task LanguagePreferenceService_NullBodyDto_ReturnsSameUnsupportedLanguageEnvelope()
    {
        var user = await SeedUserAsync(status: UserStatus.Active, preferredLanguage: SupportedLanguages.English);

        using var scope = _services.CreateScope();
        var service = new LanguagePreferenceService(new UserRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>()));

        var result = await service.UpdatePreferredLanguageAsync(user.Id, dto: null);

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(LanguagePreferenceService.UnsupportedLanguageMessage, result.Message);
        Assert.Equal(ErrorCodes.UnsupportedLanguage, result.ErrorCode);
        Assert.Equal("en", (await ReloadUserAsync(user.Id)).PreferredLanguage);
    }

    [Fact]
    public void LanguagePreferenceController_UsesExactRouteAndVerificationOnlyPolicyWithoutActiveOnlyAuthorize()
    {
        var controllerType = typeof(LanguagePreferenceController);

        var route = controllerType.GetCustomAttribute<RouteAttribute>(inherit: false);
        Assert.NotNull(route);
        Assert.Equal("api/Profile/language", route!.Template);

        Assert.Empty(controllerType.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
        var classAuth = controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
        var singleAuth = Assert.Single(classAuth);
        Assert.Equal(AuthPolicies.VerificationOnly, singleAuth.Policy);
        Assert.True(string.IsNullOrEmpty(singleAuth.Roles));

        foreach (var actionName in new[] { nameof(LanguagePreferenceController.GetPreferredLanguage), nameof(LanguagePreferenceController.UpdatePreferredLanguage) })
        {
            var method = controllerType.GetMethod(actionName);
            Assert.NotNull(method);
            Assert.Empty(method!.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
            Assert.Empty(method.GetCustomAttributes<AuthorizeAttribute>(inherit: true));
        }

        Assert.Empty(typeof(UpdatePreferredLanguageDto).GetProperty(nameof(UpdatePreferredLanguageDto.Language))!
            .GetCustomAttributes<ValidationAttribute>(inherit: true));
        Assert.Empty(typeof(RegisterDto).GetProperty(nameof(RegisterDto.PreferredLanguage))!
            .GetCustomAttributes<ValidationAttribute>(inherit: true));
        Assert.Null(typeof(UpdateProfileDto).GetProperty("PreferredLanguage"));
    }

    [Theory]
    [InlineData("Pending", true)]
    [InlineData("ReRecord", true)]
    [InlineData("Active", true)]
    [InlineData("Rejected", false)]
    [InlineData("Banned", false)]
    [InlineData(null, false)]
    public async Task AuthPolicies_VerificationOnly_EnforcesStatusAccessAndRefusesAnonymous(
        string? verificationStatus,
        bool expectedAllowed)
    {
        var authService = _services.GetRequiredService<IAuthorizationService>();
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) };
        if (verificationStatus != null)
            claims.Add(new Claim(AuthPolicies.VerificationStatusClaim, verificationStatus));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        var result = await authService.AuthorizeAsync(principal, AuthPolicies.VerificationOnly);
        Assert.Equal(expectedAllowed, result.Succeeded);

        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        var anonResult = await authService.AuthorizeAsync(anonymous, AuthPolicies.VerificationOnly);
        Assert.False(anonResult.Succeeded);
    }

    [Fact]
    public async Task LanguagePreferenceController_UsesTokenUserIdOnly_IgnoresExtraBodyUserIdAndAcceptLanguageHeader()
    {
        var caller = await SeedUserAsync(status: UserStatus.Pending, preferredLanguage: SupportedLanguages.Arabic);
        var victim = await SeedUserAsync(status: UserStatus.Active, preferredLanguage: SupportedLanguages.Arabic);
        var options = CreateApiJsonOptions();

        using var scope = _services.CreateScope();
        var service = new LanguagePreferenceService(new UserRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>()));
        var controller = CreateController(service, caller.Id, acceptLanguageHeader: "fr-FR,en;q=0.9");

        // GET ignores Accept-Language: fr-FR/en and returns stored "ar".
        var getAction = Assert.IsType<ObjectResult>(await controller.GetPreferredLanguage());
        Assert.Equal(200, getAction.StatusCode);
        using (var getDoc = JsonDocument.Parse(JsonSerializer.Serialize(getAction.Value, options)))
        {
            var data = getDoc.RootElement.GetProperty("data");
            Assert.Equal(new[] { "preferredLanguage" }, data.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal("ar", data.GetProperty("preferredLanguage").GetString());
            Assert.False(getDoc.RootElement.TryGetProperty("errorCode", out _));
        }

        // Extra userId/id in the JSON payload cannot retarget another user.
        var payloadJson = $"{{\"language\":\"en-US\",\"userId\":\"{victim.Id}\",\"id\":\"{victim.Id}\"}}";
        var dto = JsonSerializer.Deserialize<UpdatePreferredLanguageDto>(payloadJson, options);
        var putAction = Assert.IsType<ObjectResult>(await controller.UpdatePreferredLanguage(dto));
        Assert.Equal(200, putAction.StatusCode);
        using (var putDoc = JsonDocument.Parse(JsonSerializer.Serialize(putAction.Value, options)))
        {
            var data = putDoc.RootElement.GetProperty("data");
            Assert.Equal(new[] { "preferredLanguage" }, data.EnumerateObject().Select(p => p.Name).ToArray());
            Assert.Equal("en", data.GetProperty("preferredLanguage").GetString());
            Assert.False(putDoc.RootElement.TryGetProperty("errorCode", out _));
        }

        Assert.Equal("en", (await ReloadUserAsync(caller.Id)).PreferredLanguage);
        Assert.Equal("ar", (await ReloadUserAsync(victim.Id)).PreferredLanguage);

        // Missing token claim returns 401 without hitting persistence.
        var unauthController = CreateController(service, userId: null);
        Assert.IsType<UnauthorizedResult>(await unauthController.GetPreferredLanguage());
        Assert.IsType<UnauthorizedResult>(await unauthController.UpdatePreferredLanguage(new UpdatePreferredLanguageDto { Language = "en" }));
    }

    [Fact]
    public async Task ProfileService_GetAndUpdateMe_PinExactJsonShapeWithPreferredLanguage()
    {
        var user = await SeedUserAsync(status: UserStatus.Active, preferredLanguage: SupportedLanguages.English);
        var options = CreateApiJsonOptions();
        var expectedDataProps = new HashSet<string>
        {
            "id", "firstName", "lastName", "email", "profilePicturePath", "bio", "age", "birthDate", "mbti", "preferredLanguage"
        };

        using var scope = _services.CreateScope();
        var profileService = new ProfileService(
            scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            Mock.Of<IFriendRepository>(),
            Mock.Of<IUploadImage>());

        var getResponse = await profileService.GetMyProfileAsync(user.Id);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(getResponse, options)))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(expectedDataProps, data.EnumerateObject().Select(p => p.Name).ToHashSet());
            Assert.Equal("en", data.GetProperty("preferredLanguage").GetString());
            Assert.Equal("Nadia", data.GetProperty("firstName").GetString());
            Assert.Equal("INFJ", data.GetProperty("mbti").GetString());
        }

        var updateResponse = await profileService.UpdateProfileAsync(user.Id, new UpdateProfileDto
        {
            FirstName = "Updated",
            LastName = "Name",
            Bio = "Updated bio",
            Age = 27
        });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(updateResponse, options)))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(expectedDataProps, data.EnumerateObject().Select(p => p.Name).ToHashSet());
            Assert.Equal("en", data.GetProperty("preferredLanguage").GetString());
            Assert.Equal("Updated", data.GetProperty("firstName").GetString());
        }
    }

    [Theory]
    [InlineData(null, "ar")]
    [InlineData("", "ar")]
    [InlineData("   ", "ar")]
    [InlineData("en", "en")]
    [InlineData("en-US", "en")]
    [InlineData("ar-EG", "ar")]
    public async Task RegisterAsync_ValidOrBlankPreferredLanguage_PersistsNormalizedValue(
        string? requestedLanguage,
        string expectedStoredLanguage)
    {
        var uploadVoiceMock = new Mock<IUploadVoice>();
        var uploadImageMock = new Mock<IUploadImage>();
        uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/voice.m4a");
        uploadImageMock.Setup(i => i.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>())).ReturnsAsync("https://cdn.cocorra.test/pic.jpg");

        var email = $"reg-{Guid.NewGuid():N}@cocorra.test";
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));
            var authService = new AuthServices(
                scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
                _config,
                uploadVoiceMock.Object,
                new InlineEmailQueue(Mock.Of<IEmailService>(), otpCodes),
                uploadImageMock.Object,
                db,
                Mock.Of<IRoomRepository>(),
                Mock.Of<IEventTracker>(),
                Mock.Of<IBlockedDevicesService>(),
                new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
                otpCodes);

            var response = await authService.RegisterAsync(new RegisterDto
            {
                FirstName = "Sara",
                LastName = "Ali",
                Age = 24,
                Email = email,
                Password = "Password123",
                ConfirmPassword = "Password123",
                VoiceVerification = Mock.Of<IFormFile>(),
                ProfilePicture = Mock.Of<IFormFile>(),
                PreferredLanguage = requestedLanguage
            });

            Assert.True(response.Succeeded, response.Message);
        }

        using var verifyScope = _services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Email == email);
        Assert.Equal(expectedStoredLanguage, stored.PreferredLanguage);
    }

    [Theory]
    [InlineData("fr")]
    [InlineData("arabic")]
    [InlineData("-ar")]
    public async Task RegisterAsync_UnsupportedPreferredLanguage_ReturnsBadRequestBeforeUploadOrRowCreation(string unsupportedLanguage)
    {
        var uploadVoiceMock = new Mock<IUploadVoice>();
        var uploadImageMock = new Mock<IUploadImage>();
        var email = $"badlang-{Guid.NewGuid():N}@cocorra.test";

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));
        var authService = new AuthServices(
            scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
            scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
            _config,
            uploadVoiceMock.Object,
            new InlineEmailQueue(Mock.Of<IEmailService>(), otpCodes),
            uploadImageMock.Object,
            db,
            Mock.Of<IRoomRepository>(),
            Mock.Of<IEventTracker>(),
            Mock.Of<IBlockedDevicesService>(),
            new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions())),
            otpCodes);

        var response = await authService.RegisterAsync(new RegisterDto
        {
            FirstName = "Sara",
            LastName = "Ali",
            Age = 24,
            Email = email,
            Password = "Password123",
            ConfirmPassword = "Password123",
            VoiceVerification = Mock.Of<IFormFile>(),
            ProfilePicture = Mock.Of<IFormFile>(),
            PreferredLanguage = unsupportedLanguage
        });

        Assert.False(response.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(LanguagePreferenceService.UnsupportedLanguageMessage, response.Message);
        Assert.Equal(ErrorCodes.UnsupportedLanguage, response.ErrorCode);

        uploadVoiceMock.Verify(v => v.SaveVoice(It.IsAny<IFormFile>()), Times.Never);
        uploadImageMock.Verify(i => i.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>()), Times.Never);
        Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.Email == email));
    }

    [Fact]
    public async Task AccountDeletion_ResetsPreferredLanguageToDefault()
    {
        using var harness = new SqliteIdentityHarness();
        var user = await harness.CreateUserAsync("english-delete");

        await using (var updateDb = harness.NewContext())
        {
            var repo = new UserRepository(updateDb);
            Assert.True(await repo.SetPreferredLanguageAsync(user.Id, SupportedLanguages.English));
        }

        Assert.Equal("en", (await harness.ReloadAsync(user.Id)).PreferredLanguage);

        var result = await harness.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var tombstoned = await harness.ReloadAsync(user.Id);
        Assert.Equal(UserStatus.Deleted, tombstoned.Status);
        Assert.Equal(SupportedLanguages.Default, tombstoned.PreferredLanguage);
    }
}
