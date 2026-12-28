using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.BLL.Services.ProfileService;
using Cocorra.DAL.DTOS.ProfileDto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Cocorra.API.Controllers
{
    // Separate from ProfileController because its class-level [Authorize] enforces Active users only
    // and combines with method attributes via AND, while Pending and ReRecord users also need to set
    // their language to receive localized verification notifications.
    [ApiController]
    [Route("api/Profile/language")]
    [Authorize(Policy = AuthPolicies.VerificationOnly)]
    public class LanguagePreferenceController : ControllerBase
    {
        private readonly ILanguagePreferenceService _languagePreferenceService;

        public LanguagePreferenceController(ILanguagePreferenceService languagePreferenceService)
        {
            _languagePreferenceService = languagePreferenceService;
        }

        [HttpGet]
        public async Task<IActionResult> GetPreferredLanguage()
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdString, out var userId))
                return Unauthorized();

            var result = await _languagePreferenceService.GetPreferredLanguageAsync(userId);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPut]
        public async Task<IActionResult> UpdatePreferredLanguage(
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] UpdatePreferredLanguageDto? dto)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdString, out var userId))
                return Unauthorized();

            var result = await _languagePreferenceService.UpdatePreferredLanguageAsync(userId, dto);
            return StatusCode((int)result.StatusCode, result);
        }
    }
}
