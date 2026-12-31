using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.EventHandlers;
using Cocorra.API.Hubs;
using Cocorra.BLL.Events;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.FriendService;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RealTimeNotifier;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.SupportService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.DTOS.SupportChatDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.DAL.Repository.MessageRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Repository.SupportRepository;
using Cocorra.DAL.Repository.UserBlockRepository;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.Helpers;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class NotificationLocalizationTests
{
    private const string OpaqueEnvelope = "{\"type\":\"voice\",\"url\":\"https://cdn.cocorra.test/v.m4a\"}";

    // =========================================================================
    // NotificationTexts & MessagePreview catalog + fallback boundaries
    // =========================================================================

    [Theory]
    [InlineData("ar", false)]
    [InlineData("ar-EG", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("fr", false)]
    [InlineData("en", true)]
    [InlineData("en-US", true)]
    public void NotificationTexts_AllEntries_ResolveLanguageAndKeepNamesOutOfTitles(string? lang, bool expectEnglish)
    {
        const string roomTitle = "Late Night Coffee Talk";
        const string personName = "Layla";

        var activated = NotificationTexts.AccountActivated(lang);
        var activatedPush = NotificationTexts.AccountActivatedPush(lang);
        var suspended = NotificationTexts.AccountSuspended(lang);
        var rejected = NotificationTexts.VerificationRejected(lang);
        var reRecord = NotificationTexts.ReRecord(lang);
        var joinRequest = NotificationTexts.JoinRequest(lang);
        var joinApproved = NotificationTexts.JoinApproved(lang, roomTitle);
        var roomStarting = NotificationTexts.RoomStarting(lang, roomTitle);
        var friendRequest = NotificationTexts.FriendRequest(lang, personName);
        var friendAccepted = NotificationTexts.FriendAccepted(lang, personName);
        var warningDefault = NotificationTexts.AdminWarning(lang);
        var warningCustom = NotificationTexts.AdminWarning(lang, "Keep it civil");
        var tempMute = NotificationTexts.TemporarySuspension(lang);
        var permBan = NotificationTexts.PermanentBan(lang);

        var all = new[]
        {
            activated, activatedPush, suspended, rejected, reRecord,
            joinRequest, joinApproved, roomStarting, friendRequest, friendAccepted,
            warningDefault, warningCustom, tempMute, permBan
        };

        Assert.All(all, t =>
        {
            Assert.True(t.Title.Length <= 100, $"Title too long: {t.Title}");
            Assert.DoesNotContain(roomTitle, t.Title);
            Assert.DoesNotContain(personName, t.Title);
        });

        if (expectEnglish)
        {
            Assert.Equal(("Account Verified ✅", "Your voice verification has been approved. You now have full access to Cocorra."), (activated.Title, activated.Body));
            Assert.Equal(("Account Verified ✅", "Your account is now fully active."), (activatedPush.Title, activatedPush.Body));
            Assert.Equal(("Account Suspended", "Your account has been permanently suspended for violating community guidelines."), (suspended.Title, suspended.Body));
            Assert.Equal(("Verification Rejected", "Your voice verification has been rejected. Please contact support for more information."), (rejected.Title, rejected.Body));
            Assert.Equal(("Voice Re-recording Needed 🎙️", "Sorry, we need you to record your voice sample again, a little more clearly."), (reRecord.Title, reRecord.Body));
            Assert.Equal(("New Join Request 🚪", "Someone has requested to join your private room."), (joinRequest.Title, joinRequest.Body));
            Assert.Equal(("Request Approved ✅", $"Your request to join the room '{roomTitle}' has been approved! You can enter now."), (joinApproved.Title, joinApproved.Body));
            Assert.Equal(("Room Starting Now! 🎙️", $"The room '{roomTitle}' has just started. Join now!"), (roomStarting.Title, roomStarting.Body));
            Assert.Equal(("New Friend Request", $"{personName} sent you a friend request."), (friendRequest.Title, friendRequest.Body));
            Assert.Equal(("Friend Request Accepted", $"{personName} accepted your friend request."), (friendAccepted.Title, friendAccepted.Body));
            Assert.Equal(("Admin Warning", "You have received a warning from the admin team for violating community guidelines."), (warningDefault.Title, warningDefault.Body));
            Assert.Equal(("Admin Warning", "Keep it civil"), (warningCustom.Title, warningCustom.Body));
            Assert.Equal(("Account Locked", "Your account has been temporarily suspended for 24 hours."), (tempMute.Title, tempMute.Body));
            Assert.Equal(("Account Locked", "Your account has been permanently banned."), (permBan.Title, permBan.Body));
            Assert.Equal("New Message", NotificationTexts.ChatTitleFallback(lang));
            Assert.Equal("Cocorra Support", NotificationTexts.SupportBrandTitle(lang));
            Assert.Equal("Support request", NotificationTexts.SupportRequestTitleFallback(lang));
            Assert.Equal("Sent you a message.", NotificationTexts.GenericMessagePreview(lang));
            Assert.Equal("Sent you a message.", MessagePreview.ForNotificationBody(OpaqueEnvelope, lang));
        }
        else
        {
            Assert.Equal(("تم توثيق حسابك ✅", "تمت الموافقة على التحقق الصوتي الخاص بك. أصبح بإمكانك الآن استخدام كل مزايا كوكورا."), (activated.Title, activated.Body));
            Assert.Equal(("تم توثيق حسابك ✅", "حسابك مفعّل الآن بالكامل."), (activatedPush.Title, activatedPush.Body));
            Assert.Equal(("تم إيقاف حسابك", "تم إيقاف حسابك نهائياً بسبب مخالفة إرشادات المجتمع."), (suspended.Title, suspended.Body));
            Assert.Equal(("تم رفض التحقق", "تم رفض التحقق الصوتي الخاص بك. يرجى التواصل مع الدعم لمزيد من المعلومات."), (rejected.Title, rejected.Body));
            Assert.Equal(("إعادة تسجيل صوتي 🎙️", "نعتذر منك، نحتاج منك إعادة تسجيل المقطع الصوتي الخاص بك بوضوح أكبر."), (reRecord.Title, reRecord.Body));
            Assert.Equal(("طلب انضمام جديد 🚪", "هناك من يطلب الانضمام إلى غرفتك الخاصة."), (joinRequest.Title, joinRequest.Body));
            Assert.Equal(("تمت الموافقة على طلبك ✅", $"تمت الموافقة على طلبك للانضمام إلى غرفة «{roomTitle}»! يمكنك الدخول الآن."), (joinApproved.Title, joinApproved.Body));
            Assert.Equal(("الغرفة بدأت الآن! 🎙️", $"بدأت غرفة «{roomTitle}» للتو. انضم الآن!"), (roomStarting.Title, roomStarting.Body));
            Assert.Equal(("طلب صداقة جديد", $"وصلك طلب صداقة من {personName}."), (friendRequest.Title, friendRequest.Body));
            Assert.Equal(("تم قبول طلب الصداقة", $"تم قبول طلب الصداقة الذي أرسلته إلى {personName}."), (friendAccepted.Title, friendAccepted.Body));
            Assert.Equal(("تحذير من الإدارة", "تلقيت تحذيراً من فريق الإدارة بسبب مخالفة إرشادات المجتمع."), (warningDefault.Title, warningDefault.Body));
            Assert.Equal(("تحذير من الإدارة", "Keep it civil"), (warningCustom.Title, warningCustom.Body));
            Assert.Equal(("تم قفل حسابك مؤقتاً", "تم إيقاف حسابك مؤقتاً لمدة 24 ساعة."), (tempMute.Title, tempMute.Body));
            Assert.Equal(("تم قفل حسابك", "تم حظر حسابك نهائياً."), (permBan.Title, permBan.Body));
            Assert.Equal("رسالة جديدة", NotificationTexts.ChatTitleFallback(lang));
            Assert.Equal("دعم كوكورا", NotificationTexts.SupportBrandTitle(lang));
            Assert.Equal("طلب دعم", NotificationTexts.SupportRequestTitleFallback(lang));
            Assert.Equal("لديك رسالة جديدة.", NotificationTexts.GenericMessagePreview(lang));
            Assert.Equal("لديك رسالة جديدة.", MessagePreview.ForNotificationBody(OpaqueEnvelope, lang));
        }
    }

    [Theory]
    [InlineData("ar", null, "تحذير من الإدارة", "تلقيت تحذيراً من فريق الإدارة بسبب مخالفة إرشادات المجتمع.")]
    [InlineData("ar", "", "تحذير من الإدارة", "تلقيت تحذيراً من فريق الإدارة بسبب مخالفة إرشادات المجتمع.")]
    [InlineData("ar", "   ", "تحذير من الإدارة", "تلقيت تحذيراً من فريق الإدارة بسبب مخالفة إرشادات المجتمع.")]
    [InlineData("en", null, "Admin Warning", "You have received a warning from the admin team for violating community guidelines.")]
    [InlineData("en", "", "Admin Warning", "You have received a warning from the admin team for violating community guidelines.")]
    [InlineData("en", "   ", "Admin Warning", "You have received a warning from the admin team for violating community guidelines.")]
    [InlineData("ar", "الرجاء احترام الآخرين", "تحذير من الإدارة", "الرجاء احترام الآخرين")]
    [InlineData("en", "  Keep it civil  ", "Admin Warning", "  Keep it civil  ")]
    public void AdminWarning_BlankNoteUsesDefaultAndRealNoteIsKeptVerbatim(
        string language,
        string? adminNote,
        string expectedTitle,
        string expectedBody)
    {
        var warning = NotificationTexts.AdminWarning(language, adminNote);

        Assert.Equal(expectedTitle, warning.Title);
        Assert.Equal(expectedBody, warning.Body);
    }

    [Theory]
    [InlineData("ar", "[مرحبا]", "لديك رسالة جديدة.")]
    [InlineData("ar", "[1,2]", "لديك رسالة جديدة.")]
    [InlineData("ar", "{مرحبا}", "لديك رسالة جديدة.")]
    [InlineData("ar", "[{\"id\":1}]", "لديك رسالة جديدة.")]
    [InlineData("en", "[مرحبا]", "Sent you a message.")]
    [InlineData("en", "[1,2]", "Sent you a message.")]
    [InlineData("en", "{مرحبا}", "Sent you a message.")]
    [InlineData("en", "[{\"id\":1}]", "Sent you a message.")]
    [InlineData("ar", "[مرحبا] كيف حالك", "[مرحبا] كيف حالك")]
    [InlineData("ar", "{hi} there", "{hi} there")]
    [InlineData("ar", "كيف حالك [مرحبا]", "كيف حالك [مرحبا]")]
    [InlineData("ar", "there {hi}", "there {hi}")]
    [InlineData("en", "[مرحبا] كيف حالك", "[مرحبا] كيف حالك")]
    [InlineData("en", "{hi} there", "{hi} there")]
    [InlineData("en", "كيف حالك [مرحبا]", "كيف حالك [مرحبا]")]
    [InlineData("en", "there {hi}", "there {hi}")]
    public void MessagePreview_BracketedText_LocalizesFullPairsAndLeavesPartialBracketsUntouched(
        string language,
        string content,
        string expectedPreview)
    {
        Assert.Equal(expectedPreview, MessagePreview.ForNotificationBody(content, language));
    }

    // =========================================================================
    // AdminService status transitions (stored row + push + data-only invariant)
    // =========================================================================

    [Theory]
    [InlineData(UserStatus.Active, "ar", "account_activated", false)]
    [InlineData(UserStatus.Active, "en", "account_activated", false)]
    [InlineData(UserStatus.Active, "fr", "account_activated", false)]
    [InlineData(UserStatus.Banned, "ar", "account_locked", true)]
    [InlineData(UserStatus.Banned, "en", "account_locked", true)]
    [InlineData(UserStatus.Rejected, "ar", "account_rejected", true)]
    [InlineData(UserStatus.Rejected, "en", "account_rejected", true)]
    [InlineData(UserStatus.ReRecord, "ar", "reRecord", false)]
    [InlineData(UserStatus.ReRecord, "en", "reRecord", false)]
    public async Task AdminService_ChangeUserStatus_LocalizesRowAndPushAndKeepsLockoutPushesDataOnly(
        UserStatus targetStatus,
        string recipientLanguage,
        string expectedPushType,
        bool expectDataOnlyPush)
    {
        using var host = new SqliteTestHost();
        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var userId = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = userId,
            Email = "user@cocorra.test",
            FirstName = "Omar",
            Status = UserStatus.Pending,
            FcmToken = "fcm_status_token",
            PreferredLanguage = recipientLanguage
        };

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(userId.ToString())).ReturnsAsync(user);
        userManagerMock.Setup(m => m.GetRolesAsync(user)).ReturnsAsync(new List<string> { AppRoles.User });
        userManagerMock.Setup(m => m.UpdateAsync(user)).ReturnsAsync(IdentityResult.Success);
        userManagerMock.Setup(m => m.UpdateSecurityStampAsync(user)).ReturnsAsync(IdentityResult.Success);

        Notification? storedNotification = null;
        var notificationRepoMock = new Mock<INotificationRepository>();
        notificationRepoMock
            .Setup(n => n.AddAsync(It.IsAny<Notification>()))
            .Callback<Notification>(n => storedNotification = n)
            .ReturnsAsync((Notification n) => n);

        (string Title, string Body, Dictionary<string, string> Data)? pushed = null;
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((_, title, body, data) => pushed = (title, body, data))
            .Returns(Task.CompletedTask);

        var service = new AdminService(
            userManagerMock.Object,
            Mock.Of<IUploadVoice>(),
            new ConfigurationBuilder().Build(),
            Mock.Of<IEmailService>(),
            Mock.Of<IUserRepository>(),
            pushMock.Object,
            Mock.Of<IBlockedDevicesRepository>(),
            Mock.Of<IEventTracker>(),
            db,
            notificationRepoMock.Object,
            new FakePrivateFileUrlIssuer());

        var result = await service.ChangeUserStatusAsync(userId, targetStatus, "Policy review completed", Guid.NewGuid(), callerIsAdmin: true);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(storedNotification);
        Assert.NotNull(pushed);

        var expectedStored = targetStatus switch
        {
            UserStatus.Active => NotificationTexts.AccountActivated(recipientLanguage),
            UserStatus.Banned => NotificationTexts.AccountSuspended(recipientLanguage),
            UserStatus.Rejected => NotificationTexts.VerificationRejected(recipientLanguage),
            UserStatus.ReRecord => NotificationTexts.ReRecord(recipientLanguage),
            _ => throw new ArgumentOutOfRangeException(nameof(targetStatus))
        };

        Assert.Equal(expectedStored.Title, storedNotification!.Title);
        Assert.Equal(expectedStored.Body, storedNotification.Message);
        Assert.Equal(expectedPushType, pushed!.Value.Data["type"]);

        if (expectDataOnlyPush)
        {
            Assert.Equal(string.Empty, pushed.Value.Title);
            Assert.Equal(string.Empty, pushed.Value.Body);
            if (targetStatus == UserStatus.Banned)
                Assert.True(pushed.Value.Data.ContainsKey("lockout_end"));
        }
        else
        {
            var expectedPush = targetStatus == UserStatus.Active
                ? NotificationTexts.AccountActivatedPush(recipientLanguage)
                : expectedStored;
            Assert.Equal(expectedPush.Title, pushed.Value.Title);
            Assert.Equal(expectedPush.Body, pushed.Value.Body);
        }
    }

    [Fact]
    public async Task AdminService_BroadcastNotification_SendsFreeTextVerbatimRegardlessOfRecipientLanguage()
    {
        using var host = new SqliteTestHost();
        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        db.Users.AddRange(
            new ApplicationUser { Id = Guid.NewGuid(), UserName = "ar@b", NormalizedUserName = "AR@B", Email = "ar@b", NormalizedEmail = "AR@B", FirstName = "A", LastName = "R", Status = UserStatus.Active, FcmToken = "tok_ar", PreferredLanguage = "ar" },
            new ApplicationUser { Id = Guid.NewGuid(), UserName = "en@b", NormalizedUserName = "EN@B", Email = "en@b", NormalizedEmail = "EN@B", FirstName = "E", LastName = "N", Status = UserStatus.Active, FcmToken = "tok_en", PreferredLanguage = "en" });
        await db.SaveChangesAsync();

        var notifRepo = new NotificationRepository(db);
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendMulticastPushNotificationAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<MulticastPush>()))
            .ReturnsAsync(new MulticastPushResult(2, 0, Array.Empty<string>()));

        var service = new AdminService(
            TestIdentityHelper.CreateMockUserManager().Object,
            Mock.Of<IUploadVoice>(),
            new ConfigurationBuilder().Build(),
            Mock.Of<IEmailService>(),
            Mock.Of<IUserRepository>(),
            pushMock.Object,
            Mock.Of<IBlockedDevicesRepository>(),
            Mock.Of<IEventTracker>(),
            db,
            notifRepo,
            new FakePrivateFileUrlIssuer());

        var result = await service.BroadcastNotificationAsync(
            new Cocorra.DAL.DTOS.AdminDto.SendBroadcastNotificationDto
            {
                Title = "Maintenance tonight",
                Body = "Servers will restart at 03:00 UTC.",
                SaveInAppNotification = true
            },
            Guid.NewGuid());

        Assert.True(result.Succeeded, result.Message);
        var rows = await db.Notifications.AsNoTracking().ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal("Maintenance tonight", r.Title);
            Assert.Equal("Servers will restart at 03:00 UTC.", r.Message);
        });
        pushMock.Verify(p => p.SendMulticastPushNotificationAsync(
            It.Is<IReadOnlyList<string>>(tokens => tokens.Count == 2),
            new MulticastPush("Maintenance tonight", "Servers will restart at 03:00 UTC.")), Times.Once);
    }

    // =========================================================================
    // RoomService & RoomJoinRequestService + SignalR payload invariance
    // =========================================================================

    [Theory]
    [InlineData("ar", "en")]
    [InlineData("en", "ar")]
    public async Task RoomService_JoinRequest_UsesHostLanguageNotRequesterLanguageAndKeepsSignalREnglish(
        string hostLanguage,
        string requesterLanguage)
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var requesterId = Guid.NewGuid();
        const string token = "AbCdEfGhIjKlMnOpQrStUv";

        var host = new ApplicationUser { Id = hostId, FirstName = "Host", LastName = "User", Status = UserStatus.Active, FcmToken = "host_fcm", PreferredLanguage = hostLanguage };
        var requester = new ApplicationUser { Id = requesterId, FirstName = "Guest", LastName = "User", Status = UserStatus.Active, PreferredLanguage = requesterLanguage };
        var room = new Room
        {
            Id = roomId,
            HostId = hostId,
            RoomTitle = "Private Lounge",
            Status = RoomStatus.Live,
            IsPrivate = true,
            RequireHostApproval = true,
            InviteToken = token,
            TotalCapacity = 50
        };

        var roomRepoMock = new Mock<IRoomRepository>();
        roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, requesterId)).ReturnsAsync((RoomParticipant?)null);
        roomRepoMock.Setup(r => r.GetRoomParticipantsAsync(roomId)).ReturnsAsync(new List<RoomParticipant>());

        List<Notification>? stored = null;
        roomRepoMock
            .Setup(r => r.AddNotificationsAsync(It.IsAny<IEnumerable<Notification>>()))
            .Callback<IEnumerable<Notification>>(n => stored = n.ToList())
            .Returns(Task.CompletedTask);

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(hostId.ToString())).ReturnsAsync(host);
        userManagerMock.Setup(m => m.FindByIdAsync(requesterId.ToString())).ReturnsAsync(requester);
        userManagerMock.Setup(m => m.IsInRoleAsync(requester, AppRoles.Admin)).ReturnsAsync(false);

        (string Title, string Body, Dictionary<string, string> Data)? pushed = null;
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((_, t, b, d) => pushed = (t, b, d))
            .Returns(Task.CompletedTask);

        UserRequestedToJoinRoomEvent? publishedEvent = null;
        var mediatorMock = new Mock<IMediator>();
        mediatorMock
            .Setup(m => m.Publish(It.IsAny<UserRequestedToJoinRoomEvent>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((e, _) => publishedEvent = (UserRequestedToJoinRoomEvent)e)
            .Returns(Task.CompletedTask);

        var service = CreateRoomService(roomRepoMock.Object, mediatorMock.Object, pushMock.Object, userManagerMock.Object);
        var result = await service.JoinRoomAsync(roomId, requesterId, token);

        Assert.True(result.Succeeded, result.Message);
        var expected = NotificationTexts.JoinRequest(hostLanguage);
        var notif = Assert.Single(stored!);
        Assert.Equal(hostId, notif.UserId);
        Assert.Equal(expected.Title, notif.Title);
        Assert.Equal(expected.Body, notif.Message);
        Assert.Equal(expected.Title, pushed!.Value.Title);
        Assert.Equal(expected.Body, pushed.Value.Body);
        Assert.Equal("room", pushed.Value.Data["type"]);
        Assert.DoesNotContain("event", pushed.Value.Data.Keys);
        Assert.Equal(roomId.ToString(), pushed.Value.Data["roomId"]);

        // SignalR NewJoinRequest payload stays English byte-for-byte regardless of host language.
        Assert.NotNull(publishedEvent);
        var signalRClient = new Mock<IClientProxy>();
        var hubClients = new Mock<IHubClients>();
        hubClients.Setup(c => c.User(hostId.ToString())).Returns(signalRClient.Object);
        var hubContext = new Mock<IHubContext<RoomHub>>();
        hubContext.Setup(h => h.Clients).Returns(hubClients.Object);

        await new RoomEventHandlers(hubContext.Object).Handle(publishedEvent!, CancellationToken.None);

        signalRClient.Verify(c => c.SendCoreAsync(
            "NewJoinRequest",
            It.Is<object?[]>(args => args.Length == 1 && args[0]!.ToString()!.Contains("Someone wants to join your private room.")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("ar", "en")]
    [InlineData("en", "ar")]
    public async Task JoinApproval_BothRoomServiceAndJoinRequestService_UseRecipientLanguageAndKeepSignalREnglish(
        string recipientLanguage,
        string hostLanguage)
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var room = new Room
        {
            Id = roomId,
            HostId = hostId,
            RoomTitle = "Evening Circle",
            Status = RoomStatus.Live,
            IsPrivate = true,
            RequireHostApproval = true
        };
        var guest = new ApplicationUser { Id = guestId, FirstName = "Mona", Status = UserStatus.Active, FcmToken = "guest_fcm", PreferredLanguage = recipientLanguage };
        var host = new ApplicationUser { Id = hostId, FirstName = "Host", Status = UserStatus.Active, PreferredLanguage = hostLanguage };

        // 1. Legacy RoomService.ApproveUserAsync
        var roomRepoMock = new Mock<IRoomRepository>();
        roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, guestId))
            .ReturnsAsync(new RoomParticipant { RoomId = roomId, UserId = guestId, Status = ParticipantStatus.PendingApproval });

        var storedLegacy = new List<Notification>();
        roomRepoMock
            .Setup(r => r.AddNotificationsAsync(It.IsAny<IEnumerable<Notification>>()))
            .Callback<IEnumerable<Notification>>(n => storedLegacy.AddRange(n))
            .Returns(Task.CompletedTask);

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(guestId.ToString())).ReturnsAsync(guest);
        userManagerMock.Setup(m => m.FindByIdAsync(hostId.ToString())).ReturnsAsync(host);

        var pushes = new List<(string Title, string Body, Dictionary<string, string> Data)>();
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((_, t, b, d) => pushes.Add((t, b, d)))
            .Returns(Task.CompletedTask);

        UserApprovedToJoinRoomEvent? approvedEvent = null;
        var mediatorMock = new Mock<IMediator>();
        mediatorMock
            .Setup(m => m.Publish(It.IsAny<UserApprovedToJoinRoomEvent>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((e, _) => approvedEvent = (UserApprovedToJoinRoomEvent)e)
            .Returns(Task.CompletedTask);

        var roomService = CreateRoomService(roomRepoMock.Object, mediatorMock.Object, pushMock.Object, userManagerMock.Object);
        var legacyRes = await roomService.ApproveUserAsync(roomId, guestId, hostId);

        Assert.True(legacyRes.Succeeded, legacyRes.Message);
        var expected = NotificationTexts.JoinApproved(recipientLanguage, room.RoomTitle);
        var legacyNotif = Assert.Single(storedLegacy);
        Assert.Equal(expected.Title, legacyNotif.Title);
        Assert.Equal(expected.Body, legacyNotif.Message);
        Assert.Equal(expected.Title, pushes[0].Title);
        Assert.Equal(expected.Body, pushes[0].Body);
        Assert.Equal("room", pushes[0].Data["type"]);
        Assert.DoesNotContain("event", pushes[0].Data.Keys);
        Assert.Equal(roomId.ToString(), pushes[0].Data["roomId"]);

        // 2. RoomJoinRequestService.RespondAsync (real SQLite via SqliteTestHost)
        using var hostDb = new SqliteTestHost();
        using var scope = hostDb.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Users.AddRange(
            new ApplicationUser { Id = hostId, UserName = "h@t", NormalizedUserName = "H@T", Email = "h@t", NormalizedEmail = "H@T", FirstName = "H", LastName = "U", PreferredLanguage = hostLanguage },
            new ApplicationUser { Id = guestId, UserName = "g@t", NormalizedUserName = "G@T", Email = "g@t", NormalizedEmail = "G@T", FirstName = "G", LastName = "U", PreferredLanguage = recipientLanguage });
        db.Rooms.Add(room);
        db.RoomParticipants.Add(new RoomParticipant { RoomId = roomId, UserId = guestId, Status = ParticipantStatus.PendingApproval, JoinedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var joinRequestService = new RoomJoinRequestService(
            new RoomRepository(db),
            roomService,
            userManagerMock.Object,
            pushMock.Object,
            mediatorMock.Object,
            Mock.Of<IAuditLogService>(),
            Mock.Of<IEventTracker>(),
            new ConfigurationBuilder().Build());

        var respondRes = await joinRequestService.RespondAsync(roomId, guestId, approve: true, hostId, callerIsAdmin: false);
        Assert.True(respondRes.Succeeded, respondRes.Message);

        var persistedNotif = await db.Notifications.AsNoTracking().SingleAsync(n => n.UserId == guestId);
        Assert.Equal(expected.Title, persistedNotif.Title);
        Assert.Equal(expected.Body, persistedNotif.Message);
        Assert.Equal(2, pushes.Count);
        Assert.Equal(expected.Title, pushes[1].Title);
        Assert.Equal(expected.Body, pushes[1].Body);

        // SignalR RequestApproved stays English byte-for-byte.
        Assert.NotNull(approvedEvent);
        var signalRClient = new Mock<IClientProxy>();
        var hubClients = new Mock<IHubClients>();
        hubClients.Setup(c => c.User(guestId.ToString())).Returns(signalRClient.Object);
        var hubContext = new Mock<IHubContext<RoomHub>>();
        hubContext.Setup(h => h.Clients).Returns(hubClients.Object);

        await new RoomEventHandlers(hubContext.Object).Handle(approvedEvent!, CancellationToken.None);

        signalRClient.Verify(c => c.SendCoreAsync(
            "RequestApproved",
            It.Is<object?[]>(args => args.Length == 1 && args[0]!.ToString()!.Contains("Your request was approved! Joining room...")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RoomService_StartScheduledRoom_DeliversEachRecipientsOwnLanguageAndFallbacksUnknownToArabic()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var arUserId = Guid.NewGuid();
        var enUserId = Guid.NewGuid();
        var unknownUserId = Guid.NewGuid();

        var room = new Room
        {
            Id = roomId,
            HostId = hostId,
            RoomTitle = "Sunday Chill",
            Status = RoomStatus.Scheduled,
            StartDate = DateTime.UtcNow.AddMinutes(-1),
            DurationHours = 2
        };

        var reminders = new List<RoomReminder>
        {
            new() { RoomId = roomId, UserId = arUserId },
            new() { RoomId = roomId, UserId = enUserId },
            new() { RoomId = roomId, UserId = unknownUserId }
        };

        var roomRepoMock = new Mock<IRoomRepository>();
        roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        roomRepoMock.Setup(r => r.GetRemindersByRoomIdAsync(roomId)).ReturnsAsync(reminders);

        List<Notification>? stored = null;
        roomRepoMock
            .Setup(r => r.AddNotificationsAsync(It.IsAny<IEnumerable<Notification>>()))
            .Callback<IEnumerable<Notification>>(n => stored = n.ToList())
            .Returns(Task.CompletedTask);

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(arUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = arUserId, FcmToken = "tok_ar", PreferredLanguage = "ar" });
        userManagerMock.Setup(m => m.FindByIdAsync(enUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = enUserId, FcmToken = "tok_en", PreferredLanguage = "en" });
        userManagerMock.Setup(m => m.FindByIdAsync(unknownUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = unknownUserId, FcmToken = "tok_unk", PreferredLanguage = "de" });

        var pushes = new Dictionary<string, (string Title, string Body, Dictionary<string, string> Data)>();
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((tok, t, b, d) => pushes[tok] = (t, b, d))
            .Returns(Task.CompletedTask);

        var service = CreateRoomService(roomRepoMock.Object, Mock.Of<IMediator>(), pushMock.Object, userManagerMock.Object);
        var result = await service.StartScheduledRoomAsync(roomId, hostId);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(3, stored!.Count);

        var expectedAr = NotificationTexts.RoomStarting("ar", room.RoomTitle);
        var expectedEn = NotificationTexts.RoomStarting("en", room.RoomTitle);

        var arNotif = stored.Single(n => n.UserId == arUserId);
        var enNotif = stored.Single(n => n.UserId == enUserId);
        var unkNotif = stored.Single(n => n.UserId == unknownUserId);

        Assert.Equal((expectedAr.Title, expectedAr.Body), (arNotif.Title, arNotif.Message));
        Assert.Equal((expectedEn.Title, expectedEn.Body), (enNotif.Title, enNotif.Message));
        Assert.Equal((expectedAr.Title, expectedAr.Body), (unkNotif.Title, unkNotif.Message));

        Assert.Equal((expectedAr.Title, expectedAr.Body), (pushes["tok_ar"].Title, pushes["tok_ar"].Body));
        Assert.Equal((expectedEn.Title, expectedEn.Body), (pushes["tok_en"].Title, pushes["tok_en"].Body));
        Assert.Equal((expectedAr.Title, expectedAr.Body), (pushes["tok_unk"].Title, pushes["tok_unk"].Body));
        Assert.All(pushes.Values, p =>
        {
            Assert.Equal("room", p.Data["type"]);
            Assert.Equal(roomId.ToString(), p.Data["roomId"]);
            Assert.Equal("started", p.Data["event"]);
        });
    }

    // =========================================================================
    // FriendService (sender language never leaks to recipient)
    // =========================================================================

    [Theory]
    [InlineData("ar", "en")]
    [InlineData("en", "ar")]
    [InlineData("xx", "en")]
    public async Task FriendService_SendAndAccept_UseRecipientLanguageNotSenderLanguage(
        string recipientLanguage,
        string senderLanguage)
    {
        using var host = new SqliteTestHost();
        using var scope = host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var senderId = Guid.NewGuid();
        var receiverId = Guid.NewGuid();
        var sender = new ApplicationUser
        {
            Id = senderId,
            UserName = "s@t",
            NormalizedUserName = "S@T",
            Email = "s@t",
            NormalizedEmail = "S@T",
            FirstName = "Karim",
            LastName = "One",
            Status = UserStatus.Active,
            FcmToken = "fcm_sender",
            PreferredLanguage = senderLanguage
        };
        var receiver = new ApplicationUser
        {
            Id = receiverId,
            UserName = "r@t",
            NormalizedUserName = "R@T",
            Email = "r@t",
            NormalizedEmail = "R@T",
            FirstName = "Salma",
            LastName = "Two",
            Status = UserStatus.Active,
            FcmToken = "fcm_receiver",
            PreferredLanguage = recipientLanguage
        };
        db.Users.AddRange(sender, receiver);
        await db.SaveChangesAsync();

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(senderId.ToString())).ReturnsAsync(sender);
        userManagerMock.Setup(m => m.FindByIdAsync(receiverId.ToString())).ReturnsAsync(receiver);

        var pushes = new List<(string Token, string Title, string Body, Dictionary<string, string> Data)>();
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((tok, t, b, d) => pushes.Add((tok, t, b, d)))
            .Returns(Task.CompletedTask);

        var service = new FriendService(
            new FriendRepository(db),
            new NotificationRepository(db),
            userManagerMock.Object,
            pushMock.Object,
            Mock.Of<IEventTracker>(),
            NullLogger<FriendService>.Instance);

        // Send: recipient is receiver (uses recipientLanguage, NOT senderLanguage)
        Assert.True((await service.SendFriendRequestAsync(senderId, receiverId)).Succeeded);

        var expectedReq = NotificationTexts.FriendRequest(recipientLanguage, sender.FirstName);
        var reqNotif = await db.Notifications.AsNoTracking().SingleAsync(n => n.UserId == receiverId && n.Type == NotificationType.FriendRequest);
        Assert.Equal((expectedReq.Title, expectedReq.Body), (reqNotif.Title, reqNotif.Message));
        Assert.Equal(("fcm_receiver", expectedReq.Title, expectedReq.Body), (pushes[0].Token, pushes[0].Title, pushes[0].Body));
        Assert.Equal("general", pushes[0].Data["type"]);

        // Accept: recipient is original sender (uses senderLanguage, NOT receiver's language)
        Assert.True((await service.RespondToFriendRequestAsync(receiverId, senderId, accept: true)).Succeeded);

        var expectedAcc = NotificationTexts.FriendAccepted(senderLanguage, receiver.FirstName);
        var accNotif = await db.Notifications.AsNoTracking().SingleAsync(n => n.UserId == senderId && n.Type == NotificationType.FriendAccept);
        Assert.Equal((expectedAcc.Title, expectedAcc.Body), (accNotif.Title, accNotif.Message));
        Assert.Equal(("fcm_sender", expectedAcc.Title, expectedAcc.Body), (pushes[1].Token, pushes[1].Title, pushes[1].Body));
        Assert.Equal("general", pushes[1].Data["type"]);
    }

    // =========================================================================
    // ChatService (fallback title & preview in recipient's language)
    // =========================================================================

    [Theory]
    [InlineData("ar", "en", "رسالة جديدة", "لديك رسالة جديدة.")]
    [InlineData("en", "ar", "New Message", "Sent you a message.")]
    [InlineData("fr", "en", "رسالة جديدة", "لديك رسالة جديدة.")]
    public async Task ChatService_FallbackTitleAndOpaquePreview_UseRecipientLanguageNotSenderLanguage(
        string recipientLanguage,
        string senderLanguage,
        string expectedFallbackTitle,
        string expectedGenericBody)
    {
        var senderId = Guid.NewGuid();
        var receiverId = Guid.NewGuid();
        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(senderId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = senderId, FirstName = "", LastName = "", PreferredLanguage = senderLanguage });
        userManagerMock.Setup(m => m.FindByIdAsync(receiverId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = receiverId, FcmToken = "chat_fcm", PreferredLanguage = recipientLanguage });

        var blockRepoMock = new Mock<IUserBlockRepository>();
        blockRepoMock.Setup(b => b.IsBlockedAsync(senderId, receiverId)).ReturnsAsync(false);

        (string Title, string Body, Dictionary<string, string> Data)? pushed = null;
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((_, t, b, d) => pushed = (t, b, d))
            .Returns(Task.CompletedTask);

        var service = new ChatService(
            blockRepoMock.Object,
            Mock.Of<IMessageRepository>(),
            pushMock.Object,
            userManagerMock.Object,
            Mock.Of<IMediator>(),
            Mock.Of<IEventTracker>(),
            NullLogger<ChatService>.Instance);

        var res = await service.SaveMessageAsync(senderId, receiverId, OpaqueEnvelope);

        Assert.True(res.Succeeded, res.Message);
        Assert.NotNull(pushed);
        Assert.Equal(expectedFallbackTitle, pushed!.Value.Title);
        Assert.Equal(expectedGenericBody, pushed.Value.Body);
        Assert.Equal("chat", pushed.Value.Data["type"]);
        Assert.Equal(senderId.ToString(), pushed.Value.Data["senderId"]);
    }

    [Fact]
    public async Task ChatService_BracketedMessageToArabicRecipient_PushesArabicPreviewAndPassesBuildDisplayBodyUnchanged()
    {
        var senderId = Guid.NewGuid();
        var receiverId = Guid.NewGuid();
        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(senderId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = senderId, FirstName = "Omar", LastName = "Ali", PreferredLanguage = "en" });
        userManagerMock.Setup(m => m.FindByIdAsync(receiverId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = receiverId, FcmToken = "chat_fcm", PreferredLanguage = "ar" });

        var blockRepoMock = new Mock<IUserBlockRepository>();
        blockRepoMock.Setup(b => b.IsBlockedAsync(senderId, receiverId)).ReturnsAsync(false);

        (string Title, string Body, Dictionary<string, string> Data)? pushed = null;
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((_, t, b, d) => pushed = (t, b, d))
            .Returns(Task.CompletedTask);

        var service = new ChatService(
            blockRepoMock.Object,
            Mock.Of<IMessageRepository>(),
            pushMock.Object,
            userManagerMock.Object,
            Mock.Of<IMediator>(),
            Mock.Of<IEventTracker>(),
            NullLogger<ChatService>.Instance);

        var res = await service.SaveMessageAsync(senderId, receiverId, "[مرحبا]");

        Assert.True(res.Succeeded, res.Message);
        Assert.NotNull(pushed);
        Assert.Equal(NotificationTexts.GenericMessagePreview("ar"), pushed!.Value.Body);

        var pushService = new PushNotificationService(NullLogger<PushNotificationService>.Instance);
        var displayBody = pushService.BuildDisplayBody(pushed.Value.Body, pushed.Value.Data["type"]);
        Assert.Equal(pushed.Value.Body, displayBody);
        Assert.NotEqual(PushNotificationService.OpaqueBodyFallback, displayBody);
    }

    // =========================================================================
    // SupportService (report actions + support chat pushes + SignalR ForceLogout)
    // =========================================================================

    [Theory]
    [InlineData("ar", null)]
    [InlineData("en", null)]
    [InlineData("ar", "Please respect speakers.")]
    [InlineData("en", "Please respect speakers.")]
    public async Task SupportService_WarnUser_LocalizesTitleAndDefaultBodyButPreservesAdminNoteVerbatim(
        string recipientLanguage,
        string? adminNote)
    {
        var reportId = Guid.NewGuid();
        var reportedUserId = Guid.NewGuid();
        var report = new Report { Id = reportId, ReportedUserId = reportedUserId, Status = "Open" };
        var reportedUser = new ApplicationUser { Id = reportedUserId, FcmToken = "warn_fcm", PreferredLanguage = recipientLanguage };

        var supportRepoMock = new Mock<ISupportRepository>();
        supportRepoMock.Setup(r => r.GetReportByIdAsync(reportId)).ReturnsAsync(report);

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(reportedUserId.ToString())).ReturnsAsync(reportedUser);
        userManagerMock.Setup(m => m.GetRolesAsync(reportedUser)).ReturnsAsync(new List<string> { AppRoles.User });

        Notification? stored = null;
        var notifRepoMock = new Mock<INotificationRepository>();
        notifRepoMock
            .Setup(n => n.AddAsync(It.IsAny<Notification>()))
            .Callback<Notification>(n => stored = n)
            .ReturnsAsync((Notification n) => n);

        (string Title, string Body, Dictionary<string, string> Data)? pushed = null;
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((_, t, b, d) => pushed = (t, b, d))
            .Returns(Task.CompletedTask);

        var service = CreateSupportService(supportRepoMock.Object, userManagerMock.Object, notifRepoMock.Object, Mock.Of<IRealTimeNotifier>(), pushMock.Object);
        var result = await service.TakeActionOnReportAsync(
            reportId,
            new TakeReportActionDto { Action = AdminReportAction.WarnUser, AdminNote = adminNote, Reason = "Valid warning reason" },
            Guid.NewGuid(),
            callerIsAdmin: true);

        Assert.True(result.Succeeded, result.Message);
        var expected = NotificationTexts.AdminWarning(recipientLanguage, adminNote);
        Assert.Equal((expected.Title, expected.Body), (stored!.Title, stored.Message));
        Assert.Equal((expected.Title, expected.Body), (pushed!.Value.Title, pushed.Value.Body));
        Assert.Equal("report", pushed.Value.Data["type"]);
        Assert.Equal(reportId.ToString(), pushed.Value.Data["reportId"]);
    }

    [Theory]
    [InlineData(AdminReportAction.Mute24h, "ar", "Your account has been temporarily suspended for 24 hours.")]
    [InlineData(AdminReportAction.Mute24h, "en", "Your account has been temporarily suspended for 24 hours.")]
    [InlineData(AdminReportAction.BanUser, "ar", "Your account has been permanently banned.")]
    [InlineData(AdminReportAction.BanUser, "en", "Your account has been permanently banned.")]
    public async Task SupportService_MuteAndBan_LocalizeStoredRowKeepDataOnlyPushAndKeepSignalREnglish(
        AdminReportAction action,
        string recipientLanguage,
        string expectedSignalRReason)
    {
        var reportId = Guid.NewGuid();
        var reportedUserId = Guid.NewGuid();
        var report = new Report { Id = reportId, ReportedUserId = reportedUserId, Status = "Open" };
        var reportedUser = new ApplicationUser { Id = reportedUserId, Status = UserStatus.Active, FcmToken = "sanction_fcm", PreferredLanguage = recipientLanguage };

        var supportRepoMock = new Mock<ISupportRepository>();
        supportRepoMock.Setup(r => r.GetReportByIdAsync(reportId)).ReturnsAsync(report);

        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(reportedUserId.ToString())).ReturnsAsync(reportedUser);
        userManagerMock.Setup(m => m.GetRolesAsync(reportedUser)).ReturnsAsync(new List<string> { AppRoles.User });
        userManagerMock.Setup(m => m.SetLockoutEnabledAsync(reportedUser, true)).ReturnsAsync(IdentityResult.Success);
        userManagerMock.Setup(m => m.SetLockoutEndDateAsync(reportedUser, It.IsAny<DateTimeOffset?>())).ReturnsAsync(IdentityResult.Success);
        userManagerMock.Setup(m => m.UpdateAsync(reportedUser)).ReturnsAsync(IdentityResult.Success);
        userManagerMock.Setup(m => m.UpdateSecurityStampAsync(reportedUser)).ReturnsAsync(IdentityResult.Success);

        Notification? stored = null;
        var notifRepoMock = new Mock<INotificationRepository>();
        notifRepoMock
            .Setup(n => n.AddAsync(It.IsAny<Notification>()))
            .Callback<Notification>(n => stored = n)
            .ReturnsAsync((Notification n) => n);

        (string Title, string Body, Dictionary<string, string> Data)? pushed = null;
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((_, t, b, d) => pushed = (t, b, d))
            .Returns(Task.CompletedTask);

        var realTimeMock = new Mock<IRealTimeNotifier>();

        var service = CreateSupportService(supportRepoMock.Object, userManagerMock.Object, notifRepoMock.Object, realTimeMock.Object, pushMock.Object);
        var result = await service.TakeActionOnReportAsync(
            reportId,
            new TakeReportActionDto { Action = action, Reason = "Verified violation" },
            Guid.NewGuid(),
            callerIsAdmin: true);

        Assert.True(result.Succeeded, result.Message);

        var expectedStored = action == AdminReportAction.Mute24h
            ? NotificationTexts.TemporarySuspension(recipientLanguage)
            : NotificationTexts.PermanentBan(recipientLanguage);
        Assert.Equal((expectedStored.Title, expectedStored.Body), (stored!.Title, stored.Message));

        // Data-only push stays empty title & body in BOTH languages.
        Assert.Equal(string.Empty, pushed!.Value.Title);
        Assert.Equal(string.Empty, pushed.Value.Body);
        Assert.Equal("account_locked", pushed.Value.Data["type"]);
        Assert.True(pushed.Value.Data.ContainsKey("lockout_end"));

        // SignalR ForceLogout stays English byte-for-byte and carries the same lockout instant as the push.
        realTimeMock.Verify(
            r => r.ForceLogoutAsync(
                reportedUserId,
                expectedSignalRReason,
                It.Is<DateTimeOffset?>(d => d.HasValue && d.Value.UtcDateTime.ToString("O") == pushed.Value.Data["lockout_end"])),
            Times.Once);
    }

    [Theory]
    [InlineData("ar", "en", "دعم كوكورا", "طلب دعم", "لديك رسالة جديدة.")]
    [InlineData("en", "ar", "Cocorra Support", "Support request", "Sent you a message.")]
    public async Task SupportService_SupportChatPushes_ResolveTitleAndPreviewInRecipientsLanguage(
        string recipientLanguage,
        string otherPartyLanguage,
        string expectedSupportBrandTitle,
        string expectedSupportRequestFallbackTitle,
        string expectedGenericPreview)
    {
        const string userId = "user-loc";
        const string adminId = "admin-loc";
        var chat = new SupportChat { Id = Guid.NewGuid(), UserId = userId, AdminId = adminId, Status = SupportChatStatus.Active };

        var supportRepoMock = new Mock<ISupportRepository>();
        supportRepoMock.Setup(r => r.GetChatByIdAsync(chat.Id)).ReturnsAsync(chat);
        supportRepoMock.Setup(r => r.GetUserOpenChatAsync(userId)).ReturnsAsync(chat);

        var user = new ApplicationUser { FirstName = "", LastName = "", FcmToken = "user_fcm", PreferredLanguage = recipientLanguage };
        var admin = new ApplicationUser { Status = UserStatus.Active, FcmToken = "admin_fcm", PreferredLanguage = recipientLanguage };
        var userManagerMock = TestIdentityHelper.CreateMockUserManager();
        userManagerMock.Setup(m => m.FindByIdAsync(userId)).ReturnsAsync(user);
        userManagerMock.Setup(m => m.FindByIdAsync(adminId)).ReturnsAsync(admin);
        userManagerMock.Setup(m => m.GetRolesAsync(admin)).ReturnsAsync(new List<string> { AppRoles.Admin });

        var pushes = new List<(string Token, string Title, string Body, Dictionary<string, string> Data)>();
        var pushMock = new Mock<IPushNotificationService>();
        pushMock
            .Setup(p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, string, string, Dictionary<string, string>>((tok, t, b, d) => pushes.Add((tok, t, b, d)))
            .Returns(Task.CompletedTask);

        var service = CreateSupportService(supportRepoMock.Object, userManagerMock.Object, Mock.Of<INotificationRepository>(), Mock.Of<IRealTimeNotifier>(), pushMock.Object);

        // 1. Admin reply -> user (title uses recipient user's language, NOT admin's)
        admin.PreferredLanguage = otherPartyLanguage;
        await service.AdminReplyAsync(chat.Id, adminId, new SendMessageDto { Content = OpaqueEnvelope }, callerIsAdmin: false);
        Assert.Equal(("user_fcm", expectedSupportBrandTitle, expectedGenericPreview), (pushes[0].Token, pushes[0].Title, pushes[0].Body));
        Assert.Equal("support_chat", pushes[0].Data["type"]);
        Assert.Equal(chat.Id.ToString(), pushes[0].Data["chatId"]);

        // 2. User with blank name messages assigned admin -> admin (fallback title & preview use admin's language)
        user.PreferredLanguage = otherPartyLanguage;
        admin.PreferredLanguage = recipientLanguage;
        await service.SendMessageAsync(userId, new SendMessageDto { Content = OpaqueEnvelope });
        Assert.Equal(("admin_fcm", expectedSupportRequestFallbackTitle, expectedGenericPreview), (pushes[1].Token, pushes[1].Title, pushes[1].Body));
        Assert.Equal("support_chat", pushes[1].Data["type"]);
        Assert.Equal(chat.Id.ToString(), pushes[1].Data["chatId"]);
    }

    // =========================================================================
    // LocalDB: 100-character room title fits nvarchar(100)/nvarchar(500)
    // =========================================================================

    [LocalDbFact]
    public async Task RoomNotifications_With100CharacterRoomTitle_FitSqlServerColumnLimitsInBothLanguages()
    {
        var dbName = $"CocorraNotifLenIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

        var title100 = new string('غ', 50) + new string('A', 50);
        Assert.Equal(100, title100.Length);

        try
        {
            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();

                var userId = Guid.NewGuid();
                var roomId = Guid.NewGuid();
                db.Users.Add(new ApplicationUser
                {
                    Id = userId,
                    UserName = "len@sql.test",
                    NormalizedUserName = "LEN@SQL.TEST",
                    Email = "len@sql.test",
                    NormalizedEmail = "LEN@SQL.TEST",
                    FirstName = "Len",
                    LastName = "Test",
                    Status = UserStatus.Active,
                    SecurityStamp = Guid.NewGuid().ToString()
                });
                await db.SaveChangesAsync();

                var room = new Room { Id = roomId, RoomTitle = title100 };
                var startAr = NotificationTexts.RoomStarting(SupportedLanguages.Arabic, title100);
                var startEn = NotificationTexts.RoomStarting(SupportedLanguages.English, title100);

                db.Notifications.AddRange(
                    RoomPresentation.JoinApprovedNotification(room, userId, SupportedLanguages.Arabic),
                    RoomPresentation.JoinApprovedNotification(room, userId, SupportedLanguages.English),
                    new Notification { UserId = userId, Title = startAr.Title, Message = startAr.Body, Type = NotificationType.RoomReminder, ReferenceId = roomId },
                    new Notification { UserId = userId, Title = startEn.Title, Message = startEn.Body, Type = NotificationType.RoomReminder, ReferenceId = roomId });

                await db.SaveChangesAsync();
            }

            await using (var verifyDb = new AppDbContext(options))
            {
                var rows = await verifyDb.Notifications.AsNoTracking().ToListAsync();
                Assert.Equal(4, rows.Count);
                Assert.All(rows, r =>
                {
                    Assert.True(r.Title.Length <= 100);
                    Assert.True(r.Message.Length <= 500);
                    Assert.Contains(title100, r.Message);
                });
            }
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    private static RoomService CreateRoomService(
        IRoomRepository roomRepo,
        IMediator mediator,
        IPushNotificationService pushService,
        UserManager<ApplicationUser> userManager) => new(
            roomRepo,
            mediator,
            Mock.Of<IUploadImage>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AppSettings:BaseUrl"] = "https://api.cocorra.test" }).Build(),
            pushService,
            userManager,
            Mock.Of<ILiveKitService>(),
            Options.Create(new LiveKitSettings { ServerUrl = "wss://lk.test", ApiKey = "k", ApiSecret = "s" }),
            Mock.Of<IEventTracker>(),
            NullLogger<RoomService>.Instance,
            Mock.Of<IAuditLogService>(),
            Options.Create(new InviteSettings { PublicBaseUrl = "https://cocorraapp.com" }));

    private static SupportService CreateSupportService(
        ISupportRepository supportRepo,
        UserManager<ApplicationUser> userManager,
        INotificationRepository notifRepo,
        IRealTimeNotifier realTimeNotifier,
        IPushNotificationService pushService) => new(
            supportRepo,
            Mock.Of<IUploadImage>(),
            Mock.Of<IUploadVoice>(),
            userManager,
            notifRepo,
            realTimeNotifier,
            pushService,
            Mock.Of<IEventTracker>(),
            NullLogger<SupportService>.Instance,
            new FakePrivateFileUrlIssuer(),
            new ConfigurationBuilder().Build());
}
