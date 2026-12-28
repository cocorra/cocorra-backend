using System;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomInviteRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.PrivateRooms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class RoomErrorCodeTests : IDisposable
{
    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    // =========================================================================
    // RoomService: Join, State, Start, Approve, End, ToggleReminder, ParticipantMbti
    // =========================================================================

    [Fact]
    public async Task RoomService_NotFoundAcrossEndpoints_ReturnsRoomNotFound()
    {
        var user = await _host.CreateUserAsync(AppRoles.User, "Caller", "User");
        var missingId = Guid.NewGuid();

        var join = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(missingId, user.Id));
        var state = await _host.WithRoomServiceAsync(s => s.GetRoomStateAsync(missingId, user.Id));
        var start = await _host.WithRoomServiceAsync(s => s.StartScheduledRoomAsync(missingId, user.Id));
        var approve = await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(missingId, Guid.NewGuid(), user.Id));
        var end = await _host.WithRoomServiceAsync(s => s.EndRoomAsync(missingId, user.Id));
        var reminder = await _host.WithRoomServiceAsync(s => s.ToggleReminderAsync(missingId, user.Id));
        var mbti = await _host.WithRoomServiceAsync(s => s.GetParticipantMbtiAsync(missingId, Guid.NewGuid(), user.Id));

        foreach (var r in new[] { (join.StatusCode, join.ErrorCode), (state.StatusCode, state.ErrorCode), (start.StatusCode, start.ErrorCode), (approve.StatusCode, approve.ErrorCode), (end.StatusCode, end.ErrorCode), (reminder.StatusCode, reminder.ErrorCode), (mbti.StatusCode, mbti.ErrorCode) })
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.Equal(ErrorCodes.RoomNotFound, r.ErrorCode);
        }
    }

    [Fact]
    public async Task RoomService_JoinFailures_ReturnExactRoomErrorCodes()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Coach");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Guest", "User");
        var secondGuest = await _host.CreateUserAsync(AppRoles.User, "Second", "Guest");
        var pendingUser = await _host.CreateUserAsync(AppRoles.User, "Pending", "User", status: UserStatus.Pending);

        var scheduledRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Scheduled, isPrivate: false);
        var endedRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Ended, isPrivate: false);
        var fullRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: false, totalCapacity: 1);
        await _host.SeedParticipantAsync(fullRoom.Id, host.Id, ParticipantStatus.Active);

        var kickedPublicRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: false);
        await _host.SeedParticipantAsync(kickedPublicRoom.Id, guest.Id, ParticipantStatus.Kicked);

        var privateRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: true, requireHostApproval: true);
        var declinedGuest = await _host.CreateUserAsync(AppRoles.User, "Declined", "Guest");
        var kickedPrivateGuest = await _host.CreateUserAsync(AppRoles.User, "Kicked", "Guest");
        await _host.SeedParticipantAsync(privateRoom.Id, declinedGuest.Id, ParticipantStatus.Rejected);
        await _host.SeedParticipantAsync(privateRoom.Id, kickedPrivateGuest.Id, ParticipantStatus.Kicked);

        Assert.Equal(ErrorCodes.RoomNotStarted, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(scheduledRoom.Id, guest.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomEnded, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(endedRoom.Id, guest.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomFull, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(fullRoom.Id, secondGuest.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomBanned, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(kickedPublicRoom.Id, guest.Id))).ErrorCode);

        // Private admission failures
        Assert.Equal(ErrorCodes.RoomBanned, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(privateRoom.Id, kickedPrivateGuest.Id, privateRoom.InviteToken))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomJoinDeclined, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(privateRoom.Id, declinedGuest.Id, privateRoom.InviteToken))).ErrorCode);
        Assert.Equal(ErrorCodes.AccountNotActive, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(privateRoom.Id, pendingUser.Id, privateRoom.InviteToken))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomInviteRequired, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(privateRoom.Id, guest.Id, null))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomInviteRequired, (await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(privateRoom.Id, guest.Id, "wrong-token"))).ErrorCode);
    }

    [Fact]
    public async Task RoomService_LifecycleStateApproveMbtiAndReminderFailures_ReturnExactCodes()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Coach");
        var member = await _host.CreateUserAsync(AppRoles.User, "Member", "User");
        var outsider = await _host.CreateUserAsync(AppRoles.User, "Outsider", "User");

        var liveRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: false);
        await _host.SeedParticipantAsync(liveRoom.Id, host.Id, ParticipantStatus.Active);
        await _host.SeedParticipantAsync(liveRoom.Id, member.Id, ParticipantStatus.Active);

        var scheduledRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Scheduled, isPrivate: false);
        await _host.SeedParticipantAsync(scheduledRoom.Id, outsider.Id, ParticipantStatus.PendingApproval);

        var endedRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Ended, isPrivate: false);

        // State
        Assert.Equal(ErrorCodes.RoomNotLive, (await _host.WithRoomServiceAsync(s => s.GetRoomStateAsync(scheduledRoom.Id, host.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomNotMember, (await _host.WithRoomServiceAsync(s => s.GetRoomStateAsync(liveRoom.Id, outsider.Id))).ErrorCode);

        // Start
        Assert.Equal(ErrorCodes.RoomHostOnly, (await _host.WithRoomServiceAsync(s => s.StartScheduledRoomAsync(scheduledRoom.Id, outsider.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomAlreadyLive, (await _host.WithRoomServiceAsync(s => s.StartScheduledRoomAsync(liveRoom.Id, host.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomEnded, (await _host.WithRoomServiceAsync(s => s.StartScheduledRoomAsync(endedRoom.Id, host.Id))).ErrorCode);

        // Approve
        Assert.Equal(ErrorCodes.RoomHostOnly, (await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(liveRoom.Id, outsider.Id, member.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.JoinRequestNotFound, (await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(liveRoom.Id, outsider.Id, host.Id))).ErrorCode);
        await _host.SeedParticipantAsync(liveRoom.Id, outsider.Id, ParticipantStatus.Left);
        Assert.Equal(ErrorCodes.JoinRequestNotFound, (await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(liveRoom.Id, outsider.Id, host.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomNotLive, (await _host.WithRoomServiceAsync(s => s.ApproveUserAsync(scheduledRoom.Id, outsider.Id, host.Id))).ErrorCode);

        // End
        Assert.Equal(ErrorCodes.RoomHostOnly, (await _host.WithRoomServiceAsync(s => s.EndRoomAsync(liveRoom.Id, outsider.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomEnded, (await _host.WithRoomServiceAsync(s => s.EndRoomAsync(endedRoom.Id, host.Id))).ErrorCode);

        // ToggleReminder
        Assert.Equal(ErrorCodes.RoomAlreadyLive, (await _host.WithRoomServiceAsync(s => s.ToggleReminderAsync(liveRoom.Id, member.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomEnded, (await _host.WithRoomServiceAsync(s => s.ToggleReminderAsync(endedRoom.Id, member.Id))).ErrorCode);

        // ParticipantMbti
        Assert.Equal(ErrorCodes.RoomNotLive, (await _host.WithRoomServiceAsync(s => s.GetParticipantMbtiAsync(scheduledRoom.Id, host.Id, host.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomNotMember, (await _host.WithRoomServiceAsync(s => s.GetParticipantMbtiAsync(liveRoom.Id, member.Id, outsider.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomHostOnly, (await _host.WithRoomServiceAsync(s => s.GetParticipantMbtiAsync(liveRoom.Id, host.Id, member.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomNotMember, (await _host.WithRoomServiceAsync(s => s.GetParticipantMbtiAsync(liveRoom.Id, outsider.Id, host.Id))).ErrorCode);
    }

    // =========================================================================
    // RoomJoinRequestService, PrivateRoomServiceBase & RoomShareLinkService
    // =========================================================================

    [Fact]
    public async Task PrivateRoomServices_Failures_ReturnExactErrorCodes()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Coach");
        var outsider = await _host.CreateUserAsync(AppRoles.User, "Outsider", "User");
        var pendingCaller = await _host.CreateUserAsync(AppRoles.User, "Pending", "User", status: UserStatus.Pending);

        var livePrivate = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: true);
        var scheduledPrivate = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Scheduled, isPrivate: true);
        var endedPrivate = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Ended, isPrivate: true);

        // PrivateRoomServiceBase (missing / non-host)
        Assert.Equal(ErrorCodes.RoomNotFound, (await _host.WithShareLinkServiceAsync(s => s.GetShareLinkAsync(Guid.NewGuid(), host.Id, false))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomHostOnly, (await _host.WithShareLinkServiceAsync(s => s.GetShareLinkAsync(livePrivate.Id, outsider.Id, false))).ErrorCode);

        // RoomJoinRequestService
        Assert.Equal(ErrorCodes.RoomNotFound, (await _host.WithJoinRequestServiceAsync(s => s.RequestJoinAsync(Guid.NewGuid(), outsider.Id, null))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomNotFound, (await _host.WithJoinRequestServiceAsync(s => s.GetMyJoinStatusAsync(Guid.NewGuid(), outsider.Id))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomNotLive, (await _host.WithJoinRequestServiceAsync(s => s.RespondAsync(scheduledPrivate.Id, outsider.Id, true, host.Id, false))).ErrorCode);
        Assert.Equal(ErrorCodes.JoinRequestNotFound, (await _host.WithJoinRequestServiceAsync(s => s.RespondAsync(livePrivate.Id, outsider.Id, true, host.Id, false))).ErrorCode);
        Assert.Equal(ErrorCodes.RoomEnded, (await _host.WithJoinRequestServiceAsync(s => s.SetHostApprovalAsync(endedPrivate.Id, false, host.Id, false))).ErrorCode);

        // RoomShareLinkService
        Assert.Equal(ErrorCodes.RoomEnded, (await _host.WithShareLinkServiceAsync(s => s.RegenerateShareLinkAsync(endedPrivate.Id, host.Id, false))).ErrorCode);
        Assert.Equal(ErrorCodes.AccountNotActive, (await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(livePrivate.InviteToken!, pendingCaller.Id))).ErrorCode);
    }

    [Fact]
    public async Task RoomShareLinkService_ResolveByInviteToken_MalformedMissingNotPrivateAndCaseMismatched_AreIdentical()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Coach");
        var caller = await _host.CreateUserAsync(AppRoles.User, "Caller", "User");

        var privateRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: true);
        var publicRoom = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: false, leaveTokenNull: true);

        // Give the public room a well-formed token in DB to test the not-private guard explicitly.
        var publicToken = InviteCodeGenerator.Generate();
        using (var scope = _host.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Cocorra.DAL.Data.AppDbContext>();
            var entity = await db.Rooms.SingleAsync(r => r.Id == publicRoom.Id);
            entity.InviteToken = publicToken;
            await db.SaveChangesAsync();
        }

        var missingToken = InviteCodeGenerator.Generate();
        var caseFlippedToken = FlipAsciiCase(privateRoom.InviteToken!);

        var malformed = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync("bad!", caller.Id));
        var missing = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(missingToken, caller.Id));
        var notPrivate = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(publicToken, caller.Id));
        var caseMismatched = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(caseFlippedToken, caller.Id));

        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Equal(ErrorCodes.InviteNotFound, malformed.ErrorCode);

        var expected = (malformed.StatusCode, malformed.Message, malformed.ErrorCode);
        Assert.Equal(expected, (missing.StatusCode, missing.Message, missing.ErrorCode));
        Assert.Equal(expected, (notPrivate.StatusCode, notPrivate.Message, notPrivate.ErrorCode));
        Assert.Equal(expected, (caseMismatched.StatusCode, caseMismatched.Message, caseMismatched.ErrorCode));
    }

    // =========================================================================
    // RoomInviteService (including PassThroughFailure keeping ROOM_FULL)
    // =========================================================================

    [Fact]
    public async Task RoomInviteService_CreateResolveAcceptRevokeAndPassThroughFailure_ReturnExactErrorCodes()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Coach");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Guest", "User");

        var livePublic = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: false, totalCapacity: 1);
        await _host.SeedParticipantAsync(livePublic.Id, host.Id, ParticipantStatus.Active);

        var endedPublic = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Ended, isPrivate: false);
        var livePrivate = await _host.SeedRoomAsync(host.Id, status: RoomStatus.Live, isPrivate: true);

        using var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Cocorra.DAL.Data.AppDbContext>();
        var inviteRepo = new RoomInviteRepository(db);
        var roomRepo = new RoomRepository(db);
        var roomService = _host.CreateRoomServiceInScope(scope);
        var inviteSettings = Options.Create(new InviteSettings
        {
            PublicBaseUrl = "https://cocorra.test",
            MaxActivePerInviterPerRoom = 1,
            DefaultLifetimeHours = 24,
            MaxLifetimeHours = 48
        });
        var inviteService = new RoomInviteService(inviteRepo, roomRepo, roomService, Mock.Of<IEventTracker>(), inviteSettings);

        // CreateInvite failures
        Assert.Equal(ErrorCodes.RoomNotFound, (await inviteService.CreateInviteAsync(Guid.NewGuid(), host.Id, null)).ErrorCode);
        Assert.Equal(ErrorCodes.RoomEnded, (await inviteService.CreateInviteAsync(endedPublic.Id, host.Id, null)).ErrorCode);
        Assert.Equal(ErrorCodes.InviteNotAvailable, (await inviteService.CreateInviteAsync(livePrivate.Id, host.Id, null)).ErrorCode);

        var created = await inviteService.CreateInviteAsync(livePublic.Id, host.Id, null);
        Assert.True(created.Succeeded);
        var code = created.Data!.InviteCode;

        // Limit reached (MaxActivePerInviterPerRoom = 1)
        var overLimit = await inviteService.CreateInviteAsync(livePublic.Id, host.Id, null);
        Assert.Equal(ErrorCodes.InviteLimitReached, overLimit.ErrorCode);

        // Malformed vs missing -> identical INVITE_NOT_FOUND
        var resolveMalformed = await inviteService.ResolveInviteAsync("short");
        var resolveMissing = await inviteService.ResolveInviteAsync(InviteCodeGenerator.Generate());
        Assert.Equal(HttpStatusCode.NotFound, resolveMalformed.StatusCode);
        Assert.Equal(ErrorCodes.InviteNotFound, resolveMalformed.ErrorCode);
        Assert.Equal((resolveMalformed.StatusCode, resolveMalformed.Message, resolveMalformed.ErrorCode), (resolveMissing.StatusCode, resolveMissing.Message, resolveMissing.ErrorCode));

        // Own invite
        var ownAccept = await inviteService.AcceptInviteAsync(code, host.Id);
        Assert.Equal(ErrorCodes.InviteOwn, ownAccept.ErrorCode);

        // PassThroughFailure keeps ROOM_FULL and rolls back invite consumption
        var fullAccept = await inviteService.AcceptInviteAsync(code, guest.Id);
        Assert.Equal(HttpStatusCode.BadRequest, fullAccept.StatusCode);
        Assert.Equal(ErrorCodes.RoomFull, fullAccept.ErrorCode);
        var persistedInvite = await db.RoomInvites.AsNoTracking().SingleAsync(i => i.InviteCode == code);
        Assert.Equal(RoomInviteStatus.Active, persistedInvite.Status);

        // Revoked -> INVITE_REVOKED (410 Gone on resolve & accept & second revoke)
        var revokeOk = await inviteService.RevokeInviteAsync(code, host.Id, isAdmin: false);
        Assert.True(revokeOk.Succeeded);
        Assert.Equal(ErrorCodes.InviteRevoked, (await inviteService.ResolveInviteAsync(code)).ErrorCode);
        Assert.Equal(ErrorCodes.InviteRevoked, (await inviteService.AcceptInviteAsync(code, guest.Id)).ErrorCode);
        Assert.Equal(ErrorCodes.InviteRevoked, (await inviteService.RevokeInviteAsync(code, host.Id, isAdmin: false)).ErrorCode);

        // Seed expired and used invites directly to verify INVITE_EXPIRED and INVITE_USED
        var expiredCode = InviteCodeGenerator.Generate();
        var usedCode = InviteCodeGenerator.Generate();
        db.RoomInvites.AddRange(
            new RoomInvite { RoomId = livePublic.Id, InviterUserId = host.Id, InviteCode = expiredCode, Status = RoomInviteStatus.Active, ExpiresAt = DateTime.UtcNow.AddMinutes(-5), CreatedAt = DateTime.UtcNow.AddHours(-1) },
            new RoomInvite { RoomId = livePublic.Id, InviterUserId = host.Id, InviteCode = usedCode, Status = RoomInviteStatus.Used, ExpiresAt = DateTime.UtcNow.AddHours(5), CreatedAt = DateTime.UtcNow.AddMinutes(-10) });
        await db.SaveChangesAsync();

        Assert.Equal(ErrorCodes.InviteExpired, (await inviteService.ResolveInviteAsync(expiredCode)).ErrorCode);
        Assert.Equal(ErrorCodes.InviteExpired, (await inviteService.AcceptInviteAsync(expiredCode, guest.Id)).ErrorCode);
        Assert.Equal(ErrorCodes.InviteUsed, (await inviteService.ResolveInviteAsync(usedCode)).ErrorCode);
        Assert.Equal(ErrorCodes.InviteUsed, (await inviteService.AcceptInviteAsync(usedCode, guest.Id)).ErrorCode);
    }

    [Fact]
    public async Task RoomInviteService_ConcurrentConsumeConflict_ReturnsInviteUsed()
    {
        var inviteCode = InviteCodeGenerator.Generate();
        var roomId = Guid.NewGuid();
        var inviterId = Guid.NewGuid();
        var acceptorId = Guid.NewGuid();
        var invite = new RoomInvite
        {
            Id = Guid.NewGuid(),
            RoomId = roomId,
            InviterUserId = inviterId,
            InviteCode = inviteCode,
            Status = RoomInviteStatus.Active,
            ExpiresAt = DateTime.UtcNow.AddHours(4),
            CreatedAt = DateTime.UtcNow
        };

        var inviteRepoMock = new Mock<IRoomInviteRepository>();
        inviteRepoMock.Setup(r => r.GetByCodeAsync(inviteCode)).ReturnsAsync(invite);
        inviteRepoMock.Setup(r => r.TryConsumeAsync(invite.Id, acceptorId, It.IsAny<DateTime>())).ReturnsAsync(false);
        inviteRepoMock
            .Setup(r => r.ExecuteInTransactionAsync(It.IsAny<Func<Task<(bool Commit, Response<object> Result)>>>()))
            .Returns((Func<Task<(bool Commit, Response<object> Result)>> work) => work().ContinueWith(t => t.Result.Result));

        var roomRepoMock = new Mock<IRoomRepository>();
        roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(new Room { Id = roomId, HostId = inviterId, Status = RoomStatus.Live, IsPrivate = false });
        roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, acceptorId)).ReturnsAsync((RoomParticipant?)null);

        var service = new RoomInviteService(
            inviteRepoMock.Object,
            roomRepoMock.Object,
            Mock.Of<IRoomService>(),
            Mock.Of<IEventTracker>(),
            Options.Create(new InviteSettings { PublicBaseUrl = "https://cocorra.test" }));

        var result = await service.AcceptInviteAsync(inviteCode, acceptorId);

        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.Equal(ErrorCodes.InviteUsed, result.ErrorCode);
    }

    private static string FlipAsciiCase(string token)
    {
        var chars = token.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsLetter(chars[i]))
            {
                chars[i] = char.IsUpper(chars[i]) ? char.ToLowerInvariant(chars[i]) : char.ToUpperInvariant(chars[i]);
                return new string(chars);
            }
        }

        throw new InvalidOperationException("Token contained no ASCII letter to flip.");
    }
}
