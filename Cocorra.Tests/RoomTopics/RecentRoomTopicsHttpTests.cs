using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Cocorra.API.Controllers;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomTopicRepository;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.PrivateRooms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cocorra.Tests.RoomTopics;

/// <summary>GET /Api/V1/Room/RecentTopics as the app calls it, from the token down to the database.</summary>
public sealed class RecentRoomTopicsHttpTests : IAsyncLifetime
{
    private const string Path = "/Api/V1/Room/RecentTopics";
    private readonly TestTokenIssuer _tokens = new();
    private readonly PrivateRoomTestHost _host = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        string? connectionString = null;
        await _host.WithDbAsync(db =>
        {
            connectionString = db.Database.GetConnectionString();
            return Task.CompletedTask;
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _tokens.Register(builder.Services);
        builder.Services.AddControllers().AddApplicationPart(typeof(RoomTopicsController).Assembly);
        builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
        builder.Services.AddScoped<IRoomTopicRepository, RoomTopicRepository>();
        builder.Services.AddScoped<IRoomCategoryRepository, RoomCategoryRepository>();
        builder.Services.AddScoped<IRecentRoomTopicService, RecentRoomTopicService>();
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };

        await SeedOneRoomAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _host.Dispose();
    }

    [Theory]
    [InlineData(AppRoles.Admin)]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.Moderator)]
    public async Task AnyoneWhoMayCreateARoom_GetsOtherHostsTitlesWithoutTheirIdentity(string role)
    {
        using var response = await GetAsync(role);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var topic = Assert.Single(JsonDocument.Parse(body).RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal("Evening talk", topic.GetProperty("title").GetString());
        Assert.Equal("About the day", topic.GetProperty("description").GetString());
        Assert.Equal((int)RoomCategory.MentalHealth, topic.GetProperty("categoryId").GetInt32());
        Assert.DoesNotContain("Noha", body);
        Assert.DoesNotContain("host", string.Join(',', topic.EnumerateObject().Select(p => p.Name).Except(["lastHostedAt"])));
    }

    [Theory]
    [InlineData(null, UserStatus.Active, HttpStatusCode.Unauthorized)]
    [InlineData(AppRoles.User, UserStatus.Active, HttpStatusCode.Forbidden)]
    [InlineData(AppRoles.RecordReviewer, UserStatus.Active, HttpStatusCode.Forbidden)]
    [InlineData(AppRoles.Coach, UserStatus.Pending, HttpStatusCode.Forbidden)]
    [InlineData(AppRoles.Admin, UserStatus.Banned, HttpStatusCode.Forbidden)]
    public async Task AnyoneWhoMayNotCreateARoom_IsRefusedWithoutTitles(
        string? role, UserStatus accountStatus, HttpStatusCode expected)
    {
        using var response = await GetAsync(role, accountStatus);

        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain("Evening talk", await response.Content.ReadAsStringAsync());
    }

    private async Task SeedOneRoomAsync()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Noha", "Samir");
        var guest = await _host.CreateUserAsync(firstName: "Guest");
        var room = await _host.SeedRoomAsync(
            host.Id, "Evening talk", RoomStatus.Ended, isPrivate: false, description: "About the day");
        await _host.SeedParticipantAsync(room.Id, guest.Id);
    }

    private async Task<HttpResponseMessage> GetAsync(string? role, UserStatus accountStatus = UserStatus.Active)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Path);
        if (role is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", _tokens.TokenFor(Guid.NewGuid(), accountStatus, role));
        return await _client.SendAsync(request);
    }
}
