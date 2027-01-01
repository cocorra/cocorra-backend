using System;

namespace Cocorra.DAL.AppMetaData
{
    /// <summary>
    /// Cocorra is an adults-only (18+) platform. Every DTO that accepts an age validates
    /// against these bounds so sign-up, profile edits and admin-created accounts agree.
    /// </summary>
    public static class AgePolicy
    {
        public const int MinimumAge = 18;
        public const int MaximumAge = 120;
        public const string RangeErrorMessage = "You must be at least 18 years old to use Cocorra.";

        // The earliest time zone on Earth: a birthday counts as soon as it starts for the user,
        // so nobody who is 18 where she lives is refused because the server is still a day behind.
        private static readonly TimeSpan EarliestUtcOffset = TimeSpan.FromHours(14);

        public static bool IsAllowed(int age) => age is >= MinimumAge and <= MaximumAge;

        public static int AgeFromBirthDate(DateOnly birthDate, DateTime utcNow)
        {
            var today = DateOnly.FromDateTime(utcNow.Add(EarliestUtcOffset));
            var age = today.Year - birthDate.Year;
            return birthDate > today.AddYears(-age) ? age - 1 : age;
        }
    }
}
