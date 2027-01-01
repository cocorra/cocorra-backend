using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.Auth;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cocorra.BLL.Services.AccountDeletion
{
    /// <summary>
    /// Deletes an account by turning its row into an anonymized tombstone rather than removing
    /// it. A hard delete must clear every FK into AspNetUsers by hand, and any one it misses makes
    /// SQL Server roll the whole deletion back; it also destroys the other party's chat history.
    /// </summary>
    public class AccountDeletionService : ResponseHandler, IAccountDeletionService
    {
        public const string InvalidCredentialsMessage = "Invalid Email or Password";
        public const string UserNotFoundMessage = "User not found.";
        public const string LockedAccountMessage = "This account is locked. Please contact support to request deletion.";
        public const string AdminAccountMessage = "Admin accounts cannot be deleted from the app. Ask another administrator to remove the account.";
        public const string ConcurrentChangeMessage = "Your account changed while it was being deleted. Please try again.";
        public const string SuccessMessage = "Account deleted successfully.";
        public const string SessionTerminationReason = "AccountDeleted";
        public static readonly TimeSpan DefaultLiveKitRemovalTimeout = TimeSpan.FromSeconds(5);

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly AppDbContext _context;
        private readonly IRoomService _roomService;
        private readonly ILiveKitService _liveKitService;
        private readonly IUploadVoice _uploadVoice;
        private readonly IUploadImage _uploadImage;
        private readonly IEmailQueue _emailQueue;
        private readonly IAuditLogService _auditLog;
        private readonly IEventTracker _eventTracker;
        private readonly IUserSessionTerminator _sessionTerminator;
        private readonly IConfiguration _configuration;
        private readonly TimeProvider _time;
        private readonly ILogger<AccountDeletionService> _logger;
        private readonly TimeSpan _liveKitRemovalTimeout;

        public AccountDeletionService(
            UserManager<ApplicationUser> userManager,
            AppDbContext context,
            IRoomService roomService,
            ILiveKitService liveKitService,
            IUploadVoice uploadVoice,
            IUploadImage uploadImage,
            IEmailQueue emailQueue,
            IAuditLogService auditLog,
            IEventTracker eventTracker,
            IUserSessionTerminator sessionTerminator,
            IConfiguration configuration,
            TimeProvider time,
            ILogger<AccountDeletionService>? logger = null,
            TimeSpan? liveKitRemovalTimeout = null)
        {
            _userManager = userManager;
            _context = context;
            _roomService = roomService;
            _liveKitService = liveKitService;
            _uploadVoice = uploadVoice;
            _uploadImage = uploadImage;
            _emailQueue = emailQueue;
            _auditLog = auditLog;
            _eventTracker = eventTracker;
            _sessionTerminator = sessionTerminator;
            _configuration = configuration;
            _time = time;
            _logger = logger ?? NullLogger<AccountDeletionService>.Instance;
            _liveKitRemovalTimeout = liveKitRemovalTimeout ?? DefaultLiveKitRemovalTimeout;
        }

        public async Task<Response<string>> DeleteOwnAccountAsync(Guid userId)
        {
            var user = await _userManager.FindByIdAsync(userId.ToString());
            if (user == null || user.Status == UserStatus.Deleted)
                return BadRequest<string>(UserNotFoundMessage);

            return await DeleteAsync(user, DeletionChannel.InApp);
        }

        public async Task<Response<string>> DeleteWithCredentialsAsync(string email, string password)
        {
            var user = await _userManager.FindByEmailAsync(email);
            if (user == null || user.Status == UserStatus.Deleted)
            {
                DummyPasswordCheck.Run(_userManager.PasswordHasher, password);
                return BadRequest<string>(InvalidCredentialsMessage).WithErrorCode(ErrorCodes.InvalidCredentials);
            }

            if (!await _userManager.CheckPasswordAsync(user, password))
                return BadRequest<string>(InvalidCredentialsMessage).WithErrorCode(ErrorCodes.InvalidCredentials);

            return await DeleteAsync(user, DeletionChannel.Credentials);
        }

        private async Task<Response<string>> DeleteAsync(ApplicationUser user, DeletionChannel channel)
        {
            var roles = await _userManager.GetRolesAsync(user) ?? Array.Empty<string>();
            if (roles.Contains(AppRoles.Admin, StringComparer.OrdinalIgnoreCase))
                return Forbidden<string>(AdminAccountMessage);

            // Erasing a banned account would free its email for a clean re-registration.
            if (await IsSanctionedAsync(user))
                return Forbidden<string>(LockedAccountMessage).WithErrorCode(ErrorCodes.AccountLocked);

            var userId = user.Id;
            var previousStatus = user.Status;
            var recipient = new DeletionRecipient(userId, user.Email, user.FirstName, user.PreferredLanguage);
            var voicePath = user.VoiceVerificationPath;
            var profilePicturePath = user.ProfilePicturePath;
            var deletedAtUtc = _time.GetUtcNow().UtcDateTime;

            await ReleaseLiveRoomsAsync(userId);

            var scrubbed = await ScrubInTransactionAsync(userId, previousStatus, deletedAtUtc);
            if (!scrubbed.Succeeded)
                return scrubbed;

            await _sessionTerminator.TerminateAsync(userId, SessionTerminationReason);
            await DeleteStoredAssetsAsync(userId, voicePath, profilePicturePath);
            await RecordAuditAsync(userId, roles, previousStatus, channel);
            _eventTracker.Track(EventTypes.AccountDeleted, userId, new { channel = channel.ToString() });
            EnqueueConfirmationEmail(recipient, deletedAtUtc);

            return Success(SuccessMessage);
        }

        private async Task<bool> IsSanctionedAsync(ApplicationUser user)
        {
            if (user.Status == UserStatus.Banned || await _userManager.IsLockedOutAsync(user))
                return true;

            return await _context.BlockedDevices
                .AnyAsync(d => d.ApplicationUserId == user.Id && d.IsBlocked);
        }

        /// <summary>
        /// Outside the transaction because it makes outbound LiveKit calls: an unreachable
        /// LiveKit must not hold the transaction open or abort the deletion.
        /// </summary>
        private async Task ReleaseLiveRoomsAsync(Guid userId)
        {
            var hostedRoomIds = await _context.Rooms
                .Where(r => r.HostId == userId &&
                       (r.Status == RoomStatus.Live || r.Status == RoomStatus.Scheduled))
                .Select(r => r.Id)
                .ToListAsync();

            foreach (var roomId in hostedRoomIds)
            {
                try
                {
                    await _roomService.EndRoomAsync(roomId, userId, RoomEndReasons.HostAccountDeleted);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Ending room {RoomId} for deleted host {UserId} failed.", roomId, userId);
                }
            }

            var participatingRoomIds = await _context.RoomParticipants
                .Where(p => p.UserId == userId
                    && p.Status == ParticipantStatus.Active
                    && p.Room != null
                    && p.Room.Status == RoomStatus.Live)
                .Select(p => p.RoomId)
                .Distinct()
                .ToListAsync();

            foreach (var roomId in participatingRoomIds)
            {
                try
                {
                    await _roomService.LeaveRoomCleanupAsync(roomId, userId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Leaving room {RoomId} for deleted user {UserId} failed.", roomId, userId);
                }

                await RemoveFromLiveKitBestEffortAsync(roomId, userId);
            }

            // EndRoomAsync and the cleanup load entities on this scoped context; the bulk
            // statements below bypass the tracker, so nothing stale may be saved afterwards.
            _context.ChangeTracker.Clear();
        }

        private async Task RemoveFromLiveKitBestEffortAsync(Guid roomId, Guid userId)
        {
            Task? removal = null;
            try
            {
                removal = _liveKitService.RemoveParticipantAsync(roomId, userId);
                await removal.WaitAsync(_liveKitRemovalTimeout, _time);
            }
            catch (TimeoutException ex) when (removal != null)
            {
                _logger.LogWarning(ex, "Removing deleted user {UserId} from LiveKit room {RoomId} timed out.", userId, roomId);
                ObserveLateLiveKitFault(removal, roomId, userId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Removing deleted user {UserId} from LiveKit room {RoomId} failed.", userId, roomId);
            }
        }

        private void ObserveLateLiveKitFault(Task removal, Guid roomId, Guid userId)
        {
            _ = removal.ContinueWith(
                t => _logger.LogWarning(
                    t.Exception?.GetBaseException(),
                    "Timed-out LiveKit removal for deleted user {UserId} in room {RoomId} faulted later.",
                    userId,
                    roomId),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private async Task<Response<string>> ScrubInTransactionAsync(Guid userId, UserStatus previousStatus, DateTime deletedAtUtc)
        {
            var strategy = _context.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync();
                try
                {
                    await RemovePersonalRelationsAsync(userId, deletedAtUtc);

                    var tombstoned = await TombstoneUserRowAsync(userId, previousStatus, deletedAtUtc);
                    if (tombstoned == 0)
                    {
                        await transaction.RollbackAsync();
                        return Conflict<string>(ConcurrentChangeMessage);
                    }

                    await transaction.CommitAsync();
                    return Success(SuccessMessage);
                }
                catch (Exception ex)
                {
                    await transaction.RollbackAsync();
                    _logger.LogError(ex, "Account deletion failed for user {UserId}.", userId);
                    return BadRequest<string>("An unexpected error occurred during account deletion. Please try again.");
                }
            });
        }

        /// <summary>
        /// Removes what only meant something to the user themselves. Shared history — direct and
        /// text-room messages, reports both ways, feedback, ended rooms, support tickets, audit
        /// and analytics rows — stays and now resolves to "Deleted user".
        /// </summary>
        private async Task RemovePersonalRelationsAsync(Guid userId, DateTime deletedAtUtc)
        {
            await RemoveSocialRecordsAsync(userId);
            await RemoveOpenRequestsAsync(userId, deletedAtUtc);
            await RemoveIdentityRecordsAsync(userId);
        }

        private async Task RemoveSocialRecordsAsync(Guid userId)
        {
            await _context.FriendRequests
                .Where(fr => fr.SenderId == userId || fr.ReceiverId == userId)
                .ExecuteDeleteAsync();

            await _context.UserBlocks
                .Where(ub => ub.BlockerId == userId || ub.BlockedId == userId)
                .ExecuteDeleteAsync();

            await _context.Notifications.Where(n => n.UserId == userId).ExecuteDeleteAsync();
            await _context.RoomReminders.Where(r => r.UserId == userId).ExecuteDeleteAsync();
            await _context.OtpCodes.Where(o => o.UserId == userId).ExecuteDeleteAsync();
        }

        private async Task RemoveOpenRequestsAsync(Guid userId, DateTime deletedAtUtc)
        {
            var userIdText = userId.ToString();

            await _context.TopicVotes.Where(v => v.UserId == userId).ExecuteDeleteAsync();
            await _context.RoomTopicRequests.Where(tr => tr.RequesterId == userId).ExecuteDeleteAsync();
            await _context.RoomTopicRequests
                .Where(tr => tr.TargetCoachId == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(tr => tr.TargetCoachId, (Guid?)null));

            await _context.SupportChats
                .Where(sc => sc.UserId == userIdText && sc.Status != SupportChatStatus.Closed)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(sc => sc.Status, SupportChatStatus.Closed)
                    .SetProperty(sc => sc.ClosedAt, deletedAtUtc));
        }

        private async Task RemoveIdentityRecordsAsync(Guid userId)
        {
            // Only registry rows: a blocked device must keep enforcing its ban after the account
            // is gone. Sanctioned accounts are refused earlier, so this is a race backstop.
            await _context.BlockedDevices
                .Where(d => d.ApplicationUserId == userId && !d.IsBlocked)
                .ExecuteDeleteAsync();

            // Without this a deleted coach or moderator would still be listed under their role.
            await _context.UserRoles.Where(r => r.UserId == userId).ExecuteDeleteAsync();
            await _context.UserClaims.Where(c => c.UserId == userId).ExecuteDeleteAsync();
            await _context.UserLogins.Where(l => l.UserId == userId).ExecuteDeleteAsync();
            await _context.UserTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync();
        }

        /// <summary>
        /// One conditional UPDATE, so a ban that lands while the deletion is running makes it
        /// affect zero rows and roll back instead of erasing the banned identity. Rotating the
        /// security stamp is what makes every outstanding JWT fail OnTokenValidated.
        /// </summary>
        private Task<int> TombstoneUserRowAsync(Guid userId, UserStatus previousStatus, DateTime deletedAtUtc)
        {
            var userName = DeletedAccount.UserNameFor(userId);
            var email = DeletedAccount.EmailFor(userId);

            return _context.Users
                .Where(u => u.Id == userId && u.Status == previousStatus)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.Status, UserStatus.Deleted)
                    .SetProperty(u => u.UserName, userName)
                    .SetProperty(u => u.NormalizedUserName, userName.ToUpperInvariant())
                    .SetProperty(u => u.Email, email)
                    .SetProperty(u => u.NormalizedEmail, email.ToUpperInvariant())
                    .SetProperty(u => u.EmailConfirmed, false)
                    .SetProperty(u => u.PasswordHash, (string?)null)
                    .SetProperty(u => u.PhoneNumber, (string?)null)
                    .SetProperty(u => u.PhoneNumberConfirmed, false)
                    .SetProperty(u => u.TwoFactorEnabled, false)
                    .SetProperty(u => u.SecurityStamp, Guid.NewGuid().ToString("N"))
                    .SetProperty(u => u.ConcurrencyStamp, Guid.NewGuid().ToString())
                    .SetProperty(u => u.LockoutEnabled, true)
                    .SetProperty(u => u.LockoutEnd, (DateTimeOffset?)DateTimeOffset.MaxValue)
                    .SetProperty(u => u.AccessFailedCount, 0)
                    .SetProperty(u => u.FirstName, DeletedAccount.FirstName)
                    .SetProperty(u => u.LastName, DeletedAccount.LastName)
                    .SetProperty(u => u.BirthDate, (DateOnly?)null)
                    .SetProperty(u => u.Bio, (string?)null)
                    .SetProperty(u => u.MBTI, (string?)null)
                    .SetProperty(u => u.ProfilePicturePath, (string?)null)
                    .SetProperty(u => u.VoiceVerificationPath, (string?)null)
                    .SetProperty(u => u.VoiceVerificationVersion, u => u.VoiceVerificationVersion + 1)
                    .SetProperty(u => u.VoiceVerificationSubmittedAtUtc, (DateTime?)null)
                    .SetProperty(u => u.FcmToken, (string?)null)
                    .SetProperty(u => u.RefreshToken, (string?)null)
                    .SetProperty(u => u.RefreshTokenExpiryTime, deletedAtUtc)
                    .SetProperty(u => u.PreferredLanguage, SupportedLanguages.Default));
        }

        /// <summary>
        /// The voice sample is biometric data under PDPL. Best-effort: the account is already
        /// gone, so a storage failure must not report the deletion as failed.
        /// </summary>
        private async Task DeleteStoredAssetsAsync(Guid userId, string? voicePath, string? profilePicturePath)
        {
            try { await _uploadVoice.DeleteVoiceAsync(voicePath, userId, "AccountDeletion"); }
            catch (Exception ex) { _logger.LogWarning(ex, "Deleting the voice recording of deleted user {UserId} failed.", userId); }

            try { _uploadImage.DeleteImage(profilePicturePath); }
            catch (Exception ex) { _logger.LogWarning(ex, "Deleting the profile picture of deleted user {UserId} failed.", userId); }
        }

        private Task RecordAuditAsync(Guid userId, IList<string> roles, UserStatus previousStatus, DeletionChannel channel) =>
            _auditLog.RecordAsync(new AuditEntry(
                AuditActions.UserAccountDeleted,
                userId,
                userId,
                DeletedAccount.DisplayName,
                new { channel = channel.ToString(), roles })
            {
                Category = AuditCategories.UserModeration,
                EntityType = AuditEntityTypes.User,
                EntityId = userId.ToString(),
                FromState = previousStatus.ToString(),
                ToState = UserStatus.Deleted.ToString(),
                ActorRole = string.Join(",", roles)
            });

        private void EnqueueConfirmationEmail(DeletionRecipient recipient, DateTime deletedAtUtc)
        {
            if (string.IsNullOrWhiteSpace(recipient.Email))
                return;

            var logoUrl = EmailTemplates.ResolveLogoUrl(_configuration["EmailSettings:LogoUrl"]);
            var subject = EmailSubjects.AccountDeleted(recipient.PreferredLanguage);
            var html = EmailTemplates.AccountDeleted(recipient.FirstName, recipient.Email, deletedAtUtc, logoUrl, recipient.PreferredLanguage);

            var queued = _emailQueue.TryEnqueue(
                (services, ct) => services.GetRequiredService<IEmailService>()
                    .SendEmailAsync(recipient.Email, subject, html, ct),
                $"account deletion confirmation for user {recipient.UserId}");

            if (!queued)
                _logger.LogError("Email queue full; deletion confirmation for user {UserId} was not sent.", recipient.UserId);
        }

        private sealed record DeletionRecipient(Guid UserId, string? Email, string FirstName, string PreferredLanguage);

        private enum DeletionChannel
        {
            InApp,
            Credentials
        }
    }
}
