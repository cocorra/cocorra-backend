using Cocorra.API.Authorization;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.AppMetaData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cocorra.API.Controllers;

/// <summary>Titles used lately across all hosts, offered while creating a room.</summary>
[ApiController]
[Authorize]
public class RoomTopicsController : ControllerBase
{
    private readonly IRecentRoomTopicService _topicService;

    public RoomTopicsController(IRecentRoomTopicService topicService)
    {
        _topicService = topicService;
    }

    [Authorize(Policy = AuthPolicies.AdminCoachOrModerator)]
    [HttpGet(Router.RoomRouting.RecentTopics)]
    public async Task<IActionResult> GetRecentTopics()
    {
        var result = await _topicService.GetRecentAsync();
        return StatusCode((int)result.StatusCode, result);
    }
}
