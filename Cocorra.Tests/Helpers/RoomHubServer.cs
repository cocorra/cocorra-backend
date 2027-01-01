using Cocorra.API.Hubs;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.PrivateRooms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace Cocorra.Tests.Helpers;

/// <summary>The real room hub on a loopback port, over the test host's database, for real SignalR clients.</summary>
public sealed class RoomHubServer : IAsyncDisposable
{
    private const string HubPath = "/hubs/rooms";

    private readonly TestTokenIssuer _tokens = new();
    private readonly List<HubConnection> _connections = [];
    private WebApplication _app = null!;

    public static async Task<RoomHubServer> StartAsync(PrivateRoomTestHost database)
    {
        var server = new RoomHubServer();
        string? connectionString = null;
        await database.WithDbAsync(db =>
        {
            connectionString = db.Database.GetConnectionString();
            return Task.CompletedTask;
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        server._tokens.Register(builder.Services);
        builder.Services.AddSignalR();
        builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite(connectionString));
        builder.Services.AddScoped<IRoomRepository, RoomRepository>();
        builder.Services.AddSingleton(Mock.Of<IRoomService>());
        builder.Services.AddSingleton(Mock.Of<IChatService>());
        builder.Services.AddSingleton(Mock.Of<IDirectMessageNotifier>());
        builder.Services.AddSingleton(Mock.Of<IEventTracker>());
        builder.Services.AddSingleton(database.LiveKitServiceMock.Object);

        server._app = builder.Build();
        server._app.UseAuthentication();
        server._app.UseAuthorization();
        server._app.MapHub<RoomHub>(HubPath);
        await server._app.StartAsync();
        return server;
    }

    public HubConnection CreateClient(Guid? userId, UserStatus accountStatus = UserStatus.Active)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(_app.Urls.Single() + HubPath, o =>
            {
                if (userId is { } id)
                    o.AccessTokenProvider = () => Task.FromResult<string?>(_tokens.TokenFor(id, accountStatus));
            })
            .Build();
        _connections.Add(connection);
        return connection;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections)
            await connection.DisposeAsync();
        await _app.DisposeAsync();
    }
}
