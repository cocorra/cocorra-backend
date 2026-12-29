using Cocorra.DAL.DTOS;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.Storage;
using Cocorra.DAL.DTOS.StorageDto;
using Cocorra.DAL.DTOS.VoiceReviewDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.UserRepository;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Cocorra.BLL.Services.VoiceReviewService
{
    public class VoiceReviewService : ResponseHandler, IVoiceReviewService
    {
        internal const string ProtectorPurpose = "Cocorra.VoiceReview.Ref.v2";
        private const string NoVoiceMarker = "NONE";
        private const int Sha256HexLength = 64;
        private const string ShortRefPrefix = "VR-";
        private const int ShortRefLength = 11;
        private static readonly TimeSpan ReviewRefLifetime = TimeSpan.FromHours(12);
        private const int MaxPageSize = 50;

        private readonly IUserRepository _userRepository;
        private readonly IAdminService _adminService;
        private readonly IPrivateFileUrlIssuer _fileUrls;
        private readonly IAuditLogService _auditLog;
        private readonly ITimeLimitedDataProtector _protector;
        private readonly byte[] _shortRefKey;

        private readonly record struct ReviewToken(Guid UserId, int VoiceVersion, string PathFingerprint);
        private readonly record struct QueuePage(int Number, int Size, bool CallerIsAdmin);

        public VoiceReviewService(
            IUserRepository userRepository,
            IAdminService adminService,
            IPrivateFileUrlIssuer fileUrls,
            IAuditLogService auditLog,
            IDataProtectionProvider dataProtectionProvider,
            IConfiguration configuration)
        {
            _userRepository = userRepository;
            _adminService = adminService;
            _fileUrls = fileUrls;
            _auditLog = auditLog;
            _protector = dataProtectionProvider
                .CreateProtector(ProtectorPurpose)
                .ToTimeLimitedDataProtector();

            var jwtKey = configuration["JWTSetting:securityKey"];
            if (string.IsNullOrWhiteSpace(jwtKey))
                throw new InvalidOperationException("JWTSetting:securityKey is required to derive voice review references.");

            _shortRefKey = Encoding.UTF8.GetBytes(jwtKey);
        }

        public async Task<PagedResponse<VoiceReviewItemDto>> GetPendingAsync(
            int pageNumber = 1,
            int pageSize = 20,
            AccountFilters? filters = null,
            bool callerIsAdmin = false)
        {
            var page = new QueuePage(Math.Max(1, pageNumber), Math.Clamp(pageSize, 1, MaxPageSize), callerIsAdmin);

            if (!callerIsAdmin && HasDisallowedNonAdminFilters(filters))
            {
                return ForbiddenPage(page, "Only Admin access can filter non-pending accounts in voice review.");
            }

            if (filters?.Search?.Trim() is { Length: > 0 } searchTerm)
            {
                if (TryNormalizeExactShortRef(searchTerm, out var normalizedShortRef))
                {
                    var shortRefPage = await TryFindByShortRefAsync(normalizedShortRef, filters, page);
                    if (shortRefPage != null)
                        return shortRefPage;
                }
                else if (!callerIsAdmin)
                {
                    return ForbiddenPage(page, "Only exact short references (VR-XXXXXXXX) can be searched without Admin access.");
                }
            }

            var (totalCount, records) = await _userRepository.GetPendingVoiceReviewsAsync(
                page.Number,
                page.Size,
                filters,
                allowAdminFilters: callerIsAdmin);

            return Paginated(records.Select(ToReviewItemDto).ToList(), totalCount, page.Number, page.Size);
        }

        private static bool HasDisallowedNonAdminFilters(AccountFilters? filters) =>
            filters?.Status is { } status && status != UserStatus.Pending;

        private async Task<PagedResponse<VoiceReviewItemDto>?> TryFindByShortRefAsync(
            string normalizedShortRef,
            AccountFilters filters,
            QueuePage page)
        {
            var candidateIds = await _userRepository.GetPendingVoiceReviewCandidateIdsAsync(
                filters,
                allowAdminFilters: page.CallerIsAdmin);
            var matchedIds = candidateIds
                .Where(id => string.Equals(ComputeShortRef(id), normalizedShortRef, StringComparison.Ordinal))
                .ToList();

            if (matchedIds.Count == 0)
                return page.CallerIsAdmin ? null : Paginated(Array.Empty<VoiceReviewItemDto>(), 0, page.Number, page.Size);

            var matchedRecords = await _userRepository.GetPendingVoiceReviewsByIdsAsync(
                matchedIds,
                filters,
                allowAdminFilters: page.CallerIsAdmin);

            if (matchedRecords.Count == 0 && page.CallerIsAdmin)
                return null;

            var pageItems = matchedRecords
                .Skip((page.Number - 1) * page.Size)
                .Take(page.Size)
                .Select(ToReviewItemDto)
                .ToList();
            return Paginated(pageItems, matchedRecords.Count, page.Number, page.Size);
        }

        private static PagedResponse<VoiceReviewItemDto> ForbiddenPage(QueuePage page, string message) => new()
        {
            StatusCode = HttpStatusCode.Forbidden,
            Succeeded = false,
            ErrorCode = ErrorCodes.Forbidden,
            Message = message,
            Data = Array.Empty<VoiceReviewItemDto>(),
            CurrentPage = page.Number,
            PageSize = page.Size
        };

        public async Task<Response<PrivateFileUrlDto>> GetVoiceUrlAsync(string reviewId)
        {
            if (!TryResolveReviewToken(reviewId, out var token))
                return NotFound<PrivateFileUrlDto>("Voice review item not found or expired.");

            var target = await _userRepository.GetVoiceReviewTargetAsync(token.UserId);
            if (target == null || target.Status == UserStatus.Deleted)
                return NotFound<PrivateFileUrlDto>("Voice review item not found.");

            if (AppRoles.AnyProtectedFromModerators(target.Roles))
                return NotFound<PrivateFileUrlDto>("Voice review item not found.");

            if (target.Status != UserStatus.Pending
                || !MatchesRecordingVersion(target.VoiceVerificationVersion, target.VoiceVerificationPath, token))
                return Conflict<PrivateFileUrlDto>("This voice review item is no longer pending or its recording has changed.");

            var issued = (await _fileUrls.IssueAsync(
                PrivateFileKind.Voice,
                new[] { new PrivateFileRef(target.UserId, target.VoiceVerificationPath, target.UserId) },
                "VoiceReview.VoiceUrl"))[0];
            if (issued == null)
                return NotFound<PrivateFileUrlDto>("Voice recording not found.");

            return Success(new PrivateFileUrlDto { Url = issued.Url, ExpiresAtUtc = issued.ExpiresAtUtc });
        }

        public async Task<VoiceReviewDecisionResponse> DecideAsync(
            string reviewId,
            VoiceReviewDecisionDto model,
            Guid actorUserId)
        {
            if (model == null || model.Decision is not (UserStatus.Active or UserStatus.ReRecord or UserStatus.Rejected))
                return VoiceReviewDecisionResponse.From(BadRequest<string>("Decision must be Active, ReRecord, or Rejected."));

            if (!TryValidateDecisionReason(model.Decision, model.Reason, out var normalizedReason, out var reasonError))
                return VoiceReviewDecisionResponse.From(BadRequest<string>(reasonError));

            if (!TryResolveReviewToken(reviewId, out var token))
                return VoiceReviewDecisionResponse.From(NotFound<string>("Voice review item not found or expired."));

            if (token.UserId == actorUserId)
                return VoiceReviewDecisionResponse.From(BadRequest<string>("You cannot review your own account."));

            var target = await _userRepository.GetVoiceReviewTargetAsync(token.UserId);
            if (target == null)
                return VoiceReviewDecisionResponse.From(NotFound<string>("Voice review item not found."));

            if (AppRoles.AnyProtectedFromModerators(target.Roles))
                return VoiceReviewDecisionResponse.From(Forbidden<string>("Voice review decisions cannot be applied to protected accounts."));

            if (target.Status != UserStatus.Pending)
                return VoiceReviewDecisionResponse.From(Conflict<string>("This voice review item is no longer pending."));

            if (!MatchesRecordingVersion(target.VoiceVerificationVersion, target.VoiceVerificationPath, token))
                return VoiceReviewDecisionResponse.From(Conflict<string>("This voice review item is no longer pending or its recording has changed."));

            var transition = await _adminService.ApplyVoiceReviewTransitionAsync(
                target,
                model.Decision,
                actorUserId);
            if (!transition.Succeeded)
            {
                Response<string> errorResponse = transition.IsProtectedTarget
                    ? Forbidden<string>(transition.ErrorMessage ?? "Voice review decisions cannot be applied to protected accounts.")
                    : transition.IsConcurrencyConflict
                        ? Conflict<string>(transition.ErrorMessage ?? "This voice review item is no longer pending or its recording has changed.")
                        : BadRequest<string>(transition.ErrorMessage ?? "Failed to apply voice review decision.");
                return VoiceReviewDecisionResponse.From(errorResponse);
            }

            var shortRef = ComputeShortRef(target.UserId);
            await _auditLog.RecordAsync(new AuditEntry(
                AuditActions.VoiceReviewDecision,
                actorUserId,
                target.UserId,
                target.Email,
                new
                {
                    fromStatus = transition.OldStatus.ToString(),
                    toStatus = transition.NewStatus.ToString(),
                    shortRef,
                    voiceVersion = target.VoiceVerificationVersion
                })
            {
                Category = AuditCategories.VoiceReview,
                EntityType = AuditEntityTypes.User,
                EntityId = target.UserId.ToString(),
                FromState = transition.OldStatus.ToString(),
                ToState = transition.NewStatus.ToString(),
                Reason = normalizedReason
            });

            return VoiceReviewDecisionResponse.From(
                Success($"Voice review decision '{model.Decision}' applied."),
                transition.ShouldRevokeSession ? target.UserId : null);
        }

        private VoiceReviewItemDto ToReviewItemDto(PendingVoiceReviewRecord record) => new()
        {
            ReviewId = ProtectReviewId(record.UserId, record.VoiceVerificationVersion, record.VoiceVerificationPath),
            ShortRef = ComputeShortRef(record.UserId),
            SubmittedAtUtc = record.SubmittedAtUtc,
            Status = record.Status.ToString(),
            HasVoice = _fileUrls.HasFile(record.VoiceVerificationPath)
        };

        private static bool TryValidateDecisionReason(
            UserStatus decision,
            string? reason,
            out string? normalizedReason,
            out string errorMessage)
        {
            if (decision is UserStatus.ReRecord or UserStatus.Rejected)
            {
                var ok = AuditReasonValidator.TryValidateRequired(reason, out var required, out errorMessage);
                normalizedReason = ok ? required : null;
                return ok;
            }

            return AuditReasonValidator.TryValidateOptional(reason, out normalizedReason, out errorMessage);
        }

        private string ProtectReviewId(Guid userId, int voiceVersion, string? voicePath)
        {
            var fingerprint = ComputeRecordingFingerprint(voicePath) ?? NoVoiceMarker;
            var payload = FormatReviewTokenPayload(userId, voiceVersion, fingerprint);
            return _protector.Protect(payload, ReviewRefLifetime);
        }

        internal static string FormatReviewTokenPayload(Guid userId, int voiceVersion, string pathFingerprint) =>
            $"{userId:D}|{voiceVersion.ToString(CultureInfo.InvariantCulture)}|{pathFingerprint}";

        internal static string? ComputeRecordingFingerprint(string? voicePath)
        {
            var trimmed = voicePath?.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                return null;

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
            return Convert.ToHexString(hash);
        }

        private bool TryResolveReviewToken(string? reviewId, out ReviewToken token)
        {
            token = default;
            if (string.IsNullOrWhiteSpace(reviewId))
                return false;

            string unprotected;
            try
            {
                unprotected = _protector.Unprotect(reviewId);
            }
            catch (CryptographicException)
            {
                return false;
            }
            catch (FormatException)
            {
                return false;
            }

            var parts = unprotected.Split('|');
            if (parts.Length != 3)
                return false;

            if (!Guid.TryParseExact(parts[0], "D", out var userId) || userId == Guid.Empty)
                return false;

            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version < 0)
                return false;

            var fingerprint = parts[2];
            if (fingerprint != NoVoiceMarker && !IsValidSha256Hex(fingerprint))
                return false;

            token = new ReviewToken(userId, version, fingerprint);
            return true;
        }

        private static bool MatchesRecordingVersion(int currentVersion, string? currentVoicePath, ReviewToken token)
        {
            if (token.PathFingerprint == NoVoiceMarker || currentVersion != token.VoiceVersion)
                return false;

            var currentFingerprint = ComputeRecordingFingerprint(currentVoicePath);
            if (currentFingerprint == null || currentFingerprint.Length != token.PathFingerprint.Length)
                return false;

            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(currentFingerprint),
                Encoding.ASCII.GetBytes(token.PathFingerprint));
        }

        private static bool IsValidSha256Hex(string value)
        {
            if (value.Length != Sha256HexLength)
                return false;

            foreach (var c in value)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F')))
                    return false;
            }

            return true;
        }

        private static bool TryNormalizeExactShortRef(string raw, out string normalized)
        {
            normalized = string.Empty;
            var trimmed = raw.Trim();
            if (trimmed.Length != ShortRefLength || !trimmed.StartsWith(ShortRefPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            for (var i = ShortRefPrefix.Length; i < trimmed.Length; i++)
            {
                if (!char.IsAsciiHexDigit(trimmed[i]))
                    return false;
            }

            normalized = trimmed.ToUpperInvariant();
            return true;
        }

        private string ComputeShortRef(Guid userId)
        {
            var payload = Encoding.UTF8.GetBytes(userId.ToString("D"));
            var hash = HMACSHA256.HashData(_shortRefKey, payload);
            return ShortRefPrefix + Convert.ToHexString(hash, 0, 4);
        }
    }
}
