using Cocorra.DAL.DTOS;
using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Cocorra.API.Authorization;
using Cocorra.API.Hubs;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Cocorra.API.Controllers
{
    [ApiController]
    [Authorize(Policy = AuthPolicies.AdminOrModerator)]
    public class AdminController : ControllerBase
    {
        private readonly IAdminService _adminService;
        private readonly IRealTimeNotifier _realTimeNotifier;
        private readonly IStaffConnectionRevoker _staffConnectionRevoker;

        public AdminController(
            IAdminService adminService,
            IRealTimeNotifier realTimeNotifier,
            IStaffConnectionRevoker staffConnectionRevoker)
        {
            _adminService = adminService;
            _realTimeNotifier = realTimeNotifier;
            _staffConnectionRevoker = staffConnectionRevoker;
        }

        [HttpGet(Router.AdminRouting.GetAll)]
        public async Task<IActionResult> GetAllUsers(
            [FromQuery] string? search,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 10, [FromQuery] AccountFilters? filters = null)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);

            var result = await _adminService.GetAllUsersAsync(
                search,
                page,
                pageSize,
                callerIsAdmin: User.IsInRole(AppRoles.Admin), filters: filters);
            return Ok(result);
        }

        [HttpGet(Router.AdminRouting.GetById)]
        public async Task<IActionResult> GetUserById([FromRoute] Guid id)
        {
            var result = await _adminService.GetUserByIdAsync(id, callerIsAdmin: User.IsInRole(AppRoles.Admin));
            if (!result.Succeeded)
                return StatusCode((int)result.StatusCode, result);

            return Ok(result);
        }

        [Authorize(Policy = AuthPolicies.AdminOnly)]
        [HttpGet(Router.AdminRouting.VoiceUrl)]
        public async Task<IActionResult> GetUserVoiceUrl([FromRoute] Guid id)
        {
            var result = await _adminService.GetUserVoiceUrlAsync(id);
            return StatusCode((int)result.StatusCode, result);
        }

        [HttpPut(Router.AdminRouting.ChangeStatus)]
        public async Task<IActionResult> ChangeStatus([FromRoute] Guid id, [FromBody] ChangeStatusDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            if (!model.NewStatus.HasValue)
            {
                return BadRequest(new { succeeded = false, message = "NewStatus is required." });
            }

            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var actorGuid))
            {
                return BadRequest(new { succeeded = false, message = "Could not resolve the acting admin identity." });
            }

            if (actorGuid == id)
            {
                return BadRequest(new { succeeded = false, message = "You cannot change your own status." });
            }

            var newStatus = model.NewStatus.Value;
            var result = await _adminService.ChangeUserStatusAsync(
                id,
                newStatus,
                model.Reason,
                actorGuid,
                callerIsAdmin: User.IsInRole(AppRoles.Admin));
            if (!result.Succeeded)
                return StatusCode((int)result.StatusCode, result);

            await TerminateUserSessionAsync(id, newStatus, result.SessionRevoked);

            return Ok(result);
        }

        [Authorize(Policy = AuthPolicies.AdminOnly)]
        [HttpPut(Router.AdminRouting.BulkChangeStatus)]
        public async Task<IActionResult> BulkChangeStatus([FromBody] BulkChangeStatusDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var adminId);

            var result = await _adminService.BulkChangeUserStatusAsync(model, adminId);
            if (!result.Succeeded)
                return StatusCode((int)result.StatusCode, result);

            var succeededItems = result.Data!.Results.Where(r => r.Succeeded).ToList();
            if (model.NewStatus is { } bulkStatus)
            {
                foreach (var item in succeededItems)
                {
                    await TerminateUserSessionAsync(item.UserId, bulkStatus, item.SessionRevoked);
                }
            }

            return Ok(result);
        }

        [HttpGet(Router.AdminRouting.Stats)]
        public async Task<IActionResult> GetDashboardStats()
        {
            var result = await _adminService.GetDashboardStatsAsync(callerIsAdmin: User.IsInRole(AppRoles.Admin));
            return Ok(result);
        }

        [Authorize(Policy = AuthPolicies.AdminOnly)]
        [HttpPost(Router.AdminRouting.Prefix + "/BlockDeviceAndEmail")]
        public async Task<IActionResult> BlockDeviceAndEmail([FromBody] BlockDeviceAndEmailDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var adminEmail = User.FindFirstValue(ClaimTypes.Email);
            if (string.Equals(adminEmail, model.Email, StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new { succeeded = false, message = "You cannot perform this action on yourself." });
            }

            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var adminGuid))
            {
                return BadRequest(new { succeeded = false, message = "Could not resolve the acting admin identity." });
            }

            var result = await _adminService.BlockDeviceAndEmailAsync(model, adminGuid);

            // A failed device block still leaves the account banned, so the user must be disconnected.
            if (result.Data is { AccountBanned: true } banned)
            {
                await _realTimeNotifier.ForceLogoutAsync(
                    banned.UserId,
                    SessionTerminationReasons.AccountBanned,
                    DateTimeOffset.MaxValue);
            }

            return result.Succeeded ? Ok(result) : StatusCode((int)result.StatusCode, result);
        }

        [Authorize(Policy = AuthPolicies.AdminOnly)]
        [HttpPost(Router.AdminRouting.BroadcastNotification)]
        [HttpPost(Router.AdminRouting.Prefix + "/Notifications/Broadcast")]
        public async Task<IActionResult> BroadcastNotification([FromBody] SendBroadcastNotificationDto model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            if (string.IsNullOrWhiteSpace(model.Body))
            {
                return BadRequest(new { succeeded = false, message = "Notification body or message is required." });
            }

            if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var adminGuid))
            {
                return BadRequest(new { succeeded = false, message = "Could not resolve the acting admin identity." });
            }

            var result = await _adminService.BroadcastNotificationAsync(model, adminGuid);
            if (!result.Succeeded)
                return StatusCode((int)result.StatusCode, result);

            return Ok(result);
        }

        private Task TerminateUserSessionAsync(Guid userId, UserStatus newStatus, bool sessionRevoked)
        {
            if (newStatus == UserStatus.Banned)
            {
                return _realTimeNotifier.ForceLogoutAsync(
                    userId,
                    SessionTerminationReasons.AccountBanned,
                    DateTimeOffset.MaxValue);
            }

            if (newStatus == UserStatus.Rejected)
            {
                return _realTimeNotifier.ForceDisconnectAsync(
                    userId,
                    SessionTerminationReasons.AccountRejected);
            }

            return sessionRevoked ? _staffConnectionRevoker.RevokeAsync(userId) : Task.CompletedTask;
        }
    }
}
