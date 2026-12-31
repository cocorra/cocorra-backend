using System.Security.Claims;
using Cocorra.API.Hubs;
using Cocorra.API.Services;
using Cocorra.BLL.Services.RealTimeNotifier;
using Microsoft.AspNetCore.SignalR;
using Moq;

namespace Cocorra.Tests.AccountDeletion;

/// <summary>
/// The registry is static and xUnit runs classes in parallel, so every test uses fresh user ids
/// and never asserts on connections it did not create.
/// </summary>
public sealed class SessionTerminationTests
{
    private static Mock<HubCallerContext> Connection(string? userIdentifier, ClaimsPrincipal? user = null)
    {
        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns(Guid.NewGuid().ToString("N"));
        context.SetupGet(c => c.UserIdentifier).Returns(userIdentifier);
        context.SetupGet(c => c.User).Returns(user);
        return context;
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
    public async Task Terminate_BroadcastsForceLogoutAndAbortsOnlyTheDeletedUsersConnections()
    {
        var victim = Guid.NewGuid();
        var bystander = Guid.NewGuid();
        var victimRoom = Connection(victim.ToString());
        var victimChat = Connection(victim.ToString());
        var bystanderConnection = Connection(bystander.ToString());
        UserConnectionRegistry.Track(victimRoom.Object);
        UserConnectionRegistry.Track(victimChat.Object);
        UserConnectionRegistry.Track(bystanderConnection.Object);
        var notifier = new Mock<IRealTimeNotifier>();

        await new SignalRSessionTerminator(notifier.Object).TerminateAsync(victim, "AccountDeleted");

        notifier.Verify(n => n.ForceLogoutAsync(victim, "AccountDeleted", null), Times.Once);
        victimRoom.Verify(c => c.Abort(), Times.Once);
        victimChat.Verify(c => c.Abort(), Times.Once);
        bystanderConnection.Verify(c => c.Abort(), Times.Never);
        Assert.Single(UserConnectionRegistry.TakeConnections(bystander));
    }

    [Fact]
    public async Task Terminate_ForceLogoutThrows_ConnectionsStillAborted()
    {
        var victim = Guid.NewGuid();
        var connection = Connection(victim.ToString());
        UserConnectionRegistry.Track(connection.Object);
        var notifier = new Mock<IRealTimeNotifier>();
        notifier.Setup(n => n.ForceLogoutAsync(victim, It.IsAny<string>(), It.IsAny<DateTimeOffset?>())).ThrowsAsync(new InvalidOperationException("hub down"));

        await new SignalRSessionTerminator(notifier.Object).TerminateAsync(victim, "AccountDeleted");

        connection.Verify(c => c.Abort(), Times.Once);
    }

    [Fact]
    public async Task Terminate_OneAbortThrows_RemainingConnectionsStillAborted()
    {
        var victim = Guid.NewGuid();
        var broken = Connection(victim.ToString());
        broken.Setup(c => c.Abort()).Throws(new ObjectDisposedException("connection"));
        var healthy = Connection(victim.ToString());
        UserConnectionRegistry.Track(broken.Object);
        UserConnectionRegistry.Track(healthy.Object);

        await new SignalRSessionTerminator(new Mock<IRealTimeNotifier>().Object).TerminateAsync(victim, "AccountDeleted");

        healthy.Verify(c => c.Abort(), Times.Once);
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
