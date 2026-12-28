using System.Net;
using System.Reflection;
using Cocorra.API.Authorization;
using Cocorra.API.Filters;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using System.Security.Claims;
using Xunit;

namespace Cocorra.Tests;

public class RoomsControllerTests
{
    private readonly Mock<IRoomService> _roomServiceMock = new();
    private readonly Mock<ILiveKitService> _liveKitServiceMock = new();
    private readonly LiveKitSettings _liveKitSettings = new()
    {
        ServerUrl = "wss://test.livekit.dev",
        ApiKey = "testkey",
        ApiSecret = "testsecret"
    };

    private Cocorra.API.Controllers.RoomsController CreateController(Guid? userId = null)
    {
        var controller = new Cocorra.API.Controllers.RoomsController(
            _roomServiceMock.Object,
            _liveKitServiceMock.Object,
            Options.Create(_liveKitSettings)
        );

        // Set up a fake authenticated user
        var uid = userId ?? Guid.NewGuid();
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, uid.ToString()),
            new("VerificationStatus", "Active")
        };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        var principal = new ClaimsPrincipal(identity);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };

        return controller;
    }

    // ===================================================================
    // Create Endpoint Tests
    // ===================================================================

    [Fact]
    public async Task Create_Success_ReturnsOk()
    {
        var hostId = Guid.NewGuid();
        var dto = new CreateRoomDto { RoomTitle = "New Room" };
        var serviceResponse = new Response<Guid>
        {
            Succeeded = true,
            StatusCode = System.Net.HttpStatusCode.OK,
            Data = Guid.NewGuid()
        };

        _roomServiceMock.Setup(s => s.CreateRoomAsync(dto, hostId, null)).ReturnsAsync(serviceResponse);

        var controller = CreateController(hostId);
        var result = await controller.Create(dto, null);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(serviceResponse, ok.Value);
    }

    // ===================================================================
    // Join Endpoint Tests
    // ===================================================================

    [Fact]
    public async Task Join_Success_ReturnsOkWithToken()
    {
        // Arrange
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        _roomServiceMock
            .Setup(s => s.JoinRoomAsync(roomId, userId, null))
            .ReturnsAsync(new Response<JoinRoomResultDto>
            {
                Succeeded = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Data = new JoinRoomResultDto
                {
                    LiveKitToken = "jwt-token-here",
                    LiveKitServerUrl = "wss://test.livekit.dev"
                }
            });

        var controller = CreateController(userId);

        // Act
        var result = await controller.Join(roomId);

        // Assert
        var ok = Assert.IsType<OkObjectResult>(result);
        var response = ok.Value as Response<JoinRoomResultDto>;
        Assert.NotNull(response);
        Assert.True(response!.Succeeded);
        Assert.Equal("jwt-token-here", response.Data!.LiveKitToken);
    }

    [Fact]
    public async Task Join_RoomNotFound_ReturnsBadRequest()
    {
        // Arrange
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        _roomServiceMock
            .Setup(s => s.JoinRoomAsync(roomId, userId, null))
            .ReturnsAsync(new Response<JoinRoomResultDto>
            {
                Succeeded = false,
                StatusCode = System.Net.HttpStatusCode.NotFound,
                Message = "Room not found."
            });

        var controller = CreateController(userId);

        // Act
        var result = await controller.Join(roomId);

        // Assert
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var response = badRequest.Value as Response<JoinRoomResultDto>;
        Assert.NotNull(response);
        Assert.False(response!.Succeeded);
    }

    // ===================================================================
    // Approve Endpoint Tests
    // ===================================================================

    [Fact]
    public async Task Approve_Success_ReturnsOk()
    {
        var hostId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var serviceResponse = new Response<bool>
        {
            Succeeded = true,
            StatusCode = System.Net.HttpStatusCode.OK,
            Data = true
        };

        _roomServiceMock.Setup(s => s.ApproveUserAsync(roomId, targetUserId, hostId)).ReturnsAsync(serviceResponse);

        var controller = CreateController(hostId);
        var result = await controller.Approve(roomId, targetUserId);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(serviceResponse, ok.Value);
    }

    // ===================================================================
    // GetRoomState Endpoint Tests
    // ===================================================================

    [Fact]
    public async Task GetRoomState_Success_ReturnsOkWithToken()
    {
        // Arrange
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        _roomServiceMock
            .Setup(s => s.GetRoomStateAsync(roomId, userId))
            .ReturnsAsync(new Response<RoomStateDto>
            {
                Succeeded = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Data = new RoomStateDto
                {
                    RoomId = roomId,
                    RoomTitle = "Test Room",
                    HostId = Guid.NewGuid(),
                    Category = RoomCategory.Others,
                    CategoryName = "Education",
                    LiveKitToken = "state-token",
                    LiveKitServerUrl = "wss://test.livekit.dev"
                }
            });

        var controller = CreateController(userId);

        // Act
        var result = await controller.GetRoomState(roomId);

        // Assert
        var ok = Assert.IsType<OkObjectResult>(result);
        var response = ok.Value as Response<RoomStateDto>;
        Assert.NotNull(response);
        Assert.Equal("state-token", response!.Data!.LiveKitToken);
    }

    // ===================================================================
    // Feed & Reminders Tests
    // ===================================================================

    [Fact]
    public async Task GetRoomsFeed_ReturnsOk()
    {
        var userId = Guid.NewGuid();
        var feedItems = new List<RoomSummaryDto>();
        var serviceResponse = new Response<IEnumerable<RoomSummaryDto>>
        {
            Succeeded = true,
            StatusCode = System.Net.HttpStatusCode.OK,
            Data = feedItems
        };

        _roomServiceMock.Setup(s => s.GetRoomsFeedAsync(userId, null, 1, 20, null)).ReturnsAsync(serviceResponse);

        var controller = CreateController(userId);
        var result = await controller.GetRoomsFeed(null, 1, 20);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
    }

    [Fact]
    public async Task ToggleReminder_ReturnsOk()
    {
        var userId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var serviceResponse = new Response<string>
        {
            Succeeded = true,
            StatusCode = System.Net.HttpStatusCode.OK,
            Data = "Reminder toggled"
        };

        _roomServiceMock.Setup(s => s.ToggleReminderAsync(roomId, userId)).ReturnsAsync(serviceResponse);

        var controller = CreateController(userId);
        var result = await controller.ToggleReminder(roomId);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
    }

    [Fact]
    public async Task StartScheduledRoom_ReturnsOk()
    {
        var hostId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var serviceResponse = new Response<string>
        {
            Succeeded = true,
            StatusCode = System.Net.HttpStatusCode.OK,
            Data = "Room started"
        };

        _roomServiceMock.Setup(s => s.StartScheduledRoomAsync(roomId, hostId)).ReturnsAsync(serviceResponse);

        var controller = CreateController(hostId);
        var result = await controller.StartScheduledRoom(roomId);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
    }

    // ===================================================================
    // GetLiveKitToken Endpoint Tests
    // ===================================================================

    [Fact]
    public async Task GetLiveKitToken_ValidParticipant_ReturnsToken()
    {
        // Arrange
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        _roomServiceMock
            .Setup(s => s.GetRoomStateAsync(roomId, userId))
            .ReturnsAsync(new Response<RoomStateDto>
            {
                Succeeded = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Data = new RoomStateDto
                {
                    RoomId = roomId,
                    LiveKitToken = "fresh-token",
                    LiveKitServerUrl = "wss://test.livekit.dev"
                }
            });

        var controller = CreateController(userId);

        // Act
        var result = await controller.GetLiveKitToken(roomId);

        // Assert
        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value);

        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("fresh-token", json);
        Assert.Contains("wss://test.livekit.dev", json);
        Assert.Contains("IceServers", json);
    }

    [Fact]
    public async Task GetLiveKitToken_NotParticipant_ReturnsError()
    {
        // Arrange
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        _roomServiceMock
            .Setup(s => s.GetRoomStateAsync(roomId, userId))
            .ReturnsAsync(new Response<RoomStateDto>
            {
                Succeeded = false,
                StatusCode = System.Net.HttpStatusCode.BadRequest,
                Message = "You are not an active member of this room."
            });

        var controller = CreateController(userId);

        // Act
        var result = await controller.GetLiveKitToken(roomId);

        // Assert
        var statusResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(400, statusResult.StatusCode);
    }

    // ===================================================================
    // EndRoom Endpoint Tests
    // ===================================================================

    [Fact]
    public async Task EndRoom_Success_ReturnsOk()
    {
        // Arrange
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();

        _roomServiceMock
            .Setup(s => s.EndRoomAsync(roomId, hostId))
            .ReturnsAsync(new Response<string>
            {
                Succeeded = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Data = "Room has been ended successfully."
            });

        var controller = CreateController(hostId);

        // Act
        var result = await controller.EndRoom(roomId);

        // Assert
        var statusResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, statusResult.StatusCode);
    }

    [Fact]
    public async Task GetRoomHistory_ReturnsOk()
    {
        var serviceResponse = new PagedResponse<RoomSummaryDto>(
            new List<RoomSummaryDto>(),
            totalCount: 0,
            currentPage: 1,
            pageSize: 20);
        AdminRoomListQuery? captured = null;

        _roomServiceMock
            .Setup(s => s.GetAdminRoomsAsync(It.IsAny<AdminRoomListQuery>()))
            .Callback<AdminRoomListQuery>(q => captured = q)
            .ReturnsAsync(serviceResponse);

        var controller = CreateController();
        var result = await controller.GetRoomHistory();

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
        Assert.Same(serviceResponse, obj.Value);
        Assert.NotNull(captured);
        Assert.Equal(AdminRoomScope.Ended, captured!.Scope);
        Assert.Null(captured.Search);
        Assert.Null(captured.Category);
        Assert.Null(captured.HostId);
        Assert.Null(captured.From);
        Assert.Null(captured.To);
        Assert.Null(captured.HasFeedback);
        Assert.Equal(AdminRoomSortField.Date, captured.SortBy);
        Assert.Equal(SortDirection.Desc, captured.SortDir);
        Assert.Equal(1, captured.PageNumber);
        Assert.Equal(20, captured.PageSize);
    }

    [Fact]
    public async Task GetAdminRoomsFeed_DefaultParameters_PassesActiveScopeStatusAscAndReturnsOk()
    {
        var serviceResponse = new PagedResponse<RoomSummaryDto>(
            new List<RoomSummaryDto>(),
            totalCount: 0,
            currentPage: 1,
            pageSize: 20);
        AdminRoomListQuery? captured = null;

        _roomServiceMock
            .Setup(s => s.GetAdminRoomsAsync(It.IsAny<AdminRoomListQuery>()))
            .Callback<AdminRoomListQuery>(q => captured = q)
            .ReturnsAsync(serviceResponse);

        var controller = CreateController();
        var result = await controller.GetAdminRoomsFeed();

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
        Assert.Same(serviceResponse, obj.Value);
        Assert.NotNull(captured);
        Assert.Equal(AdminRoomScope.Active, captured!.Scope);
        Assert.Null(captured.Search);
        Assert.Null(captured.Category);
        Assert.Null(captured.HostId);
        Assert.Null(captured.From);
        Assert.Null(captured.To);
        Assert.Null(captured.HasFeedback);
        Assert.Equal(AdminRoomSortField.Status, captured.SortBy);
        Assert.Equal(SortDirection.Asc, captured.SortDir);
        Assert.Equal(1, captured.PageNumber);
        Assert.Equal(20, captured.PageSize);
    }

    [Theory]
    [InlineData(false, AdminRoomScope.Ended, AdminRoomSortField.Listeners, SortDirection.Asc)]
    [InlineData(true, AdminRoomScope.Active, AdminRoomSortField.Title, SortDirection.Desc)]
    public async Task AdminRoomListActions_ExplicitSortAndFilters_OverrideDefaults(
        bool isFeed,
        AdminRoomScope expectedScope,
        AdminRoomSortField sortBy,
        SortDirection sortDir)
    {
        var hostId = Guid.NewGuid();
        var from = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var serviceResponse = new PagedResponse<RoomSummaryDto>(
            new List<RoomSummaryDto>(),
            totalCount: 0,
            currentPage: 2,
            pageSize: 15);
        AdminRoomListQuery? captured = null;

        _roomServiceMock
            .Setup(s => s.GetAdminRoomsAsync(It.IsAny<AdminRoomListQuery>()))
            .Callback<AdminRoomListQuery>(q => captured = q)
            .ReturnsAsync(serviceResponse);

        var controller = CreateController();
        var result = isFeed
            ? await controller.GetAdminRoomsFeed(
                pageNumber: 2,
                pageSize: 15,
                search: "  focus  ",
                category: RoomCategory.MentalHealth,
                hostId: hostId,
                from: from,
                to: to,
                hasFeedback: true,
                sortBy: sortBy,
                sortDir: sortDir)
            : await controller.GetRoomHistory(
                pageNumber: 2,
                pageSize: 15,
                search: "  focus  ",
                category: RoomCategory.MentalHealth,
                hostId: hostId,
                from: from,
                to: to,
                hasFeedback: true,
                sortBy: sortBy,
                sortDir: sortDir);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
        Assert.NotNull(captured);
        Assert.Equal(expectedScope, captured!.Scope);
        Assert.Equal("focus", captured.Search);
        Assert.Equal(RoomCategory.MentalHealth, captured.Category);
        Assert.Equal(hostId, captured.HostId);
        Assert.Equal(from, captured.From);
        Assert.Equal(to, captured.To);
        Assert.True(captured.HasFeedback);
        Assert.Equal(sortBy, captured.SortBy);
        Assert.Equal(sortDir, captured.SortDir);
        Assert.Equal(2, captured.PageNumber);
        Assert.Equal(15, captured.PageSize);
    }

    [Theory]
    [InlineData(false, 1, 500, 1, 50)]
    [InlineData(false, 1, 0, 1, 1)]
    [InlineData(false, -3, 20, 1, 20)]
    [InlineData(true, 1, 500, 1, 50)]
    [InlineData(true, 1, 0, 1, 1)]
    [InlineData(true, -3, 20, 1, 20)]
    public async Task AdminRoomListActions_OutOfRangePaging_ClampsPageNumberAndPageSize(
        bool isFeed,
        int pageNumber,
        int pageSize,
        int expectedPageNumber,
        int expectedPageSize)
    {
        AdminRoomListQuery? captured = null;
        _roomServiceMock
            .Setup(s => s.GetAdminRoomsAsync(It.IsAny<AdminRoomListQuery>()))
            .Callback<AdminRoomListQuery>(q => captured = q)
            .ReturnsAsync(new PagedResponse<RoomSummaryDto>(
                new List<RoomSummaryDto>(),
                totalCount: 0,
                currentPage: expectedPageNumber,
                pageSize: expectedPageSize));

        var controller = CreateController();
        var result = isFeed
            ? await controller.GetAdminRoomsFeed(pageNumber: pageNumber, pageSize: pageSize)
            : await controller.GetRoomHistory(pageNumber: pageNumber, pageSize: pageSize);

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(200, obj.StatusCode);
        Assert.NotNull(captured);
        Assert.Equal(expectedPageNumber, captured!.PageNumber);
        Assert.Equal(expectedPageSize, captured.PageSize);
    }

    [Fact]
    public async Task GetAdminRoomHosts_DefaultAndExplicitScope_ForwardsScopeAndReturnsOk()
    {
        var serviceResponse = new Response<IEnumerable<AdminRoomHostDto>>
        {
            Succeeded = true,
            StatusCode = HttpStatusCode.OK,
            Data = new List<AdminRoomHostDto>()
        };
        var capturedScopes = new List<AdminRoomScope>();

        _roomServiceMock
            .Setup(s => s.GetAdminRoomHostsAsync(It.IsAny<AdminRoomScope>()))
            .Callback<AdminRoomScope>(s => capturedScopes.Add(s))
            .ReturnsAsync(serviceResponse);

        var controller = CreateController();
        var defaultResult = await controller.GetAdminRoomHosts();
        var activeResult = await controller.GetAdminRoomHosts(AdminRoomScope.Active);

        var defaultObj = Assert.IsType<ObjectResult>(defaultResult);
        Assert.Equal(200, defaultObj.StatusCode);
        Assert.Same(serviceResponse, defaultObj.Value);

        var activeObj = Assert.IsType<ObjectResult>(activeResult);
        Assert.Equal(200, activeObj.StatusCode);
        Assert.Same(serviceResponse, activeObj.Value);

        Assert.Equal(new[] { AdminRoomScope.Ended, AdminRoomScope.Active }, capturedScopes.ToArray());
    }

    [Theory]
    [InlineData("history")]
    [InlineData("feed")]
    [InlineData("hosts")]
    public async Task AdminRoomActions_ServiceReturnsBadRequest_PropagatesStatusCodeAndResponse(string action)
    {
        var controller = CreateController();
        object expectedBody;
        IActionResult result;

        if (action == "hosts")
        {
            var hostsError = new Response<IEnumerable<AdminRoomHostDto>>
            {
                Succeeded = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = "Invalid scope."
            };
            _roomServiceMock.Setup(s => s.GetAdminRoomHostsAsync(It.IsAny<AdminRoomScope>())).ReturnsAsync(hostsError);
            expectedBody = hostsError;
            result = await controller.GetAdminRoomHosts();
        }
        else
        {
            var listError = new Response<IEnumerable<RoomSummaryDto>>
            {
                Succeeded = false,
                StatusCode = HttpStatusCode.BadRequest,
                Message = "Search must be 100 characters or fewer."
            };
            _roomServiceMock.Setup(s => s.GetAdminRoomsAsync(It.IsAny<AdminRoomListQuery>())).ReturnsAsync(listError);
            expectedBody = listError;
            result = action == "feed"
                ? await controller.GetAdminRoomsFeed()
                : await controller.GetRoomHistory();
        }

        var obj = Assert.IsType<ObjectResult>(result);
        Assert.Equal(400, obj.StatusCode);
        Assert.Same(expectedBody, obj.Value);
    }

    [Fact]
    public void RoomsController_UsesPoliciesAndNoRawRoleAttributes()
    {
        var createAttr = typeof(Cocorra.API.Controllers.RoomsController)
            .GetMethod(nameof(Cocorra.API.Controllers.RoomsController.Create))!
            .GetCustomAttributes<AuthorizeAttribute>(false)
            .Single();
        Assert.Equal(AuthPolicies.AdminCoachOrModerator, createAttr.Policy);
        Assert.Null(createAttr.Roles);

        foreach (var actionName in new[]
        {
            nameof(Cocorra.API.Controllers.RoomsController.GetRoomHistory),
            nameof(Cocorra.API.Controllers.RoomsController.GetAdminRoomsFeed),
            nameof(Cocorra.API.Controllers.RoomsController.GetAdminRoomHosts)
        })
        {
            var attr = typeof(Cocorra.API.Controllers.RoomsController)
                .GetMethod(actionName)!
                .GetCustomAttributes<AuthorizeAttribute>(false)
                .Single();
            Assert.Equal(AuthPolicies.AdminOnly, attr.Policy);
            Assert.Null(attr.Roles);
        }

        var allAuthorizeAttributes = typeof(Cocorra.API.Controllers.RoomsController)
            .GetCustomAttributes<AuthorizeAttribute>(true)
            .Concat(typeof(Cocorra.API.Controllers.RoomsController)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>(false)));

        Assert.All(allAuthorizeAttributes, attr => Assert.Null(attr.Roles));
    }

    [Fact]
    public void AdminRoomListActions_CarryRequireUtcOffsetAttribute()
    {
        foreach (var actionName in new[]
        {
            nameof(Cocorra.API.Controllers.RoomsController.GetRoomHistory),
            nameof(Cocorra.API.Controllers.RoomsController.GetAdminRoomsFeed)
        })
        {
            var method = typeof(Cocorra.API.Controllers.RoomsController).GetMethod(actionName);
            Assert.NotNull(method);
            Assert.NotNull(method!.GetCustomAttribute<RequireUtcOffsetAttribute>(false));
        }
    }

    [Theory]
    [InlineData(AuthPolicies.AdminCoachOrModerator, AppRoles.Admin, AuthPolicies.ActiveStatus, true)]
    [InlineData(AuthPolicies.AdminCoachOrModerator, AppRoles.Coach, AuthPolicies.ActiveStatus, true)]
    [InlineData(AuthPolicies.AdminCoachOrModerator, AppRoles.Moderator, AuthPolicies.ActiveStatus, true)]
    [InlineData(AuthPolicies.AdminCoachOrModerator, AppRoles.Moderator, "Pending", false)]
    [InlineData(AuthPolicies.AdminCoachOrModerator, AppRoles.Moderator, "Banned", false)]
    [InlineData(AuthPolicies.AdminCoachOrModerator, AppRoles.RecordReviewer, AuthPolicies.ActiveStatus, false)]
    [InlineData(AuthPolicies.AdminCoachOrModerator, AppRoles.User, AuthPolicies.ActiveStatus, false)]
    [InlineData(AuthPolicies.AdminCoachOrModerator, AppRoles.Coach, "Pending", false)]
    [InlineData(AuthPolicies.AdminOnly, AppRoles.Admin, AuthPolicies.ActiveStatus, true)]
    [InlineData(AuthPolicies.AdminOnly, AppRoles.Moderator, AuthPolicies.ActiveStatus, false)]
    [InlineData(AuthPolicies.AdminOnly, AppRoles.RecordReviewer, AuthPolicies.ActiveStatus, false)]
    [InlineData(AuthPolicies.AdminOnly, AppRoles.Coach, AuthPolicies.ActiveStatus, false)]
    [InlineData(AuthPolicies.AdminOnly, AppRoles.User, AuthPolicies.ActiveStatus, false)]
    [InlineData(AuthPolicies.AdminOnly, AppRoles.Admin, "Pending", false)]
    public async Task RoomPolicies_EnforceRoleAndActiveVerificationStatus(
        string policy, string role, string verificationStatus, bool expectedAllowed)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(AuthPolicies.Register);
        using var provider = services.BuildServiceProvider();
        var authorizationService = provider.GetRequiredService<IAuthorizationService>();

        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, role),
            new Claim(AuthPolicies.VerificationStatusClaim, verificationStatus)
        }, "TestAuth"));

        var result = await authorizationService.AuthorizeAsync(principal, null, policy);

        Assert.Equal(expectedAllowed, result.Succeeded);
    }
}
