using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Cocorra.API.Extensions;
using Cocorra.API.Middleware;
using Cocorra.API.Validation;
using Cocorra.BLL.Base;
using Cocorra.BLL.DTOS.Auth;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.ProfileService;
using Cocorra.BLL.Services.Upload;
using Cocorra.BLL.Services.VoiceReviewService;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.Auth;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.AccountDeletion;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class ErrorCodeContractTests : IDisposable
{
    private static readonly Regex ScreamingSnakeCase = new("^[A-Z][A-Z0-9]*(_[A-Z0-9]+)*$", RegexOptions.Compiled);

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _services;
    private readonly Mock<IUploadVoice> _uploadVoiceMock = new();
    private readonly Mock<IUploadImage> _uploadImageMock = new();
    private readonly Mock<IEmailService> _emailServiceMock = new();
    private readonly Mock<IBlockedDevicesService> _blockedDevicesMock = new();
    private readonly IConfiguration _config;
    private readonly OtpAttemptLimiter _otpLimiter = new(new MemoryCache(new MemoryCacheOptions()));
    private const string TestOtpHmacKey = "test-only-otp-hmac-key-at-least-32-chars";

    public ErrorCodeContractTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        sc.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = true;
            options.Password.RequireDigit = true;
            options.Password.RequiredLength = 8;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequireUppercase = true;
            options.Password.RequireLowercase = true;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        _services = sc.BuildServiceProvider();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var roleMgr = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in AppRoles.All)
        {
            roleMgr.CreateAsync(new IdentityRole<Guid>(role)).GetAwaiter().GetResult();
        }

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

    private sealed class TestResponseHandler : ResponseHandler { }

    // =========================================================================
    // ErrorCodes catalog invariants
    // =========================================================================

    [Fact]
    public void ErrorCodes_AllConstants_AreUniqueAndScreamingSnakeCase()
    {
        var constants = typeof(ErrorCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .Select(f => (f.Name, Value: (string)f.GetRawConstantValue()!))
            .ToList();

        Assert.NotEmpty(constants);

        foreach (var (name, value) in constants)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"ErrorCodes.{name} must not be blank.");
            Assert.Matches(ScreamingSnakeCase, value);
        }

        var duplicates = constants
            .GroupBy(c => c.Value)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();
        Assert.Empty(duplicates);
    }

    // =========================================================================
    // JSON serialization contract pinning (Response<T>, PagedResponse<T>, copies)
    // =========================================================================

    [Fact]
    public void Response_SuccessSerialization_OmitsErrorCodeAndPinsExactPropertySet()
    {
        var handler = new TestResponseHandler();
        var options = CreateApiJsonOptions();

        var ok = handler.Success("hello");
        var created = handler.Created("created");
        var deleted = handler.Deleted<string>();

        var expectedProps = new[] { "statusCode", "meta", "succeeded", "message", "errors", "data" };

        foreach (var response in new[] { ok, created, deleted })
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response, options));
            var props = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();

            Assert.DoesNotContain("errorCode", props);
            Assert.Equal(expectedProps, props);
        }
    }

    [Fact]
    public void Response_FailureSerialization_AddsErrorCodeWithoutAlteringExistingProperties()
    {
        var handler = new TestResponseHandler();
        var options = CreateApiJsonOptions();

        var failure = handler.BadRequest<string>("Something went wrong").WithErrorCode(ErrorCodes.InvalidOtp);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(failure, options));

        var props = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Equal(
            new HashSet<string> { "statusCode", "meta", "succeeded", "message", "errorCode", "errors", "data" },
            props);
        Assert.Equal("BadRequest", doc.RootElement.GetProperty("statusCode").GetString());
        Assert.False(doc.RootElement.GetProperty("succeeded").GetBoolean());
        Assert.Equal("Something went wrong", doc.RootElement.GetProperty("message").GetString());
        Assert.Equal(ErrorCodes.InvalidOtp, doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("errors").ValueKind);
    }

    [Fact]
    public void PagedResponse_SuccessSerialization_OmitsErrorCodeAndPinsExactPropertySet()
    {
        var handler = new TestResponseHandler();
        var options = CreateApiJsonOptions();

        var paged = handler.Paginated(new[] { "a", "b" }, totalCount: 10, currentPage: 1, pageSize: 2);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(paged, options));

        var props = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.DoesNotContain("errorCode", props);
        Assert.Equal(
            new HashSet<string>
            {
                "totalCount", "currentPage", "pageSize", "totalPages", "hasNextPage", "hasPreviousPage",
                "statusCode", "meta", "succeeded", "message", "errors", "data"
            },
            props);
    }

    [Fact]
    public void ResponseHandler_GenericFailureHelpers_SetExpectedGenericErrorCodes()
    {
        var h = new TestResponseHandler();

        Assert.Equal(ErrorCodes.BadRequest, h.BadRequest<string>("m").ErrorCode);
        Assert.Equal(ErrorCodes.BadRequest, h.BadRequest<string>("m", new List<string> { "e" }).ErrorCode);
        Assert.Equal(ErrorCodes.BadRequest, h.BadRequest("payload", "m").ErrorCode);
        Assert.Equal(ErrorCodes.Unauthorized, h.Unauthorized<string>().ErrorCode);
        Assert.Equal(ErrorCodes.Forbidden, h.Forbidden<string>().ErrorCode);
        Assert.Equal(ErrorCodes.NotFound, h.NotFound<string>().ErrorCode);
        Assert.Equal(ErrorCodes.Conflict, h.Conflict<string>().ErrorCode);
        Assert.Equal(ErrorCodes.Gone, h.Gone("payload").ErrorCode);
        Assert.Equal(ErrorCodes.TooManyRequests, h.TooManyRequests<string>().ErrorCode);
        Assert.Equal(ErrorCodes.ValidationFailed, h.UnprocessableEntity<string>().ErrorCode);
    }

    [Fact]
    public void CopyFactories_StatusChangeAndVoiceReviewDecision_PreserveErrorCode()
    {
        var h = new TestResponseHandler();
        var failure = h.Conflict<string>("Modified").WithErrorCode(ErrorCodes.Conflict);
        var success = h.Success("OK");

        var statusFailure = StatusChangeResponse.From(failure);
        var statusSuccess = StatusChangeResponse.From(success, sessionRevoked: true);
        var reviewFailure = VoiceReviewDecisionResponse.From(failure);
        var reviewSuccess = VoiceReviewDecisionResponse.From(success, revokedUserId: Guid.NewGuid());

        Assert.Equal(ErrorCodes.Conflict, statusFailure.ErrorCode);
        Assert.Null(statusSuccess.ErrorCode);
        Assert.Equal(ErrorCodes.Conflict, reviewFailure.ErrorCode);
        Assert.Null(reviewSuccess.ErrorCode);
    }

    // =========================================================================
    // ModelStateErrorCodeEnricher and real ValidationProblemDetails pipeline
    // =========================================================================

    [Fact]
    public void ModelStateErrorCodeEnricher_ResolvesAgeOnlyVsMixedVsOtherFieldVsEmpty()
    {
        var ageOnly = new ModelStateDictionary();
        ageOnly.SetModelValue("Email", "valid@cocorra.test", "valid@cocorra.test");
        ageOnly.AddModelError("Age", AgePolicy.RangeErrorMessage);
        Assert.Equal(ErrorCodes.AgeNotAllowed, ModelStateErrorCodeEnricher.ResolveErrorCode(ageOnly));

        var agePlusOtherField = new ModelStateDictionary();
        agePlusOtherField.AddModelError("Age", AgePolicy.RangeErrorMessage);
        agePlusOtherField.AddModelError("Email", "Invalid email address.");
        Assert.Equal(ErrorCodes.ValidationFailed, ModelStateErrorCodeEnricher.ResolveErrorCode(agePlusOtherField));

        var agePlusSecondAgeError = new ModelStateDictionary();
        agePlusSecondAgeError.AddModelError("Age", AgePolicy.RangeErrorMessage);
        agePlusSecondAgeError.AddModelError("Age", "Age is required.");
        Assert.Equal(ErrorCodes.ValidationFailed, ModelStateErrorCodeEnricher.ResolveErrorCode(agePlusSecondAgeError));

        var otherFieldOnly = new ModelStateDictionary();
        otherFieldOnly.AddModelError("FirstName", "FirstName is required.");
        Assert.Equal(ErrorCodes.ValidationFailed, ModelStateErrorCodeEnricher.ResolveErrorCode(otherFieldOnly));

        var empty = new ModelStateDictionary();
        Assert.Equal(ErrorCodes.ValidationFailed, ModelStateErrorCodeEnricher.ResolveErrorCode(empty));
    }

    [Theory]
    [InlineData(true, ErrorCodes.AgeNotAllowed)]
    [InlineData(false, ErrorCodes.ValidationFailed)]
    public void ApiBehaviorOptions_WrappedFactory_KeepsAllValidationProblemDetailsFieldsAndAddsErrorCode(
        bool ageOnlyError,
        string expectedErrorCode)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddControllers();
        sc.PostConfigure<ApiBehaviorOptions>(options =>
        {
            var inner = options.InvalidModelStateResponseFactory;
            options.InvalidModelStateResponseFactory = ctx => ModelStateErrorCodeEnricher.Apply(inner, ctx);
        });

        using var provider = sc.BuildServiceProvider();
        var apiBehavior = provider.GetRequiredService<IOptions<ApiBehaviorOptions>>().Value;

        var httpContext = new DefaultHttpContext
        {
            RequestServices = provider,
            TraceIdentifier = "trace-12345"
        };
        var modelState = new ModelStateDictionary();
        if (ageOnlyError)
        {
            modelState.AddModelError("Age", AgePolicy.RangeErrorMessage);
        }
        else
        {
            modelState.AddModelError("Age", AgePolicy.RangeErrorMessage);
            modelState.AddModelError("Email", "Email is required.");
        }

        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor(), modelState);
        var actionResult = apiBehavior.InvalidModelStateResponseFactory(actionContext);

        var badRequest = Assert.IsType<BadRequestObjectResult>(actionResult);
        var problem = Assert.IsType<ValidationProblemDetails>(badRequest.Value);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(problem, CreateApiJsonOptions()));
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("type", out var typeProp) && !string.IsNullOrWhiteSpace(typeProp.GetString()));
        Assert.True(root.TryGetProperty("title", out var titleProp) && !string.IsNullOrWhiteSpace(titleProp.GetString()));
        Assert.Equal(400, root.GetProperty("status").GetInt32());
        Assert.True(root.TryGetProperty("errors", out var errorsProp) && errorsProp.ValueKind == JsonValueKind.Object);
        Assert.Equal("trace-12345", root.GetProperty("traceId").GetString());
        Assert.Equal(expectedErrorCode, root.GetProperty("errorCode").GetString());
    }

    // =========================================================================
    // DeviceBlockingMiddleware
    // =========================================================================

    [Fact]
    public async Task DeviceBlockingMiddleware_BlockedDevice_ReturnsDeviceBlockedErrorCodeAndKeepsMessage()
    {
        var blockedService = new Mock<IBlockedDevicesService>();
        blockedService.Setup(s => s.IsDeviceBlockedAsync("banned-device-1")).ReturnsAsync(true);

        var nextCalled = false;
        var middleware = new DeviceBlockingMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Headers[DeviceHeaderExtensions.DeviceIdHeader] = "banned-device-1";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context, blockedService.Object);

        Assert.False(nextCalled);
        Assert.Equal((int)HttpStatusCode.Forbidden, context.Response.StatusCode);

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal(403, doc.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Contains("permanently blocked", doc.RootElement.GetProperty("message").GetString());
        Assert.Equal(ErrorCodes.DeviceBlocked, doc.RootElement.GetProperty("errorCode").GetString());
    }

    // =========================================================================
    // AuthServices: Register, Login, Refresh, ResetPassword, UpdatePassword, ReRecord
    // =========================================================================

    private (IServiceScope Scope, AuthServices Service, UserManager<ApplicationUser> UserManager, OtpCodeService OtpCodes, AppDbContext Db)
        CreateAuthHarness(UserManager<ApplicationUser>? userManagerOverride = null)
    {
        var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var um = userManagerOverride ?? scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var rm = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var otpCodes = new OtpCodeService(db, Options.Create(new OtpOptions { HmacKey = TestOtpHmacKey }));

        var service = new AuthServices(
            um,
            rm,
            _config,
            _uploadVoiceMock.Object,
            new InlineEmailQueue(_emailServiceMock.Object, otpCodes),
            _uploadImageMock.Object,
            db,
            Mock.Of<IRoomRepository>(),
            Mock.Of<IEventTracker>(),
            _blockedDevicesMock.Object,
            _otpLimiter,
            otpCodes);

        return (scope, service, um, otpCodes, db);
    }

    [Fact]
    public async Task RegisterAsync_AgeOutOfRange_ReturnsAgeNotAllowedAndPersistsNothing()
    {
        var (scope, service, _, _, db) = CreateAuthHarness();
        using (scope)
        {
            var result = await service.RegisterAsync(new RegisterDto
            {
                FirstName = "Young",
                LastName = "User",
                Age = 16,
                Email = "underage@cocorra.test",
                Password = "Password1",
                ConfirmPassword = "Password1"
            });

            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(ErrorCodes.AgeNotAllowed, result.ErrorCode);
            Assert.False(await db.Users.AnyAsync(u => u.Email == "underage@cocorra.test"));
        }
    }

    [Fact]
    public async Task RegisterAsync_DuplicateEmail_ReturnsEmailAlreadyRegistered()
    {
        var (scope, service, um, _, _) = CreateAuthHarness();
        using (scope)
        {
            var existing = new ApplicationUser { UserName = "dup@cocorra.test", Email = "dup@cocorra.test", FirstName = "A", LastName = "B" };
            Assert.True((await um.CreateAsync(existing, "Password1")).Succeeded);

            var result = await service.RegisterAsync(new RegisterDto
            {
                FirstName = "New",
                LastName = "User",
                Age = 25,
                Email = "dup@cocorra.test",
                Password = "Password1",
                ConfirmPassword = "Password1"
            });

            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(ErrorCodes.EmailAlreadyRegistered, result.ErrorCode);
        }
    }

    [Theory]
    [InlineData("Error:FileTooLarge", ErrorCodes.FileTooLarge)]
    [InlineData("Error:InvalidExtension", ErrorCodes.FileTypeNotSupported)]
    [InlineData("Error:InvalidFileType", ErrorCodes.FileTypeNotSupported)]
    [InlineData("Error:InvalidFileType - Received: application/pdf", ErrorCodes.FileTypeNotSupported)]
    [InlineData("Error:FakeVoice", ErrorCodes.FileTypeNotSupported)]
    [InlineData("Error:FakeImage", ErrorCodes.FileTypeNotSupported)]
    [InlineData("Error:ServerException", ErrorCodes.UploadFailed)]
    [InlineData("Error:NoFile", ErrorCodes.BadRequest)]
    [InlineData("Error:Unexpected", ErrorCodes.BadRequest)]
    public async Task UploadErrors_MapIdenticallyAcrossAuthRegisterReRecordAndProfile(
        string uploadError,
        string expectedErrorCode)
    {
        var (scope, auth, um, _, _) = CreateAuthHarness();
        using (scope)
        {
            // 1. AuthServices.RegisterAsync (voice upload error)
            _uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync(uploadError);
            var regVoice = await auth.RegisterAsync(new RegisterDto
            {
                FirstName = "Test",
                LastName = "User",
                Age = 25,
                Email = $"voice-{Guid.NewGuid():N}@cocorra.test",
                Password = "Password1",
                ConfirmPassword = "Password1",
                VoiceVerification = Mock.Of<IFormFile>(),
                ProfilePicture = Mock.Of<IFormFile>()
            });
            Assert.Equal(expectedErrorCode, regVoice.ErrorCode);

            // 2. AuthServices.RegisterAsync (profile image upload error)
            _uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/ok.m4a");
            _uploadImageMock.Setup(i => i.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>())).ReturnsAsync(uploadError);
            var regImage = await auth.RegisterAsync(new RegisterDto
            {
                FirstName = "Test",
                LastName = "User",
                Age = 25,
                Email = $"img-{Guid.NewGuid():N}@cocorra.test",
                Password = "Password1",
                ConfirmPassword = "Password1",
                VoiceVerification = Mock.Of<IFormFile>(),
                ProfilePicture = Mock.Of<IFormFile>()
            });
            Assert.Equal(expectedErrorCode, regImage.ErrorCode);

            // 3. AuthServices.ReRecordVoiceAsync
            var email = $"rerecord-{Guid.NewGuid():N}@cocorra.test";
            var user = new ApplicationUser { UserName = email, Email = email, Status = UserStatus.ReRecord, FirstName = "R", LastName = "U" };
            Assert.True((await um.CreateAsync(user, "Password1")).Succeeded);
            _uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync(uploadError);
            var rerecord = await auth.ReRecordVoiceAsync(email, Mock.Of<IFormFile>());
            Assert.Equal(expectedErrorCode, rerecord.ErrorCode);
            Assert.Equal(UserStatus.ReRecord, (await um.FindByEmailAsync(email))!.Status);

            // 4. ProfileService.UploadProfilePictureAsync
            var profileService = new ProfileService(um, Mock.Of<IFriendRepository>(), _uploadImageMock.Object);
            var profile = await profileService.UploadProfilePictureAsync(user.Id, Mock.Of<IFormFile>());
            Assert.Equal(expectedErrorCode, profile.ErrorCode);
            Assert.Null((await um.FindByIdAsync(user.Id.ToString()))!.ProfilePicturePath);
        }
    }

    public static TheoryData<string[], string> RegistrationCreateAsyncIdentityErrors => new()
    {
        { new[] { "PasswordTooShort", "PasswordRequiresDigit" }, ErrorCodes.PasswordRejected },
        { new[] { "PasswordTooShort", "InvalidEmail" }, ErrorCodes.BadRequest },
        { new[] { "DuplicateEmail" }, ErrorCodes.EmailAlreadyRegistered },
        { new[] { "DuplicateUserName", "PasswordTooShort" }, ErrorCodes.EmailAlreadyRegistered },
        { new[] { "InvalidUserName" }, ErrorCodes.BadRequest },
        { Array.Empty<string>(), ErrorCodes.BadRequest }
    };

    [Theory]
    [MemberData(nameof(RegistrationCreateAsyncIdentityErrors))]
    public async Task RegisterAsync_CreateAsyncFailure_MapsIdentityErrorCodesPrecisely(
        string[] identityErrorCodes,
        string expectedErrorCode)
    {
        var umMock = TestIdentityHelper.CreateMockUserManager();
        umMock.Setup(m => m.FindByEmailAsync(It.IsAny<string>())).ReturnsAsync((ApplicationUser?)null);
        umMock.Setup(m => m.CreateAsync(It.IsAny<ApplicationUser>(), It.IsAny<string>()))
            .ReturnsAsync(IdentityResult.Failed(identityErrorCodes.Select(c => new IdentityError { Code = c, Description = c }).ToArray()));

        _uploadVoiceMock.Setup(v => v.SaveVoice(It.IsAny<IFormFile>())).ReturnsAsync("Uploads/Voices/v.m4a");
        _uploadImageMock.Setup(i => i.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>())).ReturnsAsync("https://cdn/p.jpg");

        var (scope, service, _, _, _) = CreateAuthHarness(umMock.Object);
        using (scope)
        {
            var result = await service.RegisterAsync(new RegisterDto
            {
                FirstName = "New",
                LastName = "User",
                Age = 25,
                Email = "id-err@cocorra.test",
                Password = "weak",
                ConfirmPassword = "weak",
                VoiceVerification = Mock.Of<IFormFile>(),
                ProfilePicture = Mock.Of<IFormFile>()
            });

            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(expectedErrorCode, result.ErrorCode);
        }
    }

    [Fact]
    public async Task LoginAsync_UnknownEmailDeletedAccountAndWrongPassword_ReturnIdenticalStatusMessageAndCode()
    {
        var (scope, service, um, _, _) = CreateAuthHarness();
        using (scope)
        {
            var active = new ApplicationUser { UserName = "active@cocorra.test", Email = "active@cocorra.test", EmailConfirmed = true, Status = UserStatus.Active };
            var deleted = new ApplicationUser { UserName = "deleted@cocorra.test", Email = "deleted@cocorra.test", EmailConfirmed = true, Status = UserStatus.Deleted };
            Assert.True((await um.CreateAsync(active, "Password1")).Succeeded);
            Assert.True((await um.CreateAsync(deleted, "Password1")).Succeeded);

            var unknownRes = await service.LoginAsync(new LoginDto { Email = "nobody@cocorra.test", Password = "Password1" });
            var deletedRes = await service.LoginAsync(new LoginDto { Email = "deleted@cocorra.test", Password = "Password1" });
            var wrongPassRes = await service.LoginAsync(new LoginDto { Email = "active@cocorra.test", Password = "WrongPassword1" });

            Assert.Equal(HttpStatusCode.BadRequest, unknownRes.StatusCode);
            Assert.Equal(ErrorCodes.InvalidCredentials, unknownRes.ErrorCode);

            Assert.Equal((unknownRes.StatusCode, unknownRes.Message, unknownRes.ErrorCode), (deletedRes.StatusCode, deletedRes.Message, deletedRes.ErrorCode));
            Assert.Equal((unknownRes.StatusCode, unknownRes.Message, unknownRes.ErrorCode), (wrongPassRes.StatusCode, wrongPassRes.Message, wrongPassRes.ErrorCode));
        }
    }

    [Theory]
    [InlineData(UserStatus.Banned, true, true, HttpStatusCode.Forbidden, ErrorCodes.AccountBanned)]
    [InlineData(UserStatus.Rejected, true, true, HttpStatusCode.Forbidden, ErrorCodes.AccountRejected)]
    [InlineData(UserStatus.Active, true, true, HttpStatusCode.Forbidden, ErrorCodes.AccountLocked)]
    [InlineData(UserStatus.Active, false, false, HttpStatusCode.BadRequest, ErrorCodes.EmailNotConfirmed)]
    [InlineData(UserStatus.Rejected, false, true, HttpStatusCode.BadRequest, ErrorCodes.AccountRejected)]
    [InlineData(UserStatus.Banned, false, true, HttpStatusCode.BadRequest, ErrorCodes.AccountBanned)]
    [InlineData((UserStatus)99, false, true, HttpStatusCode.BadRequest, ErrorCodes.AccountNotActive)]
    public async Task LoginAsync_AccountStateFailures_ReturnExpectedErrorCode(
        UserStatus status,
        bool lockedOut,
        bool emailConfirmed,
        HttpStatusCode expectedStatus,
        string expectedErrorCode)
    {
        var (scope, service, um, _, _) = CreateAuthHarness();
        using (scope)
        {
            var email = $"login-{Guid.NewGuid():N}@cocorra.test";
            var user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = emailConfirmed,
                Status = status
            };
            Assert.True((await um.CreateAsync(user, "Password1")).Succeeded);
            if (lockedOut)
            {
                await um.SetLockoutEnabledAsync(user, true);
                await um.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(2));
            }

            var result = await service.LoginAsync(new LoginDto { Email = email, Password = "Password1" });

            Assert.False(result.Succeeded);
            Assert.Equal(expectedStatus, result.StatusCode);
            Assert.Equal(expectedErrorCode, result.ErrorCode);
        }
    }

    [Theory]
    [InlineData(UserStatus.Banned, true, ErrorCodes.AccountBanned, true)]
    [InlineData(UserStatus.Banned, false, ErrorCodes.AccountBanned, true)]
    [InlineData(UserStatus.Rejected, false, ErrorCodes.AccountRejected, true)]
    [InlineData(UserStatus.Active, true, ErrorCodes.AccountLocked, false)]
    [InlineData(UserStatus.Pending, true, ErrorCodes.AccountLocked, false)]
    [InlineData(UserStatus.ReRecord, true, ErrorCodes.AccountLocked, false)]
    public async Task RefreshTokenAsync_InvalidAndLockedOutStates_ReturnExpectedCodesAndRevokeOnlyBannedOrRejected(
        UserStatus status,
        bool withActiveLockout,
        string expectedErrorCode,
        bool expectedTokenRevoked)
    {
        var (scope, service, um, _, db) = CreateAuthHarness();
        using (scope)
        {
            var invalid = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = "no-such-token" });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal(ErrorCodes.InvalidRefreshToken, invalid.ErrorCode);

            var email = $"refresh-{Guid.NewGuid():N}@cocorra.test";
            var token = $"rt-{Guid.NewGuid():N}";
            var user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = true,
                Status = status,
                RefreshToken = token,
                RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(5)
            };
            Assert.True((await um.CreateAsync(user, "Password1")).Succeeded);
            if (withActiveLockout)
            {
                await um.SetLockoutEnabledAsync(user, true);
                await um.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(2));
            }

            var locked = await service.RefreshTokenAsync(new RefreshTokenDto { RefreshToken = token });

            Assert.Equal(HttpStatusCode.Forbidden, locked.StatusCode);
            Assert.Equal(expectedErrorCode, locked.ErrorCode);
            Assert.Null(locked.Data);
            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            if (expectedTokenRevoked)
                Assert.Null(persisted.RefreshToken);
            else
                Assert.Equal(token, persisted.RefreshToken);
        }
    }

    [Fact]
    public async Task ResetPasswordAndVerifyOtp_UnknownUserVsWrongOtpAndRateLimitAndWeakPassword_ReturnExactCodes()
    {
        var (scope, auth, um, otpCodes, db) = CreateAuthHarness();
        using (scope)
        {
            var user = new ApplicationUser { UserName = "otp-user@cocorra.test", Email = "otp-user@cocorra.test", EmailConfirmed = false, Status = UserStatus.Active };
            Assert.True((await um.CreateAsync(user, "Password1")).Succeeded);

            // ResetPassword: weak password -> PASSWORD_REJECTED (does not consume attempts)
            var weak = await auth.ResetPasswordAsync(new ResetPasswordDto { Email = user.Email!, OtpCode = "000000", NewPassword = "short" });
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
            Assert.Equal(ErrorCodes.PasswordRejected, weak.ErrorCode);

            // ResetPassword: unknown user vs wrong OTP -> identical status, message AND code
            var resetUnknown = await auth.ResetPasswordAsync(new ResetPasswordDto { Email = "ghost-reset@cocorra.test", OtpCode = "123456", NewPassword = "NewPassword1" });
            var resetWrong = await auth.ResetPasswordAsync(new ResetPasswordDto { Email = user.Email!, OtpCode = "999999", NewPassword = "NewPassword1" });
            Assert.Equal(HttpStatusCode.BadRequest, resetUnknown.StatusCode);
            Assert.Equal(ErrorCodes.InvalidOtp, resetUnknown.ErrorCode);
            Assert.Equal((resetUnknown.StatusCode, resetUnknown.Message, resetUnknown.ErrorCode), (resetWrong.StatusCode, resetWrong.Message, resetWrong.ErrorCode));

            // ResetPassword: exhaust attempts -> TOO_MANY_OTP_ATTEMPTS
            Response<string> resetThrottled = resetWrong;
            for (var i = 0; i < 10 && resetThrottled.StatusCode != HttpStatusCode.TooManyRequests; i++)
            {
                resetThrottled = await auth.ResetPasswordAsync(new ResetPasswordDto { Email = user.Email!, OtpCode = "999999", NewPassword = "NewPassword1" });
            }
            Assert.Equal(HttpStatusCode.TooManyRequests, resetThrottled.StatusCode);
            Assert.Equal(ErrorCodes.TooManyOtpAttempts, resetThrottled.ErrorCode);

            // OTPService.VerifyOtpAsync: unknown user vs wrong code -> identical status, message AND code
            var otpLimiter = new OtpAttemptLimiter(new MemoryCache(new MemoryCacheOptions()));
            var otpService = new OTPService(
                _config,
                um,
                new InlineEmailQueue(_emailServiceMock.Object, otpCodes),
                otpCodes,
                Mock.Of<IHttpContextAccessor>(),
                Mock.Of<IEventTracker>(),
                otpLimiter);

            var verifyUnknown = await otpService.VerifyOtpAsync("ghost-otp@cocorra.test", "123456");
            var verifyWrong = await otpService.VerifyOtpAsync(user.Email!, "999999");
            Assert.Equal(HttpStatusCode.BadRequest, verifyUnknown.StatusCode);
            Assert.Equal(ErrorCodes.InvalidOtp, verifyUnknown.ErrorCode);
            Assert.Equal((verifyUnknown.StatusCode, verifyUnknown.Message, verifyUnknown.ErrorCode), (verifyWrong.StatusCode, verifyWrong.Message, verifyWrong.ErrorCode));
            Assert.False((await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).EmailConfirmed);

            // OTPService.VerifyOtpAsync: exhaust attempts -> TOO_MANY_OTP_ATTEMPTS
            Response<string> verifyThrottled = verifyWrong;
            for (var i = 0; i < 10 && verifyThrottled.StatusCode != HttpStatusCode.TooManyRequests; i++)
            {
                verifyThrottled = await otpService.VerifyOtpAsync(user.Email!, "999999");
            }
            Assert.Equal(HttpStatusCode.TooManyRequests, verifyThrottled.StatusCode);
            Assert.Equal(ErrorCodes.TooManyOtpAttempts, verifyThrottled.ErrorCode);
        }
    }

    [Fact]
    public async Task UpdatePasswordAsync_WrongCurrentVsWeakNew_ReturnsInvalidCredentialsVsPasswordRejected()
    {
        var (scope, auth, um, _, _) = CreateAuthHarness();
        using (scope)
        {
            var user = new ApplicationUser { UserName = "upd@cocorra.test", Email = "upd@cocorra.test", Status = UserStatus.Active };
            Assert.True((await um.CreateAsync(user, "Password1")).Succeeded);

            var mismatch = await auth.UpdatePasswordAsync(user.Id, "WrongPass1", "NewPassword1");
            Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
            Assert.Equal(ErrorCodes.InvalidCredentials, mismatch.ErrorCode);

            var weak = await auth.UpdatePasswordAsync(user.Id, "Password1", "weak");
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
            Assert.Equal(ErrorCodes.PasswordRejected, weak.ErrorCode);
        }
    }

    [Fact]
    public async Task UpdatePasswordAsync_ConcurrencyFailure_IsNotReportedAsRejectedPassword()
    {
        var user = new ApplicationUser { Id = Guid.NewGuid(), Email = "upd-race@cocorra.test", Status = UserStatus.Active };
        var umMock = TestIdentityHelper.CreateMockUserManager();
        umMock.Setup(m => m.FindByIdAsync(user.Id.ToString())).ReturnsAsync(user);
        umMock.Setup(m => m.ChangePasswordAsync(user, "Password1", "NewPassword1"))
            .ReturnsAsync(IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure()));

        var (scope, auth, _, _, _) = CreateAuthHarness(umMock.Object);
        using (scope)
        {
            var result = await auth.UpdatePasswordAsync(user.Id, "Password1", "NewPassword1");

            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(ErrorCodes.BadRequest, result.ErrorCode);
        }
    }

    [Fact]
    public async Task ReRecordVoiceAsync_WrongStatus_ReturnsReRecordNotAllowedAndLeavesUserUntouched()
    {
        var (scope, auth, um, _, db) = CreateAuthHarness();
        using (scope)
        {
            var user = new ApplicationUser
            {
                UserName = "active-rr@cocorra.test",
                Email = "active-rr@cocorra.test",
                Status = UserStatus.Active,
                VoiceVerificationPath = "Uploads/Voices/keep.m4a"
            };
            Assert.True((await um.CreateAsync(user, "Password1")).Succeeded);

            var result = await auth.ReRecordVoiceAsync(user.Email!, Mock.Of<IFormFile>());

            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(ErrorCodes.ReRecordNotAllowed, result.ErrorCode);
            var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.Equal(UserStatus.Active, persisted.Status);
            Assert.Equal("Uploads/Voices/keep.m4a", persisted.VoiceVerificationPath);
        }
    }

    // =========================================================================
    // AccountDeletionService
    // =========================================================================

    [Fact]
    public async Task AccountDeletion_BadCredentialsParityAndSanctionedAccountLockCode()
    {
        using var harness = new SqliteIdentityHarness();
        var active = await harness.CreateUserAsync("del-active");
        var toDelete = await harness.CreateUserAsync("del-gone");
        var banned = await harness.CreateUserAsync("del-banned", UserStatus.Banned);

        var service = harness.CreateDeletionService();
        Assert.True((await service.DeleteOwnAccountAsync(toDelete.Id)).Succeeded);

        var unknown = await service.DeleteWithCredentialsAsync("missing@cocorra.test", SqliteIdentityHarness.Password);
        var deleted = await service.DeleteWithCredentialsAsync(toDelete.Email!, SqliteIdentityHarness.Password);
        var wrongPass = await service.DeleteWithCredentialsAsync(active.Email!, "WrongPassword1!");

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(ErrorCodes.InvalidCredentials, unknown.ErrorCode);
        Assert.Equal((unknown.StatusCode, unknown.Message, unknown.ErrorCode), (deleted.StatusCode, deleted.Message, deleted.ErrorCode));
        Assert.Equal((unknown.StatusCode, unknown.Message, unknown.ErrorCode), (wrongPass.StatusCode, wrongPass.Message, wrongPass.ErrorCode));
        Assert.Equal(UserStatus.Active, (await harness.ReloadAsync(active.Id)).Status);

        var sanctioned = await service.DeleteWithCredentialsAsync(banned.Email!, SqliteIdentityHarness.Password);
        Assert.Equal(HttpStatusCode.Forbidden, sanctioned.StatusCode);
        Assert.Equal(ErrorCodes.AccountLocked, sanctioned.ErrorCode);
        Assert.Equal(UserStatus.Banned, (await harness.ReloadAsync(banned.Id)).Status);
    }
}
