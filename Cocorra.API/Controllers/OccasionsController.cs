using Cocorra.BLL.Base;
using Cocorra.BLL.Services.Occasions;
using Cocorra.DAL.AppMetaData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Cocorra.API.Controllers;

[ApiController]
public class OccasionsController : ControllerBase
{
    private readonly OccasionOptions _options;

    public OccasionsController(IOptionsSnapshot<OccasionOptions> options)
    {
        _options = options.Value;
    }

    [AllowAnonymous] // The splash screen shows the occasion before anybody signs in.
    [HttpGet(Router.OccasionRouting.Dates)]
    public IActionResult GetCorrectedDates() =>
        Ok(new ResponseHandler().Success(_options.CorrectedDates));
}
