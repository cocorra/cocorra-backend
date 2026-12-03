using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Events;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Xunit;

namespace Cocorra.Tests.PrivateRooms;

public sealed class PrivateRoomJoinAndCreationTests : IDisposable
{
    private static readonly Regex TokenShapeRegex = new("^[A-Za-z0-9_-]{22}$", RegexOptions.Compiled);

    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Theory]
    [InlineData(AppRoles.User)]
    [InlineData(AppRoles.Admin)]
    public async Task JoinRoomAsync_PrivateRoomKickedParticipantWithValidToken_ReturnsForbiddenEvenForAdmin(string callerRole)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var kickedCaller = await _host.CreateUserAsync(callerRole, "Kicked", "Caller");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: false);
        await _host.SeedParticipantAsync(room.Id, kickedCaller.Id, status: ParticipantStatus.Kicked);

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, kickedCaller.Id, room.InviteToken));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("You are banned from this room.", result.Message);

        var persisted = await _host.ReadParticipantAsync(room.Id, kickedCaller.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ParticipantStatus.Kicked, persisted!.Status);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Fact]
    public async Task JoinRoomAsync_PrivateRoomRejectedParticipantWithValidToken_ReturnsForbiddenDeclined()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var rejectedUser = await _host.CreateUserAsync(AppRoles.User, "Declined", "Guest");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: false);
        await _host.SeedParticipantAsync(room.Id, rejectedUser.Id, status: ParticipantStatus.Rejected);

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, rejectedUser.Id, room.InviteToken));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("The host declined your request to join this room.", result.Message);

        var persisted = await _host.ReadParticipantAsync(room.Id, rejectedUser.Id);
        Assert.Equal(ParticipantStatus.Rejected, persisted!.Status);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Theory]
    [InlineData(RoomStatus.Scheduled)]
    [InlineData(RoomStatus.Ended)]
    [InlineData(RoomStatus.Cancelled)]
    public async Task JoinRoomAsync_PrivateNonLiveRoom_EvaluatesPrivateGateBeforeStatusChecks(RoomStatus status)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var outsider = await _host.CreateUserAsync(AppRoles.User, "Outsider", "User");
        var kicked = await _host.CreateUserAsync(AppRoles.User, "Kicked", "User");
        var room = await _host.SeedRoomAsync(host.Id, status: status, isPrivate: true, requireHostApproval: true);
        await _host.SeedParticipantAsync(room.Id, kicked.Id, status: ParticipantStatus.Kicked);

        var noToken = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, outsider.Id, inviteToken: null));
        Assert.False(noToken.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, noToken.StatusCode);
        Assert.Equal("This room is private. Join using the invite link.", noToken.Message);

        var kickedWithToken = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, kicked.Id, room.InviteToken));
        Assert.False(kickedWithToken.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, kickedWithToken.StatusCode);
        Assert.Equal("You are banned from this room.", kickedWithToken.Message);

        Assert.Null(await _host.ReadParticipantAsync(room.Id, outsider.Id));
        Assert.Empty(await _host.ReadNotificationsAsync());
    }

    [Fact]
    public async Task JoinRoomAsync_PrivateRoomHost_AdmittedWithoutTokenAndWithoutWaiting()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Maya");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, host.Id, inviteToken: null));

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Data);
        Assert.False(result.Data!.AwaitingHostApproval);
        Assert.False(string.IsNullOrEmpty(result.Data.LiveKitToken));

        var participant = await _host.ReadParticipantAsync(room.Id, host.Id);
        Assert.NotNull(participant);
        Assert.Equal(ParticipantStatus.Active, participant!.Status);
        Assert.True(participant.IsOnStage);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Theory]
    [InlineData(UserStatus.Banned)]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.ReRecord)]
    [InlineData(UserStatus.Rejected)]
    [InlineData(UserStatus.Deleted)]
    public async Task JoinRoomAsync_PrivateRoomInactiveCallerWithValidToken_ReturnsForbidden(UserStatus callerStatus)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var caller = await _host.CreateUserAsync(AppRoles.User, "Inactive", "User", status: callerStatus);
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: false);

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, caller.Id, room.InviteToken));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("Your account is not active.", result.Message);

        Assert.Null(await _host.ReadParticipantAsync(room.Id, caller.Id));
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Fact]
    public async Task JoinRoomAsync_PrivateRoomMissingCallerAccountWithValidToken_ReturnsForbidden()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: false);
        var unknownUserId = Guid.NewGuid();

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, unknownUserId, room.InviteToken));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("Your account is not active.", result.Message);
        Assert.Empty(await _host.ReadParticipantsAsync(room.Id));
    }

    [Fact]
    public async Task JoinRoomAsync_PrivateRoomAdminCaller_AdmittedWithoutTokenAndWithoutWaiting()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var admin = await _host.CreateUserAsync(AppRoles.Admin, "Site", "Admin");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, admin.Id, inviteToken: null));

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.False(result.Data!.AwaitingHostApproval);
        Assert.False(string.IsNullOrEmpty(result.Data.LiveKitToken));

        var participant = await _host.ReadParticipantAsync(room.Id, admin.Id);
        Assert.NotNull(participant);
        Assert.Equal(ParticipantStatus.Active, participant!.Status);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Theory]
    [InlineData(ParticipantStatus.Active)]
    [InlineData(ParticipantStatus.Left)]
    public async Task JoinRoomAsync_PrivateRoomPreviouslyAdmittedParticipantAfterTokenRotation_AdmittedWithoutToken(
        ParticipantStatus priorStatus)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var member = await _host.CreateUserAsync(AppRoles.User, "Returning", "Member");
        var originalToken = InviteCodeGenerator.Generate();
        var room = await _host.SeedRoomAsync(
            host.Id,
            isPrivate: true,
            requireHostApproval: true,
            inviteToken: originalToken);
        await _host.SeedParticipantAsync(room.Id, member.Id, status: priorStatus);

        var rotated = await _host.WithShareLinkServiceAsync(s => s.RegenerateShareLinkAsync(room.Id, host.Id, callerIsAdmin: false));
        Assert.True(rotated.Succeeded);
        Assert.NotEqual(originalToken, rotated.Data!.InviteToken);

        var resultWithoutToken = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, member.Id, inviteToken: null));

        Assert.True(resultWithoutToken.Succeeded);
        Assert.Equal(HttpStatusCode.OK, resultWithoutToken.StatusCode);
        Assert.False(resultWithoutToken.Data!.AwaitingHostApproval);
        Assert.False(string.IsNullOrEmpty(resultWithoutToken.Data.LiveKitToken));

        var persisted = await _host.ReadParticipantAsync(room.Id, member.Id);
        Assert.Equal(ParticipantStatus.Active, persisted!.Status);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
    }

    [Theory]
    [InlineData(AppRoles.User, null)]
    [InlineData(AppRoles.User, "")]
    [InlineData(AppRoles.User, "short-token")]
    [InlineData(AppRoles.User, "abcdefghij12345678901")]
    [InlineData(AppRoles.User, "abcdefghij1234567890123")]
    [InlineData(AppRoles.User, "abcdefghij12345678901+")]
    [InlineData(AppRoles.User, "abcdefghij12345678901/")]
    [InlineData(AppRoles.User, "abcdefghij12345678901=")]
    [InlineData(AppRoles.User, "abcdefghij12345678901é")]
    [InlineData(AppRoles.Moderator, null)]
    [InlineData(AppRoles.Coach, null)]
    [InlineData(AppRoles.Moderator, "wrongTokenValue1234567")]
    [InlineData(AppRoles.Coach, "wrongTokenValue1234567")]
    public async Task JoinRoomAsync_PrivateRoomInvalidOrMissingToken_ReturnsForbiddenForNonHostRolesAndPersistsNothing(
        string callerRole,
        string? suppliedToken)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var caller = await _host.CreateUserAsync(callerRole, "NonHost", callerRole);
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, caller.Id, suppliedToken));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("This room is private. Join using the invite link.", result.Message);

        Assert.Null(await _host.ReadParticipantAsync(room.Id, caller.Id));
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(await _host.ReadAuditLogsAsync());
        Assert.Empty(_host.PublishedEvents);
        Assert.Empty(_host.SentPushes);
    }

    [Fact]
    public async Task JoinRoomAsync_PrivateRoomWithNullLegacyTokenOrRotatedOldToken_ReturnsForbidden()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Guest", "User");
        var legacyRoom = await _host.SeedRoomAsync(host.Id, isPrivate: true, leaveTokenNull: true);
        var rotatedRoom = await _host.SeedRoomAsync(host.Id, isPrivate: true);
        var oldToken = rotatedRoom.InviteToken!;

        var legacyResult = await _host.WithRoomServiceAsync(
            s => s.JoinRoomAsync(legacyRoom.Id, guest.Id, InviteCodeGenerator.Generate()));
        Assert.Equal(HttpStatusCode.Forbidden, legacyResult.StatusCode);
        Assert.Equal("This room is private. Join using the invite link.", legacyResult.Message);

        var regenerate = await _host.WithShareLinkServiceAsync(
            s => s.RegenerateShareLinkAsync(rotatedRoom.Id, host.Id, callerIsAdmin: false));
        Assert.True(regenerate.Succeeded);

        var oldTokenResult = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(rotatedRoom.Id, guest.Id, oldToken));
        Assert.Equal(HttpStatusCode.Forbidden, oldTokenResult.StatusCode);
        Assert.Equal("This room is private. Join using the invite link.", oldTokenResult.Message);

        Assert.Null(await _host.ReadParticipantAsync(legacyRoom.Id, guest.Id));
        Assert.Null(await _host.ReadParticipantAsync(rotatedRoom.Id, guest.Id));
    }

    [Fact]
    public async Task JoinRoomAsync_PrivateRoomValidTokenAndApprovalOff_AdmitsImmediatelyWithLiveKitToken()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner", fcmToken: "host-fcm");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Salma", "Adel");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: false);

        var result = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, guest.Id, room.InviteToken));

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.NotNull(result.Data);
        Assert.False(result.Data!.AwaitingHostApproval);
        Assert.False(string.IsNullOrEmpty(result.Data.LiveKitToken));
        Assert.Equal(_host.LiveKitSettings.ServerUrl, result.Data.LiveKitServerUrl);

        var persisted = await _host.ReadParticipantAsync(room.Id, guest.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ParticipantStatus.Active, persisted!.Status);
        Assert.Empty(await _host.ReadNotificationsAsync());
        Assert.Empty(_host.PublishedEvents);
        Assert.Empty(_host.SentPushes);
    }

    [Fact]
    public async Task JoinRoomAsync_PrivateRoomValidTokenAndApprovalOn_QueuesOnceNotifiesHostAndIsIdempotentOnRepeat()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner", fcmToken: "host-fcm-token");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Omar", "Farouk", profilePicturePath: "avatars/omar.jpg");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true);

        var first = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, guest.Id, room.InviteToken));

        Assert.True(first.Succeeded);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotNull(first.Data);
        Assert.True(first.Data!.AwaitingHostApproval);
        Assert.Null(first.Data.LiveKitToken);
        Assert.Null(first.Data.LiveKitServerUrl);

        var persisted = await _host.ReadParticipantAsync(room.Id, guest.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ParticipantStatus.PendingApproval, persisted!.Status);

        var notification = Assert.Single(await _host.ReadNotificationsAsync());
        Assert.Equal(host.Id, notification.UserId);
        Assert.Equal(room.Id, notification.ReferenceId);

        var joinEvent = Assert.Single(_host.PublishedEventsOfType<UserRequestedToJoinRoomEvent>());
        Assert.Equal(host.Id, joinEvent.HostId);
        Assert.Equal(guest.Id, joinEvent.UserId);
        Assert.Equal(room.Id, joinEvent.RoomId);
        Assert.Equal("Omar Farouk", joinEvent.UserName);
        Assert.Equal($"{PrivateRoomTestHost.MediaBaseUrl}/avatars/omar.jpg", joinEvent.ProfilePicture);

        var push = Assert.Single(_host.SentPushes);
        Assert.Equal("host-fcm-token", push.FcmToken);
        Assert.Equal(room.Id.ToString(), push.Data["roomId"]);

        var second = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, guest.Id, room.InviteToken));

        Assert.True(second.Succeeded);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True(second.Data!.AwaitingHostApproval);
        Assert.Null(second.Data.LiveKitToken);

        Assert.Single(await _host.ReadNotificationsAsync());
        Assert.Single(_host.PublishedEventsOfType<UserRequestedToJoinRoomEvent>());
        Assert.Single(_host.SentPushes);
    }

    [Fact]
    public async Task JoinRoomAsync_PrivateRoomWaitingRoomAtCapacity_PendingHoldsSeatAndRepeatPendingJoinStillSucceeds()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var pendingGuest = await _host.CreateUserAsync(AppRoles.User, "First", "Guest");
        var overflowGuest = await _host.CreateUserAsync(AppRoles.User, "Second", "Guest");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, requireHostApproval: true, totalCapacity: 2);
        await _host.SeedParticipantAsync(room.Id, host.Id, status: ParticipantStatus.Active, isOnStage: true);

        var firstJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, pendingGuest.Id, room.InviteToken));
        Assert.True(firstJoin.Succeeded);
        Assert.True(firstJoin.Data!.AwaitingHostApproval);

        var overflowJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, overflowGuest.Id, room.InviteToken));
        Assert.False(overflowJoin.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, overflowJoin.StatusCode);
        Assert.Equal("Room is full.", overflowJoin.Message);
        Assert.Null(await _host.ReadParticipantAsync(room.Id, overflowGuest.Id));

        var repeatPendingJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, pendingGuest.Id, room.InviteToken));
        Assert.True(repeatPendingJoin.Succeeded);
        Assert.True(repeatPendingJoin.Data!.AwaitingHostApproval);
        Assert.Null(repeatPendingJoin.Data.LiveKitToken);
        Assert.Empty(_host.SentPushes);
    }

    [Fact]
    public async Task JoinRoomAsync_PublicRoom_IgnoresTokenAndPreservesLegacyKickedBadRequest()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Open", "Guest");
        var kicked = await _host.CreateUserAsync(AppRoles.User, "Banned", "Guest");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: false, requireHostApproval: false, leaveTokenNull: true);
        await _host.SeedParticipantAsync(room.Id, kicked.Id, status: ParticipantStatus.Kicked);

        var guestJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, guest.Id, "ignored-arbitrary-token"));
        Assert.True(guestJoin.Succeeded);
        Assert.False(string.IsNullOrEmpty(guestJoin.Data!.LiveKitToken));
        Assert.Equal(ParticipantStatus.Active, (await _host.ReadParticipantAsync(room.Id, guest.Id))!.Status);

        var kickedJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, kicked.Id, "ignored-arbitrary-token"));
        Assert.False(kickedJoin.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, kickedJoin.StatusCode);
        Assert.Equal("You are banned from this room.", kickedJoin.Message);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public async Task CreateRoomAsync_PrivateRoom_GeneratesTokenPopulatesMetaHonoursFlagsAndAuditsWithoutToken(
        bool showInPublicFeed,
        bool? requestedApproval,
        bool expectedApproval)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Coach", "Nadia");
        var dto = new CreateRoomDto
        {
            RoomTitle = "Confidential Circle",
            Description = "Private discussion",
            DurationHours = 2,
            Category = RoomCategory.MentalHealth,
            IsPrivate = true,
            ShowInPublicFeed = showInPublicFeed,
            RequireHostApproval = requestedApproval
        };

        var result = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(dto, host.Id));

        Assert.True(result.Succeeded, result.Message);
        var meta = Assert.IsType<RoomShareLinkDto>(result.Meta);
        Assert.Equal(result.Data, meta.RoomId);
        Assert.Matches(TokenShapeRegex, meta.InviteToken);
        Assert.Equal($"{PrivateRoomTestHost.PublicBaseUrl}/join-room/{meta.InviteToken}", meta.ShareUrl);

        var persisted = await _host.ReadRoomAsync(result.Data);
        Assert.True(persisted.IsPrivate);
        Assert.Equal(meta.InviteToken, persisted.InviteToken);
        Assert.Equal(showInPublicFeed, persisted.ShowInPublicFeed);
        Assert.Equal(expectedApproval, persisted.RequireHostApproval);

        var audit = Assert.Single(await _host.ReadAuditLogsAsync());
        Assert.Equal(AuditActions.RoomCreated, audit.Action);
        Assert.DoesNotContain(meta.InviteToken, audit.DetailsJson ?? string.Empty);
        Assert.DoesNotContain(meta.InviteToken, audit.TargetDisplay ?? string.Empty);

        using var doc = JsonDocument.Parse(audit.DetailsJson!);
        Assert.True(doc.RootElement.GetProperty("isPrivate").GetBoolean());
        Assert.Equal(showInPublicFeed, doc.RootElement.GetProperty("showInPublicFeed").GetBoolean());
        Assert.Equal(expectedApproval, doc.RootElement.GetProperty("requireHostApproval").GetBoolean());
    }

    [Fact]
    public async Task CreateRoomAsync_PublicRoom_ForcesPublicFlagsHasNoTokenAndNullMeta()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Coach", "Nadia");
        var dto = new CreateRoomDto
        {
            RoomTitle = "Open Townhall",
            DurationHours = 2,
            Category = RoomCategory.Others,
            IsPrivate = false,
            ShowInPublicFeed = false,
            RequireHostApproval = true
        };

        var result = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(dto, host.Id));

        Assert.True(result.Succeeded, result.Message);
        Assert.Null(result.Meta);

        var persisted = await _host.ReadRoomAsync(result.Data);
        Assert.False(persisted.IsPrivate);
        Assert.Null(persisted.InviteToken);
        Assert.True(persisted.ShowInPublicFeed);
        Assert.False(persisted.RequireHostApproval);

        var audit = Assert.Single(await _host.ReadAuditLogsAsync());
        Assert.Equal(AuditActions.RoomCreated, audit.Action);
        using var doc = JsonDocument.Parse(audit.DetailsJson!);
        Assert.False(doc.RootElement.GetProperty("isPrivate").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("showInPublicFeed").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("requireHostApproval").GetBoolean());
    }

    [Fact]
    public async Task GetRoomsFeedAsync_RespectsShowInPublicFeedVisibilityAndNeverLeaksInviteToken()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var otherUser = await _host.CreateUserAsync(AppRoles.User, "Viewer", "User");
        var visiblePrivate = await _host.SeedRoomAsync(host.Id, title: "Listed Private", isPrivate: true, showInPublicFeed: true);
        var hiddenPrivate = await _host.SeedRoomAsync(host.Id, title: "Hidden Private", isPrivate: true, showInPublicFeed: false);
        var publicRoom = await _host.SeedRoomAsync(host.Id, title: "Open Public", isPrivate: false, showInPublicFeed: true, leaveTokenNull: true);

        var otherFeed = await _host.WithRoomServiceAsync(s => s.GetRoomsFeedAsync(otherUser.Id));
        Assert.True(otherFeed.Succeeded);
        var otherItems = otherFeed.Data!.ToList();
        Assert.Equal(2, otherItems.Count);
        Assert.Contains(otherItems, r => r.Id == visiblePrivate.Id && r.IsPrivate);
        Assert.Contains(otherItems, r => r.Id == publicRoom.Id && !r.IsPrivate);
        Assert.DoesNotContain(otherItems, r => r.Id == hiddenPrivate.Id);

        var hostFeed = await _host.WithRoomServiceAsync(s => s.GetRoomsFeedAsync(host.Id));
        Assert.True(hostFeed.Succeeded);
        var hostItems = hostFeed.Data!.ToList();
        Assert.Equal(3, hostItems.Count);
        Assert.Contains(hostItems, r => r.Id == hiddenPrivate.Id && r.IsPrivate);

        var hostFeedJson = JsonSerializer.Serialize(hostItems);
        Assert.DoesNotContain(visiblePrivate.InviteToken!, hostFeedJson);
        Assert.DoesNotContain(hiddenPrivate.InviteToken!, hostFeedJson);
    }

    [Fact]
    public async Task RoomReadDtos_ExposeNoInviteTokenPropertiesAndSerializedPayloadsNeverContainInviteToken()
    {
        var summaryTokenProps = typeof(RoomSummaryDto).GetProperties()
            .Where(p => p.Name.Contains("Token", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Empty(summaryTokenProps);

        var previewTokenProps = typeof(RoomInvitePreviewDto).GetProperties()
            .Where(p => p.Name.Contains("Token", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Empty(previewTokenProps);

        var stateTokenProps = typeof(RoomStateDto).GetProperties()
            .Where(p => p.Name.Contains("Token", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name)
            .ToList();
        Assert.Equal(new[] { nameof(RoomStateDto.LiveKitToken) }, stateTokenProps);

        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Guest", "Reader");
        var room = await _host.SeedRoomAsync(host.Id, title: "Secret Room", isPrivate: true, showInPublicFeed: true);
        await _host.SeedParticipantAsync(room.Id, host.Id, status: ParticipantStatus.Active, isOnStage: true);

        var feed = await _host.WithRoomServiceAsync(s => s.GetRoomsFeedAsync(host.Id));
        var state = await _host.WithRoomServiceAsync(s => s.GetRoomStateAsync(room.Id, host.Id));
        var preview = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(room.InviteToken!, guest.Id));

        Assert.True(feed.Succeeded);
        Assert.True(state.Succeeded);
        Assert.True(preview.Succeeded);

        Assert.DoesNotContain(room.InviteToken!, JsonSerializer.Serialize(feed.Data));
        Assert.DoesNotContain(room.InviteToken!, JsonSerializer.Serialize(state.Data));
        Assert.DoesNotContain(room.InviteToken!, JsonSerializer.Serialize(preview.Data));
    }

    [Theory]
    [InlineData(AdminRoomScope.Ended)]
    [InlineData(AdminRoomScope.Active)]
    public async Task GetAdminRoomsAsync_IsPrivateFilter_FiltersMatchingRoomsAndTotalCount(AdminRoomScope scope)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "AdminFilter", "Host");
        var status = scope == AdminRoomScope.Ended ? RoomStatus.Ended : RoomStatus.Live;
        var baseTime = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var privateOne = await _host.SeedRoomAsync(
            host.Id, "Private One", status, isPrivate: true, startDate: baseTime.AddHours(1));
        var privateTwo = await _host.SeedRoomAsync(
            host.Id, "Private Two", status, isPrivate: true, showInPublicFeed: false, startDate: baseTime.AddHours(2));
        var publicOne = await _host.SeedRoomAsync(
            host.Id, "Public One", status, isPrivate: false, leaveTokenNull: true, startDate: baseTime.AddHours(3));

        AdminRoomListQuery BuildQuery(bool? isPrivate) => new(
            scope,
            Search: null,
            Category: null,
            HostId: null,
            From: null,
            To: null,
            HasFeedback: null,
            SortBy: AdminRoomSortField.Date,
            SortDir: SortDirection.Desc,
            PageNumber: 1,
            PageSize: 10)
        {
            IsPrivate = isPrivate
        };

        var privateOnly = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(true))));
        Assert.Equal(2, privateOnly.TotalCount);
        Assert.Equal(new[] { privateTwo.Id, privateOne.Id }, privateOnly.Data!.Select(r => r.Id).ToArray());
        Assert.All(privateOnly.Data!, r => Assert.True(r.IsPrivate));

        var publicOnly = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(false))));
        Assert.Equal(1, publicOnly.TotalCount);
        Assert.Equal(new[] { publicOne.Id }, publicOnly.Data!.Select(r => r.Id).ToArray());
        Assert.All(publicOnly.Data!, r => Assert.False(r.IsPrivate));

        var all = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(BuildQuery(null))));
        Assert.Equal(3, all.TotalCount);
        Assert.Equal(new[] { publicOne.Id, privateTwo.Id, privateOne.Id }, all.Data!.Select(r => r.Id).ToArray());
    }
}
