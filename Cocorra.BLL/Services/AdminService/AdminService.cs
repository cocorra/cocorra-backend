using Cocorra.DAL.DTOS;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.Storage;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.DTOS.StorageDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.SupportRepository;
using Cocorra.DAL.Repository.UserRepository;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Cocorra.BLL.Services.AdminService
{
    public class AdminService : ResponseHandler, IAdminService
    {
        private const int MaxBulkStatusBatch = 200;
        private const string UserNotFoundMessage = "User not found";
        private const string AccountDeletedMessage = "User account has already been deleted.";
        private const string ConcurrentModificationMessage = "The user's status was modified by another request.";
        private const string DevicesNotBlockedMessage =
            "The account was banned, but its devices could not be blocked. Please try again.";

        private readonly record struct UserUpdateOutcome(bool Succeeded, bool IsConcurrencyConflict);

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IUploadVoice _uploadVoice;
        private readonly IEmailService _emailService;
        private readonly string _emailLogoUrl;
        private readonly string? _publicBaseUrl;
        private readonly IUserRepository _userRepository;
        private readonly IPushNotificationService _pushService;
        private readonly IBlockedDevicesRepository _blockedDevicesRepository;
        private readonly IEventTracker _eventTracker;
        private readonly AppDbContext _context;
        private readonly INotificationRepository _notificationRepo;
        private readonly IAuditLogService? _auditLog;
        private readonly IPrivateFileUrlIssuer _fileUrls;
        private readonly ILogger<AdminService> _logger;

        public AdminService(
            UserManager<ApplicationUser> userManager,
            IUploadVoice uploadVoice,
            IConfiguration configuration,
            IEmailService emailService,
            IUserRepository userRepository,
            IPushNotificationService pushService,
            IBlockedDevicesRepository blockedDevicesRepository,
            IEventTracker eventTracker,
            AppDbContext context,
            INotificationRepository notificationRepo,
            IPrivateFileUrlIssuer fileUrls,
            IAuditLogService? auditLog = null,
            ILogger<AdminService>? logger = null)
        {
            _blockedDevicesRepository = blockedDevicesRepository;
            _userManager = userManager;
            _uploadVoice = uploadVoice;
            _emailLogoUrl = EmailTemplates.ResolveLogoUrl(configuration["EmailSettings:LogoUrl"]);
            _publicBaseUrl = configuration["AppSettings:BaseUrl"];
            _emailService = emailService;
            _userRepository = userRepository;
            _pushService = pushService;
            _eventTracker = eventTracker;
            _context = context;
            _notificationRepo = notificationRepo;
            _auditLog = auditLog;
            _fileUrls = fileUrls;
            _logger = logger ?? NullLogger<AdminService>.Instance;
        }

        private Task RecordAuditAsync(AuditEntry entry) =>
            _auditLog is null ? Task.CompletedTask : _auditLog.RecordAsync(entry);

        public async Task<StatusChangeResponse> ChangeUserStatusAsync(
            Guid userId,
            UserStatus newStatus,
            string? reason,
            Guid actorUserId,
            bool callerIsAdmin,
            bool isBulk = false)
        {
            if (!AuditReasonValidator.TryValidateRequired(reason, out var normalizedReason, out var reasonError))
                return StatusChangeResponse.From(BadRequest<string>(reasonError));

            if (!IsAssignableStatus(newStatus))
                return StatusChangeResponse.From(BadRequest<string>("Invalid status value."));

            if (userId == actorUserId)
                return StatusChangeResponse.From(BadRequest<string>("You cannot change your own status."));

            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null)
                return StatusChangeResponse.From(NotFound<string>(UserNotFoundMessage));

            if (user.Status == UserStatus.Deleted)
                return StatusChangeResponse.From(Conflict<string>(AccountDeletedMessage));

            var targetRoles = (await _userManager.GetRolesAsync(user)) ?? Array.Empty<string>();
            var guardError = ValidateStatusChangePermission(user, targetRoles, newStatus, callerIsAdmin);
            if (guardError != null)
                return guardError;

            if (user.Status == newStatus)
                return StatusChangeResponse.From(BadRequest<string>($"User is already {newStatus}"));

            var transition = await ApplyStatusTransitionAsync(user, newStatus, targetRoles, actorUserId, isBulk);
            if (!transition.Succeeded)
            {
                var errorResponse = transition.IsConcurrencyConflict
                    ? Conflict<string>(transition.ErrorMessage ?? "The user's status was modified by another request.")
                    : BadRequest<string>(transition.ErrorMessage ?? "Failed to change status");
                return StatusChangeResponse.From(errorResponse);
            }

            await RecordAuditAsync(new AuditEntry(
                AuditActions.UserStatusChanged,
                actorUserId,
                user.Id,
                user.Email,
                new { fromStatus = transition.OldStatus.ToString(), toStatus = transition.NewStatus.ToString(), isBulk })
            {
                Category = AuditCategories.UserModeration,
                EntityType = AuditEntityTypes.User,
                EntityId = user.Id.ToString(),
                FromState = transition.OldStatus.ToString(),
                ToState = transition.NewStatus.ToString(),
                Reason = normalizedReason
            });

            return StatusChangeResponse.From(
                Success($"User status changed from {transition.OldStatus} to {transition.NewStatus}"),
                transition.ShouldRevokeSession);
        }

        // Deleted is reached only through account deletion, which also erases the account's data;
        // setting it here would leave a "deleted" account with its PII intact.
        private static bool IsAssignableStatus(UserStatus status) =>
            Enum.IsDefined(typeof(UserStatus), status) && status != UserStatus.Deleted;

        private StatusChangeResponse? ValidateStatusChangePermission(
            ApplicationUser user,
            IList<string> targetRoles,
            UserStatus newStatus,
            bool callerIsAdmin)
        {
            if (!callerIsAdmin)
            {
                if (targetRoles.Contains(AppRoles.Admin, StringComparer.OrdinalIgnoreCase))
                    return StatusChangeResponse.From(NotFound<string>(UserNotFoundMessage));

                if (AppRoles.AnyProtectedFromModerators(targetRoles))
                    return StatusChangeResponse.From(Forbidden<string>("Moderators cannot change the status of staff or admin accounts."));

                if (user.Status is UserStatus.Pending or UserStatus.ReRecord)
                    return StatusChangeResponse.From(Forbidden<string>("Moderators cannot change the status of accounts in voice verification."));

                if (user.Status == UserStatus.Rejected)
                    return StatusChangeResponse.From(Forbidden<string>("Only an Admin can change the status of a rejected account."));

                if (newStatus is not (UserStatus.Active or UserStatus.Banned))
                    return StatusChangeResponse.From(Forbidden<string>("Moderators can only set user status to Active or Banned."));

                return null;
            }

            if (targetRoles.Contains(AppRoles.Admin, StringComparer.OrdinalIgnoreCase))
                return StatusChangeResponse.From(BadRequest<string>("Cannot perform actions on an Admin account."));

            return null;
        }

        public async Task<StatusTransitionOutcome> ApplyStatusTransitionAsync(
            ApplicationUser user,
            UserStatus newStatus,
            IEnumerable<string> targetRoles,
            Guid actorUserId,
            bool isBulk = false)
        {
            var oldStatus = user.Status;
            var voicePathToDelete = newStatus is UserStatus.Active or UserStatus.Banned or UserStatus.Rejected or UserStatus.ReRecord
                ? user.VoiceVerificationPath
                : null;
            var fcmTokenToNotify = user.FcmToken;

            // Rotate security stamp for privileged accounts, terminal bans/rejections, and
            // Active demotions, while keeping plain users' Pending->Active approval tokens intact.
            var shouldRevokeSession = AppRoles.AnyProtectedFromModerators(targetRoles)
                || newStatus is UserStatus.Banned or UserStatus.Rejected
                || (oldStatus == UserStatus.Active && newStatus != UserStatus.Active);

            user.Status = newStatus;
            var banLockoutEnd = ApplyStatusMutations(user, newStatus);
            if (shouldRevokeSession)
            {
                user.SecurityStamp = Guid.NewGuid().ToString();
            }

            var updateOutcome = await TryPersistUserUpdateAsync(user);
            if (!updateOutcome.Succeeded)
            {
                return new StatusTransitionOutcome(
                    false,
                    oldStatus,
                    newStatus,
                    false,
                    updateOutcome.IsConcurrencyConflict ? ConcurrentModificationMessage : "Failed to change status",
                    IsConcurrencyConflict: updateOutcome.IsConcurrencyConflict);
            }

            if (!string.IsNullOrEmpty(voicePathToDelete))
            {
                await RunAfterCommitAsync("voice deletion", user.Id, () =>
                    _uploadVoice.DeleteVoiceAsync(voicePathToDelete, user.Id, $"StatusChange:{newStatus}"));
            }

            if (newStatus is UserStatus.Banned or UserStatus.Rejected or UserStatus.Pending or UserStatus.ReRecord)
            {
                await RunAfterCommitAsync("support chat release", user.Id, () =>
                    ReleaseActiveSupportChatsAsync(user.Id));
            }

            TrackStatusTransitionEvents(user.Id, oldStatus, newStatus, actorUserId, isBulk);
            await RunAfterCommitAsync("in-app notification", user.Id, () =>
                PersistStatusNotificationAsync(user, newStatus));
            await TrySendVerificationEmailAsync(user, newStatus);
            await RunAfterCommitAsync("push", user.Id, () =>
                DispatchStatusPushAsync(fcmTokenToNotify, user.PreferredLanguage, newStatus, banLockoutEnd));

            return new StatusTransitionOutcome(true, oldStatus, newStatus, shouldRevokeSession);
        }

        public async Task<StatusTransitionOutcome> ApplyVoiceReviewTransitionAsync(
            VoiceReviewTarget target,
            UserStatus newStatus,
            Guid actorUserId)
        {
            if (newStatus is not (UserStatus.Active or UserStatus.ReRecord or UserStatus.Rejected))
                return new StatusTransitionOutcome(false, target.Status, newStatus, false, "Decision must be Active, ReRecord, or Rejected.");

            var shouldRevokeSession = newStatus == UserStatus.Rejected;
            var (affected, protectedRoleIds, hitConcurrencyException) =
                await ExecuteAtomicVoiceReviewUpdateAsync(target, newStatus, shouldRevokeSession);

            if (hitConcurrencyException)
                return StaleVoiceReviewOutcome(target.Status, newStatus);

            if (affected == 0)
                return await ResolveVoiceReviewClaimFailureAsync(target, newStatus, protectedRoleIds);

            DetachTrackedUser(target.UserId);
            await RunPostVoiceReviewSideEffectsAsync(target, newStatus, actorUserId);

            return new StatusTransitionOutcome(true, UserStatus.Pending, newStatus, shouldRevokeSession);
        }

        private async Task<(int Affected, List<Guid> ProtectedRoleIds, bool HitConcurrencyException)> ExecuteAtomicVoiceReviewUpdateAsync(
            VoiceReviewTarget target,
            UserStatus newStatus,
            bool shouldRevokeSession)
        {
            var nextConcurrencyStamp = Guid.NewGuid().ToString();
            var nextVoiceVersion = target.VoiceVerificationVersion + 1;
            var nextSecurityStamp = shouldRevokeSession ? Guid.NewGuid().ToString() : null;
            List<Guid> protectedRoleIds = new();

            var strategy = _context.Database.CreateExecutionStrategy();
            try
            {
                var affected = await strategy.ExecuteAsync(async () =>
                {
                    protectedRoleIds = await GetProtectedRoleIdsAsync();

                    var eligible = _context.Users.Where(u =>
                        u.Id == target.UserId
                        && u.Status == UserStatus.Pending
                        && u.VoiceVerificationVersion == target.VoiceVerificationVersion
                        && u.VoiceVerificationPath == target.VoiceVerificationPath
                        && u.ConcurrencyStamp == target.ConcurrencyStamp
                        && (protectedRoleIds.Count == 0
                            || !_context.UserRoles.Any(ur => ur.UserId == u.Id && protectedRoleIds.Contains(ur.RoleId))));

                    return newStatus switch
                    {
                        UserStatus.Active => await eligible.ExecuteUpdateAsync(s => s
                            .SetProperty(u => u.Status, UserStatus.Active)
                            .SetProperty(u => u.LockoutEnabled, false)
                            .SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null)
                            .SetProperty(u => u.AccessFailedCount, 0)
                            .SetProperty(u => u.VoiceVerificationPath, (string?)null)
                            .SetProperty(u => u.VoiceVerificationSubmittedAtUtc, (DateTime?)null)
                            .SetProperty(u => u.VoiceVerificationVersion, nextVoiceVersion)
                            .SetProperty(u => u.ConcurrencyStamp, nextConcurrencyStamp)),

                        UserStatus.Rejected => await eligible.ExecuteUpdateAsync(s => s
                            .SetProperty(u => u.Status, UserStatus.Rejected)
                            .SetProperty(u => u.VoiceVerificationPath, (string?)null)
                            .SetProperty(u => u.VoiceVerificationSubmittedAtUtc, (DateTime?)null)
                            .SetProperty(u => u.VoiceVerificationVersion, nextVoiceVersion)
                            .SetProperty(u => u.RefreshToken, (string?)null)
                            .SetProperty(u => u.RefreshTokenExpiryTime, DateTime.UtcNow)
                            .SetProperty(u => u.FcmToken, (string?)null)
                            .SetProperty(u => u.SecurityStamp, nextSecurityStamp)
                            .SetProperty(u => u.ConcurrencyStamp, nextConcurrencyStamp)),

                        // Preserve VoiceVerificationSubmittedAtUtc on ReRecord so Admin IncludeReRecord
                        // queue ordering stays anchored to the latest submission until replacement upload.
                        UserStatus.ReRecord => await eligible.ExecuteUpdateAsync(s => s
                            .SetProperty(u => u.Status, UserStatus.ReRecord)
                            .SetProperty(u => u.VoiceVerificationPath, (string?)null)
                            .SetProperty(u => u.VoiceVerificationVersion, nextVoiceVersion)
                            .SetProperty(u => u.ConcurrencyStamp, nextConcurrencyStamp)),

                        _ => 0
                    };
                });

                return (affected, protectedRoleIds, false);
            }
            catch (DbUpdateConcurrencyException)
            {
                return (0, protectedRoleIds, true);
            }
        }

        private async Task<StatusTransitionOutcome> ResolveVoiceReviewClaimFailureAsync(
            VoiceReviewTarget target,
            UserStatus newStatus,
            List<Guid> protectedRoleIds)
        {
            var isNowProtected = protectedRoleIds.Count > 0 && await _context.UserRoles
                .AsNoTracking()
                .AnyAsync(ur => ur.UserId == target.UserId && protectedRoleIds.Contains(ur.RoleId));

            return isNowProtected
                ? new StatusTransitionOutcome(
                    false,
                    target.Status,
                    newStatus,
                    false,
                    "Voice review decisions cannot be applied to protected accounts.",
                    IsProtectedTarget: true)
                : StaleVoiceReviewOutcome(target.Status, newStatus);
        }

        private static StatusTransitionOutcome StaleVoiceReviewOutcome(UserStatus oldStatus, UserStatus newStatus) => new(
            false,
            oldStatus,
            newStatus,
            false,
            "This voice review item is no longer pending or its recording has changed.",
            IsConcurrencyConflict: true);

        private async Task RunPostVoiceReviewSideEffectsAsync(
            VoiceReviewTarget target,
            UserStatus newStatus,
            Guid actorUserId)
        {
            if (!string.IsNullOrEmpty(target.VoiceVerificationPath))
            {
                await RunAfterCommitAsync("voice deletion", target.UserId, () =>
                    _uploadVoice.DeleteVoiceAsync(target.VoiceVerificationPath, target.UserId, $"StatusChange:{newStatus}"));
            }

            if (newStatus is UserStatus.Rejected or UserStatus.ReRecord)
            {
                await RunAfterCommitAsync("support chat release", target.UserId, () =>
                    ReleaseActiveSupportChatsAsync(target.UserId));
            }

            TrackStatusTransitionEvents(target.UserId, UserStatus.Pending, newStatus, actorUserId, isBulk: false);
            await RunAfterCommitAsync("in-app notification", target.UserId, () =>
                PersistStatusNotificationAsync(target.UserId, target.PreferredLanguage, newStatus));
            await TrySendVerificationEmailAsync(target.Email, target.FirstName, target.PreferredLanguage, newStatus);
            await RunAfterCommitAsync("push", target.UserId, () =>
                DispatchStatusPushAsync(target.FcmToken, target.PreferredLanguage, newStatus, banLockoutEnd: null));
        }

        private async Task RunAfterCommitAsync(string step, Guid userId, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                // The status change is already committed. Failing now would skip its audit entry and
                // the live disconnect, and a retry would be refused because the status is already set.
                _logger.LogError(ex, "Status change follow-up step {Step} failed for user {UserId}.", step, userId);

                // Rows this step failed to save would otherwise fail the audit entry's save too.
                _context.ChangeTracker.Clear();
            }
        }

        private void DetachTrackedUser(Guid userId)
        {
            var tracked = _context.ChangeTracker.Entries<ApplicationUser>()
                .FirstOrDefault(e => e.Entity.Id == userId);
            if (tracked != null)
            {
                tracked.State = EntityState.Detached;
            }
        }

        private Task<List<Guid>> GetProtectedRoleIdsAsync()
        {
            var names = AppRoles.ProtectedFromModerators.ToList();
            var normalizedNames = names.Select(n => n.ToUpperInvariant()).ToList();

            return _context.Roles
                .AsNoTracking()
                .Where(r => (r.Name != null && names.Contains(r.Name))
                    || (r.NormalizedName != null && normalizedNames.Contains(r.NormalizedName)))
                .Select(r => r.Id)
                .ToListAsync();
        }

        private async Task<UserUpdateOutcome> TryPersistUserUpdateAsync(ApplicationUser user)
        {
            try
            {
                var result = await _userManager.UpdateAsync(user);
                if (result != null && result.Succeeded)
                    return new UserUpdateOutcome(true, false);

                // Detach on failure so stale modified entities cannot poison subsequent saves in bulk operations.
                DetachTrackedUser(user.Id);
                var isConcurrencyConflict = result?.Errors.Any(e =>
                    string.Equals(e.Code, nameof(IdentityErrorDescriber.ConcurrencyFailure), StringComparison.OrdinalIgnoreCase)) == true;
                return new UserUpdateOutcome(false, isConcurrencyConflict);
            }
            catch (DbUpdateConcurrencyException)
            {
                DetachTrackedUser(user.Id);
                return new UserUpdateOutcome(false, true);
            }
        }

        private static DateTimeOffset? ApplyStatusMutations(ApplicationUser user, UserStatus newStatus)
        {
            DateTimeOffset? banLockoutEnd = null;

            // Mutate in-memory so the single UpdateAsync commits every field atomically under one concurrency check.
            switch (newStatus)
            {
                case UserStatus.Active:
                    user.LockoutEnabled = false;
                    user.LockoutEnd = null;
                    user.AccessFailedCount = 0;
                    user.VoiceVerificationPath = null;
                    user.VoiceVerificationSubmittedAtUtc = null;
                    user.VoiceVerificationVersion += 1;
                    break;

                case UserStatus.Banned:
                    user.LockoutEnabled = true;
                    banLockoutEnd = DateTimeOffset.MaxValue;
                    user.LockoutEnd = banLockoutEnd;
                    user.VoiceVerificationPath = null;
                    user.VoiceVerificationSubmittedAtUtc = null;
                    user.VoiceVerificationVersion += 1;
                    user.RefreshToken = null;
                    user.RefreshTokenExpiryTime = DateTime.UtcNow;
                    user.FcmToken = null;
                    break;

                case UserStatus.Rejected:
                    user.VoiceVerificationPath = null;
                    user.VoiceVerificationSubmittedAtUtc = null;
                    user.VoiceVerificationVersion += 1;
                    user.RefreshToken = null;
                    user.RefreshTokenExpiryTime = DateTime.UtcNow;
                    user.FcmToken = null;
                    break;

                case UserStatus.ReRecord:
                    // Keep VoiceVerificationSubmittedAtUtc so Admin IncludeReRecord ordering
                    // stays anchored until the replacement upload sets a new submission time.
                    user.VoiceVerificationPath = null;
                    user.VoiceVerificationVersion += 1;
                    break;

                case UserStatus.Pending:
                    break;
            }

            return banLockoutEnd;
        }

        private Task ReleaseActiveSupportChatsAsync(Guid userId) =>
            SupportRepository.ReleaseActiveChatsForStaffAsync(_context, userId.ToString());

        private void TrackStatusTransitionEvents(
            Guid userId,
            UserStatus oldStatus,
            UserStatus newStatus,
            Guid actorUserId,
            bool isBulk)
        {
            _eventTracker.Track(EventTypes.VoiceVerificationResult, userId, new { status = newStatus.ToString() });
            _eventTracker.Track(
                EventTypes.UserStatusChanged,
                userId,
                new
                {
                    fromStatus = oldStatus.ToString(),
                    toStatus = newStatus.ToString(),
                    changedByAdminId = actorUserId,
                    isBulkOperation = isBulk
                });

            if (newStatus == UserStatus.Active)
            {
                _eventTracker.Track(
                    EventTypes.ActivationCompleted,
                    userId,
                    properties: null,
                    eventKey: $"{EventTypes.ActivationCompleted}:{userId}");
            }
        }

        private Task PersistStatusNotificationAsync(ApplicationUser user, UserStatus newStatus) =>
            PersistStatusNotificationAsync(user.Id, user.PreferredLanguage, newStatus);

        private async Task PersistStatusNotificationAsync(Guid userId, string language, UserStatus newStatus)
        {
            Notification? notification = newStatus switch
            {
                UserStatus.Active => BuildStatusNotification(userId, NotificationTexts.AccountActivated(language), NotificationType.System),
                UserStatus.Banned => BuildStatusNotification(userId, NotificationTexts.AccountSuspended(language), NotificationType.AdminWarning),
                UserStatus.Rejected => BuildStatusNotification(userId, NotificationTexts.VerificationRejected(language), NotificationType.System),
                UserStatus.ReRecord => BuildStatusNotification(userId, NotificationTexts.ReRecord(language), NotificationType.System),
                _ => null
            };

            if (notification != null)
            {
                await _notificationRepo.AddAsync(notification);
            }
        }

        private static Notification BuildStatusNotification(Guid userId, NotificationText text, NotificationType type) => new()
        {
            UserId = userId,
            Title = text.Title,
            Message = text.Body,
            Type = type,
            IsRead = false
        };

        private Task TrySendVerificationEmailAsync(ApplicationUser user, UserStatus newStatus) =>
            TrySendVerificationEmailAsync(user.Email, user.FirstName, user.PreferredLanguage, newStatus);

        private async Task TrySendVerificationEmailAsync(string? email, string? firstName, string language, UserStatus newStatus)
        {
            // Email delivery is best-effort after the status update has already committed.
            try
            {
                await SendVerificationEmailAsync(email, firstName, language, newStatus);
            }
            catch
            {
            }
        }

        private async Task DispatchStatusPushAsync(
            string? fcmToken,
            string language,
            UserStatus newStatus,
            DateTimeOffset? banLockoutEnd)
        {
            if (string.IsNullOrEmpty(fcmToken)) return;

            switch (newStatus)
            {
                case UserStatus.Active:
                    var activatedPush = NotificationTexts.AccountActivatedPush(language);
                    await _pushService.SendPushNotificationAsync(
                        fcmToken,
                        activatedPush.Title,
                        activatedPush.Body,
                        new Dictionary<string, string> { { "type", "account_activated" } });
                    break;

                case UserStatus.Banned:
                    var banData = new Dictionary<string, string> { { "type", "account_locked" } };
                    if (banLockoutEnd.HasValue)
                    {
                        banData["lockout_end"] = banLockoutEnd.Value.UtcDateTime.ToString("O");
                    }
                    await _pushService.SendPushNotificationAsync(fcmToken, "", "", banData);
                    break;

                case UserStatus.Rejected:
                    await _pushService.SendPushNotificationAsync(
                        fcmToken, "", "",
                        new Dictionary<string, string> { { "type", "account_rejected" } });
                    break;

                case UserStatus.ReRecord:
                    var reRecordPush = NotificationTexts.ReRecord(language);
                    await _pushService.SendPushNotificationAsync(
                        fcmToken, reRecordPush.Title, reRecordPush.Body,
                        new Dictionary<string, string> { { "type", "reRecord" } });
                    break;
            }
        }

        public async Task<Response<BulkChangeStatusResultDto>> BulkChangeUserStatusAsync(BulkChangeStatusDto model, Guid adminId)
        {
            if (model?.UserIds == null || model.UserIds.Count == 0)
                return BadRequest<BulkChangeStatusResultDto>("At least one user id is required.");

            if (!model.NewStatus.HasValue || !IsAssignableStatus(model.NewStatus.Value))
                return BadRequest<BulkChangeStatusResultDto>("Invalid status value.");

            var newStatus = model.NewStatus.Value;

            if (!AuditReasonValidator.TryValidateRequired(model.Reason, out var normalizedReason, out var reasonError))
                return BadRequest<BulkChangeStatusResultDto>(reasonError);

            var distinctIds = model.UserIds.Distinct().ToList();
            if (distinctIds.Count > MaxBulkStatusBatch)
                return BadRequest<BulkChangeStatusResultDto>(
                    $"Too many users in one request. Maximum is {MaxBulkStatusBatch}.");

            var bulkResult = new BulkChangeStatusResultDto { TotalRequested = distinctIds.Count };

            foreach (var userId in distinctIds)
            {
                if (userId == adminId)
                {
                    bulkResult.Results.Add(new BulkItemResultDto
                    {
                        UserId = userId,
                        Succeeded = false,
                        Message = "You cannot change your own status."
                    });
                    continue;
                }

                var single = await ChangeUserStatusAsync(
                    userId,
                    newStatus,
                    normalizedReason,
                    adminId,
                    callerIsAdmin: true,
                    isBulk: true);

                bulkResult.Results.Add(new BulkItemResultDto
                {
                    UserId = userId,
                    Succeeded = single.Succeeded,
                    Message = single.Message,
                    SessionRevoked = single.SessionRevoked
                });
            }

            bulkResult.SucceededCount = bulkResult.Results.Count(r => r.Succeeded);
            bulkResult.FailedCount = bulkResult.Results.Count(r => !r.Succeeded);

            var message = bulkResult.FailedCount == 0
                ? $"All {bulkResult.SucceededCount} user(s) updated to {newStatus}."
                : $"{bulkResult.SucceededCount} succeeded, {bulkResult.FailedCount} failed.";

            return Success(bulkResult, message: message);
        }

        private async Task SendVerificationEmailAsync(string? email, string? firstName, string language, UserStatus newStatus)
        {
            if (string.IsNullOrEmpty(email)) return;

            var displayFirstName = firstName ?? string.Empty;

            switch (newStatus)
            {
                case UserStatus.Pending:
                    await _emailService.SendEmailAsync(
                        email,
                        EmailSubjects.VerificationPending(language),
                        EmailTemplates.VerificationPending(displayFirstName, _emailLogoUrl, language));
                    break;

                case UserStatus.Active:
                    await _emailService.SendEmailAsync(
                        email,
                        EmailSubjects.AccountVerified(language),
                        EmailTemplates.AccountVerified(displayFirstName, _emailLogoUrl, language));
                    break;

                case UserStatus.ReRecord:
                    await _emailService.SendEmailAsync(
                        email,
                        EmailSubjects.ReRecordRequired(language),
                        EmailTemplates.ReRecordRequired(displayFirstName, _emailLogoUrl, language));
                    break;

                default:
                    break;
            }
        }

        public async Task<PagedResponse<UserDto>> GetAllUsersAsync(
            string? search,
            int page = 1,
            int pageSize = 10,
            bool callerIsAdmin = false, AccountFilters? filters = null)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);

            var (totalCount, users) = await _userRepository.GetPaginatedUsersWithRolesAsync(
                search,
                page,
                pageSize,
                excludeAdmins: !callerIsAdmin, filters: filters);

            var list = users.ToList();

            foreach (var user in list)
            {
                user.HasVoice = _fileUrls.HasFile(user.VoicePath);
                user.VoicePath = null;

                if (!callerIsAdmin)
                    user.Email = null;
            }

            return Paginated(list, totalCount, page, pageSize);
        }

        public async Task<Response<UserDto>> GetUserByIdAsync(Guid userId, bool callerIsAdmin = false)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null || user.Status == UserStatus.Deleted)
                return NotFound<UserDto>(UserNotFoundMessage);

            var roles = (await _userManager.GetRolesAsync(user)) ?? Array.Empty<string>();
            if (!callerIsAdmin && roles.Contains(AppRoles.Admin, StringComparer.OrdinalIgnoreCase))
                return NotFound<UserDto>(UserNotFoundMessage);

            var userDto = new UserDto
            {
                Id = user.Id.ToString(),
                FullName = $"{user.FirstName} {user.LastName}",
                Email = callerIsAdmin ? user.Email : null,
                Age = user.Age,
                MBTI = user.MBTI ?? "N/A",
                Status = user.Status.ToString(),
                CreatedAt = user.CreatedAt,
                VoicePath = null,
                HasVoice = _fileUrls.HasFile(user.VoiceVerificationPath),
                Roles = roles
            };

            return Success(userDto);
        }

        public async Task<Response<PrivateFileUrlDto>> GetUserVoiceUrlAsync(Guid userId)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null)
                return NotFound<PrivateFileUrlDto>(UserNotFoundMessage);

            var issued = (await _fileUrls.IssueAsync(
                PrivateFileKind.Voice,
                new[] { new PrivateFileRef(user.Id, user.VoiceVerificationPath, user.Id) },
                "Admin.VoiceUrl"))[0];
            if (issued == null)
                return NotFound<PrivateFileUrlDto>("This user has no voice recording.");

            return Success(new PrivateFileUrlDto { Url = issued.Url, ExpiresAtUtc = issued.ExpiresAtUtc });
        }

        private Task<List<Guid>> GetAdminRoleIdsAsync()
        {
            var normalizedAdmin = AppRoles.Admin.ToUpperInvariant();
            return _context.Roles
                .AsNoTracking()
                .Where(r => r.Name == AppRoles.Admin || r.NormalizedName == normalizedAdmin)
                .Select(r => r.Id)
                .ToListAsync();
        }

        public async Task<Response<DashboardStatsDto>> GetDashboardStatsAsync(bool callerIsAdmin)
        {
            var query = _context.Users.AsNoTracking().Where(u => u.Status != UserStatus.Deleted);

            if (!callerIsAdmin)
            {
                var adminRoleIds = await GetAdminRoleIdsAsync();
                if (adminRoleIds.Count > 0)
                {
                    query = query.Where(u => !_context.UserRoles
                        .Any(ur => ur.UserId == u.Id && adminRoleIds.Contains(ur.RoleId)));
                }
            }

            var statusCounts = await query
                .GroupBy(u => u.Status)
                .Select(g => new { Status = g.Key, Count = g.Count() })
                .ToListAsync();

            var stats = new DashboardStatsDto
            {
                TotalUsers = statusCounts.Sum(s => s.Count),
                ActiveUsers = statusCounts.FirstOrDefault(s => s.Status == UserStatus.Active)?.Count ?? 0,
                PendingUsers = statusCounts.FirstOrDefault(s => s.Status == UserStatus.Pending)?.Count ?? 0,
                BannedUsers = statusCounts.FirstOrDefault(s => s.Status == UserStatus.Banned)?.Count ?? 0,
                RejectedUsers = statusCounts.FirstOrDefault(s => s.Status == UserStatus.Rejected)?.Count ?? 0,
                ReRecordUsers = statusCounts.FirstOrDefault(s => s.Status == UserStatus.ReRecord)?.Count ?? 0
            };

            return Success(stats);
        }

        public async Task<Response<BlockDeviceAndEmailResultDto>> BlockDeviceAndEmailAsync(
            BlockDeviceAndEmailDto model,
            Guid adminId)
        {
            if (model == null || string.IsNullOrWhiteSpace(model.Email))
                return BadRequest<BlockDeviceAndEmailResultDto>("Email is required.");

            if (!AuditReasonValidator.TryValidateRequired(model.Reason, out var normalizedReason, out var reasonError))
                return BadRequest<BlockDeviceAndEmailResultDto>(reasonError);

            var user = await _userManager.FindByEmailAsync(model.Email);
            if (user == null)
                return NotFound<BlockDeviceAndEmailResultDto>("User not found with the provided email.");

            if (user.Status == UserStatus.Deleted)
                return Conflict<BlockDeviceAndEmailResultDto>(AccountDeletedMessage);

            if (await _userManager.IsInRoleAsync(user, AppRoles.Admin))
                return BadRequest<BlockDeviceAndEmailResultDto>("Cannot perform actions on an Admin account.");

            var oldStatus = user.Status;
            var voicePathToDelete = user.VoiceVerificationPath;

            user.Status = UserStatus.Banned;
            ApplyStatusMutations(user, UserStatus.Banned);
            user.SecurityStamp = Guid.NewGuid().ToString();

            var updateOutcome = await TryPersistUserUpdateAsync(user);
            if (!updateOutcome.Succeeded)
            {
                return updateOutcome.IsConcurrencyConflict
                    ? Conflict<BlockDeviceAndEmailResultDto>(ConcurrentModificationMessage)
                    : BadRequest<BlockDeviceAndEmailResultDto>("Failed to ban user account.");
            }

            if (!string.IsNullOrEmpty(voicePathToDelete))
            {
                await RunAfterCommitAsync("voice deletion", user.Id, () =>
                    _uploadVoice.DeleteVoiceAsync(voicePathToDelete, user.Id, "DeviceBlock"));
            }

            await RunAfterCommitAsync("support chat release", user.Id, () =>
                ReleaseActiveSupportChatsAsync(user.Id));

            int? devicesBlocked = null;
            await RunAfterCommitAsync("device block", user.Id, async () =>
                devicesBlocked = await _blockedDevicesRepository.BlockAllDevicesForUserAsync(user.Id));

            _eventTracker.Track(
                EventTypes.UserStatusChanged,
                user.Id,
                new
                {
                    fromStatus = oldStatus.ToString(),
                    toStatus = UserStatus.Banned.ToString(),
                    changedByAdminId = adminId,
                    isBulkOperation = false,
                    devicesBlocked
                });

            // The audit trail must not claim a device block that did not happen.
            await RecordAuditAsync(new AuditEntry(
                devicesBlocked.HasValue ? AuditActions.UserDeviceAndEmailBlocked : AuditActions.UserStatusChanged,
                adminId,
                user.Id,
                user.Email,
                new { fromStatus = oldStatus.ToString(), toStatus = UserStatus.Banned.ToString(), devicesBlocked })
            {
                Category = AuditCategories.UserModeration,
                EntityType = AuditEntityTypes.User,
                EntityId = user.Id.ToString(),
                FromState = oldStatus.ToString(),
                ToState = UserStatus.Banned.ToString(),
                Reason = normalizedReason
            });

            var result = new BlockDeviceAndEmailResultDto
            {
                UserId = user.Id,
                Email = user.Email!,
                AccountBanned = true,
                DevicesBlocked = devicesBlocked ?? 0
            };

            if (!devicesBlocked.HasValue)
            {
                var failure = Conflict<BlockDeviceAndEmailResultDto>(DevicesNotBlockedMessage);
                failure.Data = result;
                return failure;
            }

            var message = devicesBlocked > 0
                ? $"Account permanently banned and {devicesBlocked} registered device(s) blocked."
                : "Account permanently banned. No registered devices were found for this user.";

            return Success(result, message: message);
        }

        public async Task<Response<BroadcastNotificationResultDto>> BroadcastNotificationAsync(
            SendBroadcastNotificationDto model,
            Guid adminId)
        {
            if (model == null)
                return BadRequest<BroadcastNotificationResultDto>("Request model cannot be null.");

            if (string.IsNullOrWhiteSpace(model.Title))
                return BadRequest<BroadcastNotificationResultDto>("Title is required.");

            var body = model.Body;
            if (string.IsNullOrWhiteSpace(body))
                return BadRequest<BroadcastNotificationResultDto>("Notification body or message is required.");

            var query = _context.Users.AsNoTracking();
            query = model.TargetStatus.HasValue
                ? query.Where(u => u.Status == model.TargetStatus.Value)
                : query.Where(u => u.Status != UserStatus.Banned && u.Status != UserStatus.Rejected && u.Status != UserStatus.Deleted);

            var targetUsers = await query
                .Select(u => new { u.Id, u.FcmToken })
                .ToListAsync();

            if (targetUsers.Count == 0)
            {
                return Success(new BroadcastNotificationResultDto(), message: "No eligible users found to notify.");
            }

            var fcmTokens = targetUsers
                .Where(u => !string.IsNullOrWhiteSpace(u.FcmToken))
                .Select(u => u.FcmToken!)
                .Distinct()
                .ToList();

            var inAppCount = 0;
            if (model.SaveInAppNotification)
            {
                var now = DateTime.UtcNow;
                var inAppNotifications = targetUsers.Select(u => new Notification
                {
                    Id = Guid.NewGuid(),
                    UserId = u.Id,
                    Title = model.Title,
                    Message = body,
                    Type = NotificationType.System,
                    Kind = model.Kind,
                    IsRead = false,
                    CreatedAt = now
                }).ToList();

                await _notificationRepo.AddRangeAsync(inAppNotifications);
                inAppCount = inAppNotifications.Count;
            }

            var successCount = 0;
            var failureCount = 0;
            if (fcmTokens.Count > 0)
            {
                var pushResult = await _pushService.SendMulticastPushNotificationAsync(
                    fcmTokens,
                    BroadcastPush.From(model, _publicBaseUrl));

                successCount = pushResult.SuccessCount;
                failureCount = pushResult.FailureCount;
            }

            await RecordAuditAsync(new AuditEntry(
                AuditActions.NotificationBroadcastSent,
                adminId,
                null,
                null,
                new
                {
                    title = model.Title,
                    body,
                    kind = model.Kind?.ToString(),
                    targetUsersCount = targetUsers.Count,
                    tokensCount = fcmTokens.Count,
                    successCount,
                    failureCount,
                    inAppNotificationsCreated = inAppCount
                })
            {
                Category = AuditCategories.Notification
            });

            var resultDto = new BroadcastNotificationResultDto
            {
                TotalTargetUsers = targetUsers.Count,
                TokensCount = fcmTokens.Count,
                SuccessCount = successCount,
                FailureCount = failureCount,
                InAppNotificationsCreated = inAppCount
            };

            return Success(resultDto, message: $"Broadcast notification sent to {fcmTokens.Count} token(s) and saved for {inAppCount} user(s).");
        }
    }
}
