using System;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Events;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Xunit;

namespace Cocorra.Tests.PrivateRooms;

public sealed class LegacyApproveAndRejoinTests : IDisposable
{
    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task ApproveUserAsync_PendingTargetInLiveRoom_ActivatesNotifiesAuditsAndPublishesEvent()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Waiting", "Guest", fcmToken: "guest-fcm");
        var room = await _host.SeedRoomAsync(host.Id, title: "Live Private Room", status: RoomStatus.Live, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, guest.Id, status: ParticipantStatus.PendingApproval);

        var result = await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(room.Id, guest.Id, host.Id));

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Data);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);

        var persisted = await _host.ReadParticipantAsync(room.Id, guest.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ParticipantStatus.Active, persisted!.Status);

        var notification = Assert.Single(await _host.ReadNotificationsAsync());
        Assert.Equal(guest.Id, notification.UserId);
        Assert.Equal(room.Id, notification.ReferenceId);

        var push = Assert.Single(_host.SentPushes);
        Assert.Equal("guest-fcm", push.FcmToken);
        Assert.Equal(room.Id.ToString(), push.Data["roomId"]);

        var audit = Assert.Single(await _host.ReadAuditLogsAsync());
        Assert.Equal(AuditActions.RoomUserApproved, audit.Action);
        Assert.Equal(host.Id, audit.ActorUserId);
        Assert.Equal(guest.Id, audit.TargetUserId);
        Assert.Equal(room.Id.ToString(), audit.EntityId);

        var approvedEvent = Assert.Single(_host.PublishedEventsOfType<UserApprovedToJoinRoomEvent>());
        Assert.Equal(guest.Id, approvedEvent.TargetUserId);
        Assert.Equal(room.Id, approvedEvent.RoomId);

        Assert.Equal("User approved successfully.", result.Message);
    }

    [Fact]
    public async Task ApproveUserAsync_TargetAlreadyActive_ReturnsSuccessWithoutSideEffects()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var activeMember = await _host.CreateUserAsync(AppRoles.User, "Active", "Member", fcmToken: "active-fcm");
        var room = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, activeMember.Id, status: ParticipantStatus.Active);

        var result = await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(room.Id, activeMember.Id, host.Id));

        Assert.True(result.Succeeded, result.Message);
        Assert.True(result.Data);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);

        var persisted = await _host.ReadParticipantAsync(room.Id, activeMember.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ParticipantStatus.Active, persisted!.Status);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(_host.PublishedEvents);
        Assert.Empty(_host.SentPushes);

        Assert.Equal("User is already active in the room.", result.Message);
    }

    [Theory]
    [InlineData(ParticipantStatus.Kicked)]
    [InlineData(ParticipantStatus.Rejected)]
    [InlineData(ParticipantStatus.Left)]
    public async Task ApproveUserAsync_NonPendingParticipantStatus_ReturnsBadRequestAndChangesNothing(ParticipantStatus initialStatus)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var target = await _host.CreateUserAsync(AppRoles.User, "Target", "User", fcmToken: "target-fcm");
        var room = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, target.Id, status: initialStatus);

        var result = await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(room.Id, target.Id, host.Id));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("This user has no pending join request.", result.Message);

        var persisted = await _host.ReadParticipantAsync(room.Id, target.Id);
        Assert.NotNull(persisted);
        Assert.Equal(initialStatus, persisted!.Status);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(_host.PublishedEvents);
        Assert.Empty(_host.SentPushes);
    }

    [Fact]
    public async Task ApproveUserAsync_NoParticipantRow_ReturnsNotFoundAndChangesNothing()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var stranger = await _host.CreateUserAsync(AppRoles.User, "NoRow", "User", fcmToken: "stranger-fcm");
        var room = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: true, requireHostApproval: true);

        var result = await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(room.Id, stranger.Id, host.Id));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Equal("User request not found.", result.Message);

        Assert.Null(await _host.ReadParticipantAsync(room.Id, stranger.Id));
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(_host.PublishedEvents);
        Assert.Empty(_host.SentPushes);
    }

    [Theory]
    [InlineData(RoomStatus.Scheduled)]
    [InlineData(RoomStatus.Ended)]
    [InlineData(RoomStatus.Cancelled)]
    public async Task ApproveUserAsync_RoomNotLiveWithPendingTarget_ReturnsBadRequestAndChangesNothing(RoomStatus roomStatus)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Waiting", "Guest", fcmToken: "guest-fcm");
        var room = await _host.SeedRoomAsync(host.Id, status: roomStatus, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, guest.Id, status: ParticipantStatus.PendingApproval);

        var result = await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(room.Id, guest.Id, host.Id));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("This room is not live.", result.Message);

        var persisted = await _host.ReadParticipantAsync(room.Id, guest.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ParticipantStatus.PendingApproval, persisted!.Status);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(_host.PublishedEvents);
        Assert.Empty(_host.SentPushes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JoinRoomAsync_LeftParticipantRejoins_PreservesJoinedAtAndUpdatesRejoinMetadata(bool isPrivate)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var member = await _host.CreateUserAsync(AppRoles.User, "Returning", "Member");
        var room = await _host.SeedRoomAsync(
            host.Id,
            status: RoomStatus.Live,
            isPrivate: isPrivate,
            requireHostApproval: isPrivate,
            leaveTokenNull: !isPrivate);

        var originalJoinedAt = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        var previousLastJoinedAt = new DateTime(2026, 11, 1, 10, 20, 0, DateTimeKind.Utc);
        var leftAt = new DateTime(2026, 11, 1, 10, 45, 0, DateTimeKind.Utc);

        await _host.SeedParticipantAsync(
            room.Id,
            member.Id,
            status: ParticipantStatus.Left,
            isOnStage: false,
            isMuted: true,
            isHandRaised: true,
            joinedAt: originalJoinedAt,
            leftAt: leftAt,
            rejoinCount: 2,
            lastJoinedAt: previousLastJoinedAt);

        var beforeJoin = DateTime.UtcNow;
        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, member.Id, inviteToken: null));
        var afterJoin = DateTime.UtcNow;

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal("Rejoined successfully.", result.Message);
        Assert.NotNull(result.Data);
        Assert.False(result.Data!.AwaitingHostApproval);
        Assert.False(string.IsNullOrEmpty(result.Data.LiveKitToken));

        var persisted = await _host.ReadParticipantAsync(room.Id, member.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ParticipantStatus.Active, persisted!.Status);
        Assert.Equal(originalJoinedAt, persisted.JoinedAt);
        Assert.NotNull(persisted.LastJoinedAt);
        Assert.InRange(persisted.LastJoinedAt!.Value, beforeJoin, afterJoin);
        Assert.Equal(3, persisted.RejoinCount);
        Assert.Null(persisted.LeftAt);
        Assert.False(persisted.IsHandRaised);
        Assert.False(persisted.IsOnStage);
        Assert.True(persisted.IsMuted);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(_host.PublishedEvents);
        Assert.Empty(_host.SentPushes);
    }

    [Fact]
    public async Task JoinRoomAsync_KickedParticipantOnPublicRoom_ReturnsBadRequestAndDoesNotReactivate()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var kicked = await _host.CreateUserAsync(AppRoles.User, "Banned", "Member");
        var room = await _host.SeedRoomAsync(
            host.Id,
            status: RoomStatus.Live,
            isPrivate: false,
            requireHostApproval: false,
            leaveTokenNull: true);

        var originalJoinedAt = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        var leftAt = new DateTime(2026, 11, 1, 10, 15, 0, DateTimeKind.Utc);

        await _host.SeedParticipantAsync(
            room.Id,
            kicked.Id,
            status: ParticipantStatus.Kicked,
            isOnStage: false,
            isMuted: true,
            isHandRaised: false,
            joinedAt: originalJoinedAt,
            leftAt: leftAt,
            rejoinCount: 1);

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, kicked.Id, inviteToken: null));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("You are banned from this room.", result.Message);
        Assert.Null(result.Data);

        var persisted = await _host.ReadParticipantAsync(room.Id, kicked.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ParticipantStatus.Kicked, persisted!.Status);
        Assert.Equal(originalJoinedAt, persisted.JoinedAt);
        Assert.Null(persisted.LastJoinedAt);
        Assert.Equal(leftAt, persisted.LeftAt);
        Assert.Equal(1, persisted.RejoinCount);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(_host.PublishedEvents);
        Assert.Empty(_host.SentPushes);
    }
}
