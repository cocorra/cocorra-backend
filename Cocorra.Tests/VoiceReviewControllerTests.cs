using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.API.Controllers;
using Cocorra.API.Hubs;
using Cocorra.API.Services;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.VoiceReviewService;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS;
using Cocorra.DAL.DTOS.StorageDto;
using Cocorra.DAL.DTOS.VoiceReviewDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class VoiceReviewControllerTests
{
    private readonly Mock<IVoiceReviewService> _voiceReviewServiceMock = new();
    private readonly Mock<IStaffConnectionRevoker> _revokerMock = new();
    private readonly Mock<IRealTimeNotifier> _realTimeNotifierMock = new();

    private VoiceReviewController CreateController(Guid? reviewerId = null, IRealTimeNotifier? realTimeNotifier = null, params string[] roles)
    {
        var effectiveRoles = roles.Length > 0 ? roles : new[] { AppRoles.RecordReviewer };
        var claims = reviewerId.HasValue
            ? new[] { new Claim(ClaimTypes.NameIdentifier, reviewerId.Value.ToString()) }
                .Concat(effectiveRoles.Select(role => new Claim(ClaimTypes.Role, role)))
                .ToArray()
            : Array.Empty<Claim>();

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, reviewerId.HasValue ? "TestAuth" : null));
        return new VoiceReviewController(
            _voiceReviewServiceMock.Object,
            _revokerMock.Object,
            realTimeNotifier ?? _realTimeNotifierMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal }
            }
        };
    }

    [Fact]
    public void Controller_HasAdminOrRecordReviewerPolicyAndExpectedRoutes()
    {
        var controllerType = typeof(VoiceReviewController);
        Assert.Empty(controllerType.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));

        var authAttrs = controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
        var auth = Assert.Single(authAttrs);
        Assert.Equal(AuthPolicies.AdminOrRecordReviewer, auth.Policy);
        Assert.True(string.IsNullOrEmpty(auth.Roles));

        Assert.Equal(
            Router.AdminRouting.VoiceReviewsPending,
            controllerType.GetMethod(nameof(VoiceReviewController.GetPending))!.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Equal(
            Router.AdminRouting.VoiceReviewVoiceUrl,
            controllerType.GetMethod(nameof(VoiceReviewController.GetVoiceUrl))!.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Equal(
            Router.AdminRouting.VoiceReviewDecision,
            controllerType.GetMethod(nameof(VoiceReviewController.Decide))!.GetCustomAttribute<HttpPostAttribute>()!.Template);
    }

    [Fact]
    public async Task GetPending_ClampsPaginationAndReturnsServiceStatus()
    {
        var response = new PagedResponse<VoiceReviewItemDto>(
            new List<VoiceReviewItemDto>(),
            totalCount: 0,
            currentPage: 1,
            pageSize: 50);

        _voiceReviewServiceMock.Setup(s => s.GetPendingAsync(1, 50)).ReturnsAsync(response);

        var controller = CreateController(Guid.NewGuid());
        var result = await controller.GetPending(pageNumber: 0, pageSize: 200);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
        Assert.Same(response, obj.Value);
        _voiceReviewServiceMock.Verify(s => s.GetPendingAsync(1, 50), Times.Once);
    }

    [Fact]
    public async Task GetVoiceUrl_PropagatesServiceStatusCode()
    {
        var response = new Response<PrivateFileUrlDto>
        {
            Succeeded = false,
            StatusCode = HttpStatusCode.NotFound,
            Message = "Voice review item not found or expired."
        };
        _voiceReviewServiceMock.Setup(s => s.GetVoiceUrlAsync("bad-ref")).ReturnsAsync(response);

        var controller = CreateController(Guid.NewGuid());
        var result = await controller.GetVoiceUrl("bad-ref");

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(404, obj.StatusCode);
        Assert.Same(response, obj.Value);
    }

    [Theory]
    [InlineData(new[] { AppRoles.RecordReviewer }, false, HttpStatusCode.Forbidden, 403)]
    [InlineData(new[] { AppRoles.RecordReviewer, AppRoles.Moderator }, false, HttpStatusCode.Forbidden, 403)]
    [InlineData(new[] { AppRoles.Admin }, true, HttpStatusCode.OK, 200)]
    [InlineData(new[] { AppRoles.Admin, AppRoles.RecordReviewer }, true, HttpStatusCode.OK, 200)]
    public async Task GetPending_WithAdminOnlyFilters_PassesCallerIsAdminAndPropagatesStatusCode(
        string[] roles,
        bool expectedCallerIsAdmin,
        HttpStatusCode serviceStatus,
        int expectedHttpStatus)
    {
        var filterVariants = new[]
        {
            new AccountFilters { Search = "SecretFirst" },
            new AccountFilters { Status = UserStatus.ReRecord }
        };

        var controller = CreateController(Guid.NewGuid(), roles: roles);

        foreach (var filters in filterVariants)
        {
            var response = new PagedResponse<VoiceReviewItemDto>
            {
                Succeeded = serviceStatus == HttpStatusCode.OK,
                StatusCode = serviceStatus,
                ErrorCode = serviceStatus == HttpStatusCode.Forbidden ? ErrorCodes.Forbidden : null,
                Data = Array.Empty<VoiceReviewItemDto>(),
                CurrentPage = 1,
                PageSize = 20
            };

            _voiceReviewServiceMock
                .Setup(s => s.GetPendingAsync(1, 20, filters, expectedCallerIsAdmin))
                .ReturnsAsync(response);

            var result = await controller.GetPending(1, 20, filters);

            var obj = Assert.IsType<ObjectResult>(result);
            Assert.Equal(expectedHttpStatus, obj.StatusCode);
            Assert.Same(response, obj.Value);
            _voiceReviewServiceMock.Verify(
                s => s.GetPendingAsync(1, 20, filters, expectedCallerIsAdmin),
                Times.Once);
        }
    }

    [Theory]
    [InlineData(new[] { AppRoles.RecordReviewer }, false)]
    [InlineData(new[] { AppRoles.Admin }, true)]
    public async Task GetPending_WithoutFilters_PassesCallerIsAdminAccurately(
        string[] roles,
        bool expectedCallerIsAdmin)
    {
        var response = new PagedResponse<VoiceReviewItemDto>(
            new List<VoiceReviewItemDto>(),
            totalCount: 0,
            currentPage: 1,
            pageSize: 20);

        _voiceReviewServiceMock
            .Setup(s => s.GetPendingAsync(1, 20, null, expectedCallerIsAdmin))
            .ReturnsAsync(response);

        var controller = CreateController(Guid.NewGuid(), roles: roles);
        var result = await controller.GetPending(1, 20, null);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
        _voiceReviewServiceMock.Verify(
            s => s.GetPendingAsync(1, 20, null, expectedCallerIsAdmin),
            Times.Once);
    }

    [Fact]
    public async Task GetVoiceUrl_StaleConflict409_PropagatesConflictStatusCode()
    {
        var response = new Response<PrivateFileUrlDto>
        {
            Succeeded = false,
            StatusCode = HttpStatusCode.Conflict,
            ErrorCode = ErrorCodes.Conflict,
            Message = "This voice review item is no longer pending or its recording has changed."
        };
        _voiceReviewServiceMock.Setup(s => s.GetVoiceUrlAsync("stale-ref")).ReturnsAsync(response);

        var controller = CreateController(Guid.NewGuid());
        var result = await controller.GetVoiceUrl("stale-ref");

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(409, obj.StatusCode);
        Assert.Same(response, obj.Value);
    }

    [Fact]
    public async Task Decide_RejectedWithRevokedUserId_CallsForceDisconnectOnceAndNeverExposesRevokedUserId()
    {
        var reviewerId = Guid.NewGuid();
        var revokedUserId = Guid.NewGuid();
        var dto = new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Audio mismatch" };

        var serviceResponse = VoiceReviewDecisionResponse.From(
            new Response<string>
            {
                Succeeded = true,
                StatusCode = HttpStatusCode.OK,
                Data = "Voice review decision 'Rejected' applied."
            },
            revokedUserId: revokedUserId);

        _voiceReviewServiceMock
            .Setup(s => s.DecideAsync("opaque-ref", dto, reviewerId))
            .ReturnsAsync(serviceResponse);

        var controller = CreateController(reviewerId);
        var result = await controller.Decide("opaque-ref", dto);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Same(serviceResponse, ok.Value);
        _realTimeNotifierMock.Verify(
            n => n.ForceDisconnectAsync(revokedUserId, SessionTerminationReasons.AccountRejected),
            Times.Once);
        _realTimeNotifierMock.Verify(
            n => n.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()),
            Times.Never);
        _revokerMock.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);

        var serialized = JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(revokedUserId.ToString(), serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(revokedUserId.ToString("N"), serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("revokedUserId", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(UserStatus.Active, false)]
    [InlineData(UserStatus.ReRecord, false)]
    [InlineData(UserStatus.Active, true)]
    [InlineData(UserStatus.ReRecord, true)]
    public async Task Decide_ActiveOrReRecord_NeverCallsForceDisconnectAndKeepsStaffRevokerBehavior(
        UserStatus decision,
        bool hasRevokedUserId)
    {
        var reviewerId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var dto = new VoiceReviewDecisionDto { Decision = decision, Reason = decision == UserStatus.ReRecord ? "Audio unclear" : null };

        var serviceResponse = VoiceReviewDecisionResponse.From(
            new Response<string>
            {
                Succeeded = true,
                StatusCode = HttpStatusCode.OK,
                Data = $"Voice review decision '{decision}' applied."
            },
            revokedUserId: hasRevokedUserId ? targetId : null);

        _voiceReviewServiceMock
            .Setup(s => s.DecideAsync("opaque-ref", dto, reviewerId))
            .ReturnsAsync(serviceResponse);

        var controller = CreateController(reviewerId);
        var result = await controller.Decide("opaque-ref", dto);

        Assert.IsType<OkObjectResult>(result);
        _realTimeNotifierMock.Verify(n => n.ForceDisconnectAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        _realTimeNotifierMock.Verify(
            n => n.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()),
            Times.Never);
        _revokerMock.Verify(
            r => r.RevokeAsync(targetId),
            hasRevokedUserId ? Times.Once : Times.Never);
    }

    [Fact]
    public async Task Decide_RejectedWithRealSignalRNotifier_EndsLiveConnectionsOnce()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        using var db = new AppDbContext(dbOptions);
        db.Database.EnsureCreated();

        var reviewerId = Guid.NewGuid();
        var rejectedUserId = Guid.NewGuid();
        var hubContextMock = new Mock<IHubContext<RoomHub>>();
        var clientsMock = new Mock<IHubClients>();
        var userProxyMock = new Mock<IClientProxy>();
        hubContextMock.Setup(h => h.Clients).Returns(clientsMock.Object);
        clientsMock.Setup(c => c.User(rejectedUserId.ToString())).Returns(userProxyMock.Object);

        var liveKitMock = new Mock<ILiveKitService>();
        var realNotifier = new SignalRNotifier(hubContextMock.Object, _revokerMock.Object, db, liveKitMock.Object);
        var controller = CreateController(reviewerId, realNotifier);

        var dto = new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Rejected sample" };
        _voiceReviewServiceMock
            .Setup(s => s.DecideAsync("opaque-ref", dto, reviewerId))
            .ReturnsAsync(VoiceReviewDecisionResponse.From(
                new Response<string> { Succeeded = true, StatusCode = HttpStatusCode.OK, Data = "ok" },
                revokedUserId: rejectedUserId));

        var conn = new Mock<HubCallerContext>();
        conn.SetupGet(c => c.ConnectionId).Returns($"vr-{Guid.NewGuid():N}");
        conn.SetupGet(c => c.UserIdentifier).Returns(rejectedUserId.ToString());
        UserConnectionRegistry.Track(conn.Object);

        var result = await controller.Decide("opaque-ref", dto);

        Assert.IsType<OkObjectResult>(result);
        userProxyMock.Verify(p => p.SendCoreAsync("ForceDisconnect", It.Is<object?[]>(a => a.Length == 1), default), Times.Once);
        _revokerMock.Verify(r => r.RevokeAsync(rejectedUserId), Times.Once);
        conn.Verify(c => c.Abort(), Times.Once);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 400)]
    [InlineData(HttpStatusCode.Forbidden, 403)]
    [InlineData(HttpStatusCode.NotFound, 404)]
    [InlineData(HttpStatusCode.Conflict, 409)]
    public async Task Decide_FailedServiceResult_PropagatesStatusCodeAndNeverCallsRevokerOrNotifier(HttpStatusCode statusCode, int expectedCode)
    {
        var reviewerId = Guid.NewGuid();
        var dto = new VoiceReviewDecisionDto { Decision = UserStatus.Rejected, Reason = "Duplicate decision" };

        var serviceResponse = VoiceReviewDecisionResponse.From(
            new Response<string>
            {
                Succeeded = false,
                StatusCode = statusCode,
                Message = "Refused"
            },
            revokedUserId: Guid.NewGuid());

        _voiceReviewServiceMock
            .Setup(s => s.DecideAsync("opaque-ref", dto, reviewerId))
            .ReturnsAsync(serviceResponse);

        var controller = CreateController(reviewerId);
        var result = await controller.Decide("opaque-ref", dto);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(expectedCode, obj.StatusCode);
        _revokerMock.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
        _realTimeNotifierMock.Verify(n => n.ForceDisconnectAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        _realTimeNotifierMock.Verify(
            n => n.ForceLogoutAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DateTimeOffset?>()),
            Times.Never);
    }

    [Fact]
    public async Task Decide_MissingActorIdentity_ReturnsBadRequestWithoutCallingServiceOrRevoker()
    {
        var controller = CreateController(reviewerId: null);
        var result = await controller.Decide("opaque-ref", new VoiceReviewDecisionDto { Decision = UserStatus.Active });

        Assert.IsType<BadRequestObjectResult>(result);
        _voiceReviewServiceMock.Verify(
            s => s.DecideAsync(It.IsAny<string>(), It.IsAny<VoiceReviewDecisionDto>(), It.IsAny<Guid>()),
            Times.Never);
        _revokerMock.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
    }
}
