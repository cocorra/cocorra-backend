using System;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.ProfileDto;
using Cocorra.DAL.Repository.UserRepository;

namespace Cocorra.BLL.Services.ProfileService
{
    public class LanguagePreferenceService : ResponseHandler, ILanguagePreferenceService
    {
        public const string UnsupportedLanguageMessage = "Unsupported language. Use 'ar' or 'en'.";
        public const string UserNotFoundMessage = "User not found.";

        private readonly IUserRepository _userRepository;

        public LanguagePreferenceService(IUserRepository userRepository)
        {
            _userRepository = userRepository;
        }

        public async Task<Response<PreferredLanguageDto>> GetPreferredLanguageAsync(Guid userId)
        {
            var language = await _userRepository.GetPreferredLanguageAsync(userId);
            if (language is null)
                return NotFound<PreferredLanguageDto>(UserNotFoundMessage).WithErrorCode(ErrorCodes.UserNotFound);

            return Success(new PreferredLanguageDto
            {
                PreferredLanguage = SupportedLanguages.OrDefault(language)
            });
        }

        public async Task<Response<PreferredLanguageDto>> UpdatePreferredLanguageAsync(Guid userId, UpdatePreferredLanguageDto? dto)
        {
            if (!SupportedLanguages.TryNormalize(dto?.Language, out var normalized))
                return BadRequest<PreferredLanguageDto>(UnsupportedLanguageMessage)
                    .WithErrorCode(ErrorCodes.UnsupportedLanguage);

            var updated = await _userRepository.SetPreferredLanguageAsync(userId, normalized);
            if (!updated)
                return NotFound<PreferredLanguageDto>(UserNotFoundMessage)
                    .WithErrorCode(ErrorCodes.UserNotFound);

            return Success(new PreferredLanguageDto
            {
                PreferredLanguage = normalized
            });
        }
    }
}
