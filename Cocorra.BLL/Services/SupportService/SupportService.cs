using Cocorra.DAL.DTOS;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.Upload;
using Cocorra.BLL.Services.Storage;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.DTOS.SupportDto;
using Cocorra.DAL.DTOS.SupportChatDto;
using Cocorra.DAL.DTOS.StorageDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.NotificationRepository;
using Microsoft.EntityFrameworkCore;
using Cocorra.DAL.Repository.SupportRepository;
using Microsoft.AspNetCore.Identity;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.EventTracking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Cocorra.BLL.Services.SupportService
{
    public class SupportService : ResponseHandler, ISupportService
    {
        private const int MinReasonLength = 3;
        private const int MaxReasonLength = 1000;
        private const string InvalidReasonMessage = "A reason between 3 and 1000 characters is required.";
        private const string ReportAlreadyHandledMessage = "This report has already been handled.";
        private const string StaffTargetDenialMessage = "Moderators cannot take actions against staff accounts.";
        private const string VoiceVerificationTargetDenialMessage = "Moderators cannot take actions against accounts in voice verification.";
        private const string AdminTargetDenialMessage = "Cannot take disciplinary actions on an Admin account.";
        private const string RejectedTargetDenialMessage = "Only an Admin can take actions against a rejected account.";
        private const string AccountDeletedMessage = "User account has already been deleted.";
        private const string ConcurrentModificationMessage = "The user's account was modified by another request. Please retry.";

        private readonly record struct ReportBanOutcome(
            bool Succeeded,
            Response<string>? ErrorResponse,
            string? VoicePathToDelete,
            string? FcmTokenToNotify,
            string PreferredLanguage,
            DateTimeOffset LockoutEnd);

        private readonly record struct ReportFinalizationRequest(
            Report Report,
            string OldStatus,
            TakeReportActionDto ActionDto,
            string NormalizedReason,
            Guid CallerId,
            ApplicationUser? ReportedUser);

        private readonly ISupportRepository _supportRepo;
        private readonly IUploadImage _uploadImage;
        private readonly IUploadVoice _uploadVoice;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly INotificationRepository _notificationRepo;
        private readonly IRealTimeNotifier _realTimeNotifier;
        private readonly IPushNotificationService _pushService;
        private readonly IEventTracker _eventTracker;
        private readonly ILogger<SupportService> _logger;
        private readonly IPrivateFileUrlIssuer _fileUrls;
        private readonly IAuditLogService? _auditLog;
        private readonly ReportWarningSender _reportWarnings;
        private readonly string _baseUrl;

        public SupportService(
            ISupportRepository supportRepo,
            IUploadImage uploadImage,
            IUploadVoice uploadVoice,
            UserManager<ApplicationUser> userManager,
            INotificationRepository notificationRepo,
            IRealTimeNotifier realTimeNotifier,
            IPushNotificationService pushService,
            IEventTracker eventTracker,
            ILogger<SupportService> logger,
            IPrivateFileUrlIssuer fileUrls,
            IConfiguration configuration,
            // Optional so existing direct callers keep compiling; DI always supplies IAuditLogService.
            IAuditLogService? auditLog = null)
        {
            _supportRepo = supportRepo;
            _uploadImage = uploadImage;
            _uploadVoice = uploadVoice;
            _userManager = userManager;
            _notificationRepo = notificationRepo;
            _realTimeNotifier = realTimeNotifier;
            _pushService = pushService;
            _eventTracker = eventTracker;
            _logger = logger;
            _fileUrls = fileUrls;
            _auditLog = auditLog;
            _reportWarnings = new ReportWarningSender(notificationRepo, pushService, auditLog);
            _baseUrl = configuration["AppSettings:BaseUrl"]?.TrimEnd('/') ?? "";
        }

        private Task RecordAuditAsync(AuditEntry entry) =>
            _auditLog is null ? Task.CompletedTask : _auditLog.RecordAsync(entry);

        private static bool TryNormalizeReason(string? reason, out string normalized)
        {
            normalized = (reason ?? string.Empty).Trim();
            return normalized.Length >= MinReasonLength && normalized.Length <= MaxReasonLength;
        }

        private static bool TryParseReportStatus(string raw, out ReportStatus status)
        {
            if (string.IsNullOrWhiteSpace(raw) || char.IsDigit(raw[0]) || raw[0] is '+' or '-')
            {
                status = default;
                return false;
            }

            return Enum.TryParse(raw, ignoreCase: true, out status) && Enum.IsDefined(status);
        }

        private async Task<bool> IsUserAdminAsync(Guid? userId, ApplicationUser? loadedUser = null)
        {
            if (!userId.HasValue) return false;

            var user = loadedUser ?? await _userManager.FindByIdAsync(userId.Value.ToString());
            if (user is null) return false;

            var roles = await _userManager.GetRolesAsync(user) ?? Array.Empty<string>();
            return roles.Any(r => string.Equals(r, AppRoles.Admin, StringComparison.OrdinalIgnoreCase));
        }

        private async Task<bool> ReportInvolvesAdminAsync(Report report)
        {
            if (await IsUserAdminAsync(report.ReporterId, report.Reporter)
                || await IsUserAdminAsync(report.ReportedUserId, report.ReportedUser))
            {
                return true;
            }

            if (!report.ReportedRoomId.HasValue)
            {
                return false;
            }

            var hostId = report.ReportedRoom?.HostId
                ?? await _supportRepo.GetRoomHostIdAsync(report.ReportedRoomId.Value);

            return await IsUserAdminAsync(hostId, report.ReportedRoom?.Host);
        }

        private async Task<bool> IsActiveSupportStaffAsync(string staffUserId)
        {
            var staffUser = await _userManager.FindByIdAsync(staffUserId);
            if (staffUser is null || staffUser.Status != UserStatus.Active)
                return false;

            if (await _userManager.IsLockedOutAsync(staffUser))
                return false;

            var roles = await _userManager.GetRolesAsync(staffUser) ?? Array.Empty<string>();
            return roles.Any(r =>
                string.Equals(r, AppRoles.Admin, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r, AppRoles.Moderator, StringComparison.OrdinalIgnoreCase));
        }

        private static Guid? ParseGuidOrNull(string? raw) =>
            Guid.TryParse(raw, out var parsed) ? parsed : null;

        private static string FormatUserDisplay(ApplicationUser? user, string fallback)
        {
            if (user is null) return fallback;
            if (!string.IsNullOrWhiteSpace(user.Email)) return user.Email;
            var fullName = $"{user.FirstName} {user.LastName}".Trim();
            return string.IsNullOrWhiteSpace(fullName) ? fallback : fullName;
        }

        private async Task<string> ResolveUserDisplayAsync(Guid? userId, string fallback)
        {
            if (!userId.HasValue) return fallback;
            var user = await _userManager.FindByIdAsync(userId.Value.ToString());
            return FormatUserDisplay(user, fallback);
        }

        public async Task<Response<string>> SubmitTicketAsync(Guid? userId, SubmitSupportTicketDto dto)
        {
            string? screenshotPath = null;
            if (dto.Screenshot != null && dto.Screenshot.Length > 0)
            {
                screenshotPath = await _uploadImage.SavePrivateImageAsync(dto.Screenshot, "Support");
                if (screenshotPath.StartsWith("Error"))
                    return BadRequest<string>(screenshotPath).WithErrorCode(UploadErrorCodes.FromUploadResult(screenshotPath));
            }

            var ticket = new SupportTicket
            {
                UserId = userId,
                Type = dto.Type,
                Message = dto.Message,
                ContactEmail = dto.ContactEmail,
                ScreenshotPath = screenshotPath,
                Status = "Open"
            };

            await _supportRepo.AddTicketAsync(ticket);

            return Success("Support ticket submitted successfully.");
        }

        public async Task<Response<string>> SubmitReportAsync(Guid reporterId, SubmitReportDto dto)
        {
            if (dto.IsPrivateChat == true && (dto.ReportedUserId == null || dto.ReportedRoomId != null))
                return BadRequest<string>("Private chat reports require a user target without a room.");

            if (dto.ReportedUserId == null && dto.ReportedRoomId == null)
                return BadRequest<string>("You must specify a user or a room to report.");

            string? screenshotPath = null;
            if (dto.Screenshot != null && dto.Screenshot.Length > 0)
            {
                screenshotPath = await _uploadImage.SavePrivateImageAsync(dto.Screenshot, "Support");
                if (screenshotPath.StartsWith("Error"))
                    return BadRequest<string>(screenshotPath).WithErrorCode(UploadErrorCodes.FromUploadResult(screenshotPath));
            }

            var report = new Report
            {
                ReporterId = reporterId,
                IsPrivateChat = dto.IsPrivateChat,
                ReportedUserId = dto.ReportedUserId,
                ReportedRoomId = dto.ReportedRoomId,
                Category = dto.Category,
                Description = dto.Description,
                ScreenshotPath = screenshotPath,
                Status = "Open"
            };

            await _supportRepo.AddReportAsync(report);

            _eventTracker.Track(EventTypes.UserReported, reporterId, new { reportedUserId = dto.ReportedUserId, reportedRoomId = dto.ReportedRoomId, category = dto.Category.ToString(), description = dto.Description });

            return Success("Report submitted successfully.");
        }

        public async Task<PagedResponse<ReportDetailsDto>> GetFilteredReportsAsync(
            ReportCategory? category, string? status, int pageNumber = 1, int pageSize = 20, bool callerIsAdmin = false)
        {
            pageNumber = Math.Max(1, pageNumber);
            pageSize = Math.Clamp(pageSize, 1, 100);

            var (totalCount, reports) = await _supportRepo.GetPagedReportsAsync(
                category, status, pageNumber, pageSize, excludeAdmins: !callerIsAdmin);

            return await BuildReportPageAsync(totalCount, reports, pageNumber, pageSize, callerIsAdmin);
        }

        public async Task<PagedResponse<ReportDetailsDto>> GetFilteredReportsAsync(ReportListQuery query, bool callerIsAdmin)
        {
            var paged = query with
            {
                PageNumber = Math.Max(1, query.PageNumber),
                PageSize = Math.Clamp(query.PageSize, 1, 100)
            };

            var (totalCount, reports) = await _supportRepo.GetPagedReportsAsync(paged, excludeAdmins: !callerIsAdmin);
            return await BuildReportPageAsync(totalCount, reports, paged.PageNumber, paged.PageSize, callerIsAdmin);
        }

        private async Task<PagedResponse<ReportDetailsDto>> BuildReportPageAsync(
            int totalCount, List<Report> reports, int pageNumber, int pageSize, bool callerIsAdmin)
        {
            var summary = await LoadReportContextSummaryAsync(reports);
            var targetRoles = await LoadReportedUserRolesAsync(reports);
            var items = reports.Select(r => MapToReportDetailsDto(r, summary, targetRoles, callerIsAdmin)).ToList();

            return Paginated(items, totalCount, pageNumber, pageSize);
        }

        private async Task<ReportContextSummary?> LoadReportContextSummaryAsync(IReadOnlyCollection<Report> reports)
        {
            if (reports.Count == 0)
                return null;

            var reportIds = reports.Select(r => r.Id).ToList();
            var messageIds = reports
                .Where(r => r.ReportedTextRoomMessageId.HasValue)
                .Select(r => r.ReportedTextRoomMessageId!.Value)
                .Distinct()
                .ToList();

            return await _supportRepo.GetReportContextSummaryAsync(reportIds, messageIds);
        }

        private Task<Dictionary<Guid, List<string>>> LoadReportedUserRolesAsync(IReadOnlyCollection<Report> reports)
        {
            var reportedUserIds = reports
                .Where(r => r.ReportedUserId.HasValue)
                .Select(r => r.ReportedUserId!.Value)
                .Distinct()
                .ToList();

            return _supportRepo.GetRoleNamesByUserIdsAsync(reportedUserIds);
        }

        public async Task<Response<ReportDetailsDto>> GetReportByIdAsync(Guid reportId, Guid callerId, bool callerIsAdmin)
        {
            var report = await _supportRepo.GetReportDetailsByIdAsync(reportId);
            if (report == null || (!callerIsAdmin && await ReportInvolvesAdminAsync(report)))
                return NotFound<ReportDetailsDto>("Report not found.");

            var summary = await LoadReportContextSummaryAsync(new[] { report });
            var targetRoles = await LoadReportedUserRolesAsync(new[] { report });

            await RecordAuditAsync(new AuditEntry(
                AuditActions.ReportViewed,
                callerId,
                report.ReportedUserId,
                FormatUserDisplay(report.ReportedUser, $"report {report.Id}"),
                new { category = report.Category.ToString(), status = report.Status })
            {
                Category = AuditCategories.Report,
                EntityType = AuditEntityTypes.Report,
                EntityId = report.Id.ToString()
            });

            return Success(MapToReportDetailsDto(report, summary, targetRoles, callerIsAdmin));
        }

        private ReportDetailsDto MapToReportDetailsDto(
            Report report,
            ReportContextSummary? summary,
            IReadOnlyDictionary<Guid, List<string>> targetRolesByUserId,
            bool callerIsAdmin)
        {
            var targetDenial = report.ReportedUser is null
                ? null
                : ReportTargetDenialReason(
                    targetRolesByUserId.GetValueOrDefault(report.ReportedUser.Id) ?? new List<string>(),
                    report.ReportedUser.Status,
                    callerIsAdmin);
            var isOpen = report.StatusCode == ReportStatus.Open;
            var canTakeAction = isOpen && targetDenial is null;
            var canChangeStatus = callerIsAdmin || targetDenial is null;
            var canSanctionUser = canTakeAction
                && report.ReportedUser is not null
                && report.ReportedUser.Status != UserStatus.Deleted;

            return new ReportDetailsDto
            {
            Id = report.Id,
            ReporterId = report.ReporterId,
            ReporterName = report.Source == ReportSource.AutoModeration
                ? "Auto-moderation"
                : report.Reporter != null
                    ? $"{report.Reporter.FirstName} {report.Reporter.LastName}"
                    : "Unknown",
            ReportedUserId = report.ReportedUserId,
            ReportedUserName = report.ReportedUser != null
                ? $"{report.ReportedUser.FirstName} {report.ReportedUser.LastName}"
                : null,
            ReportedRoomId = report.ReportedRoomId,
            ReportedRoomName = report.ReportedRoom?.RoomTitle,
            ReportedRoomHostName = report.ReportedRoom?.Host != null
                ? $"{report.ReportedRoom.Host.FirstName} {report.ReportedRoom.Host.LastName}"
                : null,
            ReportedRoomCreatedAt = report.ReportedRoom?.CreatedAt,
            Category = (int)report.Category,
            CategoryName = report.Category.ToString(),
            Description = report.Description,
            // Never a URL in a list or detail; GetReportScreenshotUrlAsync issues one on demand.
            ScreenshotPath = null,
            HasScreenshot = _fileUrls.HasFile(report.ScreenshotPath),
            Status = report.Status,
            CreatedAt = report.CreatedAt,
            Severity = report.Severity,
            SeverityName = report.Severity?.ToString(),
            Source = report.Source.ToString(),
            IsPrivateChat = report.IsPrivateChat,
            ReportedTextRoomId = report.ReportedTextRoomId,
            ReportedTextRoomTitle = report.ReportedTextRoom?.Title,
            ReportedTextRoomMessageId = report.ReportedTextRoomMessageId,
            MatchedTerm = report.MatchedTerm,
            HasMessageContext = summary?.ReportIdsWithContext.Contains(report.Id) ?? (report.MessageContext?.Count > 0),
            IsMessageContextComplete = report.ContextCompletedAt != null,
            SameMessageReportCount = report.ReportedTextRoomMessageId.HasValue
                && summary is not null
                && summary.SameMessageUserReportCounts.TryGetValue(report.ReportedTextRoomMessageId.Value, out var sameMessageCount)
                    ? sameMessageCount
                    : 0,
                CanTakeAction = canTakeAction,
                CanChangeStatus = canChangeStatus,
                CanSanctionUser = canSanctionUser,
                ActionBlockedReason = DescribeBlockedReason(targetDenial, isOpen, canChangeStatus)
            };
        }

        public async Task<Response<PrivateFileUrlDto>> GetReportScreenshotUrlAsync(Guid reportId, bool callerIsAdmin)
        {
            var report = await _supportRepo.GetReportByIdAsync(reportId);
            if (report == null || (!callerIsAdmin && await ReportInvolvesAdminAsync(report)))
                return NotFound<PrivateFileUrlDto>("Report not found.");

            return await IssueScreenshotUrlAsync(
                PrivateFileKind.ReportScreenshot,
                new PrivateFileRef(report.Id, report.ScreenshotPath, report.ReportedUserId),
                "Support.ReportScreenshotUrl",
                "This report has no screenshot.");
        }

        public async Task<Response<PrivateFileUrlDto>> GetTicketScreenshotUrlAsync(Guid ticketId, bool callerIsAdmin)
        {
            var ticket = await _supportRepo.GetTicketByIdAsync(ticketId);
            if (ticket == null || (!callerIsAdmin && await IsUserAdminAsync(ticket.UserId, ticket.User)))
                return NotFound<PrivateFileUrlDto>("Ticket not found.");

            return await IssueScreenshotUrlAsync(
                PrivateFileKind.TicketScreenshot,
                new PrivateFileRef(ticket.Id, ticket.ScreenshotPath, ticket.UserId),
                "Support.TicketScreenshotUrl",
                "This ticket has no screenshot.");
        }

        private async Task<Response<PrivateFileUrlDto>> IssueScreenshotUrlAsync(
            PrivateFileKind kind, PrivateFileRef file, string source, string noFileMessage)
        {
            var issued = (await _fileUrls.IssueAsync(kind, new[] { file }, source))[0];
            if (issued == null) return NotFound<PrivateFileUrlDto>(noFileMessage);

            return Success(new PrivateFileUrlDto { Url = issued.Url, ExpiresAtUtc = issued.ExpiresAtUtc });
        }

        public async Task<Response<string>> UpdateReportStatusAsync(
            Guid reportId, string newStatus, string? reason, Guid callerId, bool callerIsAdmin)
        {
            if (!TryNormalizeReason(reason, out var normalizedReason))
                return BadRequest<string>(InvalidReasonMessage);

            var trimmedStatus = (newStatus ?? string.Empty).Trim();
            if (!TryParseReportStatus(trimmedStatus, out var parsedStatus))
                return BadRequest<string>("Invalid report status. Allowed values: Open, Resolved, Rejected.");

            var report = await _supportRepo.GetReportByIdAsync(reportId);
            if (report == null || (!callerIsAdmin && await ReportInvolvesAdminAsync(report)))
                return NotFound<string>("Report not found.");

            // Same target rule as TakeActionOnReportAsync: otherwise a Moderator could close, through a
            // status change, a report about a staff account (their own included) that they may not dismiss.
            if (!callerIsAdmin)
            {
                var (_, targetDenial) = await AuthorizeReportTargetAsync(report.ReportedUserId, callerIsAdmin);
                if (targetDenial != null)
                    return targetDenial;
            }

            var oldStatus = string.IsNullOrWhiteSpace(report.Status) ? report.StatusCode.ToString() : report.Status;
            var canonicalStatus = parsedStatus.ToString();

            if (string.Equals(oldStatus, canonicalStatus, StringComparison.OrdinalIgnoreCase)
                && report.StatusCode == parsedStatus)
                return BadRequest<string>($"Report is already in status '{oldStatus}'.");

            report.Status = canonicalStatus;
            report.StatusCode = parsedStatus;
            report.ResolvedAt = parsedStatus == ReportStatus.Open ? null : report.ResolvedAt ?? DateTime.UtcNow;
            report.UpdatedAt = DateTime.UtcNow;

            await _supportRepo.UpdateReportAsync(report);

            await RecordAuditAsync(new AuditEntry(
                AuditActions.ReportStatusChanged,
                callerId,
                report.ReportedUserId,
                await ResolveUserDisplayAsync(report.ReportedUserId, $"report {report.Id}"),
                new { fromStatus = oldStatus, toStatus = canonicalStatus })
            {
                Category = AuditCategories.Report,
                EntityType = AuditEntityTypes.Report,
                EntityId = report.Id.ToString(),
                FromState = oldStatus,
                ToState = canonicalStatus,
                Reason = normalizedReason
            });

            return Success($"Report status updated to '{canonicalStatus}'.");
        }

        public async Task<PagedResponse<SupportTicketDetailsDto>> GetAdminTicketsAsync(
            SupportTicketType? type, SupportTicketStatus? status, int pageNumber, int pageSize, bool callerIsAdmin, ListFilters? filters = null)
        {
            var (totalCount, tickets) = await _supportRepo.GetPagedTicketsAsync(
                type, status, pageNumber, pageSize, excludeAdmins: !callerIsAdmin, filters: filters);

            var items = tickets.Select(t => MapToTicketDetailsDto(t, callerIsAdmin)).ToList();

            return Paginated(items, totalCount, pageNumber, pageSize);
        }

        public async Task<Response<SupportTicketDetailsDto>> GetTicketByIdAsync(
            Guid ticketId, Guid callerId, bool callerIsAdmin)
        {
            var ticket = await _supportRepo.GetTicketDetailsByIdAsync(ticketId);
            if (ticket == null || (!callerIsAdmin && await IsUserAdminAsync(ticket.UserId, ticket.User)))
                return NotFound<SupportTicketDetailsDto>("Ticket not found.");

            await RecordAuditAsync(new AuditEntry(
                AuditActions.TicketViewed,
                callerId,
                ticket.UserId,
                FormatUserDisplay(ticket.User, ticket.ContactEmail ?? $"ticket {ticket.Id}"),
                new { type = ticket.Type.ToString(), status = ticket.StatusCode.ToString() })
            {
                Category = AuditCategories.Ticket,
                EntityType = AuditEntityTypes.Ticket,
                EntityId = ticket.Id.ToString()
            });

            return Success(MapToTicketDetailsDto(ticket, callerIsAdmin));
        }

        private SupportTicketDetailsDto MapToTicketDetailsDto(SupportTicket ticket, bool includeEmails) => new()
        {
            Id = ticket.Id,
            UserId = ticket.UserId,
            UserName = ticket.User != null
                ? $"{ticket.User.FirstName} {ticket.User.LastName}"
                : ticket.UserId == null ? "Anonymous" : "Deleted user",
            UserEmail = includeEmails ? ticket.User?.Email : null,
            UserProfilePicture = BuildFullUrl(ticket.User?.ProfilePicturePath),
            ContactEmail = includeEmails ? ticket.ContactEmail : null,
            Type = ticket.Type,
            TypeName = TicketTypeName(ticket.Type),
            Message = ticket.Message,
            // Never a URL in a list or detail; GetTicketScreenshotUrlAsync issues one on demand.
            HasScreenshot = _fileUrls.HasFile(ticket.ScreenshotPath),
            Status = ticket.StatusCode,
            CreatedAt = ticket.CreatedAt,
            UpdatedAt = ticket.UpdatedAt,
            ResolvedAt = ticket.ResolvedAt
        };

        private string? BuildFullUrl(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }

            return $"{_baseUrl}/{path.Replace("\\", "/").TrimStart('/')}";
        }

        private static string TicketTypeName(SupportTicketType type) => type switch
        {
            SupportTicketType.GeneralQuestion => "General question",
            SupportTicketType.TechnicalProblem => "Technical problem",
            SupportTicketType.Other => "Other",
            _ => type.ToString()
        };

        public async Task<Response<string>> UpdateTicketStatusAsync(
            Guid ticketId, SupportTicketStatus newStatus, string? reason, Guid callerId, bool callerIsAdmin)
        {
            if (!TryNormalizeReason(reason, out var normalizedReason))
                return BadRequest<string>(InvalidReasonMessage);

            if (!Enum.IsDefined(newStatus))
                return BadRequest<string>("Invalid ticket status.");

            var ticket = await _supportRepo.GetTicketByIdAsync(ticketId);
            if (ticket == null || (!callerIsAdmin && await IsUserAdminAsync(ticket.UserId, ticket.User)))
                return NotFound<string>("Ticket not found.");

            var oldStatus = ticket.StatusCode;
            if (oldStatus == newStatus)
                return BadRequest<string>($"Ticket is already '{newStatus}'.");

            // AN-033: the string and typed columns move together, and ResolvedAt marks when the
            // ticket reached a terminal state (cleared again if it is reopened).
            ticket.Status = newStatus.ToString();
            ticket.StatusCode = newStatus;
            ticket.ResolvedAt = newStatus == SupportTicketStatus.Open ? null : ticket.ResolvedAt ?? DateTime.UtcNow;
            ticket.UpdatedAt = DateTime.UtcNow;

            await _supportRepo.UpdateTicketAsync(ticket);

            await RecordAuditAsync(new AuditEntry(
                AuditActions.TicketStatusChanged,
                callerId,
                ticket.UserId,
                await ResolveUserDisplayAsync(ticket.UserId, ticket.ContactEmail ?? $"ticket {ticket.Id}"),
                new { fromStatus = oldStatus.ToString(), toStatus = newStatus.ToString() })
            {
                Category = AuditCategories.Ticket,
                EntityType = AuditEntityTypes.Ticket,
                EntityId = ticket.Id.ToString(),
                FromState = oldStatus.ToString(),
                ToState = newStatus.ToString(),
                Reason = normalizedReason
            });

            return Success($"Ticket status updated to '{newStatus}'.");
        }

        internal async Task<(ApplicationUser? User, Response<string>? Denial)> AuthorizeReportTargetAsync(
            Guid? reportedUserId, bool callerIsAdmin)
        {
            if (!reportedUserId.HasValue)
            {
                return (null, null);
            }

            var reportedUser = await _userManager.FindByIdAsync(reportedUserId.Value.ToString());
            if (reportedUser is null)
            {
                return (null, null);
            }

            var roles = await _userManager.GetRolesAsync(reportedUser) ?? Array.Empty<string>();
            if (!callerIsAdmin && HasAdminRole(roles))
            {
                return (null, NotFound<string>("Reported user not found."));
            }

            var denialReason = ReportTargetDenialReason(roles.ToList(), reportedUser.Status, callerIsAdmin);
            return (reportedUser, denialReason is null ? null : Forbidden<string>(denialReason));
        }

        internal static string? ReportTargetDenialReason(
            IReadOnlyCollection<string> targetRoles, UserStatus targetStatus, bool callerIsAdmin)
        {
            if (callerIsAdmin)
                return HasAdminRole(targetRoles) ? AdminTargetDenialMessage : null;

            if (AppRoles.AnyProtectedFromModerators(targetRoles))
                return StaffTargetDenialMessage;

            if (targetStatus is UserStatus.Pending or UserStatus.ReRecord)
                return VoiceVerificationTargetDenialMessage;

            if (targetStatus == UserStatus.Rejected)
                return RejectedTargetDenialMessage;

            return null;
        }

        // TakeActionOnReportAsync answers 409 for a handled report before it checks the target,
        // so a closed report reports "already handled" unless its status is locked as well.
        private static string? DescribeBlockedReason(string? targetDenial, bool isOpen, bool canChangeStatus)
        {
            if (!canChangeStatus || isOpen)
                return targetDenial;

            return ReportAlreadyHandledMessage;
        }

        private static bool HasAdminRole(IEnumerable<string> roles) =>
            roles.Any(r => string.Equals(r, AppRoles.Admin, StringComparison.OrdinalIgnoreCase));

        private async Task<Response<string>?> TryUpdateSanctionedUserAsync(ApplicationUser user)
        {
            IdentityResult? updateResult;
            try
            {
                updateResult = await _userManager.UpdateAsync(user);
            }
            catch (DbUpdateConcurrencyException)
            {
                return Conflict<string>("The user's account was modified by another request. Please try again.");
            }

            if (updateResult is not { Succeeded: true })
            {
                return Conflict<string>("The user's account could not be updated. Please try again.");
            }

            return null;
        }

        public async Task<Response<string>> TakeActionOnReportAsync(
            Guid reportId, TakeReportActionDto dto, Guid callerId, bool callerIsAdmin)
        {
            if (!TryNormalizeReason(dto.Reason, out var normalizedReason))
                return BadRequest<string>(InvalidReasonMessage);

            var report = await _supportRepo.GetReportByIdAsync(reportId);
            if (report == null || (!callerIsAdmin && await ReportInvolvesAdminAsync(report)))
                return NotFound<string>("Report not found.");

            if (report.StatusCode != ReportStatus.Open)
                return Conflict<string>(ReportAlreadyHandledMessage);

            var oldStatus = string.IsNullOrWhiteSpace(report.Status) ? report.StatusCode.ToString() : report.Status;

            var (reportedUser, denial) = await AuthorizeReportTargetAsync(report.ReportedUserId, callerIsAdmin);
            if (denial != null)
            {
                return denial;
            }

            // A deleted account is a tombstone: sanctioning it would flip it back to Banned or notify nobody.
            // Dismissing the report stays allowed so it can still be closed.
            if (dto.Action != AdminReportAction.RejectReport && reportedUser?.Status == UserStatus.Deleted)
            {
                return Conflict<string>(AccountDeletedMessage);
            }

            switch (dto.Action)
            {
                case AdminReportAction.WarnUser:
                    if (report.ReportedUserId == null)
                        return BadRequest<string>("This report has no reported user to warn.");

                    await _reportWarnings.SendAsync(report, reportedUser, dto.AdminNote);

                    report.Status = "Resolved";
                    report.StatusCode = ReportStatus.Resolved;
                    break;

                case AdminReportAction.Mute24h:
                    if (report.ReportedUserId == null)
                        return BadRequest<string>("This report has no reported user to mute.");

                    if (reportedUser == null) return NotFound<string>("Reported user not found.");

                    if (reportedUser.Status == UserStatus.Banned)
                        return Conflict<string>("Cannot suspend an account that is already banned.");

                    var defaultMuteEnd = DateTimeOffset.UtcNow.AddHours(24);
                    var muteLockoutEnd = reportedUser.LockoutEnabled
                        && reportedUser.LockoutEnd.HasValue
                        && reportedUser.LockoutEnd.Value > defaultMuteEnd
                            ? reportedUser.LockoutEnd.Value
                            : defaultMuteEnd;

                    reportedUser.LockoutEnabled = true;
                    reportedUser.LockoutEnd = muteLockoutEnd;

                    var muteUpdateError = await TryUpdateSanctionedUserAsync(reportedUser);
                    if (muteUpdateError != null)
                        return muteUpdateError;

                    await _realTimeNotifier.ForceLogoutAsync(
                        report.ReportedUserId.Value,
                        "Your account has been temporarily suspended for 24 hours.",
                        muteLockoutEnd);

                    var muteText = NotificationTexts.TemporarySuspension(reportedUser.PreferredLanguage);
                    var muteNotification = new Notification
                    {
                        UserId = report.ReportedUserId.Value,
                        Title = muteText.Title,
                        Message = muteText.Body,
                        Type = NotificationType.AdminWarning,
                        ReferenceId = report.Id,
                        CreatedAt = DateTime.UtcNow,
                        IsRead = false
                    };
                    await _notificationRepo.AddAsync(muteNotification);

                    if (!string.IsNullOrEmpty(reportedUser.FcmToken))
                    {
                        // Data-only, per the account_locked contract: empty title and body are
                        // what stop Firebase attaching a Notification object, so the app handles
                        // the redirect to BannedScreen itself instead of the OS showing a pop-up.
                        // lockout_end is how the app tells a 24h mute from a permanent ban now
                        // that there is no body to read it from; muteNotification is still
                        // persisted, so the wording survives in the notifications list.
                        var data = new Dictionary<string, string>
                        {
                            { "type", "account_locked" },
                            { "lockout_end", muteLockoutEnd.UtcDateTime.ToString("O") }
                        };
                        await _pushService.SendPushNotificationAsync(
                            reportedUser.FcmToken, "", "", data);
                    }

                    report.Status = "Resolved";
                    report.StatusCode = ReportStatus.Resolved;
                    break;

                case AdminReportAction.BanUser:
                    if (report.ReportedUserId == null)
                        return BadRequest<string>("This report has no reported user to ban.");

                    if (reportedUser == null) return NotFound<string>("Reported user not found.");

                    var banOutcome = await PersistReportedUserBanAsync(reportedUser);
                    if (!banOutcome.Succeeded)
                        return banOutcome.ErrorResponse!;

                    await _realTimeNotifier.ForceLogoutAsync(
                        reportedUser.Id,
                        "Your account has been permanently banned.",
                        banOutcome.LockoutEnd);

                    if (!string.IsNullOrEmpty(banOutcome.VoicePathToDelete))
                    {
                        await RunAfterBanAsync("voice deletion", reportedUser.Id, () =>
                            _uploadVoice.DeleteVoiceAsync(banOutcome.VoicePathToDelete, reportedUser.Id, "ReportBan"));
                    }

                    await RunAfterBanAsync("support chat release", reportedUser.Id, () =>
                        _supportRepo.ReleaseActiveChatsForStaffAsync(reportedUser.Id.ToString()));

                    report.Status = "Resolved";
                    report.StatusCode = ReportStatus.Resolved;
                    await FinalizeReportActionAsync(new ReportFinalizationRequest(
                        report,
                        oldStatus,
                        dto,
                        normalizedReason,
                        callerId,
                        reportedUser));

                    await RunAfterBanAsync("in-app notification", reportedUser.Id, () =>
                        PersistBanNotificationAsync(reportedUser.Id, report.Id, banOutcome.PreferredLanguage));
                    await RunAfterBanAsync("push", reportedUser.Id, () => SendBanPushAsync(banOutcome));

                    return Success($"Action '{dto.Action}' applied successfully.");

                case AdminReportAction.RejectReport:
                    report.Status = "Rejected";
                    report.StatusCode = ReportStatus.Rejected;
                    break;

                default:
                    return BadRequest<string>("Invalid action.");
            }

            await FinalizeReportActionAsync(new ReportFinalizationRequest(
                report,
                oldStatus,
                dto,
                normalizedReason,
                callerId,
                reportedUser));

            return Success($"Action '{dto.Action}' applied successfully.");
        }

        private async Task<ReportBanOutcome> PersistReportedUserBanAsync(ApplicationUser reportedUser)
        {
            var voicePathToDelete = reportedUser.VoiceVerificationPath;
            var fcmTokenToNotify = reportedUser.FcmToken;
            var preferredLanguage = reportedUser.PreferredLanguage;
            var nowUtc = DateTime.UtcNow;
            var banLockoutEnd = new DateTimeOffset(nowUtc, TimeSpan.Zero).AddYears(100);

            ApplyReportedUserBanMutations(reportedUser, nowUtc, banLockoutEnd);

            IdentityResult? updateResult;
            try
            {
                updateResult = await _userManager.UpdateAsync(reportedUser);
            }
            catch (DbUpdateConcurrencyException)
            {
                return new ReportBanOutcome(false, Conflict<string>(ConcurrentModificationMessage), null, null, preferredLanguage, banLockoutEnd);
            }

            if (updateResult != null && updateResult.Succeeded)
            {
                return new ReportBanOutcome(true, null, voicePathToDelete, fcmTokenToNotify, preferredLanguage, banLockoutEnd);
            }

            var errorResponse = IsConcurrencyFailure(updateResult)
                ? Conflict<string>(ConcurrentModificationMessage)
                : BadRequest<string>("Failed to ban user account.");
            return new ReportBanOutcome(false, errorResponse, null, null, preferredLanguage, banLockoutEnd);
        }

        private static void ApplyReportedUserBanMutations(
            ApplicationUser reportedUser,
            DateTime nowUtc,
            DateTimeOffset banLockoutEnd)
        {
            // Mutate every ban field in memory so a single UpdateAsync commits atomically under one concurrency check.
            reportedUser.Status = UserStatus.Banned;
            reportedUser.LockoutEnabled = true;
            reportedUser.LockoutEnd = banLockoutEnd;
            reportedUser.RefreshToken = null;
            reportedUser.RefreshTokenExpiryTime = nowUtc;
            reportedUser.FcmToken = null;
            reportedUser.VoiceVerificationPath = null;
            reportedUser.VoiceVerificationSubmittedAtUtc = null;
            reportedUser.VoiceVerificationVersion += 1;
            reportedUser.SecurityStamp = Guid.NewGuid().ToString();
        }

        private static bool IsConcurrencyFailure(IdentityResult? result) =>
            result?.Errors.Any(e =>
                string.Equals(e.Code, nameof(IdentityErrorDescriber.ConcurrencyFailure), StringComparison.OrdinalIgnoreCase)) == true;

        private async Task FinalizeReportActionAsync(ReportFinalizationRequest finalization)
        {
            var report = finalization.Report;
            report.UpdatedAt = DateTime.UtcNow;

            // AN-033: the only record of WHEN the report reached a terminal state. Without it
            // moderation response time is unmeasurable — only the current status exists.
            report.ResolvedAt = DateTime.UtcNow;

            await _supportRepo.UpdateReportAsync(report);

            await RecordAuditAsync(new AuditEntry(
                AuditActions.ReportActionTaken,
                finalization.CallerId,
                report.ReportedUserId,
                FormatUserDisplay(finalization.ReportedUser, $"report {report.Id}"),
                new
                {
                    action = finalization.ActionDto.Action.ToString(),
                    reportCategory = report.Category.ToString(),
                    outcome = report.StatusCode.ToString(),
                    adminNote = finalization.ActionDto.AdminNote
                })
            {
                Category = AuditCategories.Report,
                EntityType = AuditEntityTypes.Report,
                EntityId = report.Id.ToString(),
                FromState = finalization.OldStatus,
                ToState = finalization.ActionDto.Action.ToString(),
                Reason = finalization.NormalizedReason
            });

            // AN-034: the enforcement OUTCOME. Report.Status alone cannot distinguish "we
            // banned someone" from "we dismissed it" — both end as a status change — so the
            // action taken is recorded explicitly. Emitted after the write succeeds.
            if (_eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.ModerationActionTaken, report.ReportedUserId, new
                {
                    reportId = report.Id,
                    reportedRoomId = report.ReportedRoomId,
                    reportCategory = report.Category.ToString(),
                    action = finalization.ActionDto.Action.ToString(),
                    outcome = report.StatusCode.ToString(),
                    hoursFromReportToAction = Math.Round((DateTime.UtcNow - report.CreatedAt).TotalHours, 2)
                });
            }
        }

        private async Task RunAfterBanAsync(string step, Guid reportedUserId, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                // The ban is already committed. Failing now would leave its report open and unaudited.
                _logger.LogError(ex, "Report ban follow-up step {Step} failed for user {UserId}.", step, reportedUserId);
            }
        }

        private async Task PersistBanNotificationAsync(Guid reportedUserId, Guid reportId, string preferredLanguage)
        {
            var banText = NotificationTexts.PermanentBan(preferredLanguage);
            await _notificationRepo.AddAsync(new Notification
            {
                UserId = reportedUserId,
                Title = banText.Title,
                Message = banText.Body,
                Type = NotificationType.AdminWarning,
                ReferenceId = reportId,
                CreatedAt = DateTime.UtcNow,
                IsRead = false
            });
        }

        private async Task SendBanPushAsync(ReportBanOutcome banOutcome)
        {
            if (!string.IsNullOrEmpty(banOutcome.FcmTokenToNotify))
            {
                var data = new Dictionary<string, string>
                {
                    { "type", "account_locked" },
                    { "lockout_end", banOutcome.LockoutEnd.UtcDateTime.ToString("O") }
                };
                await _pushService.SendPushNotificationAsync(
                    banOutcome.FcmTokenToNotify, "", "", data);
            }
        }

        // --- Chat Support Methods ---

        /// <summary>
        /// Pushes a support message to the other party, so it still arrives when the app is
        /// backgrounded, locked or terminated — SignalR only reaches a live connection.
        ///
        /// data.type is "support_chat", which is what tells the app to deep-link to the
        /// messaging screen, and chatId lets it open this conversation rather than the list.
        /// The app mutes the notification itself when the chat is already on screen.
        ///
        /// Never throws: a failed push must not fail the message that was already written.
        /// </summary>
        private async Task SendSupportChatPushAsync(
            string? recipientUserId,
            Guid chatId,
            Func<string?, string> resolveTitle,
            string content)
        {
            if (string.IsNullOrEmpty(recipientUserId))
            {
                return;
            }

            try
            {
                var recipient = await _userManager.FindByIdAsync(recipientUserId);
                if (string.IsNullOrEmpty(recipient?.FcmToken))
                {
                    return;
                }

                var recipientLanguage = recipient.PreferredLanguage;

                var data = new Dictionary<string, string>
                {
                    { "type", "support_chat" },
                    { "chatId", chatId.ToString() }
                };

                // Content is client-supplied and may be a JSON envelope; the tray would
                // print it verbatim. See MessagePreview.
                await _pushService.SendPushNotificationAsync(
                    recipient.FcmToken,
                    resolveTitle(recipientLanguage),
                    MessagePreview.ForNotificationBody(content, recipientLanguage),
                    data);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Support chat push failed. ChatId: {ChatId}, RecipientId: {RecipientId}",
                    chatId, recipientUserId);
            }
        }


        public async Task<Response<SendMessageResultDto>> SendMessageAsync(string userId, SendMessageDto dto)
        {
            var chat = await _supportRepo.GetUserOpenChatAsync(userId);
            bool isNew = false;
            bool releasedOrphanedChat = false;

            if (chat == null)
            {
                chat = new SupportChat
                {
                    UserId = userId,
                    Status = SupportChatStatus.Pending,
                    CreatedAt = DateTime.UtcNow
                };
                await _supportRepo.AddChatAsync(chat);
                isNew = true;
            }
            else if (chat.Status == SupportChatStatus.Active)
            {
                if (string.IsNullOrEmpty(chat.AdminId) || !await IsActiveSupportStaffAsync(chat.AdminId))
                {
                    chat.AdminId = null;
                    chat.Status = SupportChatStatus.Pending;
                    await _supportRepo.UpdateChatAsync(chat);
                    releasedOrphanedChat = true;
                }
            }

            if (chat.Status == SupportChatStatus.Pending && !releasedOrphanedChat)
            {
                var pendingMessages = await _supportRepo.GetPendingUserMessageCountAsync(chat.Id);
                if (pendingMessages >= 3)
                {
                    return BadRequest<SendMessageResultDto>("You have reached the maximum messages. Please wait for an admin to reply.");
                }
            }

            var message = new SupportMessage
            {
                SupportChatId = chat.Id,
                SenderId = userId,
                Content = dto.Content,
                // SECURITY: IsFromAdmin is server-determined. Never accept from client input.
                IsFromAdmin = false,
                CreatedAt = DateTime.UtcNow
            };

            await _supportRepo.AddMessageAsync(message);

            var messageDto = new SupportMessageDto
            {
                Id = message.Id,
                ChatId = chat.Id,
                SenderId = message.SenderId,
                Content = message.Content,
                IsFromAdmin = message.IsFromAdmin,
                CreatedAt = message.CreatedAt
            };

            var resultDto = new SendMessageResultDto
            {
                ChatId = chat.Id,
                Message = messageDto,
                IsNewChat = isNew,
                ClaimedByAdminId = chat.Status == SupportChatStatus.Active && !string.IsNullOrEmpty(chat.AdminId)
                    ? chat.AdminId
                    : null
            };

            // Only an Active chat has a counterpart to push to. While the chat is Pending it
            // belongs to no one, so the admins' dashboard alert (NewPendingChatAlert over
            // SignalR) stays the only signal — pushing to every admin would notify people
            // about a conversation none of them owns yet.
            if (!string.IsNullOrEmpty(chat.AdminId))
            {
                var sender = await _userManager.FindByIdAsync(userId);
                var senderName = sender is null
                    ? null
                    : $"{sender.FirstName} {sender.LastName}".Trim();

                await SendSupportChatPushAsync(
                    chat.AdminId,
                    chat.Id,
                    lang => string.IsNullOrWhiteSpace(senderName)
                        ? NotificationTexts.SupportRequestTitleFallback(lang)
                        : senderName,
                    dto.Content);
            }

            return Success(resultDto);
        }

        public async Task<Response<string>> ClaimChatAsync(Guid chatId, string adminId)
        {
            var chat = await _supportRepo.GetChatByIdAsync(chatId);
            if (chat == null) return NotFound<string>("Chat not found.");

            if (chat.Status != SupportChatStatus.Pending || !string.IsNullOrEmpty(chat.AdminId))
                return BadRequest<string>("Chat is not pending.");

            chat.AdminId = adminId;
            chat.Status = SupportChatStatus.Active;

            try
            {
                await _supportRepo.UpdateChatAsync(chat);
            }
            catch (DbUpdateConcurrencyException)
            {
                return BadRequest<string>("This chat has already been claimed by another admin.");
            }

            var targetUserId = ParseGuidOrNull(chat.UserId);
            await RecordAuditAsync(new AuditEntry(
                AuditActions.SupportChatClaimed,
                ParseGuidOrNull(adminId),
                targetUserId,
                await ResolveUserDisplayAsync(targetUserId, $"chat {chat.Id}"),
                null)
            {
                Category = AuditCategories.SupportChat,
                EntityType = AuditEntityTypes.SupportChat,
                EntityId = chat.Id.ToString()
            });

            return Success("Chat claimed successfully.");
        }

        public async Task<Response<AdminReplyResultDto>> AdminReplyAsync(Guid chatId, string adminId, SendMessageDto dto, bool callerIsAdmin)
        {
            var chat = await _supportRepo.GetChatByIdAsync(chatId);
            if (chat == null) return NotFound<AdminReplyResultDto>("Chat not found.");

            if (chat.Status != SupportChatStatus.Active)
                return BadRequest<AdminReplyResultDto>("Chat is not active.");

            if (!callerIsAdmin && chat.AdminId != adminId)
                return BadRequest<AdminReplyResultDto>("You are not assigned to this chat.");

            var message = new SupportMessage
            {
                SupportChatId = chat.Id,
                SenderId = adminId,
                Content = dto.Content,
                // SECURITY: IsFromAdmin is server-determined. Never accept from client input.
                IsFromAdmin = true,
                CreatedAt = DateTime.UtcNow
            };

            await _supportRepo.AddMessageAsync(message);

            var targetUserId = ParseGuidOrNull(chat.UserId);
            // Only record messageId so support message content never enters the audit log.
            await RecordAuditAsync(new AuditEntry(
                AuditActions.SupportChatReplied,
                ParseGuidOrNull(adminId),
                targetUserId,
                await ResolveUserDisplayAsync(targetUserId, $"chat {chat.Id}"),
                new { messageId = message.Id })
            {
                Category = AuditCategories.SupportChat,
                EntityType = AuditEntityTypes.SupportChat,
                EntityId = chat.Id.ToString()
            });

            var messageDto = new SupportMessageDto
            {
                Id = message.Id,
                ChatId = chat.Id,
                SenderId = message.SenderId,
                Content = message.Content,
                IsFromAdmin = message.IsFromAdmin,
                CreatedAt = message.CreatedAt
            };

            var resultDto = new AdminReplyResultDto
            {
                Message = messageDto,
                UserId = chat.UserId
            };

            // "Cocorra Support" / "دعم كوكورا" rather than the admin's name: which admin claimed
            // the chat is not something the user is shown anywhere else in the product.
            await SendSupportChatPushAsync(
                chat.UserId,
                chat.Id,
                NotificationTexts.SupportBrandTitle,
                dto.Content);

            return Success(resultDto);
        }

        public async Task<Response<string>> CloseChatAsync(Guid chatId, string adminId, bool callerIsAdmin)
        {
            var chat = await _supportRepo.GetChatByIdAsync(chatId);
            if (chat == null) return NotFound<string>("Chat not found.");

            if (chat.Status == SupportChatStatus.Closed)
                return BadRequest<string>("Chat is already closed.");

            if (chat.Status != SupportChatStatus.Active)
                return BadRequest<string>("Chat is not active.");

            if (!callerIsAdmin && chat.AdminId != adminId)
                return BadRequest<string>("You are not assigned to this chat.");

            chat.Status = SupportChatStatus.Closed;
            chat.ClosedAt = DateTime.UtcNow;

            await _supportRepo.UpdateChatAsync(chat);

            var targetUserId = ParseGuidOrNull(chat.UserId);
            await RecordAuditAsync(new AuditEntry(
                AuditActions.SupportChatClosed,
                ParseGuidOrNull(adminId),
                targetUserId,
                await ResolveUserDisplayAsync(targetUserId, $"chat {chat.Id}"),
                null)
            {
                Category = AuditCategories.SupportChat,
                EntityType = AuditEntityTypes.SupportChat,
                EntityId = chat.Id.ToString()
            });

            return Success("Chat closed successfully.");
        }

        public async Task<Response<List<PendingChatDto>>> GetPendingChatsAsync(int pageNumber, int pageSize)
        {
            var totalCount = await _supportRepo.GetPendingChatsCountAsync();
            var chats = await _supportRepo.GetPendingChatsAsync(pageNumber, pageSize);
            var dtos = chats.Select(c => new PendingChatDto
            {
                Id = c.Id,
                UserId = c.UserId,
                Status = c.Status,
                CreatedAt = c.CreatedAt,
                UnreadMessageCount = c.Messages.Count(m => !m.IsFromAdmin),
                LastMessageContent = c.Messages.OrderByDescending(m => m.CreatedAt).FirstOrDefault()?.Content ?? ""
            }).ToList();

            return Success(dtos, meta: new
            {
                currentPage = pageNumber,
                pageSize,
                totalCount,
                totalPages = (int)Math.Ceiling(totalCount / (double)pageSize)
            });
        }

        public async Task<Response<List<SupportChatDetailsDto>>> GetAdminActiveChatsAsync(string adminId, int pageNumber, int pageSize)
        {
            var totalCount = await _supportRepo.GetAdminActiveChatsCountAsync(adminId);
            var chats = await _supportRepo.GetAdminActiveChatsAsync(adminId, pageNumber, pageSize);
            var dtos = chats.Select(MapToDetailsDto).ToList();
            return Success(dtos, meta: new
            {
                currentPage = pageNumber,
                pageSize,
                totalCount,
                totalPages = (int)Math.Ceiling(totalCount / (double)pageSize)
            });
        }

        public async Task<Response<List<SupportChatDetailsDto>>> GetUserChatHistoryAsync(string userId, int pageNumber, int pageSize)
        {
            var totalCount = await _supportRepo.GetUserChatHistoryCountAsync(userId);
            var chats = await _supportRepo.GetUserChatHistoryAsync(userId, pageNumber, pageSize);
            var dtos = chats.Select(MapToDetailsDto).ToList();
            return Success(dtos, meta: new
            {
                currentPage = pageNumber,
                pageSize,
                totalCount,
                totalPages = (int)Math.Ceiling(totalCount / (double)pageSize)
            });
        }

        public async Task<Response<SupportChatDetailsDto>> GetUserOpenChatAsync(string userId)
        {
            var chat = await _supportRepo.GetUserOpenChatAsync(userId);
            if (chat == null) return NotFound<SupportChatDetailsDto>("No active support chat found.");

            return Success(MapToDetailsDto(chat));
        }

        private SupportChatDetailsDto MapToDetailsDto(SupportChat chat)
        {
            return new SupportChatDetailsDto
            {
                Id = chat.Id,
                UserId = chat.UserId,
                AdminId = chat.AdminId,
                Status = chat.Status,
                CreatedAt = chat.CreatedAt,
                ClosedAt = chat.ClosedAt,
                Messages = chat.Messages.Select(m => new SupportMessageDto
                {
                    Id = m.Id,
                    ChatId = chat.Id,
                    SenderId = m.SenderId,
                    Content = m.Content,
                    IsFromAdmin = m.IsFromAdmin,
                    CreatedAt = m.CreatedAt
                }).ToList()
            };
        }
    }
}
