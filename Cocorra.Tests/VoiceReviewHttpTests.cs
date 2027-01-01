using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cocorra.API.Authorization;
using Cocorra.API.Controllers;
using Cocorra.API.Hubs;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.Upload;
using Cocorra.BLL.Services.VoiceReviewService;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public sealed class VoiceReviewHttpTests
{
    private const string Queue = Router.AdminRouting.VoiceReviewsPending;
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(32));
    private readonly Guid _applicant = Guid.NewGuid();
    private readonly Guid _reviewer = Guid.NewGuid();

    [LocalDbFact]
    public async Task BlindQueue_RefusesUnauthorizedRequests_AndCommitsOneConcurrentDecision()
    {
        var connection = $@"Server=(localdb)\MSSQLLocalDB;Database=CocorraVoiceHttp_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True";
        await using var app = BuildServer(connection);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        try
        {
            await db.Database.MigrateAsync();
            await SeedApplicant(scope.ServiceProvider);
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            await AssertPolicy(client);
            var reference = await ReadBlindReference(client);
            var decision = Router.AdminRouting.VoiceReviewDecision.Replace("{id}", reference);
            await AssertRefusals(client, decision);
            await AssertPending(db);

            var attempts = await Task.WhenAll(
                client.PostAsJsonAsync(decision, new { decision = UserStatus.Active }),
                client.PostAsJsonAsync(decision, new { decision = UserStatus.Rejected, reason = "Different speaker" }));
            Assert.Single(attempts, response => response.StatusCode == HttpStatusCode.OK);
            Assert.Single(attempts, response => response.StatusCode == HttpStatusCode.Conflict);
            var expected = attempts[0].IsSuccessStatusCode ? UserStatus.Active : UserStatus.Rejected;
            var voice = Router.AdminRouting.VoiceReviewVoiceUrl.Replace("{id}", reference);
            Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(voice)).StatusCode);
            var saved = await db.Users.AsNoTracking().SingleAsync();
            Assert.Equal(expected, saved.Status);
            Assert.Null(saved.VoiceVerificationPath);
            Assert.Single(await db.AuditLogs.Where(a => a.Action == AuditActions.VoiceReviewDecision).ToListAsync());
        }
        finally
        {
            await app.StopAsync();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private WebApplication BuildServer(string connection)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddDbContext<AppDbContext>(o => o.UseSqlServer(connection, sql => sql.EnableRetryOnFailure()));
        services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole<Guid>>().AddEntityFrameworkStores<AppDbContext>();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
            o.TokenValidationParameters = new TokenValidationParameters
            {
                IssuerSigningKey = _key, ValidIssuer = "voice-test", ValidAudience = "review-test"
            });
        services.AddAuthorization(AuthPolicies.Register);
        services.AddControllers().AddApplicationPart(typeof(VoiceReviewController).Assembly);
        services.AddSingleton(Mock.Of<IStaffConnectionRevoker>());
        services.AddSingleton(Mock.Of<IRealTimeNotifier>());
        services.AddHttpContextAccessor();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped<IVoiceReviewService>(CreateReviews);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        return app;
    }

    private static VoiceReviewService CreateReviews(IServiceProvider services)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var users = new UserRepository(db);
        var audit = new AuditLogService(new AuditLogRepository(db),
            services.GetRequiredService<IHttpContextAccessor>(), NullLogger<AuditLogService>.Instance);
        var urls = new FakePrivateFileUrlIssuer();
        var config = VoiceReviewAndRolesSqlServerTests.CreateConfiguration();
        var admin = new AdminService(services.GetRequiredService<UserManager<ApplicationUser>>(),
            Mock.Of<IUploadVoice>(), config, Mock.Of<IEmailService>(), users,
            Mock.Of<IPushNotificationService>(), Mock.Of<IBlockedDevicesRepository>(),
            Mock.Of<IEventTracker>(), db, Mock.Of<INotificationRepository>(), urls, audit);
        return new VoiceReviewService(users, admin, urls, audit, services.GetRequiredService<IDataProtectionProvider>(), config);
    }

    private async Task SeedApplicant(IServiceProvider services)
    {
        var roles = services.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        foreach (var role in AppRoles.All)
            Assert.True((await roles.CreateAsync(new IdentityRole<Guid>(role))).Succeeded);
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            Id = _applicant, FirstName = "Sensitive", LastName = "Applicant", Age = 26,
            Email = "hidden@example.test", UserName = "hidden@example.test",
            CreatedAt = DateTime.UtcNow, Status = UserStatus.Pending,
            VoiceVerificationPath = "Uploads/Voices/private.m4a", VoiceVerificationVersion = 1,
            VoiceVerificationSubmittedAtUtc = DateTime.UtcNow
        };
        Assert.True((await users.CreateAsync(user)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, AppRoles.User)).Succeeded);
    }

    private AuthenticationHeaderValue Bearer(Guid id, string role, string status = "Active")
    {
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, id.ToString()),
            new Claim(ClaimTypes.Role, role), new Claim(AuthPolicies.VerificationStatusClaim, status) };
        var token = new JwtSecurityToken("voice-test", "review-test", claims,
            expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(_key, SecurityAlgorithms.HmacSha256));
        return new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private async Task AssertPolicy(HttpClient client)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Queue)).StatusCode);
        foreach (var role in new[] { AppRoles.User, AppRoles.Coach, AppRoles.Moderator })
        {
            client.DefaultRequestHeaders.Authorization = Bearer(_reviewer, role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Queue)).StatusCode);
        }
        client.DefaultRequestHeaders.Authorization = Bearer(_reviewer, AppRoles.RecordReviewer, "Pending");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Queue)).StatusCode);
        client.DefaultRequestHeaders.Authorization = Bearer(_reviewer, AppRoles.Admin);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Queue + "?search=Sensitive")).StatusCode);
    }

    private async Task<string> ReadBlindReference(HttpClient client)
    {
        client.DefaultRequestHeaders.Authorization = Bearer(_reviewer, AppRoles.RecordReviewer);
        foreach (var query in new[] { "?search=Sensitive", "?status=ReRecord" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Queue + query)).StatusCode);
        var body = await client.GetStringAsync(Queue + "?pageNumber=0&pageSize=51&includeReRecord=true");
        foreach (var secret in new[] { "Sensitive", "hidden@example.test", "private.m4a", _applicant.ToString() })
            Assert.DoesNotContain(secret, body, StringComparison.OrdinalIgnoreCase);
        using var page = JsonDocument.Parse(body);
        var row = Assert.Single(page.RootElement.GetProperty("data").EnumerateArray());
        Assert.StartsWith("VR-", row.GetProperty("shortRef").GetString());
        return row.GetProperty("reviewId").GetString()!;
    }

    private async Task AssertRefusals(HttpClient client, string decision)
    {
        foreach (var role in new[] { AppRoles.User, AppRoles.Moderator, AppRoles.Coach })
        {
            client.DefaultRequestHeaders.Authorization = Bearer(_reviewer, role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(decision, new { decision = UserStatus.Active })).StatusCode);
        }
        client.DefaultRequestHeaders.Authorization = Bearer(_applicant, AppRoles.RecordReviewer);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(decision, new { decision = UserStatus.Active })).StatusCode);
        client.DefaultRequestHeaders.Authorization = Bearer(_reviewer, AppRoles.RecordReviewer);
        foreach (var invalid in new[] { "{", "null", "{\"decision\":999}" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(decision, new StringContent(invalid, Encoding.UTF8, "application/json"))).StatusCode);
    }

    private static async Task AssertPending(AppDbContext db)
    {
        var before = await db.Users.AsNoTracking().SingleAsync();
        Assert.Equal(UserStatus.Pending, before.Status);
        Assert.Equal("Uploads/Voices/private.m4a", before.VoiceVerificationPath);
        Assert.False(await db.AuditLogs.AnyAsync(a => a.Action == AuditActions.VoiceReviewDecision));
    }
}
