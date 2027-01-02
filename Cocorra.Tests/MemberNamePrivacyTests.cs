using System.Text.Json;
using Cocorra.API.Hubs;
using Cocorra.BLL.Events;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.PrivateRooms;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Cocorra.Tests;

/// <summary>What the rooms send about a user whose only identifier is the email she registered with.</summary>
public sealed class MemberNamePrivacyTests : IDisposable
{
    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task RoomState_UnnamedHostAndListener_CarryNoEmail()
    {
        var host = await CreateUnnamedUserAsync(AppRoles.Coach);
        var listener = await CreateUnnamedUserAsync();
        var room = await SeedLiveRoomAsync(host.Id, listener.Id);

        var state = (await _host.WithRoomServiceAsync(s => s.GetRoomStateAsync(room.Id, listener.Id))).Data!;

        Assert.Equal(string.Empty, state.HostName);
        Assert.Equal(2, state.Participants.Count());
        Assert.All(state.Participants, p => Assert.Equal(string.Empty, p.Name));
        AssertNoEmail(state);
        AssertOnlyEmptyTokenNames();
    }

    [Fact]
    public async Task RoomFeed_UnnamedHost_CarriesNoEmail()
    {
        var host = await CreateUnnamedUserAsync(AppRoles.Coach);
        var viewer = await _host.CreateUserAsync();
        await SeedLiveRoomAsync(host.Id);

        var feed = (await _host.WithRoomServiceAsync(s => s.GetRoomsFeedAsync(viewer.Id))).Data!.ToList();

        Assert.Equal(string.Empty, Assert.Single(feed).HostName);
        AssertNoEmail(feed);
    }

    [Fact]
    public async Task InvitePreview_UnnamedHost_CarriesNoEmail()
    {
        var host = await CreateUnnamedUserAsync(AppRoles.Coach);
        var viewer = await _host.CreateUserAsync();
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);

        var preview = (await _host.WithShareLinkServiceAsync(
            s => s.ResolveByInviteTokenAsync(room.InviteToken!, viewer.Id))).Data!;

        Assert.Equal(string.Empty, preview.HostName);
        AssertNoEmail(preview);
    }

    [Fact]
    public async Task JoiningOverHttp_UnnamedMember_PutsNoEmailInTheVoiceToken()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach);
        var member = await CreateUnnamedUserAsync();
        var room = await SeedLiveRoomAsync(host.Id);

        var firstJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, member.Id));
        var secondJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, member.Id));

        Assert.True(firstJoin.Succeeded, firstJoin.Message);
        Assert.True(secondJoin.Succeeded, secondJoin.Message);
        AssertOnlyEmptyTokenNames();
    }

    [Fact]
    public async Task WaitingRoom_UnnamedRequester_ShowsTheHostNoEmailButAuditsIt()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach);
        var requester = await CreateUnnamedUserAsync();
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);

        await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, requester.Id, room.InviteToken));
        var pending = (await _host.WithJoinRequestServiceAsync(
            s => s.GetPendingRequestsAsync(room.Id, host.Id, callerIsAdmin: false))).Data!;

        Assert.Equal(string.Empty, Assert.Single(pending).Name);
        AssertNoEmail(pending);
        var announced = Assert.Single(_host.PublishedEventsOfType<UserRequestedToJoinRoomEvent>());
        Assert.Equal(string.Empty, announced.UserName);

        var approved = await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(room.Id, requester.Id, host.Id));

        Assert.True(approved.Succeeded, approved.Message);
        Assert.Contains(await _host.ReadAuditLogsAsync(), log => log.TargetDisplay == requester.Email);
    }

    [Fact]
    public async Task EveryRoomBroadcast_AboutAnUnnamedMember_CarriesNoEmail()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach);
        var member = await CreateUnnamedUserAsync();
        var room = await SeedLiveRoomAsync(host.Id, member.Id);
        var (roomId, memberId) = (room.Id.ToString(), member.Id.ToString());

        var sent = new List<Broadcast>();
        sent.AddRange(await CallHubAsync(member.Id, hub => hub.JoinRoom(roomId)));
        sent.AddRange(await CallHubAsync(member.Id, hub => hub.RaiseHand(roomId)));
        sent.AddRange(await CallHubAsync(member.Id, hub => hub.LowerHand(roomId)));
        sent.AddRange(await CallHubAsync(host.Id, hub => hub.ApproveToStage(roomId, memberId)));
        sent.AddRange(await CallHubAsync(member.Id, hub => hub.ToggleMic(roomId, false)));
        sent.AddRange(await CallHubAsync(member.Id, hub => hub.ToggleMic(roomId, true)));
        sent.AddRange(await CallHubAsync(host.Id, hub => hub.GrantExtraTime(roomId, memberId, 5)));
        sent.AddRange(await CallHubAsync(member.Id, hub => hub.SendRoomGroupMessage(roomId, "hello")));
        sent.AddRange(await CallHubAsync(
            member.Id, hub => hub.SetRoomMessageReaction(roomId, Guid.NewGuid().ToString(), "love")));
        sent.AddRange(await CallHubAsync(host.Id, hub => hub.MoveToAudience(roomId, memberId)));
        sent.AddRange(await CallHubAsync(host.Id, hub => hub.KickUser(roomId, memberId)));

        string[] expectedEvents =
        [
            "UserJoined", "HandRaised", "HandLowered", "StageUpdated", "MicStatusChanged", "ExtraTimeGranted",
            "ReceiveRoomMessage", "RoomMessageReactionChanged", "UserKicked"
        ];
        Assert.Empty(expectedEvents.Except(sent.Select(b => b.Event)));
        Assert.All(sent, b => Assert.DoesNotContain("@", b.Payload.GetRawText()));
        Assert.All(
            sent.Where(b => expectedEvents.Contains(b.Event)),
            b => Assert.Equal(string.Empty, NameIn(b)));
        AssertOnlyEmptyTokenNames();
    }

    [Fact]
    public async Task HostActions_OnAnUnnamedMember_AreStillIdentifiableInTheAuditLog()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach);
        var member = await CreateUnnamedUserAsync();
        var room = await SeedLiveRoomAsync(host.Id, member.Id);
        var (roomId, memberId) = (room.Id.ToString(), member.Id.ToString());

        await CallHubAsync(member.Id, hub => hub.RaiseHand(roomId));
        await CallHubAsync(host.Id, hub => hub.ApproveToStage(roomId, memberId));
        await CallHubAsync(host.Id, hub => hub.GrantExtraTime(roomId, memberId, 5));
        await CallHubAsync(host.Id, hub => hub.MoveToAudience(roomId, memberId));
        await CallHubAsync(host.Id, hub => hub.KickUser(roomId, memberId));

        var logs = await _host.ReadAuditLogsAsync();
        string[] expectedActions =
        [
            AuditActions.RoomStageApproved, AuditActions.RoomExtraTimeGranted,
            AuditActions.RoomMovedToAudience, AuditActions.RoomUserKicked
        ];
        Assert.Empty(expectedActions.Except(logs.Select(l => l.Action)));
        Assert.All(
            logs.Where(l => expectedActions.Contains(l.Action)),
            l => Assert.Equal(member.Email, l.TargetDisplay));
    }

    [Fact]
    public async Task StaffRoomList_UnnamedHost_StillShowsWhoSheIs()
    {
        var host = await CreateUnnamedUserAsync(AppRoles.Coach);
        await SeedLiveRoomAsync(host.Id);

        var rooms = (await _host.WithRoomServiceAsync(
            s => s.GetAdminRoomsAsync(new AdminRoomListQuery(
                AdminRoomScope.Active, Search: null, Category: null, HostId: null, From: null, To: null,
                HasFeedback: null, default, default, PageNumber: 1, PageSize: 20)))).Data!;

        Assert.Equal(host.Email, Assert.Single(rooms).HostName);
    }

    private async Task<ApplicationUser> CreateUnnamedUserAsync(string role = AppRoles.User)
    {
        var user = await _host.CreateUserAsync(role, firstName: string.Empty, lastName: string.Empty);
        var email = $"member{user.Id:N}@example.com";
        await _host.WithDbAsync(db => db.Users
            .Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.UserName, email).SetProperty(u => u.Email, email)));
        user.UserName = user.Email = email;
        return user;
    }

    private async Task<Room> SeedLiveRoomAsync(Guid hostId, params Guid[] listeners)
    {
        var room = await _host.SeedRoomAsync(hostId, isPrivate: false);
        await _host.SeedParticipantAsync(room.Id, hostId, isOnStage: true);
        foreach (var listener in listeners)
            await _host.SeedParticipantAsync(room.Id, listener);
        return room;
    }

    private async Task<List<Broadcast>> CallHubAsync(Guid callerId, Func<RoomHub, Task> act)
    {
        var (scope, hub, _, group, _) = _host.CreateRoomHub(callerId);
        await using (scope)
            await act(hub);
        return group.Invocations
            .Where(call => call.Method.Name == nameof(IClientProxy.SendCoreAsync))
            .Select(call => new Broadcast(
                (string)call.Arguments[0],
                JsonSerializer.SerializeToElement(((object?[])call.Arguments[1]).FirstOrDefault())))
            .ToList();
    }

    private static string? NameIn(Broadcast broadcast) => broadcast.Payload
        .GetProperty(broadcast.Event == "ReceiveRoomMessage" ? "SenderName" : "Name")
        .GetString();

    private void AssertOnlyEmptyTokenNames()
    {
        var names = _host.LiveKitServiceMock.Invocations
            .Where(call => call.Method.Name == "GenerateToken")
            .Select(call => (string)call.Arguments[2])
            .ToList();
        Assert.NotEmpty(names);
        Assert.All(names, name => Assert.Equal(string.Empty, name));
    }

    private static void AssertNoEmail<T>(T response) =>
        Assert.DoesNotContain("@", JsonSerializer.Serialize(response));

    private sealed record Broadcast(string Event, JsonElement Payload);
}
