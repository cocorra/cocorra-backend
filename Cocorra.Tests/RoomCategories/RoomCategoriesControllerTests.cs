using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.API.Controllers;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.RoomCategoryService;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.RoomCategoryDto;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Cocorra.Tests.RoomCategories;

public sealed class RoomCategoriesControllerTests : IDisposable
{
    private readonly ServiceProvider _authServices;
    private readonly IAuthorizationService _authorizationService;
    private readonly IAuthorizationPolicyProvider _policyProvider;

    public RoomCategoriesControllerTests()
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddAuthorization(AuthPolicies.Register);
        _authServices = sc.BuildServiceProvider();
        _authorizationService = _authServices.GetRequiredService<IAuthorizationService>();
        _policyProvider = _authServices.GetRequiredService<IAuthorizationPolicyProvider>();
    }

    public void Dispose() => _authServices.Dispose();

    [Fact]
    public void Routes_DoNotCollideWithExistingRoomRoutesAndUseExpectedTemplates()
    {
        var publicRoute = typeof(RoomCategoriesController)
            .GetMethod(nameof(RoomCategoriesController.GetActiveCategories))!
            .GetCustomAttribute<HttpGetAttribute>()!
            .Template;
        Assert.Equal(Router.RoomRouting.Categories, publicRoute);
        Assert.Equal("Api/V1/Room/Categories", publicRoute);

        var roomControllerTemplates = typeof(RoomsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Concat(typeof(PrivateRoomsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .SelectMany(m => m.GetCustomAttributes<HttpMethodAttribute>())
            .Select(a => a.Template)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        Assert.DoesNotContain(publicRoute, roomControllerTemplates, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("Api/V1/Admin/RoomCategories",
            typeof(RoomCategoriesController).GetMethod(nameof(RoomCategoriesController.GetAllForAdmin))!.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Equal("Api/V1/Admin/RoomCategories",
            typeof(RoomCategoriesController).GetMethod(nameof(RoomCategoriesController.Create))!.GetCustomAttribute<HttpPostAttribute>()!.Template);
        Assert.Equal("Api/V1/Admin/RoomCategories/{id:int}",
            typeof(RoomCategoriesController).GetMethod(nameof(RoomCategoriesController.Update))!.GetCustomAttribute<HttpPutAttribute>()!.Template);
        Assert.Equal("Api/V1/Admin/RoomCategories/{id:int}",
            typeof(RoomCategoriesController).GetMethod(nameof(RoomCategoriesController.Delete))!.GetCustomAttribute<HttpDeleteAttribute>()!.Template);
    }

    [Theory]
    [InlineData(nameof(RoomCategoriesController.GetAllForAdmin))]
    [InlineData(nameof(RoomCategoriesController.Create))]
    [InlineData(nameof(RoomCategoriesController.Update))]
    [InlineData(nameof(RoomCategoriesController.Delete))]
    public async Task AdminEndpoints_EnforceAdminOnlyPolicyForEveryRoleAndAnonymousThroughRealPolicies(string actionName)
    {
        var method = typeof(RoomCategoriesController).GetMethod(actionName)!;
        var controllerAttrs = typeof(RoomCategoriesController).GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();
        var actionAttrs = method.GetCustomAttributes<AuthorizeAttribute>(inherit: true).ToList();

        Assert.Empty(typeof(RoomCategoriesController).GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
        Assert.Empty(method.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
        Assert.All(controllerAttrs.Concat(actionAttrs), a => Assert.True(string.IsNullOrEmpty(a.Roles)));

        var adminAttr = Assert.Single(actionAttrs);
        Assert.Equal(AuthPolicies.AdminOnly, adminAttr.Policy);

        var nonAdminRoles = new[] { AppRoles.Moderator, AppRoles.RecordReviewer, AppRoles.Coach, AppRoles.User };
        foreach (var role in nonAdminRoles)
        {
            var principal = BuildPrincipal(role, AuthPolicies.ActiveStatus);
            var denied = await _authorizationService.AuthorizeAsync(principal, AuthPolicies.AdminOnly);
            Assert.False(denied.Succeeded);
        }

        foreach (var badStatus in new string?[] { "Pending", "ReRecord", "Banned", "Rejected", null })
        {
            var inactiveAdmin = BuildPrincipal(AppRoles.Admin, badStatus);
            var denied = await _authorizationService.AuthorizeAsync(inactiveAdmin, AuthPolicies.AdminOnly);
            Assert.False(denied.Succeeded);
        }

        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        Assert.False((await _authorizationService.AuthorizeAsync(anonymous, AuthPolicies.AdminOnly)).Succeeded);

        var activeAdmin = BuildPrincipal(AppRoles.Admin, AuthPolicies.ActiveStatus);
        Assert.True((await _authorizationService.AuthorizeAsync(activeAdmin, AuthPolicies.AdminOnly)).Succeeded);
    }

    [Fact]
    public async Task PublicCategoriesEndpoint_UsesDefaultActivePolicyAndRefusesAnonymousOrInactive()
    {
        var method = typeof(RoomCategoriesController).GetMethod(nameof(RoomCategoriesController.GetActiveCategories))!;
        Assert.Empty(method.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
        Assert.Empty(method.GetCustomAttributes<AuthorizeAttribute>(inherit: true));
        var classAuth = Assert.Single(typeof(RoomCategoriesController).GetCustomAttributes<AuthorizeAttribute>(inherit: true));
        Assert.Null(classAuth.Policy);
        Assert.Null(classAuth.Roles);

        var defaultPolicy = await _policyProvider.GetDefaultPolicyAsync();
        Assert.True((await _authorizationService.AuthorizeAsync(BuildPrincipal(AppRoles.User, AuthPolicies.ActiveStatus), null, defaultPolicy)).Succeeded);
        Assert.False((await _authorizationService.AuthorizeAsync(BuildPrincipal(AppRoles.User, "Pending"), null, defaultPolicy)).Succeeded);
        Assert.False((await _authorizationService.AuthorizeAsync(new ClaimsPrincipal(new ClaimsIdentity()), null, defaultPolicy)).Succeeded);
    }

    [Fact]
    public async Task WriteActions_WithoutUserIdClaim_Return401AndNeverInvokeService()
    {
        var serviceMock = new Mock<IRoomCategoryService>(MockBehavior.Strict);
        var controller = new RoomCategoriesController(serviceMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) }
            }
        };

        Assert.IsType<UnauthorizedResult>(await controller.Create(new CreateRoomCategoryDto { NameAr = "فئة", NameEn = "Cat" }));
        Assert.IsType<UnauthorizedResult>(await controller.Update(4, new UpdateRoomCategoryDto { NameAr = "فئة", NameEn = "Cat", SortOrder = 1, IsActive = true }));
        Assert.IsType<UnauthorizedResult>(await controller.Delete(4));
    }

    [Fact]
    public void DtoSerialization_PinsExactJsonShapesForPublicAndAdminItems()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new UtcDateTimeJsonConverter());

        var publicItem = new RoomCategoryDto { Id = 1, NameAr = "العلاقات", NameEn = "Relationships", SortOrder = 1 };
        using var publicDoc = JsonDocument.Parse(JsonSerializer.Serialize(publicItem, options));
        Assert.Equal(
            new HashSet<string> { "id", "nameAr", "nameEn", "sortOrder" },
            publicDoc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet());

        var adminItem = new AdminRoomCategoryDto
        {
            Id = 1,
            NameAr = "العلاقات",
            NameEn = "Relationships",
            SortOrder = 1,
            IsActive = true,
            IsBuiltIn = true,
            RoomCount = 3,
            CreatedAt = RoomCategoryRules.SeededAtUtc,
            UpdatedAt = null
        };
        using var adminDoc = JsonDocument.Parse(JsonSerializer.Serialize(adminItem, options));
        Assert.Equal(
            new HashSet<string> { "id", "nameAr", "nameEn", "sortOrder", "isActive", "isBuiltIn", "roomCount", "createdAt", "updatedAt" },
            adminDoc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet());
    }

    private static ClaimsPrincipal BuildPrincipal(string role, string? verificationStatus)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
            new(ClaimTypes.Role, role)
        };
        if (verificationStatus is not null)
            claims.Add(new Claim(AuthPolicies.VerificationStatusClaim, verificationStatus));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }
}
