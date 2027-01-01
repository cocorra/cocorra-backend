using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Cocorra.API.Authorization;
using Cocorra.API.Controllers;
using Cocorra.API.Hubs;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Xunit;

namespace Cocorra.Tests;

/// <summary>The broadcast endpoint as the dashboard calls it: who may send, and which kinds are accepted.</summary>
public sealed class BroadcastHttpTests : IAsyncLifetime
{
    private const string Issuer = "broadcast-test";
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(32));
    private readonly Mock<IAdminService> _admin = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _admin.Setup(a => a.BroadcastNotificationAsync(It.IsAny<SendBroadcastNotificationDto>(), It.IsAny<Guid>()))
            .ReturnsAsync(new Cocorra.BLL.Base.Response<BroadcastNotificationResultDto> { Succeeded = true });
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
            o.TokenValidationParameters = new TokenValidationParameters
            {
                IssuerSigningKey = _key, ValidIssuer = Issuer, ValidAudience = Issuer
            });
        builder.Services.AddAuthorization(AuthPolicies.Register);
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(AdminController).Assembly)
            .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(_admin.Object);
        builder.Services.AddSingleton(Mock.Of<IRealTimeNotifier>());
        builder.Services.AddSingleton(Mock.Of<IStaffConnectionRevoker>());
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Theory]
    [InlineData("\"kind\":\"Urgent\",", BroadcastKind.Urgent)]
    [InlineData("\"kind\":\"remind\",", BroadcastKind.Remind)]
    [InlineData("\"kind\":null,", null)]
    [InlineData("", null)]
    public async Task KnownKindOrNone_IsAccepted(string kindJson, BroadcastKind? expected)
    {
        Assert.Equal(HttpStatusCode.OK, await PostAsync(kindJson, AppRoles.Admin));

        _admin.Verify(a => a.BroadcastNotificationAsync(
            It.Is<SendBroadcastNotificationDto>(sent => sent.Kind == expected && sent.Title == "Title"),
            It.IsAny<Guid>()), Times.Once);
    }

    [Theory]
    [InlineData("\"party\"")]
    [InlineData("\"\"")]
    [InlineData("0")]
    [InlineData("6")]
    [InlineData("true")]
    public async Task UnknownKind_IsRefusedBeforeAnythingIsSent(string kind)
    {
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync($"\"kind\":{kind},", AppRoles.Admin));

        _admin.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData(AppRoles.User, HttpStatusCode.Forbidden)]
    [InlineData(AppRoles.Coach, HttpStatusCode.Forbidden)]
    [InlineData(AppRoles.RecordReviewer, HttpStatusCode.Forbidden)]
    public async Task WithoutARightRole_NothingIsSent(string? role, HttpStatusCode expected)
    {
        Assert.Equal(expected, await PostAsync("\"kind\":\"Good\",", role));

        _admin.VerifyNoOtherCalls();
    }

    private async Task<HttpStatusCode> PostAsync(string kindJson, string? role)
    {
        var body = $"{{{kindJson}\"title\":\"Title\",\"body\":\"Body\"}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, Router.AdminRouting.BroadcastNotification)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (role is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", TokenOf(role));
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    private string TokenOf(string role) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
        Issuer, Issuer,
        [
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, role),
            new Claim(AuthPolicies.VerificationStatusClaim, nameof(UserStatus.Active))
        ],
        expires: DateTime.UtcNow.AddMinutes(5),
        signingCredentials: new SigningCredentials(_key, SecurityAlgorithms.HmacSha256)));
}
