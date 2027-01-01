using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.PrivateRooms;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Cocorra.Tests;

/// <summary>Voice-room messages and reactions as two phones see them, over real SignalR connections.</summary>
public sealed class RoomMessageReactionEndToEndTests : IAsyncLifetime
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private readonly PrivateRoomTestHost _host = new();
    private RoomHubServer _server = null!;
    private Guid _roomId;

    public async Task InitializeAsync()
    {
        _server = await RoomHubServer.StartAsync(_host);
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "One");
        _roomId = (await _host.SeedRoomAsync(host.Id, isPrivate: false)).Id;
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task ReactThenChangeThenRemove_IsSeenByBothPhonesInOrder()
    {
        var sender = await JoinAsync("Sara");
        var reader = await JoinAsync("Mona");

        await sender.Connection.InvokeAsync("SendRoomGroupMessage", RoomId, "Hello");
        var onSender = await sender.NextMessageAsync();
        var onReader = await reader.NextMessageAsync();
        var messageId = onSender.GetProperty("messageId").GetGuid();
        Assert.Equal(messageId, onReader.GetProperty("messageId").GetGuid());

        foreach (var reaction in new[] { "flower", "love" })
            await reader.Connection.InvokeAsync("SetRoomMessageReaction", RoomId, messageId.ToString(), reaction);
        await reader.Connection.InvokeAsync("RemoveRoomMessageReaction", RoomId, messageId.ToString());

        foreach (var phone in new[] { sender, reader })
        {
            foreach (var expected in new[] { "flower", "love", null })
            {
                var change = await phone.NextReactionAsync();
                Assert.Equal(messageId, change.GetProperty("messageId").GetGuid());
                Assert.Equal(reader.UserId, change.GetProperty("userId").GetGuid());
                Assert.Equal("Mona User", change.GetProperty("name").GetString());
                Assert.Equal(expected, change.GetProperty("reaction").GetString());
            }
        }
    }

    [Fact]
    public async Task BothReactingAtOnce_BothReactionsArriveEverywhere()
    {
        var sara = await JoinAsync("Sara");
        var mona = await JoinAsync("Mona");
        var messageId = Guid.NewGuid().ToString();

        await Task.WhenAll(
            sara.Connection.InvokeAsync("SetRoomMessageReaction", RoomId, messageId, "laugh"),
            mona.Connection.InvokeAsync("SetRoomMessageReaction", RoomId, messageId, "sad"));

        foreach (var phone in new[] { sara, mona })
        {
            var changes = new[] { await phone.NextReactionAsync(), await phone.NextReactionAsync() };
            var byUser = changes.ToDictionary(
                c => c.GetProperty("userId").GetGuid(),
                c => c.GetProperty("reaction").GetString());
            Assert.Equal("laugh", byUser[sara.UserId]);
            Assert.Equal("sad", byUser[mona.UserId]);
        }
    }

    [Fact]
    public async Task KickedWhileConnected_HerNextReactionIsRefusedAndNobodySeesIt()
    {
        var witness = await JoinAsync("Sara");
        var kicked = await JoinAsync("Mona");
        await _host.WithDbAsync(async db =>
        {
            var row = db.RoomParticipants.Single(p => p.RoomId == _roomId && p.UserId == kicked.UserId);
            row.Status = ParticipantStatus.Kicked;
            await db.SaveChangesAsync();
        });

        await Assert.ThrowsAsync<HubException>(() => kicked.Connection.InvokeAsync(
            "SetRoomMessageReaction", RoomId, Guid.NewGuid().ToString(), "flower"));

        await AssertNothingArrivedBeforeOwnReactionAsync(witness);
    }

    [Fact]
    public async Task ConnectedOutsider_CannotReact()
    {
        var witness = await JoinAsync("Sara");
        var outsider = await _host.CreateUserAsync(firstName: "Outsider");
        var connection = _server.CreateClient(outsider.Id);
        await connection.StartAsync();

        await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync(
            "SetRoomMessageReaction", RoomId, Guid.NewGuid().ToString(), "flower"));

        await AssertNothingArrivedBeforeOwnReactionAsync(witness);
    }

    [Theory]
    [InlineData(false, UserStatus.Active, HttpStatusCode.Unauthorized)]
    [InlineData(true, UserStatus.Pending, HttpStatusCode.Forbidden)]
    public async Task SignedOutOrUnapprovedAccount_CannotEvenConnect(
        bool signedIn, UserStatus accountStatus, HttpStatusCode expected)
    {
        var connection = _server.CreateClient(signedIn ? Guid.NewGuid() : null, accountStatus);

        var refusal = await Assert.ThrowsAsync<HttpRequestException>(() => connection.StartAsync());

        Assert.Equal(expected, refusal.StatusCode);
    }

    private string RoomId => _roomId.ToString();

    /// <summary>SignalR keeps order per connection, so the witness's own reaction arriving first proves no other was relayed.</summary>
    private async Task AssertNothingArrivedBeforeOwnReactionAsync(Phone witness)
    {
        await witness.Connection.InvokeAsync("SetRoomMessageReaction", RoomId, Guid.NewGuid().ToString(), "wow");

        Assert.Equal(witness.UserId, (await witness.NextReactionAsync()).GetProperty("userId").GetGuid());
    }

    private async Task<Phone> JoinAsync(string firstName)
    {
        var user = await _host.CreateUserAsync(firstName: firstName);
        await _host.SeedParticipantAsync(_roomId, user.Id);
        var phone = new Phone(user.Id, _server.CreateClient(user.Id));
        await phone.Connection.StartAsync();
        await phone.Connection.InvokeAsync("JoinRoom", RoomId);
        return phone;
    }

    private sealed class Phone
    {
        private readonly Channel<JsonElement> _messages = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<JsonElement> _reactions = Channel.CreateUnbounded<JsonElement>();

        public Phone(Guid userId, HubConnection connection)
        {
            UserId = userId;
            Connection = connection;
            connection.On<JsonElement>("ReceiveRoomMessage", m => _messages.Writer.TryWrite(m));
            connection.On<JsonElement>("RoomMessageReactionChanged", r => _reactions.Writer.TryWrite(r));
        }

        public Guid UserId { get; }
        public HubConnection Connection { get; }

        public Task<JsonElement> NextMessageAsync() => _messages.Reader.ReadAsync().AsTask().WaitAsync(Patience);
        public Task<JsonElement> NextReactionAsync() => _reactions.Reader.ReadAsync().AsTask().WaitAsync(Patience);
    }
}
