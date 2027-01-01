using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.Storage;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.DTOS.Role;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.SupportRepository;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Cocorra.BLL.Services.RolesService
{
    public class RolesService : ResponseHandler, IRolesService
    {
        private readonly RoleManager<IdentityRole<Guid>> _roleManager;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IAuditLogService _auditLog;
        private readonly AppDbContext _context;
        private readonly IPrivateFileUrlIssuer _fileUrls;

        public RolesService(
            RoleManager<IdentityRole<Guid>> roleManager,
            UserManager<ApplicationUser> userManager,
            IAuditLogService auditLog,
            AppDbContext context,
            IPrivateFileUrlIssuer fileUrls)
        {
            _roleManager = roleManager;
            _userManager = userManager;
            _auditLog = auditLog;
            _context = context;
            _fileUrls = fileUrls;
        }

        public async Task<Response<List<RoleDto>>> GetRolesAsync()
        {
            var roles = await _roleManager.Roles.ToListAsync();
            var displayNames = await LoadDisplayNamesAsync();
            return Success(roles.Select(r => ToDto(r, displayNames)).ToList());
        }

        public async Task<Response<RoleDto>> GetRoleByIdAsync(string roleId)
        {
            var role = await _roleManager.FindByIdAsync(roleId);
            if (role == null) return BadRequest<RoleDto>("Role not found");
            return Success(ToDto(role, await LoadDisplayNamesAsync()));
        }

        public async Task<Response<RoleDto>> UpdateRoleDisplayNameAsync(string roleId, UpdateRoleDisplayNameDto model, Guid actorUserId)
        {
            var role = await _roleManager.FindByIdAsync(roleId);
            if (role == null) return BadRequest<RoleDto>("Role not found");

            var requested = model.DisplayName?.Trim() ?? string.Empty;
            if (requested == role.Name) requested = string.Empty;

            if (requested.Length > RoleDisplayName.MaxLength)
                return BadRequest<RoleDto>($"Display name must be at most {RoleDisplayName.MaxLength} characters.");

            var displayNames = await LoadDisplayNamesAsync();
            var current = displayNames.GetValueOrDefault(role.Id) ?? string.Empty;
            if (requested == current)
                return BadRequest<RoleDto>("No changes detected.");

            if (requested.Length > 0)
            {
                var allRoles = await _roleManager.Roles.ToListAsync();
                var clash = allRoles.Any(r => r.Id != role.Id &&
                    string.Equals(ToDto(r, displayNames).DisplayName, requested, StringComparison.OrdinalIgnoreCase));
                if (clash)
                    return BadRequest<RoleDto>($"Another role is already shown as '{requested}'.");
            }

            var row = await _context.RoleDisplayNames.FindAsync(role.Id);
            if (requested.Length == 0)
            {
                if (row != null) _context.RoleDisplayNames.Remove(row);
            }
            else
            {
                if (row == null)
                {
                    row = new RoleDisplayName { RoleId = role.Id };
                    _context.RoleDisplayNames.Add(row);
                }
                row.DisplayName = requested;
                row.UpdatedAtUtc = DateTime.UtcNow;
                row.UpdatedByUserId = actorUserId;
            }
            await _context.SaveChangesAsync();

            var from = current.Length > 0 ? current : role.Name!;
            var to = requested.Length > 0 ? requested : role.Name!;

            await _auditLog.RecordAsync(new AuditEntry(
                AuditActions.RoleDisplayNameChanged,
                actorUserId,
                null,
                role.Name,
                new { roleName = role.Name, from, to })
            {
                Category = AuditCategories.Roles,
                EntityType = AuditEntityTypes.Role,
                EntityId = role.Id.ToString(),
                FromState = from,
                ToState = to
            });

            return Success(new RoleDto { Id = role.Id.ToString(), Name = role.Name!, DisplayName = to });
        }

        private Task<Dictionary<Guid, string>> LoadDisplayNamesAsync() =>
            _context.RoleDisplayNames.AsNoTracking().ToDictionaryAsync(x => x.RoleId, x => x.DisplayName);

        private static RoleDto ToDto(IdentityRole<Guid> role, IReadOnlyDictionary<Guid, string> displayNames) => new()
        {
            Id = role.Id.ToString(),
            Name = role.Name!,
            DisplayName = displayNames.GetValueOrDefault(role.Id) ?? role.Name!
        };

        private sealed record RoleReplacementOutcome(
            bool Committed,
            Response<string> Response,
            string? TargetEmail = null,
            List<string>? Added = null,
            List<string>? Removed = null);

        public async Task<Response<string>> ManageUserRolesAsync(ManageUserRolesDto model, Guid actorUserId)
        {
            var inputError = ValidateManageUserRolesInput(model, actorUserId);
            if (inputError != null)
                return inputError;

            var strategy = _context.Database.CreateExecutionStrategy();
            var outcome = await strategy.ExecuteAsync(() => ExecuteRoleReplacementAsync(model));

            if (!outcome.Committed)
                return outcome.Response;

            await _auditLog.RecordAsync(new AuditEntry(
                AuditActions.UserRolesChanged,
                actorUserId,
                model.UserId,
                outcome.TargetEmail,
                new { added = outcome.Added, removed = outcome.Removed })
            {
                Category = AuditCategories.Roles,
                EntityType = AuditEntityTypes.User,
                EntityId = model.UserId.ToString()
            });

            return outcome.Response;
        }

        private Response<string>? ValidateManageUserRolesInput(ManageUserRolesDto? model, Guid actorUserId)
        {
            if (model == null)
                return BadRequest<string>("Invalid role update request.");

            if (model.UserId == Guid.Empty)
                return BadRequest<string>("User not found");

            if (model.UserId == actorUserId)
                return BadRequest<string>("You cannot modify your own roles.");

            if (model.Roles == null || model.Roles.Count == 0)
                return BadRequest<string>("At least one role is required.");

            if (model.Roles.Any(string.IsNullOrWhiteSpace))
                return BadRequest<string>("Role names cannot be blank.");

            if (model.ExpectedRoles != null && model.ExpectedRoles.Any(string.IsNullOrWhiteSpace))
                return BadRequest<string>("Expected role names cannot be blank.");

            return null;
        }

        private async Task<RoleReplacementOutcome> ExecuteRoleReplacementAsync(ManageUserRolesDto model)
        {
            var isRelational = _context.Database.IsRelational();
            await using var transaction = isRelational
                ? await _context.Database.BeginTransactionAsync()
                : null;

            async Task<RoleReplacementOutcome> RollbackAsync(Response<string> response)
            {
                if (transaction != null)
                    await transaction.RollbackAsync();

                _context.ChangeTracker.Clear();
                return new RoleReplacementOutcome(false, response);
            }

            try
            {
                var (user, userError) = await LoadAndLockRoleTargetAsync(model.UserId, isRelational);
                if (userError != null)
                    return await RollbackAsync(userError);

                var currentRoles = await LoadUserRoleNamesAsync(user!.Id);
                if (currentRoles.Contains(AppRoles.Admin, StringComparer.OrdinalIgnoreCase))
                    return await RollbackAsync(BadRequest<string>("Cannot modify roles of an Admin account."));

                var (resolvedRoles, roleError) = await ValidateAndResolveAssignableRolesAsync(
                    model.Roles,
                    "Cannot assign the Admin role through this endpoint.");
                if (roleError != null)
                    return await RollbackAsync(BadRequest<string>(roleError));

                var expectedRolesError = await VerifyExpectedRolesAsync(model.ExpectedRoles, currentRoles);
                if (expectedRolesError != null)
                    return await RollbackAsync(expectedRolesError);

                var rolesToAdd = resolvedRoles.Except(currentRoles, StringComparer.OrdinalIgnoreCase).ToList();
                var rolesToRemove = currentRoles.Except(resolvedRoles, StringComparer.OrdinalIgnoreCase).ToList();
                if (!rolesToAdd.Any() && !rolesToRemove.Any())
                    return await RollbackAsync(BadRequest<string>("No changes detected."));

                var mutationError = await ApplyRoleMutationsAsync(user, resolvedRoles, rolesToAdd, rolesToRemove);
                if (mutationError != null)
                    return await RollbackAsync(mutationError);

                if (transaction != null)
                    await transaction.CommitAsync();

                return new RoleReplacementOutcome(
                    true,
                    Success("User roles updated successfully"),
                    user.Email,
                    rolesToAdd,
                    rolesToRemove);
            }
            catch (DbUpdateConcurrencyException)
            {
                return await RollbackAsync(Conflict<string>(
                    "The user's roles were modified by another request. Reload and try again."));
            }
            catch
            {
                _context.ChangeTracker.Clear();
                throw;
            }
        }

        private async Task<(ApplicationUser? User, Response<string>? Error)> LoadAndLockRoleTargetAsync(
            Guid userId,
            bool isRelational)
        {
            if (isRelational)
            {
                // Acquire a row-level write lock on the target user before reading AspNetUserRoles so
                // concurrent role replacements on the same account serialize without deadlocking.
                var locked = await _context.Users
                    .Where(u => u.Id == userId)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.ConcurrencyStamp, u => u.ConcurrencyStamp));
                if (locked == 0)
                    return (null, BadRequest<string>("User not found"));
            }

            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null)
                return (null, BadRequest<string>("User not found"));

            if (isRelational)
                await _context.Entry(user).ReloadAsync();

            if (user.Status == UserStatus.Deleted)
                return (null, Conflict<string>("User account has already been deleted."));

            return (user, null);
        }

        private async Task<Response<string>?> VerifyExpectedRolesAsync(
            List<string>? expectedRoles,
            List<string> currentRoles)
        {
            if (expectedRoles == null)
                return null;

            var (resolvedExpectedRoles, expectedRoleError) = await ValidateAndResolveExistingRolesAsync(
                expectedRoles,
                "Expected role");
            if (expectedRoleError != null)
                return BadRequest<string>(expectedRoleError);

            var currentRoleSet = new HashSet<string>(currentRoles, StringComparer.OrdinalIgnoreCase);
            if (!currentRoleSet.SetEquals(resolvedExpectedRoles))
            {
                return Conflict<string>(
                    "The user's roles have changed since they were loaded. Reload and try again.");
            }

            return null;
        }

        private async Task<Response<string>?> ApplyRoleMutationsAsync(
            ApplicationUser user,
            List<string> resolvedRoles,
            List<string> rolesToAdd,
            List<string> rolesToRemove)
        {
            if (rolesToAdd.Any())
            {
                var addResult = await _userManager.AddToRolesAsync(user, rolesToAdd);
                if (!addResult.Succeeded)
                    return ToIdentityFailureResponse("Failed to add roles", addResult);
            }

            if (rolesToRemove.Any())
            {
                var removeResult = await _userManager.RemoveFromRolesAsync(user, rolesToRemove);
                if (!removeResult.Succeeded)
                    return ToIdentityFailureResponse("Failed to remove roles", removeResult);
            }

            var stampResult = await _userManager.UpdateSecurityStampAsync(user);
            if (!stampResult.Succeeded)
                return ToIdentityFailureResponse("Failed to update user security stamp", stampResult);

            var removedModerator = rolesToRemove.Contains(AppRoles.Moderator, StringComparer.OrdinalIgnoreCase);
            var holdsAdmin = resolvedRoles.Contains(AppRoles.Admin, StringComparer.OrdinalIgnoreCase);
            if (removedModerator && !holdsAdmin)
            {
                await SupportRepository.ReleaseActiveChatsForStaffAsync(_context, user.Id.ToString());
            }

            return null;
        }

        private Task<List<string>> LoadUserRoleNamesAsync(Guid userId) =>
            (from userRole in _context.UserRoles.AsNoTracking()
             join role in _context.Roles.AsNoTracking() on userRole.RoleId equals role.Id
             where userRole.UserId == userId && role.Name != null
             select role.Name!)
            .ToListAsync();

        private Response<string> ToIdentityFailureResponse(string prefix, IdentityResult result)
        {
            var isConcurrencyConflict = result.Errors.Any(e =>
                string.Equals(e.Code, nameof(IdentityErrorDescriber.ConcurrencyFailure), StringComparison.OrdinalIgnoreCase));

            if (isConcurrencyConflict)
                return Conflict<string>("The user's roles were modified by another request. Reload and try again.");

            return BadRequest<string>($"{prefix}: {string.Join(", ", result.Errors.Select(e => e.Description))}");
        }

        public async Task<Response<List<UserDto>>> GetUsersInRoleAsync(string roleName, Cocorra.DAL.DTOS.AccountFilters? filters = null)
        {
            if (!await _roleManager.RoleExistsAsync(roleName))
                return BadRequest<List<UserDto>>("Role not found");

            filters ??= new();
            filters.Role = roleName;
            var size = filters.PageSize.HasValue ? Math.Clamp(filters.PageSize.Value, 1, 100) : int.MaxValue;
            var page = Math.Clamp(filters.PageNumber, 1, int.MaxValue / size);
            var repository = new Cocorra.DAL.Repository.UserRepository.UserRepository(_context);
            var (totalCount, rows) = await repository.GetPaginatedUsersWithRolesAsync(
                filters.Search, page, size, filters: filters);
            var users = rows.ToList();
            foreach (var user in users)
            {
                user.HasVoice = _fileUrls.HasFile(user.VoicePath);
                user.VoicePath = null;
            }
            return Success(users, new { totalCount });
        }

        public async Task<Response<UserDto>> CreateUserWithRoleAsync(CreateUserDto model, Guid actorUserId)
        {
            if (string.IsNullOrWhiteSpace(model.Email))
                return BadRequest<UserDto>("Email is required.");

            var requestedRoles = ExtractRequestedRoles(model);
            var (rolesToAssign, roleError) = await ValidateAndResolveAssignableRolesAsync(
                requestedRoles,
                "Cannot assign the Admin role through this endpoint.");
            if (roleError != null)
                return BadRequest<UserDto>(roleError);

            var normalizedEmail = model.Email.Trim();
            var existingUser = await _userManager.FindByEmailAsync(normalizedEmail);
            if (existingUser != null)
                return BadRequest<UserDto>("A user with this email already exists.");

            var user = new ApplicationUser
            {
                UserName = normalizedEmail,
                Email = normalizedEmail,
                FirstName = model.FirstName?.Trim() ?? string.Empty,
                LastName = model.LastName?.Trim() ?? string.Empty,
                Age = model.Age > 0 ? model.Age : 25,
                EmailConfirmed = true,
                Status = UserStatus.Active,
                SecurityStamp = Guid.NewGuid().ToString(),
                CreatedAt = DateTime.UtcNow
            };

            var createResult = await _userManager.CreateAsync(user, model.Password);
            if (!createResult.Succeeded)
            {
                var errors = string.Join("; ", createResult.Errors.Select(e => e.Description));
                return BadRequest<UserDto>($"Failed to create user: {errors}");
            }

            var roleResult = await _userManager.AddToRolesAsync(user, rolesToAssign);
            if (!roleResult.Succeeded)
            {
                var errors = string.Join("; ", roleResult.Errors.Select(e => e.Description));
                return BadRequest<UserDto>($"User created, but role assignment failed: {errors}");
            }

            await _auditLog.RecordAsync(new AuditEntry(
                AuditActions.UserCreatedWithRole,
                actorUserId,
                user.Id,
                user.Email,
                new { roles = rolesToAssign })
            {
                Category = AuditCategories.Roles,
                EntityType = AuditEntityTypes.User,
                EntityId = user.Id.ToString()
            });

            var userDto = new UserDto
            {
                Id = user.Id.ToString(),
                FullName = $"{user.FirstName} {user.LastName}".Trim(),
                Email = user.Email,
                Age = user.Age,
                MBTI = user.MBTI ?? "N/A",
                Status = user.Status.ToString(),
                CreatedAt = user.CreatedAt,
                Roles = rolesToAssign
            };

            return Success(userDto);
        }

        private static List<string> ExtractRequestedRoles(CreateUserDto model)
        {
            var requested = new List<string>();
            if (model.Roles != null && model.Roles.Any())
            {
                requested.AddRange(model.Roles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()));
            }
            else if (!string.IsNullOrWhiteSpace(model.Role))
            {
                requested.Add(model.Role.Trim());
            }

            if (requested.Count == 0)
            {
                requested.Add(AppRoles.User);
            }

            return requested;
        }

        private async Task<(List<string> ResolvedRoles, string? ErrorMessage)> ValidateAndResolveAssignableRolesAsync(
            IEnumerable<string> requestedRoles,
            string adminRefusalMessage)
        {
            var resolved = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawRole in requestedRoles)
            {
                var role = rawRole?.Trim();
                if (string.IsNullOrEmpty(role))
                    return (resolved, "Role names cannot be blank.");

                if (role.Equals(AppRoles.Admin, StringComparison.OrdinalIgnoreCase))
                    return (resolved, adminRefusalMessage);

                var roleEntity = await _roleManager.FindByNameAsync(role);
                if (roleEntity == null || string.IsNullOrEmpty(roleEntity.Name))
                    return (resolved, $"Role '{role}' does not exist in the system.");

                if (seen.Add(roleEntity.Name))
                    resolved.Add(roleEntity.Name);
            }

            return (resolved, null);
        }

        private async Task<(HashSet<string> ResolvedRoles, string? ErrorMessage)> ValidateAndResolveExistingRolesAsync(
            IEnumerable<string> requestedRoles,
            string roleLabel)
        {
            var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawRole in requestedRoles)
            {
                var role = rawRole?.Trim();
                if (string.IsNullOrEmpty(role))
                    return (resolved, $"{roleLabel} names cannot be blank.");

                var roleEntity = await _roleManager.FindByNameAsync(role);
                if (roleEntity == null || string.IsNullOrEmpty(roleEntity.Name))
                    return (resolved, $"{roleLabel} '{role}' does not exist in the system.");

                resolved.Add(roleEntity.Name);
            }

            return (resolved, null);
        }
    }
}
