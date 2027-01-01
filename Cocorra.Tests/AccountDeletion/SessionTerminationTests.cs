using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.API.Hubs;
using Cocorra.API.Services;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Cocorra.Tests.AccountDeletion;

/// <summary>
/// The registry is static and xUnit runs classes in parallel, so every test uses fresh user ids
/// and never asserts on connections it did not create.
/// </summary>
public sealed class SessionTerminationTests
{
    private static Mock<HubCallerContext> Connection(
        string? userIdentifier,
        ClaimsPrincipal? user = null,
        IFeatureCollection? features = null)
    {
        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns(Guid.NewGuid().ToString("N"));
        context.SetupGet(c => c.UserIdentifier).Returns(userIdentifier);
        context.SetupGet(c => c.User).Returns(user);
        if (features != null)
            context.SetupGet(c => c.Features).Returns(features);
        return context;
    }

    private sealed class TestTrackingHub : UserTrackingHub
    {
    }

    private sealed class FixedHttpContextFeature : IHttpContextFeature
    {
        public FixedHttpContextFeature(HttpContext httpContext) => HttpContext = httpContext;

        public HttpContext? HttpContext { get; set; }
    }

    [Fact]
    public void TakeConnections_ReturnsOnlyThatUsersConnectionsAndOnlyOnce()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var a1 = Connection(a.ToString());
        var a2 = Connection(a.ToString());
        var b1 = Connection(b.ToString());
        UserConnectionRegistry.Track(a1.Object);
        UserConnectionRegistry.Track(a2.Object);
        UserConnectionRegistry.Track(b1.Object);

        var first = UserConnectionRegistry.TakeConnections(a);
        var second = UserConnectionRegistry.TakeConnections(a);

        Assert.Equal(
            new[] { a1.Object.ConnectionId, a2.Object.ConnectionId }.OrderBy(x => x),
            first.Select(c => c.ConnectionId).OrderBy(x => x));
        Assert.Empty(second);
        Assert.Equal(b1.Object.ConnectionId, Assert.Single(UserConnectionRegistry.TakeConnections(b)).ConnectionId);
    }

    [Fact]
    public void Untrack_DisconnectedConnectionIsNotReturned()
    {
        var user = Guid.NewGuid();
        var gone = Connection(user.ToString());
        var open = Connection(user.ToString());
        UserConnectionRegistry.Track(gone.Object);
        UserConnectionRegistry.Track(open.Object);

        UserConnectionRegistry.Untrack(gone.Object.ConnectionId);

        Assert.Equal(open.Object.ConnectionId, Assert.Single(UserConnectionRegistry.TakeConnections(user)).ConnectionId);
    }

    [Fact]
    public void Track_FallsBackToNameIdentifierClaimWhenUserIdentifierIsMissing()
    {
        var user = Guid.NewGuid();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user.ToString()) }));
        var connection = Connection(null, principal);

        UserConnectionRegistry.Track(connection.Object);

        Assert.Single(UserConnectionRegistry.TakeConnections(user));
    }

    [Fact]
    public async Task TakeConnections_WhileTrackRunsConcurrently_TakesEveryConnectionExactlyOnceWithoutLoss()
    {
        var userId = Guid.NewGuid();
        const int totalConnections = 400;
        var allConnections = Enumerable.Range(0, totalConnections)
            .Select(_ => Connection(userId.ToString()))
            .ToArray();

        var takenIds = new ConcurrentBag<string>();
        var trackingDone = 0;

        var trackerTask = Task.Run(() =>
        {
            Parallel.ForEach(allConnections, new ParallelOptions { MaxDegreeOfParallelism = 4 }, conn =>
            {
                UserConnectionRegistry.Track(conn.Object);
            });
            Volatile.Write(ref trackingDone, 1);
        });

        var takerTasks = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref trackingDone) == 0)
            {
                foreach (var ctx in UserConnectionRegistry.TakeConnections(userId))
                    takenIds.Add(ctx.ConnectionId);
                Thread.Yield();
            }
        })).ToArray();

        await trackerTask;
        await Task.WhenAll(takerTasks);

        foreach (var ctx in UserConnectionRegistry.TakeConnections(userId))
            takenIds.Add(ctx.ConnectionId);

        var expectedIds = allConnections.Select(c => c.Object.ConnectionId).OrderBy(x => x).ToArray();
        var actualIds = takenIds.OrderBy(x => x).ToArray();
        Assert.Equal(totalConnections, actualIds.Length);
        Assert.Equal(expectedIds, actualIds);
        Assert.Empty(UserConnectionRegistry.TakeConnections(userId));
    }

    [Fact]
    public async Task Terminate_DelegatesOnlyToForceLogoutWithoutSecondAbortLoop()
    {
        var victim = Guid.NewGuid();
        var connection = Connection(victim.ToString());
        UserConnectionRegistry.Track(connection.Object);
        var notifier = new Mock<IRealTimeNotifier>();

        try
        {
            await new SignalRSessionTerminator(notifier.Object).TerminateAsync(victim, "AccountDeleted");

            notifier.Verify(n => n.ForceLogoutAsync(victim, "AccountDeleted", null), Times.Once);
            connection.Verify(c => c.Abort(), Times.Never);
            Assert.Single(UserConnectionRegistry.TakeConnections(victim));
        }
        finally
        {
            UserConnectionRegistry.TakeConnections(victim);
        }
    }

    [Fact]
    public async Task Terminate_WhenNotifierThrows_SwallowsAndNeverThrows()
    {
        var victim = Guid.NewGuid();
        var notifier = new Mock<IRealTimeNotifier>();
        notifier
            .Setup(n => n.ForceLogoutAsync(victim, It.IsAny<string>(), It.IsAny<DateTimeOffset?>()))
            .ThrowsAsync(new InvalidOperationException("hub down"));

        var ex = await Record.ExceptionAsync(
            () => new SignalRSessionTerminator(notifier.Object).TerminateAsync(victim, "AccountDeleted"));

        Assert.Null(ex);
    }

    [Fact]
    public async Task Terminate_WithRealSignalRNotifier_BroadcastsForceLogoutAndAbortsOnlyVictimConnections()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        using var db = new AppDbContext(dbOptions);
        db.Database.EnsureCreated();

        var hubContextMock = new Mock<IHubContext<RoomHub>>();
        var clientsMock = new Mock<IHubClients>();
        var userProxyMock = new Mock<IClientProxy>();
        hubContextMock.Setup(h => h.Clients).Returns(clientsMock.Object);
        clientsMock.Setup(c => c.User(It.IsAny<string>())).Returns(userProxyMock.Object);

        var revokerMock = new Mock<IStaffConnectionRevoker>();
        var notifier = new SignalRNotifier(hubContextMock.Object, revokerMock.Object, db, Mock.Of<ILiveKitService>());

        var victim = Guid.NewGuid();
        var bystander = Guid.NewGuid();
        var victimRoom = Connection(victim.ToString());
        var victimChat = Connection(victim.ToString());
        var bystanderConnection = Connection(bystander.ToString());
        UserConnectionRegistry.Track(victimRoom.Object);
        UserConnectionRegistry.Track(victimChat.Object);
        UserConnectionRegistry.Track(bystanderConnection.Object);

        try
        {
            await new SignalRSessionTerminator(notifier).TerminateAsync(victim, "AccountDeleted");

            userProxyMock.Verify(p => p.SendCoreAsync("ForceLogout", It.Is<object?[]>(a => a.Length == 1), default), Times.Once);
            revokerMock.Verify(r => r.RevokeAsync(victim), Times.Once);
            victimRoom.Verify(c => c.Abort(), Times.Once);
            victimChat.Verify(c => c.Abort(), Times.Once);
            bystanderConnection.Verify(c => c.Abort(), Times.Never);
            Assert.Single(UserConnectionRegistry.TakeConnections(bystander));
        }
        finally
        {
            UserConnectionRegistry.TakeConnections(bystander);
        }
    }

    [Theory]
    [InlineData("banned")]
    [InlineData("muted")]
    [InlineData("rejected")]
    [InlineData("deleted")]
    public async Task UserTrackingHub_ConnectionArrivingAfterSaveAndTakeConnections_IsAbortedEvenWhenRequestScopeCachedPreBanState(string scenario)
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AppDbContext>();

        using var provider = services.BuildServiceProvider();
        using (var initScope = provider.CreateScope())
        {
            initScope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        }

        Guid userId;
        string? initialStamp;
        using (var seedScope = provider.CreateScope())
        {
            var userManager = seedScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                UserName = $"race-{scenario}@cocorra.test",
                Email = $"race-{scenario}@cocorra.test",
                EmailConfirmed = true,
                Status = UserStatus.Active
            };
            Assert.True((await userManager.CreateAsync(user, SqliteIdentityHarness.Password)).Succeeded);
            userId = user.Id;
            initialStamp = user.SecurityStamp;
        }

        var principalBeforeSave = scenario == "rejected"
            ? new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "TestAuth"))
            : SqliteIdentityHarness.PrincipalFor(userId, initialStamp);

        // One request scope mirrors the WebSocket upgrade request: OnTokenValidated loads and
        // tracks the pre-sanction user in this scope before OnConnectedAsync later runs.
        using var requestScope = provider.CreateScope();
        var requestUserManager = requestScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var hubPath = new PathString("/hubs/rooms");
        Assert.Null(await TokenSessionValidator.GetRejectionReasonAsync(requestUserManager, principalBeforeSave, hubPath));

        using (var sanctionScope = provider.CreateScope())
        {
            var sanctionUserManager = sanctionScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var target = (await sanctionUserManager.FindByIdAsync(userId.ToString()))!;
            switch (scenario)
            {
                case "banned":
                    target.Status = UserStatus.Banned;
                    target.LockoutEnabled = true;
                    target.LockoutEnd = DateTimeOffset.MaxValue;
                    Assert.True((await sanctionUserManager.UpdateAsync(target)).Succeeded);
                    Assert.True((await sanctionUserManager.UpdateSecurityStampAsync(target)).Succeeded);
                    break;
                case "muted":
                    target.LockoutEnabled = true;
                    target.LockoutEnd = DateTimeOffset.UtcNow.AddHours(24);
                    Assert.True((await sanctionUserManager.UpdateAsync(target)).Succeeded);
                    break;
                case "rejected":
                    target.Status = UserStatus.Rejected;
                    Assert.True((await sanctionUserManager.UpdateAsync(target)).Succeeded);
                    break;
                case "deleted":
                    var sanctionDb = sanctionScope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await sanctionDb.Users
                        .Where(u => u.Id == userId)
                        .ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.Deleted));
                    break;
            }
        }

        // Proves the request scope's change tracker still returns the stale pre-sanction entity.
        Assert.Null(await TokenSessionValidator.GetRejectionReasonAsync(requestUserManager, principalBeforeSave, hubPath));
        Assert.Empty(UserConnectionRegistry.TakeConnections(userId));

        var httpContext = new DefaultHttpContext
        {
            RequestServices = requestScope.ServiceProvider
        };
        httpContext.Request.Path = hubPath;
        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new FixedHttpContextFeature(httpContext));

        var hubContext = Connection(userId.ToString(), principalBeforeSave, features);
        var hub = new TestTrackingHub { Context = hubContext.Object };

        await hub.OnConnectedAsync();

        hubContext.Verify(c => c.Abort(), Times.Once);
        Assert.Empty(UserConnectionRegistry.TakeConnections(userId));
    }

    [Fact]
    public async Task UserTrackingHub_ActiveUserConnectingAfterPriorTakeConnections_StaysTrackedAndNotAborted()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AppDbContext>();

        using var provider = services.BuildServiceProvider();
        using (var initScope = provider.CreateScope())
        {
            initScope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
        }

        Guid userId;
        string? stamp;
        using (var seedScope = provider.CreateScope())
        {
            var userManager = seedScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                UserName = "reconnected-active@cocorra.test",
                Email = "reconnected-active@cocorra.test",
                EmailConfirmed = true,
                Status = UserStatus.Active
            };
            Assert.True((await userManager.CreateAsync(user, SqliteIdentityHarness.Password)).Succeeded);
            userId = user.Id;
            stamp = user.SecurityStamp;
        }

        Assert.Empty(UserConnectionRegistry.TakeConnections(userId));

        using var requestScope = provider.CreateScope();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = requestScope.ServiceProvider
        };
        httpContext.Request.Path = "/hubs/rooms";
        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new FixedHttpContextFeature(httpContext));

        var principal = SqliteIdentityHarness.PrincipalFor(userId, stamp);
        var hubContext = Connection(userId.ToString(), principal, features);
        var hub = new TestTrackingHub { Context = hubContext.Object };

        try
        {
            await hub.OnConnectedAsync();

            hubContext.Verify(c => c.Abort(), Times.Never);
            Assert.Equal(hubContext.Object.ConnectionId, Assert.Single(UserConnectionRegistry.TakeConnections(userId)).ConnectionId);
        }
        finally
        {
            UserConnectionRegistry.TakeConnections(userId);
        }
    }

    [Theory]
    [InlineData(typeof(RoomHub))]
    [InlineData(typeof(ChatHub))]
    [InlineData(typeof(SupportHub))]
    [InlineData(typeof(TextRoomHub))]
    public void EveryHubAUserCanHoldOpen_IsRevocable(Type hub)
    {
        Assert.True(typeof(UserTrackingHub).IsAssignableFrom(hub), $"{hub.Name} would survive account deletion.");
    }
}
