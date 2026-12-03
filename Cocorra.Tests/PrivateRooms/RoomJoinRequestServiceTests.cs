using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Events;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Xunit;

namespace Cocorra.Tests.PrivateRooms;

public sealed class RoomJoinRequestServiceTests : IDisposable
{
    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task RequestJoinAsync_PublicOrMissingRoom_ReturnsBadRequestOrNotFoundWithNoSideEffects()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Guest", "User");
        var publicRoom = await _host.SeedRoomAsync(host.Id, isPrivate: false, leaveTokenNull: true);

        var publicResult = await _host.WithJoinRequestServiceAsync(
            s => s.RequestJoinAsync(publicRoom.Id, guest.Id, inviteToken: null));
        var missingResult = await _host.WithJoinRequestServiceAsync(
            s => s.RequestJoinAsync(Guid.NewGuid(), guest.Id, inviteToken: null));

        Assert.Equal(HttpStatusCode.BadRequest, publicResult.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingResult.StatusCode);
        Assert.Null(await _host.ReadParticipantAsync(publicRoom.Id, guest.Id));
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Fact]
    public async Task RequestJoinAsync_PrivateRoom_MatchesJoinRoomAsyncOutcomes()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Guest", "User");
        var roomWithApproval = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);
        var roomDirect = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: false);

        var missingToken = await _host.WithJoinRequestServiceAsync(
            s => s.RequestJoinAsync(roomWithApproval.Id, guest.Id, inviteToken: null));
        Assert.Equal(HttpStatusCode.Forbidden, missingToken.StatusCode);
        Assert.Equal("This room is private. Join using the invite link.", missingToken.Message);

        var queued = await _host.WithJoinRequestServiceAsync(
            s => s.RequestJoinAsync(roomWithApproval.Id, guest.Id, roomWithApproval.InviteToken));
        Assert.True(queued.Succeeded);
        Assert.True(queued.Data!.AwaitingHostApproval);
        Assert.Null(queued.Data.LiveKitToken);
        Assert.Equal(ParticipantStatus.PendingApproval, (await _host.ReadParticipantAsync(roomWithApproval.Id, guest.Id))!.Status);

        var direct = await _host.WithJoinRequestServiceAsync(
            s => s.RequestJoinAsync(roomDirect.Id, guest.Id, roomDirect.InviteToken));
        Assert.True(direct.Succeeded);
        Assert.False(direct.Data!.AwaitingHostApproval);
        Assert.False(string.IsNullOrEmpty(direct.Data.LiveKitToken));
        Assert.Equal(ParticipantStatus.Active, (await _host.ReadParticipantAsync(roomDirect.Id, guest.Id))!.Status);
    }

    [Fact]
    public async Task GetPendingRequestsAsync_HostAndAdmin_ReturnOnlyPendingOldestFirst()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var admin = await _host.CreateUserAsync(AppRoles.Admin, "Site", "Admin");
        var older = await _host.CreateUserAsync(AppRoles.User, "First", "Waiter", profilePicturePath: "avatars/first.png");
        var newer = await _host.CreateUserAsync(AppRoles.User, "Second", "Waiter");
        var active = await _host.CreateUserAsync(AppRoles.User, "Active", "Member");
        var left = await _host.CreateUserAsync(AppRoles.User, "Left", "Member");
        var rejected = await _host.CreateUserAsync(AppRoles.User, "Rejected", "Member");
        var kicked = await _host.CreateUserAsync(AppRoles.User, "Kicked", "Member");

        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);
        var baseTime = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        await _host.SeedParticipantAsync(room.Id, newer.Id, ParticipantStatus.PendingApproval, joinedAt: baseTime.AddMinutes(5));
        await _host.SeedParticipantAsync(room.Id, older.Id, ParticipantStatus.PendingApproval, joinedAt: baseTime.AddMinutes(1));
        await _host.SeedParticipantAsync(room.Id, active.Id, ParticipantStatus.Active, joinedAt: baseTime);
        await _host.SeedParticipantAsync(room.Id, left.Id, ParticipantStatus.Left, joinedAt: baseTime);
        await _host.SeedParticipantAsync(room.Id, rejected.Id, ParticipantStatus.Rejected, joinedAt: baseTime);
        await _host.SeedParticipantAsync(room.Id, kicked.Id, ParticipantStatus.Kicked, joinedAt: baseTime);

        var hostResult = await _host.WithJoinRequestServiceAsync(
            s => s.GetPendingRequestsAsync(room.Id, host.Id, callerIsAdmin: false));
        var adminResult = await _host.WithJoinRequestServiceAsync(
            s => s.GetPendingRequestsAsync(room.Id, admin.Id, callerIsAdmin: true));

        Assert.True(hostResult.Succeeded);
        Assert.Equal(new[] { older.Id, newer.Id }, hostResult.Data!.Select(r => r.UserId).ToArray());
        Assert.Equal("First Waiter", hostResult.Data![0].Name);
        Assert.Equal($"{PrivateRoomTestHost.MediaBaseUrl}/avatars/first.png", hostResult.Data[0].ProfilePicture);
        Assert.Equal(baseTime.AddMinutes(1), hostResult.Data[0].RequestedAt);

        Assert.True(adminResult.Succeeded);
        Assert.Equal(new[] { older.Id, newer.Id }, adminResult.Data!.Select(r => r.UserId).ToArray());
    }

    [Theory]
    [InlineData(AppRoles.Moderator)]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.User)]
    public async Task GetPendingRequestsAsync_NonHostRole_ReturnsForbidden(string callerRole)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var outsider = await _host.CreateUserAsync(callerRole, "Outsider", callerRole);
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.GetPendingRequestsAsync(room.Id, outsider.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
    }

    [Fact]
    public async Task RespondAsync_Approve_ActivatesNotifiesAuditsPublishesEventsAndAllowsTokenlessJoin()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Approved", "Guest", fcmToken: "guest-fcm");
        var room = await _host.SeedRoomAsync(host.Id, title: "VIP Room", isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, guest.Id, ParticipantStatus.PendingApproval);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, guest.Id, approve: true, host.Id, callerIsAdmin: false));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(JoinRequestStatus.Approved, result.Data!.Status);

        var persisted = await _host.ReadParticipantAsync(room.Id, guest.Id);
        Assert.Equal(ParticipantStatus.Active, persisted!.Status);

        var notification = Assert.Single(await _host.ReadNotificationsAsync());
        Assert.Equal(guest.Id, notification.UserId);
        Assert.Equal(room.Id, notification.ReferenceId);

        var push = Assert.Single(_host.SentPushes);
        Assert.Equal("guest-fcm", push.FcmToken);

        var approvedEvent = Assert.Single(_host.PublishedEventsOfType<UserApprovedToJoinRoomEvent>());
        Assert.Equal(guest.Id, approvedEvent.TargetUserId);
        Assert.Equal(room.Id, approvedEvent.RoomId);

        var resolvedEvent = Assert.Single(_host.PublishedEventsOfType<JoinRequestResolvedEvent>());
        Assert.Equal(guest.Id, resolvedEvent.TargetUserId);
        Assert.Equal(room.Id, resolvedEvent.RoomId);
        Assert.True(resolvedEvent.Approved);

        var audit = Assert.Single(await _host.ReadAuditLogsAsync());
        Assert.Equal(AuditActions.RoomUserApproved, audit.Action);
        Assert.Equal(host.Id, audit.ActorUserId);
        Assert.Equal(guest.Id, audit.TargetUserId);
        Assert.Equal(room.Id.ToString(), audit.EntityId);

        var joinAfterApproval = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, guest.Id, inviteToken: null));
        Assert.True(joinAfterApproval.Succeeded);
        Assert.False(string.IsNullOrEmpty(joinAfterApproval.Data!.LiveKitToken));
    }

    [Fact]
    public async Task RespondAsync_Reject_MarksRejectedAuditsPublishesResolvedFalseWithNoNotificationAndBlocksFutureJoin()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Declined", "Guest", fcmToken: "guest-fcm");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, guest.Id, ParticipantStatus.PendingApproval);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, guest.Id, approve: false, host.Id, callerIsAdmin: false));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(JoinRequestStatus.Rejected, result.Data!.Status);

        var persisted = await _host.ReadParticipantAsync(room.Id, guest.Id);
        Assert.Equal(ParticipantStatus.Rejected, persisted!.Status);

        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.SentPushes);
        Assert.Empty(_host.PublishedEventsOfType<UserApprovedToJoinRoomEvent>());

        var resolvedEvent = Assert.Single(_host.PublishedEventsOfType<JoinRequestResolvedEvent>());
        Assert.Equal(guest.Id, resolvedEvent.TargetUserId);
        Assert.Equal(room.Id, resolvedEvent.RoomId);
        Assert.False(resolvedEvent.Approved);

        var audit = Assert.Single(await _host.ReadAuditLogsAsync());
        Assert.Equal(AuditActions.RoomJoinRequestRejected, audit.Action);
        Assert.Equal(host.Id, audit.ActorUserId);
        Assert.Equal(guest.Id, audit.TargetUserId);

        var joinWithValidToken = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, guest.Id, room.InviteToken));
        Assert.Equal(HttpStatusCode.Forbidden, joinWithValidToken.StatusCode);
        Assert.Equal("The host declined your request to join this room.", joinWithValidToken.Message);
    }

    [Theory]
    [InlineData(ParticipantStatus.Active, true)]
    [InlineData(ParticipantStatus.Left, true)]
    [InlineData(ParticipantStatus.Kicked, true)]
    [InlineData(ParticipantStatus.Rejected, false)]
    [InlineData(null, true)]
    public async Task RespondAsync_NonPendingTarget_ReturnsConflictAndLeavesStateUntouched(
        ParticipantStatus? existingStatus,
        bool approve)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var target = await _host.CreateUserAsync(AppRoles.User, "Target", "User");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);
        if (existingStatus.HasValue)
            await _host.SeedParticipantAsync(room.Id, target.Id, existingStatus.Value);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, target.Id, approve, host.Id, callerIsAdmin: false));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);

        var persisted = await _host.ReadParticipantAsync(room.Id, target.Id);
        Assert.Equal(existingStatus, persisted?.Status);
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Theory]
    [InlineData(AppRoles.Moderator)]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.User)]
    public async Task RespondAsync_NonHostRole_ReturnsForbiddenAndLeavesPendingUntouched(string callerRole)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var outsider = await _host.CreateUserAsync(callerRole, "Outsider", callerRole);
        var guest = await _host.CreateUserAsync(AppRoles.User, "Waiting", "Guest");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, guest.Id, ParticipantStatus.PendingApproval);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, guest.Id, approve: true, outsider.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal(ParticipantStatus.PendingApproval, (await _host.ReadParticipantAsync(room.Id, guest.Id))!.Status);
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Theory]
    [InlineData(RoomStatus.Scheduled)]
    [InlineData(RoomStatus.Ended)]
    [InlineData(RoomStatus.Cancelled)]
    public async Task RespondAsync_RoomNotLive_ReturnsBadRequestAndLeavesPendingUntouched(RoomStatus status)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Waiting", "Guest");
        var room = await _host.SeedRoomAsync(host.Id, status: status, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, guest.Id, ParticipantStatus.PendingApproval);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, guest.Id, approve: true, host.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(ParticipantStatus.PendingApproval, (await _host.ReadParticipantAsync(room.Id, guest.Id))!.Status);
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(await _host.ReadNotificationsAsync());
    }

    [Fact]
    public async Task RespondAsync_ConcurrentApproveAndReject_ExactlyOneWinsStatusMatchesWinnerAndSingleAudit()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var admin = await _host.CreateUserAsync(AppRoles.Admin, "Site", "Admin");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Racing", "Guest");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, guest.Id, ParticipantStatus.PendingApproval);
        var barrier = new AsyncTwoPartyBarrier();

        var approveTask = _host.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, guest.Id, approve: true, host.Id, callerIsAdmin: false),
            changeStatusBarrier: barrier);
        var rejectTask = _host.WithJoinRequestServiceAsync(
            s => s.RespondAsync(room.Id, guest.Id, approve: false, admin.Id, callerIsAdmin: true),
            changeStatusBarrier: barrier);

        await Task.WhenAll(approveTask, rejectTask);
        var approveResult = await approveTask;
        var rejectResult = await rejectTask;

        var statuses = new[] { approveResult.StatusCode, rejectResult.StatusCode };
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.Conflict));

        var persisted = await _host.ReadParticipantAsync(room.Id, guest.Id);
        var audit = Assert.Single(await _host.ReadAuditLogsAsync());

        if (approveResult.Succeeded)
        {
            Assert.Equal(ParticipantStatus.Active, persisted!.Status);
            Assert.Equal(AuditActions.RoomUserApproved, audit.Action);
            Assert.Single(await _host.ReadNotificationsAsync());
        }
        else
        {
            Assert.True(rejectResult.Succeeded);
            Assert.Equal(ParticipantStatus.Rejected, persisted!.Status);
            Assert.Equal(AuditActions.RoomJoinRequestRejected, audit.Action);
            Assert.Empty(await _host.ReadNotificationsAsync());
        }
    }

    [Fact]
    public async Task ApproveAllAsync_AdmitsEveryPendingUserLeavesOtherStatusesUntouchedAndHandlesEmptyQueue()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var pending1 = await _host.CreateUserAsync(AppRoles.User, "Pending", "One");
        var pending2 = await _host.CreateUserAsync(AppRoles.User, "Pending", "Two");
        var kicked = await _host.CreateUserAsync(AppRoles.User, "Kicked", "User");
        var rejected = await _host.CreateUserAsync(AppRoles.User, "Rejected", "User");
        var left = await _host.CreateUserAsync(AppRoles.User, "Left", "User");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);

        var baseTime = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        await _host.SeedParticipantAsync(room.Id, pending1.Id, ParticipantStatus.PendingApproval, joinedAt: baseTime);
        await _host.SeedParticipantAsync(room.Id, pending2.Id, ParticipantStatus.PendingApproval, joinedAt: baseTime.AddMinutes(1));
        await _host.SeedParticipantAsync(room.Id, kicked.Id, ParticipantStatus.Kicked, joinedAt: baseTime);
        await _host.SeedParticipantAsync(room.Id, rejected.Id, ParticipantStatus.Rejected, joinedAt: baseTime);
        await _host.SeedParticipantAsync(room.Id, left.Id, ParticipantStatus.Left, joinedAt: baseTime);

        var first = await _host.WithJoinRequestServiceAsync(
            s => s.ApproveAllAsync(room.Id, host.Id, callerIsAdmin: false));

        Assert.True(first.Succeeded, first.Message);
        Assert.Equal(new[] { pending1.Id, pending2.Id }, first.Data!.AdmittedUserIds.ToArray());
        Assert.Equal(ParticipantStatus.Active, (await _host.ReadParticipantAsync(room.Id, pending1.Id))!.Status);
        Assert.Equal(ParticipantStatus.Active, (await _host.ReadParticipantAsync(room.Id, pending2.Id))!.Status);
        Assert.Equal(ParticipantStatus.Kicked, (await _host.ReadParticipantAsync(room.Id, kicked.Id))!.Status);
        Assert.Equal(ParticipantStatus.Rejected, (await _host.ReadParticipantAsync(room.Id, rejected.Id))!.Status);
        Assert.Equal(ParticipantStatus.Left, (await _host.ReadParticipantAsync(room.Id, left.Id))!.Status);

        var secondEmpty = await _host.WithJoinRequestServiceAsync(
            s => s.ApproveAllAsync(room.Id, host.Id, callerIsAdmin: false));
        Assert.True(secondEmpty.Succeeded);
        Assert.Empty(secondEmpty.Data!.AdmittedUserIds);
    }

    [Theory]
    [InlineData(AppRoles.Moderator)]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.User)]
    public async Task ApproveAllAsync_NonHostRole_ReturnsForbiddenAndLeavesQueueUntouched(string callerRole)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var outsider = await _host.CreateUserAsync(callerRole, "Outsider", callerRole);
        var pending = await _host.CreateUserAsync(AppRoles.User, "Waiting", "User");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, pending.Id, ParticipantStatus.PendingApproval);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.ApproveAllAsync(room.Id, outsider.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal(ParticipantStatus.PendingApproval, (await _host.ReadParticipantAsync(room.Id, pending.Id))!.Status);
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(await _host.ReadNotificationsAsync());
    }

    [Fact]
    public async Task GetMyJoinStatusAsync_MapsAllStatusesHostAndMissingRoom()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var noneUser = await _host.CreateUserAsync(AppRoles.User, "None", "User");
        var pendingUser = await _host.CreateUserAsync(AppRoles.User, "Pending", "User");
        var activeUser = await _host.CreateUserAsync(AppRoles.User, "Active", "User");
        var leftUser = await _host.CreateUserAsync(AppRoles.User, "Left", "User");
        var rejectedUser = await _host.CreateUserAsync(AppRoles.User, "Rejected", "User");
        var kickedUser = await _host.CreateUserAsync(AppRoles.User, "Kicked", "User");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);

        await _host.SeedParticipantAsync(room.Id, pendingUser.Id, ParticipantStatus.PendingApproval);
        await _host.SeedParticipantAsync(room.Id, activeUser.Id, ParticipantStatus.Active);
        await _host.SeedParticipantAsync(room.Id, leftUser.Id, ParticipantStatus.Left);
        await _host.SeedParticipantAsync(room.Id, rejectedUser.Id, ParticipantStatus.Rejected);
        await _host.SeedParticipantAsync(room.Id, kickedUser.Id, ParticipantStatus.Kicked);

        Assert.Equal(JoinRequestStatus.None, (await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(room.Id, noneUser.Id))).Data!.Status);
        Assert.Equal(JoinRequestStatus.Pending, (await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(room.Id, pendingUser.Id))).Data!.Status);
        Assert.Equal(JoinRequestStatus.Approved, (await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(room.Id, activeUser.Id))).Data!.Status);
        Assert.Equal(JoinRequestStatus.Approved, (await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(room.Id, leftUser.Id))).Data!.Status);
        Assert.Equal(JoinRequestStatus.Rejected, (await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(room.Id, rejectedUser.Id))).Data!.Status);
        Assert.Equal(JoinRequestStatus.Kicked, (await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(room.Id, kickedUser.Id))).Data!.Status);
        Assert.Equal(JoinRequestStatus.Approved, (await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(room.Id, host.Id))).Data!.Status);

        var missing = await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(Guid.NewGuid(), noneUser.Id));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task SetHostApprovalAsync_ToggleOffAdmitsWaitingAuditsOnToOffAndIdempotentRepeatWritesNoSecondAudit()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var waiting1 = await _host.CreateUserAsync(AppRoles.User, "Waiting", "One");
        var waiting2 = await _host.CreateUserAsync(AppRoles.User, "Waiting", "Two");
        var kicked = await _host.CreateUserAsync(AppRoles.User, "Kicked", "User");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);

        await _host.SeedParticipantAsync(room.Id, waiting1.Id, ParticipantStatus.PendingApproval);
        await _host.SeedParticipantAsync(room.Id, waiting2.Id, ParticipantStatus.PendingApproval);
        await _host.SeedParticipantAsync(room.Id, kicked.Id, ParticipantStatus.Kicked);

        var turnedOff = await _host.WithJoinRequestServiceAsync(
            s => s.SetHostApprovalAsync(room.Id, requireHostApproval: false, host.Id, callerIsAdmin: false));

        Assert.True(turnedOff.Succeeded, turnedOff.Message);
        Assert.False(turnedOff.Data!.RequireHostApproval);
        Assert.Equal(2, turnedOff.Data.AdmittedUserIds.Count);
        Assert.Contains(waiting1.Id, turnedOff.Data.AdmittedUserIds);
        Assert.Contains(waiting2.Id, turnedOff.Data.AdmittedUserIds);

        Assert.False((await _host.ReadRoomAsync(room.Id)).RequireHostApproval);
        Assert.Equal(ParticipantStatus.Active, (await _host.ReadParticipantAsync(room.Id, waiting1.Id))!.Status);
        Assert.Equal(ParticipantStatus.Active, (await _host.ReadParticipantAsync(room.Id, waiting2.Id))!.Status);
        Assert.Equal(ParticipantStatus.Kicked, (await _host.ReadParticipantAsync(room.Id, kicked.Id))!.Status);

        var approvalAudit = Assert.Single(
            await _host.ReadAuditLogsAsync(),
            a => a.Action == AuditActions.RoomHostApprovalChanged);
        Assert.Equal("On", approvalAudit.FromState);
        Assert.Equal("Off", approvalAudit.ToState);

        var repeatOff = await _host.WithJoinRequestServiceAsync(
            s => s.SetHostApprovalAsync(room.Id, requireHostApproval: false, host.Id, callerIsAdmin: false));

        Assert.True(repeatOff.Succeeded);
        Assert.Empty(repeatOff.Data!.AdmittedUserIds);
        Assert.Single(
            await _host.ReadAuditLogsAsync(),
            a => a.Action == AuditActions.RoomHostApprovalChanged);

        var admin = await _host.CreateUserAsync(AppRoles.Admin, "Site", "Admin");
        var turnedOnByAdmin = await _host.WithJoinRequestServiceAsync(
            s => s.SetHostApprovalAsync(room.Id, requireHostApproval: true, admin.Id, callerIsAdmin: true));

        Assert.True(turnedOnByAdmin.Succeeded, turnedOnByAdmin.Message);
        Assert.True((await _host.ReadRoomAsync(room.Id)).RequireHostApproval);
        var hostApprovalAudits = (await _host.ReadAuditLogsAsync())
            .Where(a => a.Action == AuditActions.RoomHostApprovalChanged)
            .ToList();
        Assert.Equal(2, hostApprovalAudits.Count);
        Assert.Equal("Off", hostApprovalAudits[1].FromState);
        Assert.Equal("On", hostApprovalAudits[1].ToState);
        Assert.Equal(admin.Id, hostApprovalAudits[1].ActorUserId);
    }

    [Theory]
    [InlineData(AppRoles.Moderator)]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.User)]
    public async Task SetHostApprovalAsync_NonHostRole_ReturnsForbiddenAndLeavesStateUntouched(string callerRole)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var outsider = await _host.CreateUserAsync(callerRole, "Outsider", callerRole);
        var waiting = await _host.CreateUserAsync(AppRoles.User, "Waiting", "User");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, waiting.Id, ParticipantStatus.PendingApproval);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.SetHostApprovalAsync(room.Id, requireHostApproval: false, outsider.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.True((await _host.ReadRoomAsync(room.Id)).RequireHostApproval);
        Assert.Equal(ParticipantStatus.PendingApproval, (await _host.ReadParticipantAsync(room.Id, waiting.Id))!.Status);
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(await _host.ReadNotificationsAsync());
    }

    [Theory]
    [InlineData(false, RoomStatus.Live)]
    [InlineData(true, RoomStatus.Ended)]
    [InlineData(true, RoomStatus.Cancelled)]
    public async Task SetHostApprovalAsync_PublicEndedOrCancelledRoom_ReturnsBadRequestWithNoAudit(
        bool isPrivate,
        RoomStatus status)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var room = await _host.SeedRoomAsync(
            host.Id,
            status: status,
            isPrivate: isPrivate,
            requireHostApproval: isPrivate,
            leaveTokenNull: !isPrivate);

        var result = await _host.WithJoinRequestServiceAsync(
            s => s.SetHostApprovalAsync(room.Id, requireHostApproval: !isPrivate, host.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(isPrivate, (await _host.ReadRoomAsync(room.Id)).RequireHostApproval);
        Assert.Empty(await _host.ReadAuditLogsAsync());
    }
}
