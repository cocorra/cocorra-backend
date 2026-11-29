using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.BLL.Services.RecycleBin;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.RecycleBinDto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cocorra.API.Controllers
{
    [ApiController]
    [Authorize(Policy = AuthPolicies.AdminOnly)]
    public class RecycleBinController : ControllerBase
    {
        private readonly IRecycleBinService _service;

        public RecycleBinController(IRecycleBinService service)
        {
            _service = service;
        }

        [HttpGet(Router.RecycleBinRouting.List)]
        public async Task<IActionResult> GetList([FromQuery] RecycleBinQueryDto query)
        {
            var actor = User.ToStaffActor();
            if (actor is null)
                return Unauthorized();

            var result = await _service.GetPagedAsync(query, actor);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpGet(Router.RecycleBinRouting.Summary)]
        public async Task<IActionResult> GetSummary()
        {
            var actor = User.ToStaffActor();
            if (actor is null)
                return Unauthorized();

            var result = await _service.GetSummaryAsync(actor);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPost(Router.RecycleBinRouting.Restore)]
        public async Task<IActionResult> Restore([FromRoute] string type, [FromRoute] string id)
        {
            var actor = User.ToStaffActor();
            if (actor is null)
                return Unauthorized();

            var result = await _service.RestoreAsync(type, id, actor);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPost(Router.RecycleBinRouting.Purge)]
        public async Task<IActionResult> Purge([FromRoute] string type, [FromRoute] string id, [FromBody] RecycleBinPurgeDto dto)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var actor = User.ToStaffActor();
            if (actor is null)
                return Unauthorized();

            var result = await _service.PurgeAsync(type, id, dto.Reason, actor);
            return StatusCode((int)result.StatusCode, result);
        }
    }
}
