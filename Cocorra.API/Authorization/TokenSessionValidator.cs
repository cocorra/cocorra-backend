using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;

namespace Cocorra.API.Authorization
{
    /// <summary>
    /// Re-checks a signature-valid JWT against the account's current state on every request, so
    /// deletion, a ban or a password change revokes tokens that have not expired yet.
    /// </summary>
    public static class TokenSessionValidator
    {
        private static readonly PathString HubsPrefix = new("/hubs");

        /// <summary>Returns why the token must be rejected, or null when it is still good.</summary>
        public static async Task<string?> GetRejectionReasonAsync(
            UserManager<ApplicationUser> userManager,
            ClaimsPrincipal? principal,
            PathString requestPath = default)
        {
            var userId = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId))
                return null;

            var user = await userManager.FindByIdAsync(userId);
            if (user == null || user.Status == UserStatus.Deleted)
                return "User no longer exists.";

            if (await userManager.IsLockedOutAsync(user))
                return "User is locked out.";

            if (user.Status == UserStatus.Banned)
                return "User account has been banned.";

            if (user.Status == UserStatus.Rejected && IsHubPath(requestPath))
                return "User account has been rejected.";

            // The stamp rotates on password reset/change and on deletion. Tokens without the
            // claim predate it and are still accepted; they expire within a day of it shipping.
            var stampClaim = principal?.FindFirst(SecurityStampClaim.Type)?.Value;
            if (stampClaim != null && !SecurityStampClaim.Matches(user.SecurityStamp, stampClaim))
                return "Token was issued before the last password change.";

            return null;
        }

        private static bool IsHubPath(PathString requestPath) =>
            requestPath.StartsWithSegments(HubsPrefix, StringComparison.OrdinalIgnoreCase);
    }
}
