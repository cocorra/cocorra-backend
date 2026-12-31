using System.Net;
using Cocorra.API.Hubs;
using Cocorra.API.Services;
using Cocorra.BLL.Services.AccountDeletion;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Cocorra.Tests.AccountDeletion;

public sealed class AccountDeletionServiceTests : IDisposable
{
    private readonly SqliteIdentityHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task DeleteOwnAccount_ScrubsEveryPersonalFieldAndRevokesEveryCredential()
    {
        var user = await _h.CreateUserAsync("scrub");
        var stampBefore = user.SecurityStamp;

        var result = await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var row = await _h.ReloadAsync(user.Id);
        Assert.Equal(UserStatus.Deleted, row.Status);
        Assert.Equal(DeletedAccount.EmailFor(user.Id), row.Email);
        Assert.Equal(DeletedAccount.EmailFor(user.Id).ToUpperInvariant(), row.NormalizedEmail);
        Assert.Equal(DeletedAccount.UserNameFor(user.Id), row.UserName);
        Assert.Equal(DeletedAccount.UserNameFor(user.Id).ToUpperInvariant(), row.NormalizedUserName);
        Assert.Equal((DeletedAccount.FirstName, DeletedAccount.LastName), (row.FirstName, row.LastName));
        Assert.Null(row.PasswordHash);
        Assert.Null(row.PhoneNumber);
        Assert.Null(row.Bio);
        Assert.Null(row.BirthDate);
        Assert.Null(row.MBTI);
        Assert.Null(row.ProfilePicturePath);
        Assert.Null(row.VoiceVerificationPath);
        Assert.Null(row.FcmToken);
        Assert.Null(row.RefreshToken);
        Assert.False(row.EmailConfirmed);
        Assert.NotEqual(stampBefore, row.SecurityStamp);
        Assert.True(row.LockoutEnabled);
        Assert.Equal(DateTimeOffset.MaxValue, row.LockoutEnd);
        Assert.False(await _h.NewContext().UserRoles.AnyAsync(r => r.UserId == user.Id));
    }

    [Fact]
    public async Task DeleteOwnAccount_SideEffects_UseValuesCapturedBeforeTheScrub()
    {
        var user = await _h.CreateUserAsync("effects");
        string? sentHtml = null;
        _h.EmailService
            .Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((_, _, html, _) => sentHtml = html)
            .Returns(Task.CompletedTask);

        await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        _h.EmailService.Verify(e => e.SendEmailAsync(
            "effects@cocorra.test", EmailSubjects.AccountDeleted(SupportedLanguages.Default), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("effects", sentHtml);
        Assert.Contains("2026-11-28 12:00", sentHtml);
        _h.UploadVoice.Verify(v => v.DeleteVoiceAsync("voices/effects.mp3", user.Id, "AccountDeletion"), Times.Once);
        _h.UploadImage.Verify(i => i.DeleteImage("profiles/effects.jpg"), Times.Once);
        _h.Terminator.Verify(t => t.TerminateAsync(user.Id, AccountDeletionService.SessionTerminationReason), Times.Once);
        _h.EventTracker.Verify(t => t.Track(EventTypes.AccountDeleted, user.Id, It.IsAny<object>()), Times.Once);
        var audit = await _h.NewContext().AuditLogs.SingleAsync(a => a.Action == AuditActions.UserAccountDeleted);
        Assert.Equal((user.Id, user.Id), (audit.ActorUserId, audit.TargetUserId));
        Assert.Equal(DeletedAccount.DisplayName, audit.TargetDisplay);
        Assert.Equal((nameof(UserStatus.Active), nameof(UserStatus.Deleted)), (audit.FromState, audit.ToState));
    }

    [Fact]
    public async Task DeleteOwnAccount_AlreadyDeleted_RejectedWithoutRepeatingSideEffects()
    {
        var user = await _h.CreateUserAsync("twice");
        await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);
        _h.EmailService.Invocations.Clear();
        _h.Terminator.Invocations.Clear();

        var second = await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        Assert.Equal(AccountDeletionService.UserNotFoundMessage, second.Message);
        _h.EmailService.VerifyNoOtherCalls();
        _h.Terminator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeleteOwnAccount_UnknownUser_BadRequest()
    {
        var result = await _h.CreateDeletionService().DeleteOwnAccountAsync(Guid.NewGuid());

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(AccountDeletionService.UserNotFoundMessage, result.Message);
    }

    [Theory]
    [InlineData("nobody@cocorra.test", SqliteIdentityHarness.Password)]
    [InlineData("victim@cocorra.test", "WrongPassword1!")]
    [InlineData("victim@cocorra.test", "")]
    public async Task DeleteWithCredentials_BadCredentials_SameMessageAndAccountUntouched(string email, string password)
    {
        var user = await _h.CreateUserAsync("victim");

        var result = await _h.CreateDeletionService().DeleteWithCredentialsAsync(email, password);

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(AccountDeletionService.InvalidCredentialsMessage, result.Message);
        Assert.Equal(UserStatus.Active, (await _h.ReloadAsync(user.Id)).Status);
        _h.EmailService.VerifyNoOtherCalls();
        _h.Terminator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeleteWithCredentials_OriginalEmailAfterDeletion_LooksLikeUnknownAccount()
    {
        var user = await _h.CreateUserAsync("gone");
        await _h.CreateDeletionService().DeleteWithCredentialsAsync(user.Email!, SqliteIdentityHarness.Password);

        var again = await _h.CreateDeletionService().DeleteWithCredentialsAsync(user.Email!, SqliteIdentityHarness.Password);

        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal(AccountDeletionService.InvalidCredentialsMessage, again.Message);
    }

    [Fact]
    public async Task DeleteWithCredentials_LockedOutWithWrongPassword_DoesNotRevealTheLock()
    {
        var user = await _h.CreateUserAsync("locked");
        await _h.ChangeUserAsync(user.Id, (um, u) => um.SetLockoutEndDateAsync(u, DateTimeOffset.UtcNow.AddHours(1)));

        var wrong = await _h.CreateDeletionService().DeleteWithCredentialsAsync(user.Email!, "WrongPassword1!");
        var right = await _h.CreateDeletionService().DeleteWithCredentialsAsync(user.Email!, SqliteIdentityHarness.Password);

        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, right.StatusCode);
        Assert.Equal(AccountDeletionService.LockedAccountMessage, right.Message);
        Assert.Equal(UserStatus.Active, (await _h.ReloadAsync(user.Id)).Status);
    }

    [Fact]
    public async Task DeleteOwnAccount_BannedWithoutLockout_StillForbidden()
    {
        var user = await _h.CreateUserAsync("banned", UserStatus.Banned);

        var result = await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        var row = await _h.ReloadAsync(user.Id);
        Assert.Equal(UserStatus.Banned, row.Status);
        Assert.Equal(user.Email, row.Email);
        _h.EmailService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeleteOwnAccount_ActiveUserOnBlockedDevice_ForbiddenAndBlockKept()
    {
        var user = await _h.CreateUserAsync("device");
        await using (var db = _h.NewContext())
        {
            db.BlockedDevices.Add(new BlockedDevices { ApplicationUserId = user.Id, DeviceId = "dev-1", IsBlocked = true });
            await db.SaveChangesAsync();
        }

        var result = await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal(AccountDeletionService.LockedAccountMessage, result.Message);
        Assert.True(await _h.NewContext().BlockedDevices.AnyAsync(d => d.ApplicationUserId == user.Id && d.IsBlocked));
        Assert.Equal(UserStatus.Active, (await _h.ReloadAsync(user.Id)).Status);
    }

    [Fact]
    public async Task Delete_AdminRole_ForbiddenOnBothPathsEvenWithOtherAdmins()
    {
        await _h.CreateUserAsync("otheradmin", role: AppRoles.Admin);
        var admin = await _h.CreateUserAsync("admin", role: AppRoles.Admin);

        var inApp = await _h.CreateDeletionService().DeleteOwnAccountAsync(admin.Id);
        var web = await _h.CreateDeletionService().DeleteWithCredentialsAsync(admin.Email!, SqliteIdentityHarness.Password);

        Assert.Equal(HttpStatusCode.Forbidden, inApp.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, web.StatusCode);
        Assert.Equal(AccountDeletionService.AdminAccountMessage, web.Message);
        Assert.Equal(UserStatus.Active, (await _h.ReloadAsync(admin.Id)).Status);
    }

    [Theory]
    [InlineData(AppRoles.Coach)]
    [InlineData(AppRoles.Moderator)]
    public async Task DeleteOwnAccount_StaffRole_AllowedAndRoleRevoked(string role)
    {
        var staff = await _h.CreateUserAsync("staff", role: role);

        var result = await _h.CreateDeletionService().DeleteOwnAccountAsync(staff.Id);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Empty(await _h.NewUserManager().GetUsersInRoleAsync(role));
    }

    [Fact]
    public async Task DeleteOwnAccount_BannedWhileRoomsWereReleased_ConflictAndNothingRemoved()
    {
        var other = await _h.CreateUserAsync("other");
        var user = await _h.CreateUserAsync("racer");
        var liveRoomId = Guid.NewGuid();
        await using (var db = _h.NewContext())
        {
            db.Rooms.Add(new Room { Id = liveRoomId, HostId = user.Id, RoomTitle = "live", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth });
            db.FriendRequests.Add(new FriendRequest { SenderId = user.Id, ReceiverId = other.Id, Status = FriendRequestStatus.Accepted });
            await db.SaveChangesAsync();
        }
        _h.RoomService
            .Setup(r => r.EndRoomAsync(liveRoomId, user.Id, It.IsAny<string>()))
            .Returns(async () =>
            {
                await using var moderator = _h.NewContext();
                await moderator.Users.Where(u => u.Id == user.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, UserStatus.Banned));
                return new Cocorra.BLL.Base.Response<string> { Succeeded = true, StatusCode = HttpStatusCode.OK };
            });

        var result = await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        var row = await _h.ReloadAsync(user.Id);
        Assert.Equal(UserStatus.Banned, row.Status);
        Assert.Equal(user.Email, row.Email);
        Assert.True(await _h.NewContext().FriendRequests.AnyAsync(f => f.SenderId == user.Id));
        _h.UploadVoice.Verify(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>()), Times.Never);
        _h.UploadImage.Verify(i => i.DeleteImage(It.IsAny<string?>()), Times.Never);
        _h.EmailService.VerifyNoOtherCalls();
        _h.Terminator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeleteOwnAccount_EndsEveryOpenHostedRoomAndNoOtherRoom()
    {
        var otherHost = await _h.CreateUserAsync("otherhost");
        var user = await _h.CreateUserAsync("multihost");
        var live = Guid.NewGuid();
        var scheduled = Guid.NewGuid();
        var ended = Guid.NewGuid();
        var someoneElses = Guid.NewGuid();
        await using (var db = _h.NewContext())
        {
            Room RoomOf(Guid id, Guid hostId, RoomStatus status) => new() { Id = id, HostId = hostId, RoomTitle = status.ToString(), Status = status, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth };
            db.Rooms.AddRange(
                RoomOf(live, user.Id, RoomStatus.Live),
                RoomOf(scheduled, user.Id, RoomStatus.Scheduled),
                RoomOf(ended, user.Id, RoomStatus.Ended),
                RoomOf(someoneElses, otherHost.Id, RoomStatus.Live));
            await db.SaveChangesAsync();
        }

        await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        _h.RoomService.Verify(r => r.EndRoomAsync(live, user.Id, RoomEndReasons.HostAccountDeleted), Times.Once);
        _h.RoomService.Verify(r => r.EndRoomAsync(scheduled, user.Id, RoomEndReasons.HostAccountDeleted), Times.Once);
        _h.RoomService.Verify(r => r.EndRoomAsync(ended, It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        _h.RoomService.Verify(r => r.EndRoomAsync(someoneElses, It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        Assert.True(await _h.NewContext().Rooms.AnyAsync(r => r.Id == ended));
    }

    [Fact]
    public async Task DeleteOwnAccount_LiveRoomTeardownThrows_AccountStillDeleted()
    {
        var host = await _h.CreateUserAsync("host");
        var user = await _h.CreateUserAsync("roomer");
        var hostedLive = Guid.NewGuid();
        var joinedLive = Guid.NewGuid();
        await using (var db = _h.NewContext())
        {
            db.Rooms.Add(new Room { Id = hostedLive, HostId = user.Id, RoomTitle = "mine", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth });
            db.Rooms.Add(new Room { Id = joinedLive, HostId = host.Id, RoomTitle = "theirs", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth });
            db.RoomParticipants.Add(new RoomParticipant { RoomId = joinedLive, UserId = user.Id, Status = ParticipantStatus.Active, JoinedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        _h.RoomService.Setup(r => r.EndRoomAsync(hostedLive, user.Id, It.IsAny<string>())).ThrowsAsync(new HttpRequestException("LiveKit down"));
        _h.RoomService.Setup(r => r.LeaveRoomCleanupAsync(joinedLive, user.Id)).ThrowsAsync(new HttpRequestException("LiveKit down"));

        var result = await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(UserStatus.Deleted, (await _h.ReloadAsync(user.Id)).Status);
        _h.RoomService.Verify(r => r.EndRoomAsync(hostedLive, user.Id, RoomEndReasons.HostAccountDeleted), Times.Once);
        _h.RoomService.Verify(r => r.LeaveRoomCleanupAsync(joinedLive, user.Id), Times.Once);
    }

    [Fact]
    public async Task DeleteOwnAccount_AssetStorageAndEmailQueueFail_DeletionStillSucceeds()
    {
        var user = await _h.CreateUserAsync("storage");
        _h.UploadVoice.Setup(v => v.DeleteVoiceAsync(It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string>())).ThrowsAsync(new IOException("MinIO down"));
        _h.UploadImage.Setup(i => i.DeleteImage(It.IsAny<string?>())).Throws(new IOException("MinIO down"));
        var fullQueue = new Mock<IEmailQueue>();
        fullQueue.Setup(q => q.TryEnqueue(It.IsAny<Func<IServiceProvider, CancellationToken, Task>>(), It.IsAny<string>())).Returns(false);

        var result = await _h.CreateDeletionService(fullQueue.Object).DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(UserStatus.Deleted, (await _h.ReloadAsync(user.Id)).Status);
        _h.UploadImage.Verify(i => i.DeleteImage("profiles/storage.jpg"), Times.Once);
        fullQueue.Verify(q => q.TryEnqueue(It.IsAny<Func<IServiceProvider, CancellationToken, Task>>(), It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task DeleteOwnAccount_SmtpThrows_DeletionStillSucceeds()
    {
        var user = await _h.CreateUserAsync("smtp");
        _h.EmailService
            .Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SMTP down"));

        var result = await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(UserStatus.Deleted, (await _h.ReloadAsync(user.Id)).Status);
    }

    [Fact]
    public async Task DeleteOwnAccount_RemovesPrivateRecordsButKeepsSharedHistory()
    {
        var other = await _h.CreateUserAsync("other");
        var user = await _h.CreateUserAsync("history");
        await using (var db = _h.NewContext())
        {
            db.Messages.Add(new Message { SenderId = other.Id, ReceiverId = user.Id, Content = "kept" });
            db.FriendRequests.Add(new FriendRequest { SenderId = other.Id, ReceiverId = user.Id, Status = FriendRequestStatus.Pending });
            db.UserBlocks.Add(new UserBlock { BlockerId = other.Id, BlockedId = user.Id });
            db.BlockedDevices.Add(new BlockedDevices { ApplicationUserId = user.Id, DeviceId = "registry", IsBlocked = false });
            await db.SaveChangesAsync();
        }

        await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        await using var after = _h.NewContext();
        Assert.True(await after.Messages.AnyAsync(m => m.ReceiverId == user.Id));
        Assert.False(await after.FriendRequests.AnyAsync(f => f.ReceiverId == user.Id));
        Assert.False(await after.UserBlocks.AnyAsync(b => b.BlockedId == user.Id));
        Assert.False(await after.BlockedDevices.AnyAsync(d => d.ApplicationUserId == user.Id));
    }

    [Fact]
    public async Task DeleteOwnAccount_FreesTheEmailForAGenuineNewRegistration()
    {
        var user = await _h.CreateUserAsync("reuse");
        await _h.CreateDeletionService().DeleteOwnAccountAsync(user.Id);

        var fresh = new ApplicationUser { UserName = user.Email, Email = user.Email, FirstName = "New", LastName = "Person" };
        var created = await _h.NewUserManager().CreateAsync(fresh, SqliteIdentityHarness.Password);

        Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(e => e.Description)));
        Assert.NotEqual(user.Id, fresh.Id);
        Assert.Equal(UserStatus.Deleted, (await _h.ReloadAsync(user.Id)).Status);
    }

    [Fact]
    public async Task DeleteOwnAccount_WithRealRoomServiceAndRealTerminator_RemovesFromLiveKitForEveryJoinedRoomAndAbortsConnections()
    {
        var host = await _h.CreateUserAsync("realhost");
        var user = await _h.CreateUserAsync("realroomer");
        var joinedLive1 = Guid.NewGuid();
        var joinedLive2 = Guid.NewGuid();
        var leftLive = Guid.NewGuid();
        var endedRoom = Guid.NewGuid();

        await using (var db = _h.NewContext())
        {
            db.Rooms.AddRange(
                new Room { Id = joinedLive1, HostId = host.Id, RoomTitle = "live-1", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth },
                new Room { Id = joinedLive2, HostId = host.Id, RoomTitle = "live-2", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth },
                new Room { Id = leftLive, HostId = host.Id, RoomTitle = "left-live", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth },
                new Room { Id = endedRoom, HostId = host.Id, RoomTitle = "ended", Status = RoomStatus.Ended, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth });
            db.RoomParticipants.AddRange(
                new RoomParticipant { RoomId = joinedLive1, UserId = user.Id, Status = ParticipantStatus.Active, IsOnStage = true, JoinedAt = DateTime.UtcNow },
                new RoomParticipant { RoomId = joinedLive2, UserId = user.Id, Status = ParticipantStatus.Active, JoinedAt = DateTime.UtcNow },
                new RoomParticipant { RoomId = leftLive, UserId = user.Id, Status = ParticipantStatus.Left, JoinedAt = DateTime.UtcNow },
                new RoomParticipant { RoomId = endedRoom, UserId = user.Id, Status = ParticipantStatus.Active, JoinedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var realRoomService = new RoomService(
            new RoomRepository(_h.Context),
            Mock.Of<IMediator>(),
            Mock.Of<IUploadImage>(),
            _h.Configuration,
            Mock.Of<IPushNotificationService>(),
            _h.UserManager,
            _h.LiveKitService.Object,
            Options.Create(new LiveKitSettings { ServerUrl = "wss://lk.test", ApiKey = "k", ApiSecret = "s" }),
            _h.EventTracker.Object,
            NullLogger<RoomService>.Instance);

        var hubContextMock = new Mock<IHubContext<RoomHub>>();
        var clientsMock = new Mock<IHubClients>();
        var userProxyMock = new Mock<IClientProxy>();
        hubContextMock.Setup(h => h.Clients).Returns(clientsMock.Object);
        clientsMock.Setup(c => c.User(user.Id.ToString())).Returns(userProxyMock.Object);

        var revokerMock = new Mock<IStaffConnectionRevoker>();
        var realNotifier = new SignalRNotifier(hubContextMock.Object, revokerMock.Object, _h.Context, _h.LiveKitService.Object);
        var realTerminator = new SignalRSessionTerminator(realNotifier);

        var roomConn = new Mock<HubCallerContext>();
        roomConn.SetupGet(c => c.ConnectionId).Returns($"del-room-{Guid.NewGuid():N}");
        roomConn.SetupGet(c => c.UserIdentifier).Returns(user.Id.ToString());
        var chatConn = new Mock<HubCallerContext>();
        chatConn.SetupGet(c => c.ConnectionId).Returns($"del-chat-{Guid.NewGuid():N}");
        chatConn.SetupGet(c => c.UserIdentifier).Returns(user.Id.ToString());
        UserConnectionRegistry.Track(roomConn.Object);
        UserConnectionRegistry.Track(chatConn.Object);

        var service = _h.CreateDeletionService(roomService: realRoomService, sessionTerminator: realTerminator);

        var result = await service.DeleteOwnAccountAsync(user.Id);

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(UserStatus.Deleted, (await _h.ReloadAsync(user.Id)).Status);

        await using (var after = _h.NewContext())
        {
            Assert.Equal(ParticipantStatus.Left, (await after.RoomParticipants.AsNoTracking().SingleAsync(p => p.RoomId == joinedLive1 && p.UserId == user.Id)).Status);
            Assert.Equal(ParticipantStatus.Left, (await after.RoomParticipants.AsNoTracking().SingleAsync(p => p.RoomId == joinedLive2 && p.UserId == user.Id)).Status);
        }

        _h.LiveKitService.Verify(l => l.RemoveParticipantAsync(joinedLive1, user.Id), Times.Once);
        _h.LiveKitService.Verify(l => l.RemoveParticipantAsync(joinedLive2, user.Id), Times.Once);
        _h.LiveKitService.Verify(l => l.RemoveParticipantAsync(leftLive, user.Id), Times.Never);
        _h.LiveKitService.Verify(l => l.RemoveParticipantAsync(endedRoom, user.Id), Times.Never);
        userProxyMock.Verify(p => p.SendCoreAsync("ForceLogout", It.Is<object?[]>(a => a.Length == 1), default), Times.Once);
        roomConn.Verify(c => c.Abort(), Times.Once);
        chatConn.Verify(c => c.Abort(), Times.Once);
    }

    [Fact]
    public async Task DeleteOwnAccount_WhenLiveKitThrowsOrHangsOrCleanupFails_CompletesWithinTimeoutAndDeletesAccount()
    {
        var host = await _h.CreateUserAsync("host-timeout");
        var user = await _h.CreateUserAsync("user-timeout");
        var cleanupFailsRoom = Guid.NewGuid();
        var hangingRoom = Guid.NewGuid();
        var healthyRoom = Guid.NewGuid();

        await using (var db = _h.NewContext())
        {
            db.Rooms.AddRange(
                new Room { Id = cleanupFailsRoom, HostId = host.Id, RoomTitle = "r1", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth },
                new Room { Id = hangingRoom, HostId = host.Id, RoomTitle = "r2", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth },
                new Room { Id = healthyRoom, HostId = host.Id, RoomTitle = "r3", Status = RoomStatus.Live, StartDate = DateTime.UtcNow, Category = RoomCategory.MentalHealth });
            db.RoomParticipants.AddRange(
                new RoomParticipant { RoomId = cleanupFailsRoom, UserId = user.Id, Status = ParticipantStatus.Active, JoinedAt = DateTime.UtcNow },
                new RoomParticipant { RoomId = hangingRoom, UserId = user.Id, Status = ParticipantStatus.Active, JoinedAt = DateTime.UtcNow },
                new RoomParticipant { RoomId = healthyRoom, UserId = user.Id, Status = ParticipantStatus.Active, JoinedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        _h.RoomService.Setup(r => r.LeaveRoomCleanupAsync(cleanupFailsRoom, user.Id))
            .ThrowsAsync(new InvalidOperationException("DB cleanup error"));
        _h.LiveKitService.Setup(l => l.RemoveParticipantAsync(cleanupFailsRoom, user.Id))
            .ThrowsAsync(new HttpRequestException("LiveKit down"));

        var neverCompleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.LiveKitService.Setup(l => l.RemoveParticipantAsync(hangingRoom, user.Id))
            .Returns(neverCompleting.Task);
        _h.LiveKitService.Setup(l => l.RemoveParticipantAsync(healthyRoom, user.Id))
            .Returns(Task.CompletedTask);

        var service = _h.CreateDeletionService(
            timeProvider: TimeProvider.System,
            liveKitRemovalTimeout: TimeSpan.FromMilliseconds(50));

        var result = await service.DeleteOwnAccountAsync(user.Id).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal(UserStatus.Deleted, (await _h.ReloadAsync(user.Id)).Status);
        _h.LiveKitService.Verify(l => l.RemoveParticipantAsync(cleanupFailsRoom, user.Id), Times.Once);
        _h.LiveKitService.Verify(l => l.RemoveParticipantAsync(hangingRoom, user.Id), Times.Once);
        _h.LiveKitService.Verify(l => l.RemoveParticipantAsync(healthyRoom, user.Id), Times.Once);
    }
}
