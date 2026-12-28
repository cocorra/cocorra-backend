using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.FriendService;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.DAL.DTOS.FriendDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class FriendServiceTests
{
    private readonly Mock<IFriendRepository> _friendRepoMock = new();
    private readonly Mock<INotificationRepository> _notificationRepoMock = new();
    private readonly Mock<UserManager<ApplicationUser>> _userManagerMock = TestIdentityHelper.CreateMockUserManager();
    private readonly Mock<IPushNotificationService> _pushServiceMock = new();
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly CapturingLogger<FriendService> _logger = new();
    private int _commitCount;
    private readonly FriendService _service;

    public FriendServiceTests()
    {
        _friendRepoMock
            .Setup(r => r.ExecuteInTransactionAsync(It.IsAny<Func<Task<(bool Commit, It.IsAnyType Result)>>>()))
            .Returns(new InvocationFunc(invocation => ExecuteTransactionStubAsync(invocation)));
        _service = new FriendService(
            _friendRepoMock.Object,
            _notificationRepoMock.Object,
            _userManagerMock.Object,
            _pushServiceMock.Object,
            _eventTrackerMock.Object,
            _logger
        );
    }

    private object ExecuteTransactionStubAsync(IInvocation invocation)
    {
        var resultType = invocation.Method.GetGenericArguments()[0];
        var helper = typeof(FriendServiceTests)
            .GetMethod(nameof(InvokeTransactionWorkAsync), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .MakeGenericMethod(resultType);
        return helper.Invoke(this, new[] { invocation.Arguments[0] })!;
    }

    private async Task<T> InvokeTransactionWorkAsync<T>(Func<Task<(bool Commit, T Result)>> work)
    {
        var (commit, result) = await work();
        if (commit)
            _commitCount++;
        return result;
    }

    [Fact]
    public async Task SearchUserByIdAsync_TargetNotFound_ReturnsNotFound()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync((ApplicationUser?)null);

        var result = await _service.SearchUserByIdAsync(currentUserId, targetUserId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Equal("User not found.", result.Message);
    }

    [Theory]
    [InlineData(FriendRequestStatus.Accepted, "Friends")]
    [InlineData(FriendRequestStatus.Pending, "RequestSent")]
    public async Task SearchUserByIdAsync_TargetFound_ReturnsCorrectStatus(FriendRequestStatus status, string expectedStatus)
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var targetUser = new ApplicationUser
        {
            Id = targetUserId,
            FirstName = "Alice",
            LastName = "Smith",
            Email = "alice@cocorra.com",
            ProfilePicturePath = "pic.jpg"
        };
        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync(targetUser);

        var request = new FriendRequest
        {
            SenderId = currentUserId,
            ReceiverId = targetUserId,
            Status = status
        };
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, targetUserId))
            .ReturnsAsync(request);

        var result = await _service.SearchUserByIdAsync(currentUserId, targetUserId);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.Data);
        Assert.Equal(expectedStatus, result.Data.FriendshipStatus);
        Assert.Equal("Alice Smith", result.Data.FullName);
    }

    [Fact]
    public async Task SendFriendRequestAsync_SelfRequest_ReturnsBadRequest()
    {
        var userId = Guid.NewGuid();
        var result = await _service.SendFriendRequestAsync(userId, userId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("You cannot send a friend request to yourself.", result.Message);
    }

    [Fact]
    public async Task SendFriendRequestAsync_TargetNotFound_ReturnsNotFound()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync((ApplicationUser?)null);

        var result = await _service.SendFriendRequestAsync(currentUserId, targetUserId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
    }

    [Fact]
    public async Task SendFriendRequestAsync_AlreadyFriends_ReturnsBadRequest()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = targetUserId });

        var existing = new FriendRequest
        {
            SenderId = currentUserId,
            ReceiverId = targetUserId,
            Status = FriendRequestStatus.Accepted
        };
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, targetUserId))
            .ReturnsAsync(existing);

        var result = await _service.SendFriendRequestAsync(currentUserId, targetUserId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("You are already friends.", result.Message);
    }

    [Fact]
    public async Task SendFriendRequestAsync_ValidRequest_SendsNotificationAndTracksEvent()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var currentUser = new ApplicationUser { Id = currentUserId, FirstName = "Sender", LastName = "User" };
        var targetUser = new ApplicationUser { Id = targetUserId, FcmToken = "target_token" };

        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString())).ReturnsAsync(targetUser);
        _userManagerMock.Setup(m => m.FindByIdAsync(currentUserId.ToString())).ReturnsAsync(currentUser);
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, targetUserId))
            .ReturnsAsync((FriendRequest?)null);

        var result = await _service.SendFriendRequestAsync(currentUserId, targetUserId);

        Assert.True(result.Succeeded);
        Assert.Equal("Friend request sent successfully.", result.Data);

        _friendRepoMock.Verify(r => r.AddAsync(It.Is<FriendRequest>(f =>
            f.SenderId == currentUserId &&
            f.ReceiverId == targetUserId &&
            f.Status == FriendRequestStatus.Pending)), Times.Once);

        _notificationRepoMock.Verify(n => n.AddAsync(It.Is<Notification>(notif =>
            notif.UserId == targetUserId &&
            notif.Type == NotificationType.FriendRequest)), Times.Once);

        _pushServiceMock.Verify(p => p.SendPushNotificationAsync(
            "target_token",
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<System.Collections.Generic.Dictionary<string, string>>()
        ), Times.Once);

        _eventTrackerMock.Verify(t => t.Track(
            EventTypes.FriendRequestSent,
            currentUserId,
            It.IsAny<object>()), Times.Once);

        Assert.Equal(1, _commitCount);
    }

    [Fact]
    public async Task RespondToFriendRequestAsync_NoPendingRequest_ReturnsBadRequest()
    {
        var currentUserId = Guid.NewGuid();
        var senderId = Guid.NewGuid();
        _friendRepoMock.Setup(r => r.GetPendingRequestAsync(senderId, currentUserId))
            .ReturnsAsync((FriendRequest?)null);

        var result = await _service.RespondToFriendRequestAsync(currentUserId, senderId, accept: true);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task RespondToFriendRequestAsync_AcceptRequest_UpdatesStatusAndNotifiesSender()
    {
        var currentUserId = Guid.NewGuid();
        var senderId = Guid.NewGuid();
        var request = new FriendRequest
        {
            SenderId = senderId,
            ReceiverId = currentUserId,
            Status = FriendRequestStatus.Pending
        };
        var currentUser = new ApplicationUser { Id = currentUserId, FirstName = "Acceptor" };
        var senderUser = new ApplicationUser { Id = senderId, FcmToken = "sender_fcm" };

        _friendRepoMock.Setup(r => r.GetPendingRequestAsync(senderId, currentUserId))
            .ReturnsAsync(request);
        _userManagerMock.Setup(m => m.FindByIdAsync(currentUserId.ToString())).ReturnsAsync(currentUser);
        _userManagerMock.Setup(m => m.FindByIdAsync(senderId.ToString())).ReturnsAsync(senderUser);

        var result = await _service.RespondToFriendRequestAsync(currentUserId, senderId, accept: true);

        Assert.True(result.Succeeded);
        Assert.Equal("Friend request accepted.", result.Data);
        Assert.Equal(FriendRequestStatus.Accepted, request.Status);

        _friendRepoMock.Verify(r => r.UpdateAsync(request), Times.Once);
        _notificationRepoMock.Verify(n => n.AddAsync(It.Is<Notification>(notif =>
            notif.UserId == senderId &&
            notif.Type == NotificationType.FriendAccept)), Times.Once);

        _eventTrackerMock.Verify(t => t.Track(
            EventTypes.FriendRequestAccepted,
            currentUserId,
            It.IsAny<object>()), Times.Once);

        Assert.Equal(1, _commitCount);
    }

    [Fact]
    public async Task RespondToFriendRequestAsync_DeclineRequest_UpdatesToRejected()
    {
        var currentUserId = Guid.NewGuid();
        var senderId = Guid.NewGuid();
        var request = new FriendRequest
        {
            SenderId = senderId,
            ReceiverId = currentUserId,
            Status = FriendRequestStatus.Pending
        };

        _friendRepoMock.Setup(r => r.GetPendingRequestAsync(senderId, currentUserId))
            .ReturnsAsync(request);

        var result = await _service.RespondToFriendRequestAsync(currentUserId, senderId, accept: false);

        Assert.True(result.Succeeded);
        Assert.Equal("Friend request rejected.", result.Data);
        Assert.Equal(FriendRequestStatus.Rejected, request.Status);
        _friendRepoMock.Verify(r => r.UpdateAsync(request), Times.Once);
        Assert.Equal(1, _commitCount);
    }

    [Fact]
    public async Task RemoveFriendOrCancelRequestAsync_NotFound_ReturnsBadRequest()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, targetUserId))
            .ReturnsAsync((FriendRequest?)null);

        var result = await _service.RemoveFriendOrCancelRequestAsync(currentUserId, targetUserId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task RemoveFriendOrCancelRequestAsync_ValidRelation_DeletesRelation()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var relation = new FriendRequest
        {
            SenderId = currentUserId,
            ReceiverId = targetUserId,
            Status = FriendRequestStatus.Accepted
        };
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, targetUserId))
            .ReturnsAsync(relation);

        var result = await _service.RemoveFriendOrCancelRequestAsync(currentUserId, targetUserId);

        Assert.True(result.Succeeded);
        Assert.Equal("Action completed successfully.", result.Data);
        _friendRepoMock.Verify(r => r.DeleteAsync(relation), Times.Once);
    }

    [Fact]
    public async Task SendFriendRequestAsync_SaveThrowsDbUpdateException_ReturnsInProgressMessageLogsWarningAndSendsNothing()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var dbException = new DbUpdateException("Duplicate pending request");

        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = targetUserId, FcmToken = "target_token" });
        _userManagerMock.Setup(m => m.FindByIdAsync(currentUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = currentUserId, FirstName = "Sender" });
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, targetUserId))
            .ReturnsAsync((FriendRequest?)null);
        _friendRepoMock.Setup(r => r.AddAsync(It.IsAny<FriendRequest>()))
            .ThrowsAsync(dbException);

        var result = await _service.SendFriendRequestAsync(currentUserId, targetUserId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("A request is already in progress.", result.Message);
        Assert.Equal(0, _commitCount);

        var warning = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Same(dbException, warning.Exception);
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Error);

        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
        _eventTrackerMock.Verify(
            t => t.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()),
            Times.Never);
        _notificationRepoMock.Verify(n => n.AddAsync(It.IsAny<Notification>()), Times.Never);
    }

    [Fact]
    public async Task SendFriendRequestAsync_SaveThrowsUnexpectedException_ReturnsInternalErrorLogsErrorAndSendsNothing()
    {
        var currentUserId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var unexpected = new InvalidOperationException("Database unavailable");

        _userManagerMock.Setup(m => m.FindByIdAsync(targetUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = targetUserId, FcmToken = "target_token" });
        _userManagerMock.Setup(m => m.FindByIdAsync(currentUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = currentUserId, FirstName = "Sender" });
        _friendRepoMock.Setup(r => r.GetFriendshipRelationAsync(currentUserId, targetUserId))
            .ReturnsAsync((FriendRequest?)null);
        _friendRepoMock.Setup(r => r.AddAsync(It.IsAny<FriendRequest>()))
            .ThrowsAsync(unexpected);

        var result = await _service.SendFriendRequestAsync(currentUserId, targetUserId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("An internal error occurred while processing the request.", result.Message);
        Assert.Equal(0, _commitCount);

        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Same(unexpected, error.Exception);
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Warning);

        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
        _eventTrackerMock.Verify(
            t => t.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()),
            Times.Never);
        _notificationRepoMock.Verify(n => n.AddAsync(It.IsAny<Notification>()), Times.Never);
    }

    [Fact]
    public async Task RespondToFriendRequestAsync_SaveThrowsUnexpectedException_ReturnsFailureMessageLogsErrorAndSendsNothing()
    {
        var currentUserId = Guid.NewGuid();
        var senderId = Guid.NewGuid();
        var request = new FriendRequest
        {
            SenderId = senderId,
            ReceiverId = currentUserId,
            Status = FriendRequestStatus.Pending
        };
        var unexpected = new InvalidOperationException("Database unavailable");

        _friendRepoMock.Setup(r => r.GetPendingRequestAsync(senderId, currentUserId))
            .ReturnsAsync(request);
        _userManagerMock.Setup(m => m.FindByIdAsync(currentUserId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = currentUserId, FirstName = "Acceptor" });
        _userManagerMock.Setup(m => m.FindByIdAsync(senderId.ToString()))
            .ReturnsAsync(new ApplicationUser { Id = senderId, FcmToken = "sender_fcm" });
        _friendRepoMock.Setup(r => r.UpdateAsync(request))
            .ThrowsAsync(unexpected);

        var result = await _service.RespondToFriendRequestAsync(currentUserId, senderId, accept: true);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("Failed to respond to friend request.", result.Message);
        Assert.Equal(0, _commitCount);

        var error = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Same(unexpected, error.Exception);
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Warning);

        _pushServiceMock.Verify(
            p => p.SendPushNotificationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
        _eventTrackerMock.Verify(
            t => t.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()),
            Times.Never);
        _notificationRepoMock.Verify(n => n.AddAsync(It.IsAny<Notification>()), Times.Never);
    }

    private sealed record CapturedLogEntry(LogLevel Level, Exception? Exception, string Message);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<CapturedLogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new CapturedLogEntry(logLevel, exception, formatter(state, exception)));
        }
    }
}
