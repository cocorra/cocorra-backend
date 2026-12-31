using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Cocorra.BLL.Services.TextRooms
{
    public sealed class TextRoomModerationService : ResponseHandler, ITextRoomModerationService
    {
        private readonly AppDbContext _db;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ITextRoomPresenceTracker _presence;
        private readonly ITextRoomBroadcaster _broadcaster;
        private readonly IAuditLogService _auditLog;
        private readonly TextRoomFamilyLockProvider _familyLocks;
        private readonly TimeProvider _time;
        private readonly ILogger<TextRoomModerationService> _logger;

        public TextRoomModerationService(
            AppDbContext db,
            UserManager<ApplicationUser> userManager,
            ITextRoomPresenceTracker presence,
            ITextRoomBroadcaster broadcaster,
            IAuditLogService auditLog,
            TextRoomFamilyLockProvider familyLocks,
            TimeProvider time,
            ILogger<TextRoomModerationService> logger)
        {
            _db = db;
            _userManager = userManager;
            _presence = presence;
            _broadcaster = broadcaster;
            _auditLog = auditLog;
            _familyLocks = familyLocks;
            _time = time;
            _logger = logger;
        }

        public async Task<Response<string>> DeleteMessageAsync(long messageId, string? reason, StaffActor actor)
        {
            if (TextRoomSettingsValidator.NormalizeSanctionReason(reason) is not { } trimmedReason)
                return BadRequest<string>(TextRoomSettingsValidator.SanctionReasonError);

            var message = await _db.TextRoomMessages.FirstOrDefaultAsync(m => m.Id == messageId);
            if (message is null)
                return NotFound<string>("Message not found.");

            var (targetUser, policyFailure) = await ValidateTargetUserAsync(message.SenderId, actor);
            if (policyFailure is not null)
                return policyFailure;

            if (message.IsDeleted)
                return Conflict<string>("Message is already deleted.");

            message.IsDeleted = true;
            message.DeletedAt = _time.GetUtcNow().UtcDateTime;
            message.DeletedById = actor.UserId;
            message.DeleteReason = trimmedReason;
            await _db.SaveChangesAsync();

            await RecordSanctionAuditAsync(new SanctionAuditRecord(
                AuditActions.TextRoomMessageDeleted,
                AuditEntityTypes.TextRoomMessage,
                message.Id.ToString(),
                "Deleted",
                trimmedReason,
                targetUser!,
                actor,
                new { roomId = message.TextRoomId, messageId = message.Id }));

            await _broadcaster.MessageDeletedAsync(message.TextRoomId, message.Id);
            return Success("Message deleted.");
        }

        public async Task<Response<string>> MuteUserAsync(
            Guid roomId, Guid userId, int minutes, string? reason, StaffActor actor)
        {
            if (TextRoomSettingsValidator.NormalizeSanctionReason(reason) is not { } trimmedReason)
                return BadRequest<string>(TextRoomSettingsValidator.SanctionReasonError);

            if (minutes < TextRoomLimits.MuteMinutesMin || minutes > TextRoomLimits.MuteMinutesMax)
            {
                return BadRequest<string>(
                    $"Minutes must be between {TextRoomLimits.MuteMinutesMin} and {TextRoomLimits.MuteMinutesMax}.");
            }

            var participant = await _db.TextRoomParticipants
                .FirstOrDefaultAsync(p => p.TextRoomId == roomId && p.UserId == userId);
            if (participant is null)
                return NotFound<string>("Participant not found in this text room.");

            var (targetUser, policyFailure) = await ValidateTargetUserAsync(userId, actor);
            if (policyFailure is not null)
                return policyFailure;

            var mutedUntil = _time.GetUtcNow().UtcDateTime.AddMinutes(minutes);
            participant.MutedUntil = mutedUntil;
            participant.MutedById = actor.UserId;
            await _db.SaveChangesAsync();

            await RecordSanctionAuditAsync(new SanctionAuditRecord(
                AuditActions.TextRoomUserMuted,
                AuditEntityTypes.TextRoom,
                roomId.ToString(),
                $"Muted:{minutes}m",
                trimmedReason,
                targetUser!,
                actor,
                new { roomId, minutes, mutedUntil }));

            await _broadcaster.UserMutedAsync(roomId, userId, mutedUntil, trimmedReason);
            return Success("User muted.");
        }

        public async Task<Response<string>> KickUserAsync(
            Guid roomId, Guid userId, string? reason, StaffActor actor)
        {
            if (TextRoomSettingsValidator.NormalizeSanctionReason(reason) is not { } trimmedReason)
                return BadRequest<string>(TextRoomSettingsValidator.SanctionReasonError);

            var outcome = await ExecuteKickUnderFamilyLockAsync(roomId, userId, actor);
            if (outcome.Failure is not null)
                return outcome.Failure;

            await BroadcastFamilyKickAsync(roomId, userId, trimmedReason, outcome.RemovedPresence!);

            await RecordSanctionAuditAsync(new SanctionAuditRecord(
                AuditActions.TextRoomUserKicked,
                AuditEntityTypes.TextRoom,
                roomId.ToString(),
                "Kicked",
                trimmedReason,
                outcome.TargetUser!,
                actor,
                new { roomId }));

            return Success("User kicked.");
        }

        private async Task<KickLockOutcome> ExecuteKickUnderFamilyLockAsync(
            Guid roomId, Guid userId, StaffActor actor)
        {
            var (heldGate, room) = await _familyLocks.AcquireForRoomAsync(_db, roomId);
            if (heldGate is null)
                return KickLockOutcome.Failed(NotFound<string>("Participant not found in this text room."));

            try
            {
                if (room is null)
                    return KickLockOutcome.Failed(NotFound<string>("Participant not found in this text room."));

                var participant = await _db.TextRoomParticipants
                    .FirstOrDefaultAsync(p => p.TextRoomId == roomId && p.UserId == userId);
                if (participant is null)
                    return KickLockOutcome.Failed(NotFound<string>("Participant not found in this text room."));

                var (targetUser, policyFailure) = await ValidateTargetUserAsync(userId, actor);
                if (policyFailure is not null)
                    return KickLockOutcome.Failed(policyFailure);

                var familyRoomIds = await TextRoomFamily.GetRoomIdsAsync(_db, TextRoomFamily.PrimaryIdOf(room));

                participant.IsKicked = true;
                participant.KickedAt = _time.GetUtcNow().UtcDateTime;
                participant.KickedById = actor.UserId;
                await _db.SaveChangesAsync();

                var removedPresence = RemovePresenceAcrossFamily(familyRoomIds, userId);

                return KickLockOutcome.Succeeded(targetUser!, removedPresence);
            }
            finally
            {
                heldGate.Release();
            }
        }

        private List<RemovedRoomPresence> RemovePresenceAcrossFamily(
            List<Guid> familyRoomIds, Guid userId)
        {
            var removed = new List<RemovedRoomPresence>();
            foreach (var familyRoomId in familyRoomIds)
            {
                var connectionIds = _presence.RemoveUser(familyRoomId, userId);
                if (connectionIds.Count > 0)
                    removed.Add(new RemovedRoomPresence(familyRoomId, connectionIds));
            }

            return removed;
        }

        private async Task BroadcastFamilyKickAsync(
            Guid kickedRoomId,
            Guid userId,
            string reason,
            List<RemovedRoomPresence> removedPresence)
        {
            var kickedRoomConnections = removedPresence
                .FirstOrDefault(entry => entry.RoomId == kickedRoomId)
                .ConnectionIds ?? Array.Empty<string>();

            await TryBroadcastUserKickedAsync(kickedRoomId, userId, reason, kickedRoomConnections);

            foreach (var entry in removedPresence)
            {
                if (entry.RoomId != kickedRoomId)
                    await TryBroadcastUserKickedAsync(entry.RoomId, userId, reason, entry.ConnectionIds);
            }

            foreach (var entry in removedPresence)
                await TryPublishPresenceAsync(entry.RoomId);
        }

        private async Task TryBroadcastUserKickedAsync(
            Guid roomId, Guid userId, string reason, IReadOnlyList<string> connectionIds)
        {
            try
            {
                await _broadcaster.UserKickedAsync(roomId, userId, reason, connectionIds);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to broadcast kick for user {UserId} in text room {RoomId}.",
                    userId,
                    roomId);
            }
        }

        private async Task TryPublishPresenceAsync(Guid roomId)
        {
            try
            {
                await TextRoomPresencePublisher.PublishAsync(_db, _presence, _broadcaster, roomId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to publish presence after kick in text room {RoomId}.",
                    roomId);
            }
        }

        private async Task<(ApplicationUser? User, Response<string>? Failure)> ValidateTargetUserAsync(
            Guid targetUserId, StaffActor actor)
        {
            var targetUser = await _userManager.FindByIdAsync(targetUserId.ToString());
            if (targetUser is null)
                return (null, NotFound<string>("Target user not found."));

            if (targetUserId == actor.UserId)
                return (null, BadRequest<string>("You cannot moderate yourself."));

            if (!actor.IsAdmin)
            {
                var targetRoles = await _userManager.GetRolesAsync(targetUser);
                // Admins are invisible to Moderators: return NotFound rather than Forbidden.
                if (targetRoles.Any(r => string.Equals(r, AppRoles.Admin, StringComparison.OrdinalIgnoreCase)))
                    return (null, NotFound<string>("Target not found."));

                if (AppRoles.AnyProtectedFromModerators(targetRoles))
                    return (null, Forbidden<string>("Moderators cannot sanction protected staff roles."));
            }

            return (targetUser, null);
        }

        private Task RecordSanctionAuditAsync(SanctionAuditRecord sanction) =>
            _auditLog.RecordAsync(new AuditEntry(
                sanction.Action,
                sanction.Actor.UserId,
                TargetUserId: sanction.TargetUser.Id,
                TargetDisplay: TextRoomMapper.FormatDisplayName(sanction.TargetUser.FirstName, sanction.TargetUser.LastName),
                Details: sanction.Details)
            {
                Category = AuditCategories.TextRoom,
                EntityType = sanction.EntityType,
                EntityId = sanction.EntityId,
                ToState = sanction.ToState,
                Reason = sanction.Reason,
                ActorRole = sanction.Actor.Roles
            });

        private readonly record struct KickLockOutcome(
            ApplicationUser? TargetUser,
            List<RemovedRoomPresence>? RemovedPresence,
            Response<string>? Failure)
        {
            public static KickLockOutcome Succeeded(
                ApplicationUser targetUser, List<RemovedRoomPresence> removedPresence) =>
                new(targetUser, removedPresence, null);

            public static KickLockOutcome Failed(Response<string> failure) =>
                new(null, null, failure);
        }

        private readonly record struct RemovedRoomPresence(
            Guid RoomId,
            IReadOnlyList<string> ConnectionIds);

        private readonly record struct SanctionAuditRecord(
            string Action,
            string EntityType,
            string EntityId,
            string ToState,
            string Reason,
            ApplicationUser TargetUser,
            StaffActor Actor,
            object Details);
    }
}
