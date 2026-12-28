using System;

namespace Cocorra.DAL.AppMetaData
{
    public static class SupportedLanguages
    {
        public const string Arabic = "ar";
        public const string English = "en";
        public const string Default = Arabic;
        public const int MaxLength = 5;

        public static bool TryNormalize(string? value, out string language)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                language = string.Empty;
                return false;
            }

            var trimmed = value.AsSpan().Trim();
            var separatorIndex = trimmed.IndexOfAny('-', '_');
            var primary = separatorIndex >= 0 ? trimmed[..separatorIndex] : trimmed;

            if (primary.Equals(Arabic, StringComparison.OrdinalIgnoreCase))
            {
                language = Arabic;
                return true;
            }

            if (primary.Equals(English, StringComparison.OrdinalIgnoreCase))
            {
                language = English;
                return true;
            }

            language = string.Empty;
            return false;
        }

        public static string OrDefault(string? value) =>
            TryNormalize(value, out var language) ? language : Default;

        public static bool IsEnglish(string? value) => OrDefault(value) == English;
    }
}
