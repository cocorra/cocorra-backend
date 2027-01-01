using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.NotificationRepository;

namespace Cocorra.BLL.Services.SupportService
{
    /// <summary>Tells a reported member about a warning, in the app and by push, with the same text.</summary>
    internal sealed class ReportWarningSender(
        INotificationRepository notifications,
        IPushNotificationService push,
        IAuditLogService? auditLog)
    {
        /// <param name="report">Must have a reported user.</param>
        /// <param name="reportedUser">Null when the account no longer exists.</param>
        public async Task SendAsync(Report report, ApplicationUser? reportedUser, string? adminNote)
        {
            var userId = report.ReportedUserId!.Value;
            var warnedBefore = auditLog is not null && await auditLog.HasBeenWarnedAsync(userId);
            var text = NotificationTexts.AdminWarning(
                reportedUser?.PreferredLanguage, adminNote, StageFor(report, warnedBefore));

            await notifications.AddAsync(new Notification
            {
                UserId = userId,
                Title = text.Title,
                Message = text.Body,
                Type = NotificationType.AdminWarning,
                ReferenceId = report.Id,
                CreatedAt = DateTime.UtcNow,
                IsRead = false
            });

            if (string.IsNullOrEmpty(reportedUser?.FcmToken))
                return;

            var data = new Dictionary<string, string> { { "type", "report" }, { "reportId", report.Id.ToString() } };
            await push.SendPushNotificationAsync(reportedUser.FcmToken, text.Title, text.Body, data);
        }

        private static WarningStage StageFor(Report report, bool warnedBefore)
        {
            if (warnedBefore)
                return WarningStage.Final;

            return report.ReportedRoomId.HasValue || report.ReportedTextRoomId.HasValue
                ? WarningStage.FirstInRoom
                : WarningStage.General;
        }
    }
}
