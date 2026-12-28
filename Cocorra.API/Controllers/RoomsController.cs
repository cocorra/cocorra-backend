using Cocorra.API.Authorization;
using Cocorra.API.Filters;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Options;
using System;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;

namespace Cocorra.API.Controllers
{
    [ApiController]
    [Authorize]
    public class RoomsController : ControllerBase
    {
        private readonly IRoomService _roomService;
        private readonly ILiveKitService _liveKitService;
        private readonly LiveKitSettings _liveKitSettings;

        public RoomsController(IRoomService roomService, ILiveKitService liveKitService, IOptions<LiveKitSettings> liveKitSettings)
        {
            _roomService = roomService;
            _liveKitService = liveKitService;
            _liveKitSettings = liveKitSettings.Value;
        }

        [HttpPost(Router.RoomRouting.Create)]
        [Authorize(Policy = AuthPolicies.AdminCoachOrModerator)]
        public async Task<IActionResult> Create([FromForm] CreateRoomDto dto, IFormFile? roomImage)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (string.IsNullOrEmpty(userIdString) || !Guid.TryParse(userIdString, out Guid hostId))
            {
                return Unauthorized("User ID is invalid or missing.");
            }

            var result = await _roomService.CreateRoomAsync(dto, hostId, roomImage);

            if (!result.Succeeded)
                return BadRequest(result);

            return Ok(result);
        }

        [HttpPost(Router.RoomRouting.Join)]
        public async Task<IActionResult> Join(
            [FromRoute] Guid roomId,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JoinRoomRequestDto? dto = null)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userIdString) || !Guid.TryParse(userIdString, out Guid userId))
            {
                return Unauthorized("User ID is invalid or missing.");
            }

            var result = await _roomService.JoinRoomAsync(roomId, userId, dto?.InviteToken);

            // Every other failure stays 400, which is what released app versions expect.
            if (result.StatusCode == HttpStatusCode.Forbidden)
                return StatusCode(StatusCodes.Status403Forbidden, result);

            if (!result.Succeeded)
                return BadRequest(result);

            return Ok(result);
        }

        [HttpPost(Router.RoomRouting.Approve)]
        public async Task<IActionResult> Approve([FromRoute] Guid roomId, [FromRoute] Guid userId)
        {
            var currentUserIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(currentUserIdString, out Guid hostId))
                return Unauthorized();

            var result = await _roomService.ApproveUserAsync(roomId, userId, hostId);

            if (!result.Succeeded) return BadRequest(result);
            return Ok(result);
        }

        [HttpGet(Router.RoomRouting.State)]
        public async Task<IActionResult> GetRoomState([FromRoute] Guid roomId)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userIdString) || !Guid.TryParse(userIdString, out Guid userId))
            {
                return Unauthorized("User ID is invalid or missing.");
            }

            var result = await _roomService.GetRoomStateAsync(roomId, userId);

            if (!result.Succeeded)
                return BadRequest(result);

            return Ok(result);
        }

        // Role is checked in the service (host of this room, or Admin/Coach/Moderator), not by
        // [Authorize(Roles)], because a room's host is a per-room fact the token cannot express.
        [HttpGet(Router.RoomRouting.ParticipantMbti)]
        public async Task<IActionResult> GetParticipantMbti([FromRoute] Guid roomId, [FromRoute] Guid userId)
        {
            var currentUserIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(currentUserIdString, out Guid currentUserId))
                return Unauthorized();

            var result = await _roomService.GetParticipantMbtiAsync(roomId, userId, currentUserId);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpGet(Router.RoomRouting.Feed)]
        public async Task<IActionResult> GetRoomsFeed(
            [FromQuery] RoomCategory? categoryId = null,
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] int? roomCategoryId = null)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdString, out Guid userId)) return Unauthorized();

            if (pageSize > 50) pageSize = 50;
            if (pageNumber < 1) pageNumber = 1;

            var result = await _roomService.GetRoomsFeedAsync(userId, categoryId, pageNumber, pageSize, roomCategoryId);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPost(Router.RoomRouting.ToggleReminder)]
        public async Task<IActionResult> ToggleReminder([FromRoute] Guid roomId)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdString, out Guid userId)) return Unauthorized();

            var result = await _roomService.ToggleReminderAsync(roomId, userId);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPost(Router.RoomRouting.Start)]
        public async Task<IActionResult> StartScheduledRoom([FromRoute] Guid roomId)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdString, out Guid hostId)) return Unauthorized();

            var result = await _roomService.StartScheduledRoomAsync(roomId, hostId);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPost(Router.RoomRouting.End)]
        public async Task<IActionResult> EndRoom([FromRoute] Guid roomId)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdString, out Guid hostId)) return Unauthorized();

            var result = await _roomService.EndRoomAsync(roomId, hostId);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpGet(Router.RoomRouting.Token)]
        public async Task<IActionResult> GetLiveKitToken([FromRoute] Guid roomId)
        {
            var userIdString = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdString, out Guid userId)) return Unauthorized();

            // Delegate to GetRoomStateAsync which already validates participation & generates a token
            var result = await _roomService.GetRoomStateAsync(roomId, userId);
            if (!result.Succeeded)
                return StatusCode((int)result.StatusCode, result);

            return Ok(new
            {
                Succeeded = true,
                Data = new
                {
                    LiveKitToken = result.Data!.LiveKitToken,
                    LiveKitServerUrl = result.Data.LiveKitServerUrl,
                    IceServers = result.Data.IceServers
                }
            });
        }


        /// <summary>
        /// Ended rooms filtered by search, category, host, StartDate [from, to) and feedback
        /// presence; totalCount reflects all matching rooms before pagination.
        /// </summary>
        [Authorize(Policy = AuthPolicies.AdminOnly)]
        [RequireUtcOffset]
        [HttpGet(Router.RoomRouting.AdminHistory)]
        public async Task<IActionResult> GetRoomHistory(
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? search = null,
            [FromQuery] RoomCategory? category = null,
            [FromQuery] Guid? hostId = null,
            [FromQuery] DateTime? from = null,
            [FromQuery] DateTime? to = null,
            [FromQuery] bool? hasFeedback = null,
            [FromQuery] AdminRoomSortField? sortBy = null,
            [FromQuery] SortDirection? sortDir = null,
            [FromQuery] bool? isPrivate = null,
            [FromQuery] RoomCompletion? completionStatus = null,
            [FromQuery] int? roomCategoryId = null)
        {
            var query = BuildAdminRoomListQuery(
                AdminRoomScope.Ended,
                pageNumber,
                pageSize,
                search,
                category,
                hostId,
                from,
                to,
                hasFeedback,
                sortBy ?? AdminRoomSortField.Date,
                sortDir ?? SortDirection.Desc,
                isPrivate) with { CompletionStatus = completionStatus, RoomCategoryId = roomCategoryId };

            var response = await _roomService.GetAdminRoomsAsync(query);
            return StatusCode((int)response.StatusCode, response);
        }

        /// <summary>
        /// Live and Scheduled rooms filtered by search, category, host, StartDate [from, to) and
        /// feedback presence; totalCount reflects all matching rooms before pagination.
        /// </summary>
        [Authorize(Policy = AuthPolicies.AdminOnly)]
        [RequireUtcOffset]
        [HttpGet(Router.RoomRouting.AdminFeed)]
        public async Task<IActionResult> GetAdminRoomsFeed(
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? search = null,
            [FromQuery] RoomCategory? category = null,
            [FromQuery] Guid? hostId = null,
            [FromQuery] DateTime? from = null,
            [FromQuery] DateTime? to = null,
            [FromQuery] bool? hasFeedback = null,
            [FromQuery] AdminRoomSortField? sortBy = null,
            [FromQuery] SortDirection? sortDir = null,
            [FromQuery] bool? isPrivate = null,
            [FromQuery] RoomCompletion? completionStatus = null,
            [FromQuery] int? roomCategoryId = null)
        {
            var query = BuildAdminRoomListQuery(
                AdminRoomScope.Active,
                pageNumber,
                pageSize,
                search,
                category,
                hostId,
                from,
                to,
                hasFeedback,
                sortBy ?? AdminRoomSortField.Status,
                sortDir ?? SortDirection.Asc,
                isPrivate) with { CompletionStatus = completionStatus, RoomCategoryId = roomCategoryId };

            var response = await _roomService.GetAdminRoomsAsync(query);
            return StatusCode((int)response.StatusCode, response);
        }

        /// <summary>
        /// Hosts with at least one room in the requested scope and their room count in that scope.
        /// </summary>
        [Authorize(Policy = AuthPolicies.AdminOnly)]
        [HttpGet(Router.RoomRouting.AdminHosts)]
        public async Task<IActionResult> GetAdminRoomHosts([FromQuery] AdminRoomScope scope = AdminRoomScope.Ended)
        {
            var response = await _roomService.GetAdminRoomHostsAsync(scope);
            return StatusCode((int)response.StatusCode, response);
        }

        // Direct [FromQuery] parameters are required instead of a bound DTO because
        // RequireUtcOffsetAttribute inspects top-level DateTime entries in ActionArguments;
        // revisit if RequireUtcOffsetAttribute is extended to walk complex model properties.
        private static AdminRoomListQuery BuildAdminRoomListQuery(
            AdminRoomScope scope,
            int pageNumber,
            int pageSize,
            string? search,
            RoomCategory? category,
            Guid? hostId,
            DateTime? from,
            DateTime? to,
            bool? hasFeedback,
            AdminRoomSortField sortBy,
            SortDirection sortDir,
            bool? isPrivate) =>
            new(
                Scope: scope,
                Search: string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
                Category: category,
                HostId: hostId,
                From: UtcDateTime.Normalize(from),
                To: UtcDateTime.Normalize(to),
                HasFeedback: hasFeedback,
                SortBy: sortBy,
                SortDir: sortDir,
                PageNumber: Math.Max(1, pageNumber),
                PageSize: Math.Clamp(pageSize, 1, 50))
            {
                IsPrivate = isPrivate
            };
    }
}