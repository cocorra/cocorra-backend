using System.Text.RegularExpressions;

namespace Cocorra.DAL.Models
{
    /// <summary>
    /// The name shown for a user, which depends on who is looking. Registration stores the email
    /// address as UserName, so neither may reach another member.
    /// </summary>
    public static partial class UserDisplayName
    {
        /// <summary>
        /// For anything another member can receive. Empty when the user has no usable name: the
        /// apps show their own translated text for an empty name.
        /// </summary>
        public static string ForMembers(string? firstName, string? lastName)
        {
            var fullName = FullNameOf(firstName, lastName);
            return EmailAddress().IsMatch(fullName) ? string.Empty : fullName;
        }

        /// <inheritdoc cref="ForMembers(string?, string?)"/>
        public static string ForMembers(ApplicationUser? user) =>
            user == null ? string.Empty : ForMembers(user.FirstName, user.LastName);

        /// <summary>
        /// For staff screens and audit entries only: an unnamed account is identified by its
        /// UserName or email.
        /// </summary>
        public static string? ForStaff(string? firstName, string? lastName, string? userName, string? email)
        {
            var fullName = FullNameOf(firstName, lastName);
            if (fullName.Length > 0) return fullName;
            if (!string.IsNullOrWhiteSpace(userName)) return userName.Trim();
            return string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        }

        /// <inheritdoc cref="ForStaff(string?, string?, string?, string?)"/>
        public static string ForStaff(ApplicationUser? user, string fallback) =>
            user == null
                ? fallback
                : ForStaff(user.FirstName, user.LastName, user.UserName, user.Email) ?? fallback;

        private static string FullNameOf(string? firstName, string? lastName) =>
            $"{firstName} {lastName}".Trim();

        [GeneratedRegex(@"[^\s@]@[^\s@]+\.[^\s@]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
        private static partial Regex EmailAddress();
    }
}
