using Cocorra.DAL.AppMetaData;

namespace Cocorra.DAL.DTOS.ProfileDto
{
    public class PreferredLanguageDto
    {
        public string PreferredLanguage { get; set; } = SupportedLanguages.Default;
    }
}
