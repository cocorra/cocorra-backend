using System.Security.Claims;
using Cocorra.BLL.Services.AccountDeletion;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Cocorra.Tests.AccountDeletion;

/// <summary>
/// Real Identity (password hashing, lockout, normalized lookups) over in-memory SQLite, with the
/// deletion service's side-effect dependencies mocked so each test can assert on them.
/// </summary>
internal sealed class SqliteIdentityHarness : IDisposable
{
    public const string Password = "Password123!";
    public static readonly DateTimeOffset Now = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;
    private readonly IServiceScope _scope;

    public Mock<IRoomService> RoomService { get; } = new();
    public Mock<ILiveKitService> LiveKitService { get; } = new();
    public Mock<IUploadVoice> UploadVoice { get; } = new();
    public Mock<IUploadImage> UploadImage { get; } = new();
    public Mock<IEmailService> EmailService { get; } = new();
    public Mock<IEventTracker> EventTracker { get; } = new();
    public Mock<IUserSessionTerminator> Terminator { get; } = new();
    public InlineEmailQueue EmailQueue { get; }
    public IConfiguration Configuration { get; }

    public SqliteIdentityHarness()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AppDbContext>();
        _provider = services.BuildServiceProvider();
        _scope = _provider.CreateScope();
        Context.Database.EnsureCreated();

        EmailQueue = new InlineEmailQueue(EmailService.Object, new Mock<IOtpCodeService>().Object);
        Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JWTSetting:securityKey"] = new string('k', 64),
            ["JWTSetting:ValidAudience"] = "cocorra-tests",
            ["JWTSetting:ValidIssuer"] = "cocorra-tests"
        }).Build();
    }

    public AppDbContext Context => _scope.ServiceProvider.GetRequiredService<AppDbContext>();

    public UserManager<ApplicationUser> UserManager => _scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

    /// <summary>A context outside the services' scope, so reads see the database and not tracked entities.</summary>
    public AppDbContext NewContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);

    /// <summary>A manager on a fresh scope, for the same reason as <see cref="NewContext"/>.</summary>
    public UserManager<ApplicationUser> NewUserManager() =>
        _provider.CreateScope().ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

    public AccountDeletionService CreateDeletionService(
        IEmailQueue? emailQueue = null,
        IRoomService? roomService = null,
        IUserSessionTerminator? sessionTerminator = null,
        TimeProvider? timeProvider = null,
        TimeSpan? liveKitRemovalTimeout = null) => new(
        UserManager,
        Context,
        roomService ?? RoomService.Object,
        LiveKitService.Object,
        UploadVoice.Object,
        UploadImage.Object,
        emailQueue ?? EmailQueue,
        new AuditLogService(new AuditLogRepository(Context), new HttpContextAccessor(), NullLogger<AuditLogService>.Instance),
        EventTracker.Object,
        sessionTerminator ?? Terminator.Object,
        Configuration,
        timeProvider ?? new FixedTimeProvider(Now),
        liveKitRemovalTimeout: liveKitRemovalTimeout);

    public AuthServices CreateAuthServices() => new(
        UserManager,
        _scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
        Configuration,
        new Mock<IUploadVoice>().Object,
        EmailQueue,
        new Mock<IUploadImage>().Object,
        Context,
        new Mock<IRoomRepository>().Object,
        new Mock<IEventTracker>().Object,
        new Mock<IBlockedDevicesService>().Object,
        new Mock<IOtpAttemptLimiter>().Object,
        new Mock<IOtpCodeService>().Object);

    public async Task<ApplicationUser> CreateUserAsync(
        string name,
        UserStatus status = UserStatus.Active,
        string role = AppRoles.User)
    {
        var roleManager = _scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        if (!await roleManager.RoleExistsAsync(role))
            await roleManager.CreateAsync(new IdentityRole<Guid>(role));

        var email = $"{name}@cocorra.test";
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            FirstName = name,
            LastName = "Tester",
            EmailConfirmed = true,
            Status = status,
            Bio = "personal bio",
            BirthDate = new DateOnly(2000, 5, 17),
            MBTI = "INTJ",
            PhoneNumber = "+201000000000",
            ProfilePicturePath = $"profiles/{name}.jpg",
            VoiceVerificationPath = $"voices/{name}.mp3",
            FcmToken = $"fcm-{name}",
            RefreshToken = $"refresh-{name}",
            RefreshTokenExpiryTime = DateTime.UtcNow.AddDays(7)
        };
        var created = await UserManager.CreateAsync(user, Password);
        Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(e => e.Description)));
        Assert.True((await UserManager.AddToRoleAsync(user, role)).Succeeded);

        // A request boundary: otherwise the services under test get this tracked instance back
        // and never see changes a test makes to the row through another context.
        Context.ChangeTracker.Clear();
        return user;
    }

    /// <summary>Changes a user through Identity as a separate request would, e.g. a password reset or a lockout.</summary>
    public async Task ChangeUserAsync(Guid userId, Func<UserManager<ApplicationUser>, ApplicationUser, Task> change)
    {
        var userManager = NewUserManager();
        var user = await userManager.FindByIdAsync(userId.ToString());
        await change(userManager, user!);
    }

    public async Task<ApplicationUser> ReloadAsync(Guid userId)
    {
        await using var db = NewContext();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    public static ClaimsPrincipal PrincipalFor(Guid userId, string? securityStamp) => new(new ClaimsIdentity(new[]
    {
        new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
        new Claim(SecurityStampClaim.Type, SecurityStampClaim.Compute(securityStamp))
    }, "Bearer"));

    public void Dispose()
    {
        _scope.Dispose();
        _provider.Dispose();
        _connection.Dispose();
    }
}
