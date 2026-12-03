using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Xunit;

namespace Cocorra.Tests.PrivateRooms;

public sealed class RoomShareLinkServiceTests : IDisposable
{
    private static readonly Regex TokenShapeRegex = new("^[A-Za-z0-9_-]{22}$", RegexOptions.Compiled);

    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task GetShareLinkAsync_HostAndAdmin_ReturnPersistedTokenAndShareUrl()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var admin = await _host.CreateUserAsync(AppRoles.Admin, "Site", "Admin");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);

        var hostResult = await _host.WithShareLinkServiceAsync(s => s.GetShareLinkAsync(room.Id, host.Id, callerIsAdmin: false));
        var adminResult = await _host.WithShareLinkServiceAsync(s => s.GetShareLinkAsync(room.Id, admin.Id, callerIsAdmin: true));

        Assert.True(hostResult.Succeeded);
        Assert.Equal(HttpStatusCode.OK, hostResult.StatusCode);
        Assert.Equal(room.Id, hostResult.Data!.RoomId);
        Assert.Equal(room.InviteToken, hostResult.Data.InviteToken);
        Assert.Equal($"{PrivateRoomTestHost.PublicBaseUrl}/join-room/{room.InviteToken}", hostResult.Data.ShareUrl);

        Assert.True(adminResult.Succeeded);
        Assert.Equal(room.InviteToken, adminResult.Data!.InviteToken);
        Assert.Equal(hostResult.Data.ShareUrl, adminResult.Data.ShareUrl);
    }

    [Theory]
    [InlineData(AppRoles.Moderator)]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.User)]
    public async Task GetShareLinkAsync_NonHostRole_ReturnsForbiddenAndLeavesRoomUnchanged(string callerRole)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var outsider = await _host.CreateUserAsync(callerRole, "Outsider", callerRole);
        var roomWithToken = await _host.SeedRoomAsync(host.Id, isPrivate: true);
        var legacyRoom = await _host.SeedRoomAsync(host.Id, isPrivate: true, leaveTokenNull: true);

        var first = await _host.WithShareLinkServiceAsync(
            s => s.GetShareLinkAsync(roomWithToken.Id, outsider.Id, callerIsAdmin: false));
        var second = await _host.WithShareLinkServiceAsync(
            s => s.GetShareLinkAsync(legacyRoom.Id, outsider.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        Assert.Equal(roomWithToken.InviteToken, (await _host.ReadRoomAsync(roomWithToken.Id)).InviteToken);
        Assert.Null((await _host.ReadRoomAsync(legacyRoom.Id)).InviteToken);
        Assert.Empty(await _host.ReadAuditLogsAsync());
    }

    [Fact]
    public async Task GetShareLinkAsync_PublicOrMissingRoom_ReturnsBadRequestOrNotFound()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var publicRoom = await _host.SeedRoomAsync(host.Id, isPrivate: false, leaveTokenNull: true);

        var publicResult = await _host.WithShareLinkServiceAsync(
            s => s.GetShareLinkAsync(publicRoom.Id, host.Id, callerIsAdmin: false));
        var missingResult = await _host.WithShareLinkServiceAsync(
            s => s.GetShareLinkAsync(Guid.NewGuid(), host.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.BadRequest, publicResult.StatusCode);
        Assert.Null((await _host.ReadRoomAsync(publicRoom.Id)).InviteToken);
        Assert.Equal(HttpStatusCode.NotFound, missingResult.StatusCode);
    }

    [Fact]
    public async Task GetShareLinkAsync_LegacyPrivateRoomWithNullToken_IssuesAndPersistsToken()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, leaveTokenNull: true);

        var result = await _host.WithShareLinkServiceAsync(s => s.GetShareLinkAsync(room.Id, host.Id, callerIsAdmin: false));

        Assert.True(result.Succeeded);
        Assert.Matches(TokenShapeRegex, result.Data!.InviteToken);
        Assert.Equal($"{PrivateRoomTestHost.PublicBaseUrl}/join-room/{result.Data.InviteToken}", result.Data.ShareUrl);

        var persisted = await _host.ReadRoomAsync(room.Id);
        Assert.Equal(result.Data.InviteToken, persisted.InviteToken);
    }

    [Fact]
    public async Task GetShareLinkAsync_ConcurrentFirstTimeCallsOnLegacyRoom_ReturnSamePersistedToken()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var admin = await _host.CreateUserAsync(AppRoles.Admin, "Site", "Admin");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true, leaveTokenNull: true);
        var barrier = new AsyncTwoPartyBarrier();

        var results = await Task.WhenAll(
            _host.WithShareLinkServiceAsync(
                s => s.GetShareLinkAsync(room.Id, host.Id, callerIsAdmin: false),
                replaceTokenBarrier: barrier),
            _host.WithShareLinkServiceAsync(
                s => s.GetShareLinkAsync(room.Id, admin.Id, callerIsAdmin: true),
                replaceTokenBarrier: barrier));

        Assert.All(results, r =>
        {
            Assert.True(r.Succeeded, r.Message);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Matches(TokenShapeRegex, r.Data!.InviteToken);
        });

        Assert.Equal(results[0].Data!.InviteToken, results[1].Data!.InviteToken);
        var persisted = await _host.ReadRoomAsync(room.Id);
        Assert.Equal(results[0].Data!.InviteToken, persisted.InviteToken);
    }

    [Fact]
    public async Task RegenerateShareLinkAsync_ByHost_RotatesTokenInvalidatesOldAndAuditsWithoutLeakingTokens()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Guest", "Joiner");
        var room = await _host.SeedRoomAsync(host.Id, title: "Private Workshop", isPrivate: true, requireHostApproval: false);
        var oldToken = room.InviteToken!;

        var rotated = await _host.WithShareLinkServiceAsync(
            s => s.RegenerateShareLinkAsync(room.Id, host.Id, callerIsAdmin: false));

        Assert.True(rotated.Succeeded, rotated.Message);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var newToken = rotated.Data!.InviteToken;
        Assert.Matches(TokenShapeRegex, newToken);
        Assert.NotEqual(oldToken, newToken);
        Assert.Equal($"{PrivateRoomTestHost.PublicBaseUrl}/join-room/{newToken}", rotated.Data.ShareUrl);

        var persisted = await _host.ReadRoomAsync(room.Id);
        Assert.Equal(newToken, persisted.InviteToken);

        var oldResolve = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(oldToken, guest.Id));
        Assert.Equal(HttpStatusCode.NotFound, oldResolve.StatusCode);

        var oldJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, guest.Id, oldToken));
        Assert.Equal(HttpStatusCode.Forbidden, oldJoin.StatusCode);
        Assert.Equal("This room is private. Join using the invite link.", oldJoin.Message);

        var newResolve = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(newToken, guest.Id));
        Assert.Equal(HttpStatusCode.OK, newResolve.StatusCode);

        var newJoin = await _host.WithRoomServiceAsync(s => s.JoinRoomAsync(room.Id, guest.Id, newToken));
        Assert.True(newJoin.Succeeded);

        var audit = Assert.Single(await _host.ReadAuditLogsAsync());
        Assert.Equal(AuditActions.RoomShareLinkRegenerated, audit.Action);
        Assert.Equal(AuditCategories.Room, audit.Category);
        Assert.Equal(AuditEntityTypes.Room, audit.EntityType);
        Assert.Equal(room.Id.ToString(), audit.EntityId);
        Assert.Equal(host.Id, audit.ActorUserId);
        Assert.DoesNotContain(oldToken, audit.DetailsJson ?? string.Empty);
        Assert.DoesNotContain(newToken, audit.DetailsJson ?? string.Empty);

        using var doc = JsonDocument.Parse(audit.DetailsJson!);
        Assert.True(doc.RootElement.GetProperty("isPrivate").GetBoolean());
        Assert.Equal("host", doc.RootElement.GetProperty("rotatedAs").GetString());
    }

    [Theory]
    [InlineData(RoomStatus.Ended)]
    [InlineData(RoomStatus.Cancelled)]
    public async Task RegenerateShareLinkAsync_EndedOrCancelledRoom_ReturnsBadRequestWithNoMutationOrAudit(RoomStatus status)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var room = await _host.SeedRoomAsync(host.Id, status: status, isPrivate: true);
        var originalToken = room.InviteToken!;

        var result = await _host.WithShareLinkServiceAsync(
            s => s.RegenerateShareLinkAsync(room.Id, host.Id, callerIsAdmin: false));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(originalToken, (await _host.ReadRoomAsync(room.Id)).InviteToken);
        Assert.Empty(await _host.ReadAuditLogsAsync());
    }

    [Theory]
    [InlineData(AppRoles.Moderator)]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.User)]
    public async Task RegenerateShareLinkAsync_NonHostRole_ReturnsForbiddenWithTokenUnchangedAndNoAudit(string callerRole)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var outsider = await _host.CreateUserAsync(callerRole, "Outsider", callerRole);
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);
        var originalToken = room.InviteToken!;

        var result = await _host.WithShareLinkServiceAsync(
            s => s.RegenerateShareLinkAsync(room.Id, outsider.Id, callerIsAdmin: false));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal(originalToken, (await _host.ReadRoomAsync(room.Id)).InviteToken);
        Assert.Empty(await _host.ReadAuditLogsAsync());
    }

    [Fact]
    public async Task RegenerateShareLinkAsync_PublicOrMissingRoom_ReturnsErrorWithNoAudit()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var publicRoom = await _host.SeedRoomAsync(host.Id, isPrivate: false, leaveTokenNull: true);

        var publicResult = await _host.WithShareLinkServiceAsync(
            s => s.RegenerateShareLinkAsync(publicRoom.Id, host.Id, callerIsAdmin: false));
        var missingResult = await _host.WithShareLinkServiceAsync(
            s => s.RegenerateShareLinkAsync(Guid.NewGuid(), host.Id, callerIsAdmin: false));

        Assert.Equal(HttpStatusCode.BadRequest, publicResult.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingResult.StatusCode);
        Assert.Null((await _host.ReadRoomAsync(publicRoom.Id)).InviteToken);
        Assert.Empty(await _host.ReadAuditLogsAsync());
    }

    [Fact]
    public async Task RegenerateShareLinkAsync_ConcurrentRaceOnSameOldToken_OneSucceedsOneConflictsAndDbMatchesWinner()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var admin = await _host.CreateUserAsync(AppRoles.Admin, "Site", "Admin");
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);
        var oldToken = room.InviteToken!;
        var barrier = new AsyncTwoPartyBarrier();

        var results = await Task.WhenAll(
            _host.WithShareLinkServiceAsync(
                s => s.RegenerateShareLinkAsync(room.Id, host.Id, callerIsAdmin: false),
                replaceTokenBarrier: barrier),
            _host.WithShareLinkServiceAsync(
                s => s.RegenerateShareLinkAsync(room.Id, admin.Id, callerIsAdmin: true),
                replaceTokenBarrier: barrier));

        Assert.Equal(1, results.Count(r => r.Succeeded && r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => !r.Succeeded && r.StatusCode == HttpStatusCode.Conflict));

        var winner = results.Single(r => r.Succeeded);
        Assert.NotEqual(oldToken, winner.Data!.InviteToken);

        var persisted = await _host.ReadRoomAsync(room.Id);
        Assert.Equal(winner.Data.InviteToken, persisted.InviteToken);

        var audit = Assert.Single(await _host.ReadAuditLogsAsync());
        Assert.Equal(AuditActions.RoomShareLinkRegenerated, audit.Action);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abcdefghij12345678901")]
    [InlineData("abcdefghij1234567890123")]
    [InlineData("abcdefghij12345678901+")]
    [InlineData("abcdefghij12345678901/")]
    [InlineData("abcdefghij12345678901=")]
    [InlineData("abcdefghij12345678901é")]
    [InlineData("مرحبا12345678901234567")]
    public async Task ResolveByInviteTokenAsync_MalformedToken_ReturnsNotFound(string malformedToken)
    {
        var caller = await _host.CreateUserAsync(AppRoles.User, "Active", "Caller");

        var result = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(malformedToken, caller.Id));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
    }

    [Fact]
    public async Task ResolveByInviteTokenAsync_UnknownWellFormedToken_ReturnsNotFound()
    {
        var caller = await _host.CreateUserAsync(AppRoles.User, "Active", "Caller");

        var result = await _host.WithShareLinkServiceAsync(
            s => s.ResolveByInviteTokenAsync(InviteCodeGenerator.Generate(), caller.Id));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
    }

    [Theory]
    [InlineData(UserStatus.Banned)]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.ReRecord)]
    [InlineData(UserStatus.Rejected)]
    [InlineData(UserStatus.Deleted)]
    public async Task ResolveByInviteTokenAsync_InactiveCaller_ReturnsForbidden(UserStatus callerStatus)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Owner");
        var caller = await _host.CreateUserAsync(AppRoles.User, "Inactive", "Caller", status: callerStatus);
        var room = await _host.SeedRoomAsync(host.Id, isPrivate: true);

        var result = await _host.WithShareLinkServiceAsync(
            s => s.ResolveByInviteTokenAsync(room.InviteToken!, caller.Id));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("Your account is not active.", result.Message);
    }

    [Fact]
    public async Task ResolveByInviteTokenAsync_ValidToken_ReturnsFullPreviewWithAbsoluteCoverUrl()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Sara", "Nabil");
        var caller = await _host.CreateUserAsync(AppRoles.User, "Active", "Viewer");
        var scheduledAt = new DateTime(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc);
        var room = await _host.SeedRoomAsync(
            host.Id,
            title: "Moderator Training",
            description: "Weekly onboarding",
            status: RoomStatus.Scheduled,
            isPrivate: true,
            requireHostApproval: true,
            category: RoomCategory.Relationships,
            durationHours: 3,
            startDate: scheduledAt,
            imagePath: "uploads/Rooms/cover.jpg");

        var result = await _host.WithShareLinkServiceAsync(
            s => s.ResolveByInviteTokenAsync(room.InviteToken!, caller.Id));

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);

        var preview = result.Data!;
        Assert.Equal(room.Id, preview.RoomId);
        Assert.Equal("Moderator Training", preview.Title);
        Assert.Equal("Weekly onboarding", preview.Description);
        Assert.Equal(RoomCategory.Relationships, preview.Category);
        Assert.Equal(nameof(RoomCategory.Relationships), preview.CategoryName);
        Assert.Equal(host.Id, preview.HostId);
        Assert.Equal("Sara Nabil", preview.HostName);
        Assert.Equal($"{PrivateRoomTestHost.MediaBaseUrl}/uploads/Rooms/cover.jpg", preview.CoverImageUrl);
        Assert.Equal(RoomStatus.Scheduled, preview.Status);
        Assert.Equal(scheduledAt, preview.ScheduledAt);
        Assert.Equal(3, preview.DurationHours);
        Assert.True(preview.IsPrivate);
        Assert.True(preview.RequireHostApproval);
    }
}
