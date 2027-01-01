using System.Runtime.CompilerServices;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Cocorra.Tests;

/// <summary>The kind of a message to everybody: in the saved rows, in the push and in the app's list.</summary>
public sealed class BroadcastKindTests : IDisposable
{
    private const string PublicBaseUrl = "https://api.cocorra.test";

    private readonly SqliteTestHost _host = new();
    private readonly IServiceScope _scope;
    private readonly AppDbContext _db;
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Mock<IPushNotificationService> _phones = new();
    private readonly Mock<IAuditLogService> _audit = new();
    private MulticastPush? _sent;

    public BroadcastKindTests()
    {
        _scope = _host.CreateScope();
        _db = _scope.ServiceProvider.GetRequiredService<AppDbContext>();
        _db.Users.Add(new ApplicationUser
        {
            Id = _userId, UserName = "sara@cocorra.test", NormalizedUserName = "SARA@COCORRA.TEST",
            Email = "sara@cocorra.test", NormalizedEmail = "SARA@COCORRA.TEST",
            FirstName = "Sara", LastName = "Test", Status = UserStatus.Active, FcmToken = "phone"
        });
        _db.SaveChanges();
        _phones
            .Setup(p => p.SendMulticastPushNotificationAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<MulticastPush>()))
            .Callback<IReadOnlyList<string>, MulticastPush>((_, push) => _sent = push)
            .ReturnsAsync(new MulticastPushResult(1, 0, []));
    }

    public void Dispose()
    {
        _scope.Dispose();
        _host.Dispose();
    }

    public static TheoryData<BroadcastKind> Kinds => new(Enum.GetValues<BroadcastKind>());

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ChosenKind_ReachesTheListThePushAndTheAuditLog(BroadcastKind kind)
    {
        await SendAsync(new SendBroadcastNotificationDto { Title = "Title", Body = "Body", Kind = kind });

        var list = await new NotificationService(new NotificationRepository(_db)).GetMyNotificationsAsync(_userId);
        var row = Assert.Single(list.Data!);
        Assert.Equal(kind, row.Kind);
        Assert.Equal(nameof(NotificationType.System), row.Type);
        Assert.Equal(new Dictionary<string, string> { ["kind"] = kind.ToString() }, _sent!.Data);
        Assert.Equal(new Uri($"{PublicBaseUrl}/Push/{kind.ToString().ToLowerInvariant()}.jpg"), _sent.Picture);
        _audit.Verify(a => a.RecordAsync(It.Is<AuditEntry>(entry =>
            entry.Details!.ToString()!.Contains($"kind = {kind}"))), Times.Once);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void EveryKind_HasAPictureInThePublicFolder(BroadcastKind kind)
    {
        // Exact names, because the server runs on Linux.
        Assert.Contains(BroadcastPush.PictureFile(kind), Directory.GetFiles(PublicPictures()).Select(Path.GetFileName));
    }

    [Fact]
    public async Task KindInTheFreeData_IsDroppedAndTheRestIsKept()
    {
        var data = new Dictionary<string, string> { ["kind"] = "Urgent", ["Kind"] = "Urgent", ["screen"] = "home" };

        await SendAsync(new SendBroadcastNotificationDto { Title = "Title", Body = "Body", Data = data });

        Assert.Equal(new Dictionary<string, string> { ["screen"] = "home" }, _sent!.Data);
        Assert.Null(_sent.Picture);
        Assert.Null((await _db.Notifications.AsNoTracking().SingleAsync()).Kind);
        Assert.Equal(3, data.Count);
    }

    [Fact]
    public async Task KindInTheFreeData_NeverReplacesTheChosenOne()
    {
        await SendAsync(new SendBroadcastNotificationDto
        {
            Title = "Title", Body = "Body", Kind = BroadcastKind.Good,
            Data = new Dictionary<string, string> { ["KIND"] = "Urgent" }
        });

        Assert.Equal(new Dictionary<string, string> { ["kind"] = "Good" }, _sent!.Data);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://localhost:5000")]
    [InlineData("api.cocorra.test")]
    public async Task WithoutAPublicAddress_ThePushIsSentWithoutPicture(string? baseUrl)
    {
        await SendAsync(new SendBroadcastNotificationDto { Title = "Title", Body = "Body", Kind = BroadcastKind.Room }, baseUrl);

        Assert.Null(_sent!.Picture);
        Assert.Equal("Room", _sent.Data!["kind"]);
    }

    [Fact]
    public async Task KindWithoutSavedRows_IsOnlyInThePush()
    {
        await SendAsync(new SendBroadcastNotificationDto
        {
            Title = "Title", Body = "Body", Kind = BroadcastKind.Update, SaveInAppNotification = false
        });

        Assert.Equal("Update", _sent!.Data!["kind"]);
        Assert.Empty(await _db.Notifications.ToListAsync());
    }

    [Fact]
    public void PictureOfThePush_IsForTheAndroidTrayOnly()
    {
        var picture = new Uri($"{PublicBaseUrl}/Push/good.jpg");
        var phones = new PushNotificationService(NullLogger<PushNotificationService>.Instance);

        var message = phones.BuildMulticastMessage(new MulticastPush("Title", "Body", Picture: picture));

        Assert.Equal(picture.AbsoluteUri, message.Android.Notification.ImageUrl);
        Assert.Equal(("Title", "Body"), (message.Notification.Title, message.Notification.Body));
        Assert.Null(message.Notification.ImageUrl);
        Assert.Equal("system_broadcast", message.Data["type"]);
        Assert.Null(phones.BuildMulticastMessage(new MulticastPush("Title", "Body")).Android.Notification);
    }

    [Fact]
    public void SilentPush_StaysSilentEvenWithAPicture()
    {
        var phones = new PushNotificationService(NullLogger<PushNotificationService>.Instance);

        var message = phones.BuildMulticastMessage(
            new MulticastPush("", " ", Picture: new Uri($"{PublicBaseUrl}/Push/good.jpg")));

        Assert.Null(message.Notification);
        Assert.Null(message.Android.Notification);
        Assert.Equal("background", message.Apns.Headers["apns-push-type"]);
    }

    private async Task SendAsync(SendBroadcastNotificationDto broadcast, string? baseUrl = PublicBaseUrl)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppSettings:BaseUrl"] = baseUrl })
            .Build();
        var service = new AdminService(
            TestIdentityHelper.CreateMockUserManager().Object, Mock.Of<IUploadVoice>(), configuration,
            Mock.Of<IEmailService>(), Mock.Of<IUserRepository>(), _phones.Object, Mock.Of<IBlockedDevicesRepository>(),
            Mock.Of<IEventTracker>(), _db, new NotificationRepository(_db), new FakePrivateFileUrlIssuer(), _audit.Object);

        var result = await service.BroadcastNotificationAsync(broadcast, Guid.NewGuid());

        Assert.True(result.Succeeded, result.Message);
    }

    private static string PublicPictures([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "Cocorra.API", "wwwroot", BroadcastPush.PictureFolder);
}
