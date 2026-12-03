using Cocorra.API.Authorization;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using System;
using System.Security.Claims;
using System.Threading.Tasks;

namespace Cocorra.API.Controllers
{
    /// <summary>
    /// Private (link-only) rooms: share links, the host-approval waiting room, and
    /// title/description suggestions for new rooms.
    /// </summary>
    [ApiController]
    [Authorize]
    public class PrivateRoomsController : ControllerBase
    {
        private readonly IRoomShareLinkService _shareLinkService;
        private readonly IRoomCreationSuggestionService _suggestionService;
        private readonly IRoomJoinRequestService _joinRequestService;

        public PrivateRoomsController(
            IRoomShareLinkService shareLinkService,
            IRoomCreationSuggestionService suggestionService,
            IRoomJoinRequestService joinRequestService)
        {
            _shareLinkService = shareLinkService;
            _suggestionService = suggestionService;
            _joinRequestService = joinRequestService;
        }

        [HttpGet(Router.RoomRouting.ShareLink)]
        public async Task<IActionResult> GetShareLink([FromRoute] Guid roomId)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _shareLinkService.GetShareLinkAsync(roomId, userId, User.IsInRole(AppRoles.Admin));
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPost(Router.RoomRouting.RegenerateShareLink)]
        public async Task<IActionResult> RegenerateShareLink([FromRoute] Guid roomId)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _shareLinkService.RegenerateShareLinkAsync(roomId, userId, User.IsInRole(AppRoles.Admin));
            return StatusCode((int)result.StatusCode, result);
        }

        // Rate limited because every miss tells the caller a guessed token is wrong.
        [EnableRateLimiting("invites")]
        [HttpGet(Router.RoomRouting.ByInvite)]
        public async Task<IActionResult> ResolveByInvite([FromRoute] string inviteToken)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _shareLinkService.ResolveByInviteTokenAsync(inviteToken, userId);
            return StatusCode((int)result.StatusCode, result);
        }

        [Authorize(Policy = AuthPolicies.AdminCoachOrModerator)]
        [HttpGet(Router.RoomRouting.CreationSuggestions)]
        public async Task<IActionResult> GetCreationSuggestions([FromQuery] bool? isPrivate = null)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _suggestionService.GetSuggestionsAsync(userId, isPrivate);
            return StatusCode((int)result.StatusCode, result);
        }

        [EnableRateLimiting("invites")]
        [HttpPost(Router.RoomRouting.RequestJoin)]
        public async Task<IActionResult> RequestJoin(
            [FromRoute] Guid roomId,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JoinRoomRequestDto? dto)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _joinRequestService.RequestJoinAsync(roomId, userId, dto?.InviteToken);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpGet(Router.RoomRouting.JoinRequests)]
        public async Task<IActionResult> GetJoinRequests([FromRoute] Guid roomId)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _joinRequestService.GetPendingRequestsAsync(roomId, userId, User.IsInRole(AppRoles.Admin));
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPost(Router.RoomRouting.RespondToJoinRequest)]
        public async Task<IActionResult> RespondToJoinRequest(
            [FromRoute] Guid roomId,
            [FromRoute(Name = "userId")] Guid targetUserId,
            [FromBody] RespondJoinRequestDto dto)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _joinRequestService.RespondAsync(
                roomId, targetUserId, dto.Approve!.Value, userId, User.IsInRole(AppRoles.Admin));
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPost(Router.RoomRouting.ApproveAllJoinRequests)]
        public async Task<IActionResult> ApproveAllJoinRequests([FromRoute] Guid roomId)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _joinRequestService.ApproveAllAsync(roomId, userId, User.IsInRole(AppRoles.Admin));
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpGet(Router.RoomRouting.MyJoinStatus)]
        public async Task<IActionResult> GetMyJoinStatus([FromRoute] Guid roomId)
        {
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _joinRequestService.GetMyJoinStatusAsync(roomId, userId);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPut(Router.RoomRouting.HostApproval)]
        public async Task<IActionResult> SetHostApproval([FromRoute] Guid roomId, [FromBody] SetHostApprovalDto dto)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            if (!TryGetUserId(out var userId)) return Unauthorized();

            var result = await _joinRequestService.SetHostApprovalAsync(
                roomId, dto.RequireHostApproval!.Value, userId, User.IsInRole(AppRoles.Admin));
            return StatusCode((int)result.StatusCode, result);
        }

        private bool TryGetUserId(out Guid userId) =>
            Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out userId);
    }
}
