using System.Text.Json;
using Cocorra.API.Hubs;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.PrivateRooms;
using Microsoft.AspNetCore.SignalR;
using Moq;

namespace Cocorra.Tests;

/// <summary>Who may react to a voice-room message, and what the room is told, against stored participants.</summary>
public sealed class RoomHubReactionTests : IDisposable
{
    private const string ReactionChanged = "RoomMessageReactionChanged";
    private const string? Removal = null;
    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Theory]
    [InlineData("flower")]
    [InlineData("love")]
    [InlineData("laugh")]
    [InlineData("wow")]
    [InlineData("sad")]
    [InlineData("pray")]
    [InlineData(Removal)]
    public async Task ActiveMember_ReactionOrRemovalReachesTheRoomWithHerStoredIdentity(string? reaction)
    {
        var (roomId, member) = await SeedMemberAsync(ParticipantStatus.Active);
        var messageId = Guid.NewGuid();
        await using var call = new HubCall(_host, member.Id);

        await ReactAsync(call.Hub, roomId.ToString(), messageId.ToString(), reaction);

        var payload = Assert.Single(call.SentToGroup(ReactionChanged));
        Assert.Equal(roomId, payload.GetProperty("RoomId").GetGuid());
        Assert.Equal(messageId, payload.GetProperty("MessageId").GetGuid());
        Assert.Equal(member.Id, payload.GetProperty("UserId").GetGuid());
        Assert.Equal("Mona Adel", payload.GetProperty("Name").GetString());
        Assert.Equal(reaction, payload.GetProperty("Reaction").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("like")]
    [InlineData("Flower")]
    [InlineData("flower ")]
    [InlineData("🌸")]
    [InlineData("flower,love")]
    [InlineData("<script>alert(1)</script>")]
    public async Task UnknownReaction_IsRefusedAndNeverRelayed(string? reaction)
    {
        var (roomId, member) = await SeedMemberAsync(ParticipantStatus.Active);

        await AssertRefusedAsync(member.Id, hub =>
            hub.SetRoomMessageReaction(roomId.ToString(), Guid.NewGuid().ToString(), reaction!));
    }

    [Theory]
    [InlineData(ParticipantStatus.PendingApproval)]
    [InlineData(ParticipantStatus.Rejected)]
    [InlineData(ParticipantStatus.Kicked)]
    [InlineData(ParticipantStatus.Left)]
    public async Task MemberWhoIsNotInsideTheRoom_CannotReactAndHerStatusIsUntouched(ParticipantStatus status)
    {
        var (roomId, member) = await SeedMemberAsync(status);

        await AssertCannotReactAsync(member.Id, roomId.ToString(), Guid.NewGuid().ToString());

        Assert.Equal(status, (await _host.ReadParticipantAsync(roomId, member.Id))!.Status);
    }

    [Fact]
    public async Task ActiveInOneRoom_CannotReactInAnother()
    {
        var (_, member) = await SeedMemberAsync(ParticipantStatus.Active);
        var (otherRoomId, _) = await SeedMemberAsync(ParticipantStatus.Active);

        await AssertCannotReactAsync(member.Id, otherRoomId.ToString(), Guid.NewGuid().ToString());

        Assert.Null(await _host.ReadParticipantAsync(otherRoomId, member.Id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("1")]
    public async Task MalformedIds_AreRefused(string malformed)
    {
        var (roomId, member) = await SeedMemberAsync(ParticipantStatus.Active);

        await AssertCannotReactAsync(member.Id, malformed, Guid.NewGuid().ToString());
        await AssertCannotReactAsync(member.Id, roomId.ToString(), malformed);
    }

    [Fact]
    public async Task EachMessage_CarriesItsOwnId()
    {
        var (roomId, member) = await SeedMemberAsync(ParticipantStatus.Active);
        await using var call = new HubCall(_host, member.Id);

        await call.Hub.SendRoomGroupMessage(roomId.ToString(), "same text");
        await call.Hub.SendRoomGroupMessage(roomId.ToString(), "same text");

        var ids = call.SentToGroup("ReceiveRoomMessage")
            .Select(message => message.GetProperty("MessageId").GetGuid())
            .ToList();
        Assert.Equal(2, ids.Distinct().Count());
        Assert.DoesNotContain(Guid.Empty, ids);
    }

    private static Task ReactAsync(RoomHub hub, string roomId, string messageId, string? reaction) =>
        reaction == Removal
            ? hub.RemoveRoomMessageReaction(roomId, messageId)
            : hub.SetRoomMessageReaction(roomId, messageId, reaction);

    private async Task AssertCannotReactAsync(Guid callerId, string roomId, string messageId)
    {
        foreach (var reaction in new[] { "flower", Removal })
            await AssertRefusedAsync(callerId, hub => ReactAsync(hub, roomId, messageId, reaction));
    }

    private async Task AssertRefusedAsync(Guid callerId, Func<RoomHub, Task> callHub)
    {
        await using var call = new HubCall(_host, callerId);

        await Assert.ThrowsAsync<HubException>(() => callHub(call.Hub));

        call.GroupProxy.VerifyNoOtherCalls();
        // The app marks the message it is sending as failed when it hears SendMessageError.
        call.CallerProxy.VerifyNoOtherCalls();
    }

    private async Task<(Guid RoomId, ApplicationUser Member)> SeedMemberAsync(ParticipantStatus status)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "One");
        var member = await _host.CreateUserAsync(firstName: "Mona", lastName: "Adel");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: false);
        await _host.SeedParticipantAsync(room.Id, member.Id, status);
        return (room.Id, member);
    }

    private sealed class HubCall : IAsyncDisposable
    {
        private readonly IAsyncDisposable _scope;

        public HubCall(PrivateRoomTestHost host, Guid callerId)
        {
            (var scope, Hub, _, GroupProxy, CallerProxy) = host.CreateRoomHub(callerId);
            _scope = scope;
        }

        public RoomHub Hub { get; }
        public Mock<IClientProxy> GroupProxy { get; }
        public Mock<ISingleClientProxy> CallerProxy { get; }

        public List<JsonElement> SentToGroup(string eventName) => GroupProxy.Invocations
            .Where(call => (string)call.Arguments[0] == eventName)
            .Select(call => JsonSerializer.SerializeToElement(Assert.Single((object?[])call.Arguments[1])))
            .ToList();

        public ValueTask DisposeAsync() => _scope.DisposeAsync();
    }
}
