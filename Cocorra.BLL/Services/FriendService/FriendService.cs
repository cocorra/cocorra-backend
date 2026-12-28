using Cocorra.BLL.Services.NotificationService; 
using Cocorra.DAL.DTOS.FriendDto;
using Cocorra.DAL.DTOS.NotificationDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.BLL.Base;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.BLL.Services.EventTracking;

using Microsoft.Extensions.Logging;

namespace Cocorra.BLL.Services.FriendService
{
    public class FriendService : ResponseHandler, IFriendService 
    {
        private readonly IFriendRepository _friendRepo;
        private readonly INotificationRepository _notificationRepo;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IPushNotificationService _pushService; 
        private readonly IEventTracker _eventTracker;
        private readonly ILogger<FriendService> _logger;

        public FriendService(
            IFriendRepository friendRepo,
            INotificationRepository notificationRepo,
            UserManager<ApplicationUser> userManager,
            IPushNotificationService pushService,
            IEventTracker eventTracker,
            ILogger<FriendService> logger)
        {
            _friendRepo = friendRepo;
            _notificationRepo = notificationRepo;
            _userManager = userManager;
            _pushService = pushService;
            _eventTracker = eventTracker;
            _logger = logger;
        }

        public async Task<Response<UserSearchDto>> SearchUserByIdAsync(Guid currentUserId, Guid targetUserId)
        {
            var targetUser = await _userManager.FindByIdAsync(targetUserId.ToString());
            if (targetUser == null) return NotFound<UserSearchDto>("User not found.");

            var friendRequest = await _friendRepo.GetFriendshipRelationAsync(currentUserId, targetUserId);

            string status = "None";
            if (friendRequest != null)
            {
                if (friendRequest.Status == FriendRequestStatus.Accepted) status = "Friends";
                else if (friendRequest.Status == FriendRequestStatus.Pending)
                {
                    status = friendRequest.SenderId == currentUserId ? "RequestSent" : "RequestReceived";
                }
            }

            var dto = new UserSearchDto
            {
                Id = targetUser.Id,
                FullName = $"{targetUser.FirstName} {targetUser.LastName}",
                FriendshipStatus = status
            };

            return Success(dto);
        }

        public async Task<Response<string>> SendFriendRequestAsync(Guid currentUserId, Guid targetUserId)
        {
            if (currentUserId == targetUserId)
                return BadRequest<string>("You cannot send a friend request to yourself.");

            var targetUser = await _userManager.FindByIdAsync(targetUserId.ToString());
            if (targetUser == null || targetUser.Status == UserStatus.Deleted) return NotFound<string>("Target user not found.");

            var currentUser = await _userManager.FindByIdAsync(currentUserId.ToString());

            try
            {
                var outcome = await _friendRepo.ExecuteInTransactionAsync(async () =>
                {
                    var existingRequest = await _friendRepo.GetFriendshipRelationAsync(currentUserId, targetUserId);

                    if (existingRequest != null)
                    {
                        if (existingRequest.Status == FriendRequestStatus.Pending)
                            return (false, (Response: BadRequest<string>("A friend request is already pending between you two."), NotificationText: (NotificationText?)null));
                        if (existingRequest.Status == FriendRequestStatus.Accepted)
                            return (false, (Response: BadRequest<string>("You are already friends."), NotificationText: (NotificationText?)null));
                    }

                    FriendRequest request;

                    if (existingRequest != null && existingRequest.Status == FriendRequestStatus.Rejected)
                    {
                        existingRequest.SenderId = currentUserId;
                        existingRequest.ReceiverId = targetUserId;
                        existingRequest.Status = FriendRequestStatus.Pending;
                        existingRequest.CreatedAt = DateTime.UtcNow;
                        await _friendRepo.UpdateAsync(existingRequest);
                        request = existingRequest;
                    }
                    else
                    {
                        request = new FriendRequest
                        {
                            SenderId = currentUserId,
                            ReceiverId = targetUserId,
                            Status = FriendRequestStatus.Pending,
                            CreatedAt = DateTime.UtcNow
                        };
                        await _friendRepo.AddAsync(request);
                    }

                    var notificationText = NotificationTexts.FriendRequest(targetUser.PreferredLanguage, currentUser?.FirstName);
                    var notification = new Notification
                    {
                        UserId = targetUserId,
                        Title = notificationText.Title,
                        Message = notificationText.Body,
                        Type = NotificationType.FriendRequest,
                        ReferenceId = request.Id,
                        CreatedAt = DateTime.UtcNow,
                        IsRead = false
                    };
                    await _notificationRepo.AddAsync(notification);

                    return (true, (Response: Success("Friend request sent successfully."), NotificationText: (NotificationText?)notificationText));
                });

                if (!outcome.Response.Succeeded)
                    return outcome.Response;

                // AN-030: without an origin, friend requests cannot be attributed to the
                // surface that produced them, so there is no way to tell whether rooms actually
                // generate social connection or people just browse the friend list.
                _eventTracker.Track(EventTypes.FriendRequestSent, currentUserId, new
                {
                    targetUserId,
                    origin = "friend_list"
                });

                try
                {
                    if (!string.IsNullOrEmpty(targetUser.FcmToken))
                        await _pushService.SendPushNotificationAsync(targetUser.FcmToken, outcome.NotificationText!.Title, outcome.NotificationText.Body, new Dictionary<string, string> { { "type", "general" } });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "FCM push notification failed for friend request. SenderId: {SenderId}, TargetUserId: {TargetUserId}", currentUserId, targetUserId);
                }

                return outcome.Response;
            }
            catch (DbUpdateException ex)
            {
                _logger.LogWarning(ex, "Friend request could not be saved. SenderId: {SenderId}, TargetUserId: {TargetUserId}", currentUserId, targetUserId);
                return BadRequest<string>("A request is already in progress.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Friend request failed. SenderId: {SenderId}, TargetUserId: {TargetUserId}", currentUserId, targetUserId);
                return BadRequest<string>("An internal error occurred while processing the request.");
            }
        }

        public async Task<Response<string>> RespondToFriendRequestAsync(Guid currentUserId, Guid senderId, bool accept)
        {
            try
            {
                var outcome = await _friendRepo.ExecuteInTransactionAsync(async () =>
                {
                    var request = await _friendRepo.GetPendingRequestAsync(senderId, currentUserId);

                    if (request == null)
                        return (false, (Response: BadRequest<string>("Friend request not found or already processed."), RequestCreatedAt: default(DateTime), SenderFcmToken: (string?)null, NotificationText: (NotificationText?)null));

                    request.Status = accept ? FriendRequestStatus.Accepted : FriendRequestStatus.Rejected;
                    await _friendRepo.UpdateAsync(request);

                    string? senderFcmToken = null;
                    NotificationText? notificationText = null;
                    if (accept)
                    {
                        var currentUser = await _userManager.FindByIdAsync(currentUserId.ToString());
                        var senderUser = await _userManager.FindByIdAsync(senderId.ToString());
                        senderFcmToken = senderUser?.FcmToken;
                        notificationText = NotificationTexts.FriendAccepted(senderUser?.PreferredLanguage, currentUser?.FirstName);

                        var notification = new Notification
                        {
                            UserId = senderId,
                            Title = notificationText.Title,
                            Message = notificationText.Body,
                            Type = NotificationType.FriendAccept,
                            ReferenceId = request.Id,
                            CreatedAt = DateTime.UtcNow,
                            IsRead = false
                        };
                        await _notificationRepo.AddAsync(notification);
                    }

                    return (true, (Response: Success(accept ? "Friend request accepted." : "Friend request rejected."), RequestCreatedAt: request.CreatedAt, SenderFcmToken: senderFcmToken, NotificationText: notificationText));
                });

                if (!outcome.Response.Succeeded)
                    return outcome.Response;

                if (accept)
                {
                    // Reciprocity before volume: an accepted request is the connection, a sent
                    // one is only an attempt. hoursToAccept exposes the deliberation gap.
                    _eventTracker.Track(EventTypes.FriendRequestAccepted, currentUserId, new
                    {
                        senderId,
                        hoursToAccept = Math.Round((DateTime.UtcNow - outcome.RequestCreatedAt).TotalHours, 2)
                    });

                    try
                    {
                        if (!string.IsNullOrEmpty(outcome.SenderFcmToken))
                            await _pushService.SendPushNotificationAsync(outcome.SenderFcmToken, outcome.NotificationText!.Title, outcome.NotificationText.Body, new Dictionary<string, string> { { "type", "general" } });
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "FCM push notification failed for accepted friend request. SenderId: {SenderId}, CurrentUserId: {CurrentUserId}", senderId, currentUserId);
                    }
                }

                return outcome.Response;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Responding to a friend request failed. SenderId: {SenderId}, CurrentUserId: {CurrentUserId}", senderId, currentUserId);
                return BadRequest<string>("Failed to respond to friend request.");
            }
        }

        public async Task<Response<string>> RemoveFriendOrCancelRequestAsync(Guid currentUserId, Guid targetUserId)
        {
            var existingRequest = await _friendRepo.GetFriendshipRelationAsync(currentUserId, targetUserId);

            if (existingRequest == null)
                return BadRequest<string>("No friendship or pending request found between you two.");

            if (existingRequest.Status == FriendRequestStatus.Pending)
            {
                var relatedNotification = await _notificationRepo.GetTableAsTracking()
                    .FirstOrDefaultAsync(n => n.ReferenceId == existingRequest.Id && n.Type == NotificationType.FriendRequest);

                if (relatedNotification != null)
                {
                    await _notificationRepo.DeleteAsync(relatedNotification);
                }
            }
            await _friendRepo.DeleteAsync(existingRequest);

            return Success("Action completed successfully.");
        }
    }
}