using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.DAL.Enums;
using Cocorra.Tests.AccountDeletion;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Cocorra.Tests;

public sealed class TokenSessionValidatorTests : IDisposable
{
    private readonly SqliteIdentityHarness _harness = new();

    public void Dispose() => _harness.Dispose();

    private static ClaimsPrincipal PrincipalWithoutStamp(Guid userId) =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "TestAuth"));

    [Theory]
    [InlineData("/hubs/rooms")]
    [InlineData("/hubs/rooms/negotiate")]
    [InlineData("/hubs/chat")]
    [InlineData("/hubs/support")]
    [InlineData("/hubs/text-rooms")]
    [InlineData("/HUBS/rooms")]
    public async Task GetRejectionReasonAsync_RejectedUserOnHubPath_IsRefusedWithOrWithoutStampClaim(string path)
    {
        var user = await _harness.CreateUserAsync("rejected-hub", UserStatus.Rejected);

        var withMatchingStamp = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);
        var withoutStamp = PrincipalWithoutStamp(user.Id);

        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(_harness.NewUserManager(), withMatchingStamp, new PathString(path)));
        Assert.NotNull(await TokenSessionValidator.GetRejectionReasonAsync(_harness.NewUserManager(), withoutStamp, new PathString(path)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/api/profile/me")]
    [InlineData("/Api/V1/Authentication/RefreshToken")]
    [InlineData("/hubspot/rooms")]
    [InlineData("/hubs-extra/rooms")]
    public async Task GetRejectionReasonAsync_RejectedUserOnNonHubPath_KeepsNormalRequestBehavior(string path)
    {
        var user = await _harness.CreateUserAsync("rejected-http", UserStatus.Rejected);
        var requestPath = string.IsNullOrEmpty(path) ? default : new PathString(path);

        var withMatchingStamp = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);
        var withoutStamp = PrincipalWithoutStamp(user.Id);

        Assert.Null(await TokenSessionValidator.GetRejectionReasonAsync(_harness.NewUserManager(), withMatchingStamp, requestPath));
        Assert.Null(await TokenSessionValidator.GetRejectionReasonAsync(_harness.NewUserManager(), withoutStamp, requestPath));
    }

    [Fact]
    public async Task GetRejectionReasonAsync_RejectedUserWithRotatedStampOnNormalHttpPath_StillRefusedByStampCheck()
    {
        var user = await _harness.CreateUserAsync("rejected-rotated", UserStatus.Rejected);
        var oldStampPrincipal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);
        await _harness.ChangeUserAsync(user.Id, (um, u) => um.UpdateSecurityStampAsync(u));

        var rejection = await TokenSessionValidator.GetRejectionReasonAsync(
            _harness.NewUserManager(),
            oldStampPrincipal,
            new PathString("/api/profile/me"));

        Assert.NotNull(rejection);
    }

    [Theory]
    [InlineData(UserStatus.Active)]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.ReRecord)]
    public async Task GetRejectionReasonAsync_NonRejectedUnlockedAccountOnHubPath_IsAccepted(UserStatus status)
    {
        var user = await _harness.CreateUserAsync($"ok-{status}", status);
        var principal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);

        var rejection = await TokenSessionValidator.GetRejectionReasonAsync(
            _harness.NewUserManager(),
            principal,
            new PathString("/hubs/rooms"));

        Assert.Null(rejection);
    }

    [Theory]
    [InlineData("/hubs/rooms")]
    [InlineData("/api/profile/me")]
    public async Task GetRejectionReasonAsync_LockedOutAccount_RefusedOnBothHubAndHttpPaths(string path)
    {
        var user = await _harness.CreateUserAsync("locked-both", UserStatus.Active);
        await _harness.ChangeUserAsync(user.Id, async (um, u) =>
        {
            await um.SetLockoutEnabledAsync(u, true);
            await um.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddHours(24));
        });
        var principal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);

        var rejection = await TokenSessionValidator.GetRejectionReasonAsync(
            _harness.NewUserManager(),
            principal,
            new PathString(path));

        Assert.Equal("User is locked out.", rejection);
    }

    [Theory]
    [InlineData("/api/profile/me", false)]
    [InlineData("/hubs/rooms", false)]
    [InlineData("/api/profile/me", true)]
    [InlineData("/hubs/rooms", true)]
    public async Task GetRejectionReasonAsync_BannedAccountWithoutActiveLockout_RefusedOnHttpAndHubPaths(
        string path,
        bool withExpiredLockout)
    {
        var user = await _harness.CreateUserAsync($"banned-{withExpiredLockout}-{Guid.NewGuid():N}", UserStatus.Banned);
        if (withExpiredLockout)
        {
            await _harness.ChangeUserAsync(user.Id, async (um, u) =>
            {
                await um.SetLockoutEnabledAsync(u, true);
                await um.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddMinutes(-5));
            });
        }

        var principal = SqliteIdentityHarness.PrincipalFor(user.Id, user.SecurityStamp);

        var rejection = await TokenSessionValidator.GetRejectionReasonAsync(
            _harness.NewUserManager(),
            principal,
            new PathString(path));

        Assert.NotNull(rejection);
    }
}
