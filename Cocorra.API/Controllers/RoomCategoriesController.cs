using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.BLL.Services.RoomCategoryService;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.RoomCategoryDto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cocorra.API.Controllers;

[ApiController]
[Authorize]
public class RoomCategoriesController : ControllerBase
{
    private readonly IRoomCategoryService _categoryService;

    public RoomCategoriesController(IRoomCategoryService categoryService)
    {
        _categoryService = categoryService;
    }

    [HttpGet(Router.RoomRouting.Categories)]
    public async Task<IActionResult> GetActiveCategories()
    {
        var result = await _categoryService.GetActiveAsync();
        return StatusCode((int)result.StatusCode, result);
    }

    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [HttpGet(Router.RoomCategoryAdminRouting.List)]
    public async Task<IActionResult> GetAllForAdmin()
    {
        var result = await _categoryService.GetAllForAdminAsync();
        return StatusCode((int)result.StatusCode, result);
    }

    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [HttpPost(Router.RoomCategoryAdminRouting.Create)]
    public async Task<IActionResult> Create([FromBody] CreateRoomCategoryDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var actor = User.ToStaffActor();
        if (actor is null)
            return Unauthorized();

        var result = await _categoryService.CreateAsync(dto, actor);
        return StatusCode((int)result.StatusCode, result);
    }

    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [HttpPut(Router.RoomCategoryAdminRouting.ById)]
    public async Task<IActionResult> Update([FromRoute] int id, [FromBody] UpdateRoomCategoryDto dto)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var actor = User.ToStaffActor();
        if (actor is null)
            return Unauthorized();

        var result = await _categoryService.UpdateAsync(id, dto, actor);
        return StatusCode((int)result.StatusCode, result);
    }

    [Authorize(Policy = AuthPolicies.AdminOnly)]
    [HttpDelete(Router.RoomCategoryAdminRouting.ById)]
    public async Task<IActionResult> Delete([FromRoute] int id)
    {
        var actor = User.ToStaffActor();
        if (actor is null)
            return Unauthorized();

        var result = await _categoryService.DeleteAsync(id, actor);
        return StatusCode((int)result.StatusCode, result);
    }
}
