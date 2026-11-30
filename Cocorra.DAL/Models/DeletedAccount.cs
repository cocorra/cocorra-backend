using System;

namespace Cocorra.DAL.Models
{
    /// <summary>
    /// The values a deleted account's row is overwritten with. The row itself is kept so that
    /// messages, reports, tickets and audit entries pointing at it keep resolving; every place
    /// that renders "FirstName LastName" therefore shows <see cref="DisplayName"/>.
    /// </summary>
    public static class DeletedAccount
    {
        public const string FirstName = "Deleted";
        public const string LastName = "user";
        public const string DisplayName = FirstName + " " + LastName;

        // .invalid is reserved (RFC 2606), so this address can never receive mail or collide
        // with a real registration.
        private const string EmailDomain = "deleted.cocorra.invalid";

        public static string UserNameFor(Guid userId) => $"deleted-{userId:N}";

        public static string EmailFor(Guid userId) => $"deleted-{userId:N}@{EmailDomain}";
    }
}
