using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Cocorra.API.Controllers;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.RecycleBin;
using Cocorra.DAL.DTOS.RecycleBinDto;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Cocorra.Tests.RecycleBin;

public class RecycleBinControllerTests
{
    private readonly Mock<IRecycleBinService> _serviceMock = new(MockBehavior.Strict);

    private RecycleBinController CreateController(Guid? actorId, params string[] roles)
    {
        var controller = new RecycleBinController(_serviceMock.Object);

        ClaimsPrincipal principal;
        if (actorId is null)
        {
            principal = new ClaimsPrincipal(new ClaimsIdentity());
        }
        else
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, actorId.Value.ToString())
            };
            foreach (var role in roles)
                claims.Add(new Claim(ClaimTypes.Role, role));

            principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };

        return controller;
    }

    [Fact]
    public async Task AllActions_UnauthenticatedCaller_ReturnUnauthorizedWithoutCallingService()
    {
        var controller = CreateController(actorId: null);

        var list = await controller.GetList(new RecycleBinQueryDto { Type = AuditEntityTypes.WordDictionaryEntry });
        var summary = await controller.GetSummary();
        var restore = await controller.Restore(AuditEntityTypes.WordDictionaryEntry, Guid.NewGuid().ToString());
        var purge = await controller.Purge(
            AuditEntityTypes.WordDictionaryEntry,
            Guid.NewGuid().ToString(),
            new RecycleBinPurgeDto { Reason = "Permanent cleanup" });

        Assert.Equal(401, Assert.IsType<UnauthorizedResult>(list).StatusCode);
        Assert.Equal(401, Assert.IsType<UnauthorizedResult>(summary).StatusCode);
        Assert.Equal(401, Assert.IsType<UnauthorizedResult>(restore).StatusCode);
        Assert.Equal(401, Assert.IsType<UnauthorizedResult>(purge).StatusCode);
        _serviceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetList_AdminClaims_ForwardsQueryAndAdminActorAndReturnsServiceResult()
    {
        var adminId = Guid.NewGuid();
        var query = new RecycleBinQueryDto
        {
            Type = AuditEntityTypes.WordDictionaryEntry,
            Search = "spam",
            PageNumber = 2,
            PageSize = 15
        };
        var serviceResponse = new PagedResponse<RecycleBinItemDto>(
            new[]
            {
                new RecycleBinItemDto
                {
                    Id = Guid.NewGuid().ToString(),
                    EntityType = AuditEntityTypes.WordDictionaryEntry,
                    Title = "spamword"
                }
            },
            totalCount: 16,
            currentPage: 2,
            pageSize: 15);

        RecycleBinQueryDto? capturedQuery = null;
        StaffActor? capturedActor = null;
        _serviceMock
            .Setup(s => s.GetPagedAsync(It.IsAny<RecycleBinQueryDto>(), It.IsAny<StaffActor>()))
            .Callback<RecycleBinQueryDto, StaffActor>((q, a) =>
            {
                capturedQuery = q;
                capturedActor = a;
            })
            .ReturnsAsync(serviceResponse);

        var controller = CreateController(adminId, AppRoles.Admin);
        var result = await controller.GetList(query);

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(200, objectResult.StatusCode);
        Assert.Same(serviceResponse, objectResult.Value);
        Assert.Same(query, capturedQuery);
        Assert.NotNull(capturedActor);
        Assert.Equal(adminId, capturedActor!.UserId);
        Assert.True(capturedActor.IsAdmin);
        Assert.Equal(AppRoles.Admin, capturedActor.Roles);
        _serviceMock.Verify(s => s.GetPagedAsync(query, It.IsAny<StaffActor>()), Times.Once);
    }

    [Fact]
    public async Task GetSummary_AdminClaims_ForwardsAdminActorAndReturnsServiceResult()
    {
        var adminId = Guid.NewGuid();
        var serviceResponse = new Response<List<RecycleBinTypeCountDto>>
        {
            Succeeded = true,
            StatusCode = HttpStatusCode.OK,
            Data = new List<RecycleBinTypeCountDto>
            {
                new() { EntityType = AuditEntityTypes.WordDictionaryEntry, Count = 2 },
                new() { EntityType = AuditEntityTypes.TextRoomSchedule, Count = 1 },
                new() { EntityType = AuditEntityTypes.TextRoomMessage, Count = 4 }
            }
        };

        StaffActor? capturedActor = null;
        _serviceMock
            .Setup(s => s.GetSummaryAsync(It.IsAny<StaffActor>()))
            .Callback<StaffActor>(a => capturedActor = a)
            .ReturnsAsync(serviceResponse);

        var controller = CreateController(adminId, AppRoles.Admin);
        var result = await controller.GetSummary();

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(200, objectResult.StatusCode);
        Assert.Same(serviceResponse, objectResult.Value);
        Assert.NotNull(capturedActor);
        Assert.Equal(adminId, capturedActor!.UserId);
        Assert.True(capturedActor.IsAdmin);
        Assert.Equal(AppRoles.Admin, capturedActor.Roles);
        _serviceMock.Verify(s => s.GetSummaryAsync(It.IsAny<StaffActor>()), Times.Once);
    }

    [Fact]
    public async Task GetSummary_ModeratorClaims_PassesNonAdminActorAndPropagatesForbidden()
    {
        var moderatorId = Guid.NewGuid();
        var serviceResponse = new Response<List<RecycleBinTypeCountDto>>
        {
            Succeeded = false,
            StatusCode = HttpStatusCode.Forbidden,
            Message = "Admin access required."
        };

        StaffActor? capturedActor = null;
        _serviceMock
            .Setup(s => s.GetSummaryAsync(It.IsAny<StaffActor>()))
            .Callback<StaffActor>(a => capturedActor = a)
            .ReturnsAsync(serviceResponse);

        var controller = CreateController(moderatorId, AppRoles.Moderator);
        var result = await controller.GetSummary();

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(403, objectResult.StatusCode);
        Assert.Same(serviceResponse, objectResult.Value);
        Assert.NotNull(capturedActor);
        Assert.Equal(moderatorId, capturedActor!.UserId);
        Assert.False(capturedActor.IsAdmin);
        Assert.Equal(AppRoles.Moderator, capturedActor.Roles);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task Restore_AdminClaims_ForwardsRouteArgumentsActorAndStatusCode(HttpStatusCode statusCode)
    {
        var adminId = Guid.NewGuid();
        var itemId = Guid.NewGuid().ToString();
        var serviceResponse = new Response<string>
        {
            Succeeded = statusCode == HttpStatusCode.OK,
            StatusCode = statusCode,
            Message = $"Result {statusCode}"
        };

        string? capturedType = null;
        string? capturedId = null;
        StaffActor? capturedActor = null;
        _serviceMock
            .Setup(s => s.RestoreAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<StaffActor>()))
            .Callback<string?, string?, StaffActor>((t, i, a) =>
            {
                capturedType = t;
                capturedId = i;
                capturedActor = a;
            })
            .ReturnsAsync(serviceResponse);

        var controller = CreateController(adminId, AppRoles.Admin);
        var result = await controller.Restore(AuditEntityTypes.WordDictionaryEntry, itemId);

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal((int)statusCode, objectResult.StatusCode);
        Assert.Same(serviceResponse, objectResult.Value);
        Assert.Equal(AuditEntityTypes.WordDictionaryEntry, capturedType);
        Assert.Equal(itemId, capturedId);
        Assert.NotNull(capturedActor);
        Assert.Equal(adminId, capturedActor!.UserId);
        Assert.True(capturedActor.IsAdmin);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Purge_AdminClaims_ForwardsRouteArgumentsReasonActorAndStatusCode(HttpStatusCode statusCode)
    {
        var adminId = Guid.NewGuid();
        const string messageId = "42";
        var dto = new RecycleBinPurgeDto { Reason = "Permanent retention cleanup" };
        var serviceResponse = new Response<string>
        {
            Succeeded = statusCode == HttpStatusCode.OK,
            StatusCode = statusCode,
            Message = $"Result {statusCode}"
        };

        string? capturedType = null;
        string? capturedId = null;
        string? capturedReason = null;
        StaffActor? capturedActor = null;
        _serviceMock
            .Setup(s => s.PurgeAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<StaffActor>()))
            .Callback<string?, string?, string?, StaffActor>((t, i, r, a) =>
            {
                capturedType = t;
                capturedId = i;
                capturedReason = r;
                capturedActor = a;
            })
            .ReturnsAsync(serviceResponse);

        var controller = CreateController(adminId, AppRoles.Admin);
        var result = await controller.Purge(AuditEntityTypes.TextRoomMessage, messageId, dto);

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal((int)statusCode, objectResult.StatusCode);
        Assert.Same(serviceResponse, objectResult.Value);
        Assert.Equal(AuditEntityTypes.TextRoomMessage, capturedType);
        Assert.Equal(messageId, capturedId);
        Assert.Equal(dto.Reason, capturedReason);
        Assert.NotNull(capturedActor);
        Assert.Equal(adminId, capturedActor!.UserId);
        Assert.True(capturedActor.IsAdmin);
    }
}
