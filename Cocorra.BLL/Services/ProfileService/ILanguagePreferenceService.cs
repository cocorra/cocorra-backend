using System;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.ProfileDto;

namespace Cocorra.BLL.Services.ProfileService
{
    public interface ILanguagePreferenceService
    {
        Task<Response<PreferredLanguageDto>> GetPreferredLanguageAsync(Guid userId);
        Task<Response<PreferredLanguageDto>> UpdatePreferredLanguageAsync(Guid userId, UpdatePreferredLanguageDto? dto);
    }
}
