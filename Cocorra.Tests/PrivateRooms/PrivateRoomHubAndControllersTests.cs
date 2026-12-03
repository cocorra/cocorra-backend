using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Controllers;
using Cocorra.API.EventHandlers;
using Cocorra.API.Hubs;
using Cocorra.BLL.Base;
using Cocorra.BLL.Events;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.DTOS.StaffActivityDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests.PrivateRooms;

public sealed class PrivateRoomHubAndControllersTests : IDisposable
{
    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Theory]
    [InlineData(ParticipantStatus.PendingApproval)]
    [InlineData(ParticipantStatus.Rejected)]
    [InlineData(ParticipantStatus.Kicked)]
    public async Task RoomHub_JoinRoom_BlockedParticipantStatus_ThrowsBeforeTokenGenerationAndNeverAddsToGroup(
        ParticipantStatus status)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var caller = await _host.CreateUserAsync(AppRoles.User, "Blocked", "Caller");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);
        await _host.SeedParticipantAsync(room.Id, caller.Id, status: status);

        var (scope, hub, groupsMock, _, callerProxyMock) = _host.CreateRoomHub(caller.Id, AppRoles.User);
        await using (scope)
        {
            await Assert.ThrowsAsync<HubException>(() => hub.JoinRoom(room.Id.ToString()));
        }

        _host.LiveKitServiceMock.Verify(
            l => l.GenerateToken(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);
        groupsMock.Verify(
            g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        callerProxyMock.Verify(
            p => p.SendCoreAsync("LiveKitToken", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(ParticipantStatus.PendingApproval)]
    [InlineData(ParticipantStatus.Rejected)]
    [InlineData(ParticipantStatus.Kicked)]
    [InlineData(ParticipantStatus.Left)]
    public async Task RoomHub_RaiseHandAndLowerHand_NonActiveStatus_ThrowsAndDoesNotModifyIsHandRaised(
        ParticipantStatus status)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var userForRaise = await _host.CreateUserAsync(AppRoles.User, "Raise", "Attempt");
        var userForLower = await _host.CreateUserAsync(AppRoles.User, "Lower", "Attempt");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);

        await _host.SeedParticipantAsync(room.Id, userForRaise.Id, status: status, isHandRaised: false);
        await _host.SeedParticipantAsync(room.Id, userForLower.Id, status: status, isHandRaised: true);

        var (raiseScope, raiseHub, _, raiseGroupProxy, _) = _host.CreateRoomHub(userForRaise.Id, AppRoles.User);
        await using (raiseScope)
        {
            var ex = await Assert.ThrowsAsync<HubException>(() => raiseHub.RaiseHand(room.Id.ToString()));
            Assert.Equal("You are not a member of this room.", ex.Message);
        }

        var (lowerScope, lowerHub, _, lowerGroupProxy, _) = _host.CreateRoomHub(userForLower.Id, AppRoles.User);
        await using (lowerScope)
        {
            var ex = await Assert.ThrowsAsync<HubException>(() => lowerHub.LowerHand(room.Id.ToString()));
            Assert.Equal("You are not a member of this room.", ex.Message);
        }

        Assert.False((await _host.ReadParticipantAsync(room.Id, userForRaise.Id))!.IsHandRaised);
        Assert.True((await _host.ReadParticipantAsync(room.Id, userForLower.Id))!.IsHandRaised);
        raiseGroupProxy.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
        lowerGroupProxy.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RoomHub_ApproveToStage_PendingApprovalTarget_ThrowsLeavesIsOnStageFalseAndWritesNoAudit()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var pending = await _host.CreateUserAsync(AppRoles.User, "Waiting", "User");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);
        await _host.SeedParticipantAsync(room.Id, pending.Id, status: ParticipantStatus.PendingApproval, isOnStage: false);

        var (scope, hub, _, groupProxy, _) = _host.CreateRoomHub(host.Id, AppRoles.Coach);
        await using (scope)
        {
            var ex = await Assert.ThrowsAsync<HubException>(() =>
                hub.ApproveToStage(room.Id.ToString(), pending.Id.ToString()));
            Assert.Equal("User not found in room.", ex.Message);
        }

        var persisted = await _host.ReadParticipantAsync(room.Id, pending.Id);
        Assert.False(persisted!.IsOnStage);
        Assert.Equal(ParticipantStatus.PendingApproval, persisted.Status);
        Assert.Empty(await _host.ReadAuditLogsAsync());
        groupProxy.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RoomEventHandlers_UserRequestedToJoinRoom_SendsJoinRequestReceivedToHostWithPayload()
    {
        var hostId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var captured = new List<(string Method, object?[] Args)>();

        var userProxy = new Mock<IClientProxy>();
        userProxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((method, args, _) => captured.Add((method, args)))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.User(hostId.ToString())).Returns(userProxy.Object);

        var hubContext = new Mock<IHubContext<RoomHub>>();
        hubContext.Setup(h => h.Clients).Returns(clients.Object);

        var handler = new RoomEventHandlers(hubContext.Object);
        await handler.Handle(
            new UserRequestedToJoinRoomEvent(hostId, userId, roomId)
            {
                UserName = "Nour Tarek",
                ProfilePicture = "https://api.cocorra.test/avatars/nour.png"
            },
            CancellationToken.None);

        var received = Assert.Single(captured, c => c.Method == "JoinRequestReceived");
        var payload = Assert.Single(received.Args);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        Assert.Equal(roomId, doc.RootElement.GetProperty("RoomId").GetGuid());
        Assert.Equal(userId, doc.RootElement.GetProperty("UserId").GetGuid());
        Assert.Equal("Nour Tarek", doc.RootElement.GetProperty("UserName").GetString());
        Assert.Equal("https://api.cocorra.test/avatars/nour.png", doc.RootElement.GetProperty("ProfilePicture").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RoomEventHandlers_JoinRequestResolved_SendsApprovedFlagToTargetUser(bool approved)
    {
        var targetUserId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var captured = new List<(string Method, object?[] Args)>();

        var userProxy = new Mock<IClientProxy>();
        userProxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((method, args, _) => captured.Add((method, args)))
            .Returns(Task.CompletedTask);

        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.User(targetUserId.ToString())).Returns(userProxy.Object);

        var hubContext = new Mock<IHubContext<RoomHub>>();
        hubContext.Setup(h => h.Clients).Returns(clients.Object);

        var handler = new RoomEventHandlers(hubContext.Object);
        await handler.Handle(new JoinRequestResolvedEvent(targetUserId, roomId, approved), CancellationToken.None);

        var resolved = Assert.Single(captured, c => c.Method == "JoinRequestResolved");
        var payload = Assert.Single(resolved.Args);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        Assert.Equal(roomId, doc.RootElement.GetProperty("RoomId").GetGuid());
        Assert.Equal(approved, doc.RootElement.GetProperty("Approved").GetBoolean());
    }

    [Fact]
    public async Task RoomsController_Join_MapsForbiddenTo403OtherFailuresTo400AndForwardsTokenAndNullBody()
    {
        var roomServiceMock = new Mock<IRoomService>();
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var controller = CreateRoomsController(roomServiceMock.Object, userId);

        var forbiddenResponse = new Response<JoinRoomResultDto>
        {
            Succeeded = false,
            StatusCode = HttpStatusCode.Forbidden,
            Message = "This room is private. Join using the invite link."
        };
        roomServiceMock.Setup(s => s.JoinRoomAsync(roomId, userId, null)).ReturnsAsync(forbiddenResponse);

        var forbiddenResult = await controller.Join(roomId, null);
        var forbiddenObj = Assert.IsType<ObjectResult>(forbiddenResult);
        Assert.Equal(StatusCodes.Status403Forbidden, forbiddenObj.StatusCode);
        Assert.Same(forbiddenResponse, forbiddenObj.Value);

        var notFoundResponse = new Response<JoinRoomResultDto>
        {
            Succeeded = false,
            StatusCode = HttpStatusCode.NotFound,
            Message = "Room not found."
        };
        roomServiceMock.Setup(s => s.JoinRoomAsync(roomId, userId, "tok-123")).ReturnsAsync(notFoundResponse);

        var notFoundResult = await controller.Join(roomId, new JoinRoomRequestDto { InviteToken = "tok-123" });
        var badRequest = Assert.IsType<BadRequestObjectResult>(notFoundResult);
        Assert.Same(notFoundResponse, badRequest.Value);

        var conflictResponse = new Response<JoinRoomResultDto>
        {
            Succeeded = false,
            StatusCode = HttpStatusCode.Conflict,
            Message = "Conflict."
        };
        roomServiceMock.Setup(s => s.JoinRoomAsync(roomId, userId, "tok-409")).ReturnsAsync(conflictResponse);

        var conflictResult = await controller.Join(roomId, new JoinRoomRequestDto { InviteToken = "tok-409" });
        Assert.IsType<BadRequestObjectResult>(conflictResult);

        roomServiceMock.Verify(s => s.JoinRoomAsync(roomId, userId, null), Times.Once);
        roomServiceMock.Verify(s => s.JoinRoomAsync(roomId, userId, "tok-123"), Times.Once);
        roomServiceMock.Verify(s => s.JoinRoomAsync(roomId, userId, "tok-409"), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task RoomsController_AdminHistoryAndFeed_ForwardIsPrivateFilter(bool? isPrivate)
    {
        var roomServiceMock = new Mock<IRoomService>();
        var captured = new List<AdminRoomListQuery>();
        roomServiceMock
            .Setup(s => s.GetAdminRoomsAsync(It.IsAny<AdminRoomListQuery>()))
            .Callback<AdminRoomListQuery>(q => captured.Add(q))
            .ReturnsAsync(new PagedResponse<RoomSummaryDto>(Array.Empty<RoomSummaryDto>(), 0, 1, 20));

        var controller = CreateRoomsController(roomServiceMock.Object, Guid.NewGuid());

        var historyResult = await controller.GetRoomHistory(isPrivate: isPrivate);
        var feedResult = await controller.GetAdminRoomsFeed(isPrivate: isPrivate);

        Assert.Equal(200, Assert.IsType<ObjectResult>(historyResult).StatusCode);
        Assert.Equal(200, Assert.IsType<ObjectResult>(feedResult).StatusCode);
        Assert.Equal(2, captured.Count);
        Assert.Equal(AdminRoomScope.Ended, captured[0].Scope);
        Assert.Equal(isPrivate, captured[0].IsPrivate);
        Assert.Equal(AdminRoomScope.Active, captured[1].Scope);
        Assert.Equal(isPrivate, captured[1].IsPrivate);
    }

    [Theory]
    [InlineData(AppRoles.Admin, true)]
    [InlineData(AppRoles.Moderator, false)]
    [InlineData(AppRoles.Coach, false)]
    [InlineData(AppRoles.User, false)]
    public async Task PrivateRoomsController_ForwardsAdminFlagNullBodyAndStatusCodes(string role, bool expectedIsAdmin)
    {
        var shareLinkMock = new Mock<IRoomShareLinkService>();
        var suggestionMock = new Mock<IRoomCreationSuggestionService>();
        var joinRequestMock = new Mock<IRoomJoinRequestService>();
        var userId = Guid.NewGuid();
        var roomId = Guid.NewGuid();

        shareLinkMock
            .Setup(s => s.GetShareLinkAsync(roomId, userId, expectedIsAdmin))
            .ReturnsAsync(new Response<RoomShareLinkDto>
            {
                Succeeded = expectedIsAdmin,
                StatusCode = expectedIsAdmin ? HttpStatusCode.OK : HttpStatusCode.Forbidden
            });

        joinRequestMock
            .Setup(s => s.RequestJoinAsync(roomId, userId, null))
            .ReturnsAsync(new Response<JoinRoomResultDto>
            {
                Succeeded = false,
                StatusCode = HttpStatusCode.Forbidden
            });

        var controller = new PrivateRoomsController(
            shareLinkMock.Object,
            suggestionMock.Object,
            joinRequestMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                        new Claim(ClaimTypes.Role, role)
                    }, "TestAuth"))
                }
            }
        };

        var shareResult = Assert.IsType<ObjectResult>(await controller.GetShareLink(roomId));
        Assert.Equal(expectedIsAdmin ? 200 : 403, shareResult.StatusCode);

        var joinResult = Assert.IsType<ObjectResult>(await controller.RequestJoin(roomId, dto: null));
        Assert.Equal(403, joinResult.StatusCode);

        shareLinkMock.Verify(s => s.GetShareLinkAsync(roomId, userId, expectedIsAdmin), Times.Once);
        joinRequestMock.Verify(s => s.RequestJoinAsync(roomId, userId, null), Times.Once);
    }

    [Theory]
    [InlineData(AuditActions.RoomShareLinkRegenerated)]
    [InlineData(AuditActions.RoomJoinRequestRejected)]
    [InlineData(AuditActions.RoomHostApprovalChanged)]
    public async Task StaffActivity_PrivateRoomModerationAuditAction_IncrementsRoomModerationActions(string auditAction)
    {
        var staff = await _host.CreateUserAsync(AppRoles.Moderator, "Mod", "Activity");

        await _host.WithDbAsync(async db =>
        {
            db.AuditLogs.Add(new AuditLog
            {
                ActorUserId = staff.Id,
                Action = auditAction,
                Category = AuditCategories.Room,
                EntityType = AuditEntityTypes.Room,
                EntityId = Guid.NewGuid().ToString(),
                OccurredAtUtc = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc)
            });
            await db.SaveChangesAsync();
        });

        var result = await _host.WithStaffActivityServiceAsync(
            s => s.GetStaffActivityAsync(staff.Id, new StaffActivityQueryDto { ActionType = auditAction }));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, result.Data!.Summary.RoomModerationActions);
        Assert.Equal(1, result.Data.Summary.TotalActions);
        Assert.Equal(auditAction, Assert.Single(result.Data.Items).Action);
    }

    [Fact]
    public async Task StaffActivity_AllThreePrivateRoomModerationActions_SumIntoRoomModerationActions()
    {
        var staff = await _host.CreateUserAsync(AppRoles.Coach, "Coach", "Activity");
        var t0 = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

        await _host.WithDbAsync(async db =>
        {
            db.AuditLogs.AddRange(
                new AuditLog { ActorUserId = staff.Id, Action = AuditActions.RoomShareLinkRegenerated, Category = AuditCategories.Room, OccurredAtUtc = t0 },
                new AuditLog { ActorUserId = staff.Id, Action = AuditActions.RoomJoinRequestRejected, Category = AuditCategories.Room, OccurredAtUtc = t0.AddMinutes(1) },
                new AuditLog { ActorUserId = staff.Id, Action = AuditActions.RoomHostApprovalChanged, Category = AuditCategories.Room, FromState = "On", ToState = "Off", OccurredAtUtc = t0.AddMinutes(2) });
            await db.SaveChangesAsync();
        });

        var result = await _host.WithStaffActivityServiceAsync(
            s => s.GetStaffActivityAsync(staff.Id, new StaffActivityQueryDto { Category = AuditCategories.Room }));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(3, result.Data!.Summary.RoomModerationActions);
        Assert.Equal(3, result.Data.Summary.TotalActions);
        Assert.Equal(3, result.Data.TotalCount);
    }

    private static RoomsController CreateRoomsController(IRoomService roomService, Guid userId)
    {
        var controller = new RoomsController(
            roomService,
            Mock.Of<ILiveKitService>(),
            Options.Create(new LiveKitSettings
            {
                ServerUrl = "wss://test.livekit.dev",
                ApiKey = "key",
                ApiSecret = "secret"
            }));

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId.ToString())
                }, "TestAuth"))
            }
        };

        return controller;
    }
}
