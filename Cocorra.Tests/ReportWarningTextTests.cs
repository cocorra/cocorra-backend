using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.SupportService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.SupportRepository;
using Cocorra.Tests.AccountDeletion;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public sealed class ReportWarningTextTests : IDisposable
{
    public enum ReportSubject
    {
        VoiceRoom,
        TextRoom,
        PrivateChat,
        NoContext
    }

    private const string GeneralTitleAr = "تحذير من الإدارة";
    private const string GeneralBodyAr = "تلقيت تحذيراً من فريق الإدارة بسبب مخالفة إرشادات المجتمع.";
    private const string GeneralTitleEn = "Admin Warning";
    private const string GeneralBodyEn = "You have received a warning from the admin team for violating community guidelines.";
    private const string FirstTitleAr = "تنبيه";
    private const string FirstBodyAr = "كلامك في الأوضة خالف قواعد المكان. راجعيها عشان نفضل كلنا مرتاحين.";
    private const string FirstTitleEn = "Warning";
    private const string FirstBodyEn = "What you said in the room broke our community rules. Please read them again so we can all stay comfortable.";
    private const string FinalTitleAr = "تنبيه نهائي";
    private const string FinalBodyAr = "الموضوع اتكرر. لو حصل تاني هنوقف مشاركتك شوية.";
    private const string FinalTitleEn = "Final warning";
    private const string FinalBodyEn = "This has happened again. If it happens once more, we'll pause your participation for a while.";

    private readonly SqliteIdentityHarness _harness = new();
    private readonly List<(string Token, string Title, string Body, Dictionary<string, string> Data)> _pushes = new();

    public void Dispose() => _harness.Dispose();

    [Theory]
    [InlineData(ReportSubject.VoiceRoom, "ar", FirstTitleAr, FirstBodyAr)]
    [InlineData(ReportSubject.VoiceRoom, "en", FirstTitleEn, FirstBodyEn)]
    [InlineData(ReportSubject.TextRoom, "ar", FirstTitleAr, FirstBodyAr)]
    [InlineData(ReportSubject.TextRoom, "en", FirstTitleEn, FirstBodyEn)]
    [InlineData(ReportSubject.PrivateChat, "ar", GeneralTitleAr, GeneralBodyAr)]
    [InlineData(ReportSubject.PrivateChat, "en", GeneralTitleEn, GeneralBodyEn)]
    [InlineData(ReportSubject.NoContext, "ar", GeneralTitleAr, GeneralBodyAr)]
    [InlineData(ReportSubject.NoContext, "en", GeneralTitleEn, GeneralBodyEn)]
    public async Task FirstWarning_NamesTheRoomOnlyWhenTheReportIsAboutOne(
        ReportSubject subject, string language, string expectedTitle, string expectedBody)
    {
        var (admin, member) = await CreatePeopleAsync(language);
        var reportId = await SeedReportAsync(admin.Id, member.Id, subject);

        await ActAsync(reportId, AdminReportAction.WarnUser, admin.Id);

        await AssertStoredAndPushedAsync(member, reportId, expectedTitle, expectedBody);
    }

    [Theory]
    [InlineData(ReportSubject.VoiceRoom, "ar", FinalTitleAr, FinalBodyAr)]
    [InlineData(ReportSubject.TextRoom, "en", FinalTitleEn, FinalBodyEn)]
    [InlineData(ReportSubject.PrivateChat, "ar", FinalTitleAr, FinalBodyAr)]
    [InlineData(ReportSubject.NoContext, "en", FinalTitleEn, FinalBodyEn)]
    public async Task RepeatedWarning_IsFinalWhateverTheReportIsAbout(
        ReportSubject subject, string language, string expectedTitle, string expectedBody)
    {
        var (admin, member) = await CreatePeopleAsync(language);
        await ActAsync(
            await SeedReportAsync(admin.Id, member.Id, ReportSubject.NoContext), AdminReportAction.WarnUser, admin.Id);
        var secondReportId = await SeedReportAsync(admin.Id, member.Id, subject);

        await ActAsync(secondReportId, AdminReportAction.WarnUser, admin.Id);

        await AssertStoredAndPushedAsync(member, secondReportId, expectedTitle, expectedBody);
    }

    [Theory]
    [InlineData("ar", false, "  التزمي بالهدوء  ", FirstTitleAr, "  التزمي بالهدوء  ")]
    [InlineData("en", false, "Keep it civil", FirstTitleEn, "Keep it civil")]
    [InlineData("ar", true, "آخر مرة", FinalTitleAr, "آخر مرة")]
    [InlineData("en", true, "Last time", FinalTitleEn, "Last time")]
    [InlineData("ar", false, "", FirstTitleAr, FirstBodyAr)]
    [InlineData("en", true, "   ", FinalTitleEn, FinalBodyEn)]
    public async Task AdminNote_ReplacesTheBodyAndKeepsTheStageTitle(
        string language, bool warnedBefore, string adminNote, string expectedTitle, string expectedBody)
    {
        var (admin, member) = await CreatePeopleAsync(language);
        if (warnedBefore)
        {
            await ActAsync(
                await SeedReportAsync(admin.Id, member.Id, ReportSubject.VoiceRoom), AdminReportAction.WarnUser, admin.Id);
        }
        var reportId = await SeedReportAsync(admin.Id, member.Id, ReportSubject.VoiceRoom);

        await ActAsync(reportId, AdminReportAction.WarnUser, admin.Id, adminNote);

        await AssertStoredAndPushedAsync(member, reportId, expectedTitle, expectedBody);
    }

    [Theory]
    [InlineData(AdminReportAction.Mute24h)]
    [InlineData(AdminReportAction.RejectReport)]
    public async Task EarlierActionThatIsNotAWarning_DoesNotMakeTheNextWarningFinal(AdminReportAction earlierAction)
    {
        var (admin, member) = await CreatePeopleAsync("en");
        await ActAsync(
            await SeedReportAsync(admin.Id, member.Id, ReportSubject.VoiceRoom), earlierAction, admin.Id);
        var reportId = await SeedReportAsync(admin.Id, member.Id, ReportSubject.VoiceRoom);

        await ActAsync(reportId, AdminReportAction.WarnUser, admin.Id);

        await AssertStoredAndPushedAsync(member, reportId, FirstTitleEn, FirstBodyEn);
    }

    [Fact]
    public async Task AnotherMembersWarning_DoesNotMakeThisWarningFinal()
    {
        var (admin, member) = await CreatePeopleAsync("en");
        var otherMember = await _harness.CreateUserAsync("other");
        await ActAsync(
            await SeedReportAsync(admin.Id, otherMember.Id, ReportSubject.VoiceRoom), AdminReportAction.WarnUser, admin.Id);
        var reportId = await SeedReportAsync(otherMember.Id, member.Id, ReportSubject.VoiceRoom);

        await ActAsync(reportId, AdminReportAction.WarnUser, admin.Id);

        await AssertStoredAndPushedAsync(member, reportId, FirstTitleEn, FirstBodyEn);
    }

    [Fact]
    public async Task RefusedWarning_TellsNobodyAndDoesNotCountTowardsAFinalWarning()
    {
        var (admin, member) = await CreatePeopleAsync("en", UserStatus.Rejected);
        var moderator = await _harness.CreateUserAsync("moderator", role: AppRoles.Moderator);
        var reporter = await _harness.CreateUserAsync("reporter");
        var reportId = await SeedReportAsync(reporter.Id, member.Id, ReportSubject.VoiceRoom);

        var refused = await CreateService().TakeActionOnReportAsync(
            reportId, WarnDto(AdminReportAction.WarnUser, null), moderator.Id, callerIsAdmin: false);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        await using (var db = _harness.NewContext())
        {
            Assert.Empty(await db.Notifications.ToListAsync());
            Assert.Empty(await db.AuditLogs.ToListAsync());
            Assert.Equal(ReportStatus.Open, (await db.Reports.SingleAsync()).StatusCode);
        }
        Assert.Empty(_pushes);

        await ActAsync(reportId, AdminReportAction.WarnUser, admin.Id);

        await AssertStoredAndPushedAsync(member, reportId, FirstTitleEn, FirstBodyEn);
    }

    [Fact]
    public async Task RepeatingTheActionOnAHandledReport_IsRefusedAndSendsNoSecondWarning()
    {
        var (admin, member) = await CreatePeopleAsync("en");
        var reportId = await SeedReportAsync(admin.Id, member.Id, ReportSubject.VoiceRoom);
        await ActAsync(reportId, AdminReportAction.WarnUser, admin.Id);

        var repeated = await CreateService().TakeActionOnReportAsync(
            reportId, WarnDto(AdminReportAction.WarnUser, null), admin.Id, callerIsAdmin: true);

        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        await AssertStoredAndPushedAsync(member, reportId, FirstTitleEn, FirstBodyEn);
        Assert.Single(_pushes);
    }

    private async Task<(ApplicationUser Admin, ApplicationUser Member)> CreatePeopleAsync(
        string language, UserStatus memberStatus = UserStatus.Active)
    {
        var admin = await _harness.CreateUserAsync("admin", role: AppRoles.Admin);
        var member = await _harness.CreateUserAsync("member", memberStatus);
        await using var db = _harness.NewContext();
        await db.Users
            .Where(u => u.Id == member.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(u => u.PreferredLanguage, language));
        return (admin, member);
    }

    private async Task<Guid> SeedReportAsync(Guid reporterId, Guid reportedUserId, ReportSubject subject)
    {
        await using var db = _harness.NewContext();
        var report = new Report
        {
            Id = Guid.NewGuid(),
            ReporterId = reporterId,
            ReportedUserId = reportedUserId,
            Category = ReportCategory.Harassment,
            Description = "Reported in a test",
            IsPrivateChat = subject == ReportSubject.PrivateChat
        };
        if (subject == ReportSubject.VoiceRoom)
        {
            report.ReportedRoom = new Room
            {
                Id = Guid.NewGuid(),
                HostId = reporterId,
                RoomTitle = "Voice room",
                Status = RoomStatus.Live,
                StartDate = DateTime.UtcNow,
                Category = RoomCategory.MentalHealth
            };
        }
        if (subject == ReportSubject.TextRoom)
        {
            report.ReportedTextRoom = new TextRoom { Title = "Text room" };
        }
        db.Reports.Add(report);
        await db.SaveChangesAsync();
        return report.Id;
    }

    private async Task ActAsync(Guid reportId, AdminReportAction action, Guid adminId, string? adminNote = null)
    {
        var result = await CreateService().TakeActionOnReportAsync(
            reportId, WarnDto(action, adminNote), adminId, callerIsAdmin: true);
        Assert.True(result.Succeeded, result.Message);
    }

    private static TakeReportActionDto WarnDto(AdminReportAction action, string? adminNote) =>
        new() { Action = action, AdminNote = adminNote, Reason = "Checked by staff" };

    private async Task AssertStoredAndPushedAsync(
        ApplicationUser member, Guid reportId, string expectedTitle, string expectedBody)
    {
        await using var db = _harness.NewContext();
        var stored = Assert.Single(await db.Notifications
            .Where(n => n.UserId == member.Id && n.ReferenceId == reportId)
            .ToListAsync());
        Assert.Equal((expectedTitle, expectedBody), (stored.Title, stored.Message));
        Assert.Equal(NotificationType.AdminWarning, stored.Type);

        var push = Assert.Single(_pushes, p => p.Data.GetValueOrDefault("reportId") == reportId.ToString());
        Assert.Equal((member.FcmToken, expectedTitle, expectedBody), (push.Token, push.Title, push.Body));
        Assert.Equal("report", push.Data["type"]);
    }

    private SupportService CreateService()
    {
        _harness.Context.ChangeTracker.Clear();
        var push = new Mock<IPushNotificationService>();
        push.Setup(p => p.SendPushNotificationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((token, title, body, data) =>
                _pushes.Add((token, title, body, data)))
            .Returns(Task.CompletedTask);

        return new SupportService(
            new SupportRepository(_harness.Context),
            Mock.Of<IUploadImage>(),
            Mock.Of<IUploadVoice>(),
            _harness.UserManager,
            new NotificationRepository(_harness.Context),
            Mock.Of<IRealTimeNotifier>(),
            push.Object,
            Mock.Of<IEventTracker>(),
            NullLogger<SupportService>.Instance,
            new FakePrivateFileUrlIssuer(),
            new ConfigurationBuilder().Build(),
            new AuditLogService(
                new AuditLogRepository(_harness.Context),
                Mock.Of<IHttpContextAccessor>(),
                NullLogger<AuditLogService>.Instance));
    }
}
