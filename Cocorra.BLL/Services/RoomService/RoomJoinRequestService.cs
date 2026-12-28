using Cocorra.BLL.Base;
using Cocorra.BLL.Events;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cocorra.BLL.Services.RoomService;

public class RoomJoinRequestService : PrivateRoomServiceBase, IRoomJoinRequestService
{
    private readonly IRoomRepository _roomRepo;
    private readonly IRoomService _roomService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IPushNotificationService _pushService;
    private readonly IMediator _mediator;
    private readonly IAuditLogService _auditLog;
    private readonly IEventTracker _eventTracker;
    private readonly string _mediaBaseUrl;

    public RoomJoinRequestService(
        IRoomRepository roomRepo,
        IRoomService roomService,
        UserManager<ApplicationUser> userManager,
        IPushNotificationService pushService,
        IMediator mediator,
        IAuditLogService auditLog,
        IEventTracker eventTracker,
        IConfiguration configuration)
    {
        _roomRepo = roomRepo;
        _roomService = roomService;
        _userManager = userManager;
        _pushService = pushService;
        _mediator = mediator;
        _auditLog = auditLog;
        _eventTracker = eventTracker;
        _mediaBaseUrl = configuration["AppSettings:BaseUrl"]?.TrimEnd('/') ?? "";
    }

    public async Task<Response<JoinRoomResultDto>> RequestJoinAsync(Guid roomId, Guid userId, string? inviteToken)
    {
        var isPrivate = await _roomRepo.GetTableNoTracking()
            .Where(r => r.Id == roomId)
            .Select(r => (bool?)r.IsPrivate)
            .FirstOrDefaultAsync();

        if (isPrivate == null)
            return NotFound<JoinRoomResultDto>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);
        if (isPrivate == false)
            return BadRequest<JoinRoomResultDto>("This room is public. Join it directly.");

        return await _roomService.JoinRoomAsync(roomId, userId, inviteToken);
    }

    public async Task<Response<IReadOnlyList<RoomJoinRequestDto>>> GetPendingRequestsAsync(Guid roomId, Guid callerId, bool callerIsAdmin)
    {
        var room = await FindRoomAsync(roomId);
        var refusal = RefuseUnlessManageable<IReadOnlyList<RoomJoinRequestDto>>(room, callerId, callerIsAdmin);
        if (refusal != null) return refusal;

        var participants = await _roomRepo.GetRoomParticipantsAsync(roomId);
        var pending = participants
            .Where(p => p.Status == ParticipantStatus.PendingApproval)
            .OrderBy(p => p.JoinedAt)
            .Select(p => new RoomJoinRequestDto
            {
                UserId = p.UserId,
                Name = RoomPresentation.ResolveFullName(p.User, fallback: "User"),
                ProfilePicture = RoomPresentation.BuildMediaUrl(_mediaBaseUrl, p.User?.ProfilePicturePath),
                RequestedAt = p.JoinedAt
            })
            .ToList();

        return Success<IReadOnlyList<RoomJoinRequestDto>>(pending);
    }

    public async Task<Response<JoinRequestStatusDto>> RespondAsync(Guid roomId, Guid targetUserId, bool approve, Guid callerId, bool callerIsAdmin)
    {
        var room = await FindRoomAsync(roomId);
        var refusal = RefuseUnlessManageable<JoinRequestStatusDto>(room, callerId, callerIsAdmin)
                      ?? RefuseUnlessLive<JoinRequestStatusDto>(room!);
        if (refusal != null) return refusal;

        var decided = approve
            ? await TryAdmitAsync(room!, targetUserId, callerId)
            : await TryDeclineAsync(room!, targetUserId, callerId);

        if (!decided)
            return Conflict<JoinRequestStatusDto>("This join request was already handled or withdrawn.").WithErrorCode(ErrorCodes.JoinRequestNotFound);

        return Success(new JoinRequestStatusDto
        {
            RoomId = room!.Id,
            UserId = targetUserId,
            Status = approve ? JoinRequestStatus.Approved : JoinRequestStatus.Rejected,
            IsPrivate = room.IsPrivate,
            RequireHostApproval = room.RequireHostApproval
        }, message: approve ? "Join request approved." : "Join request declined.");
    }

    public async Task<Response<AdmittedJoinRequestsDto>> ApproveAllAsync(Guid roomId, Guid callerId, bool callerIsAdmin)
    {
        var room = await FindRoomAsync(roomId);
        var refusal = RefuseUnlessManageable<AdmittedJoinRequestsDto>(room, callerId, callerIsAdmin)
                      ?? RefuseUnlessLive<AdmittedJoinRequestsDto>(room!);
        if (refusal != null) return refusal;

        var admitted = await AdmitEveryoneWaitingAsync(room!, callerId);
        return Success(new AdmittedJoinRequestsDto
        {
            RoomId = room!.Id,
            RequireHostApproval = room.RequireHostApproval,
            AdmittedUserIds = admitted
        }, message: $"{admitted.Count} join request(s) approved.");
    }

    public async Task<Response<JoinRequestStatusDto>> GetMyJoinStatusAsync(Guid roomId, Guid userId)
    {
        var room = await FindRoomAsync(roomId);
        if (room == null)
            return NotFound<JoinRequestStatusDto>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);

        var participant = await _roomRepo.GetTableNoTracking()
            .SelectMany(r => r.Participants)
            .Where(p => p.RoomId == roomId && p.UserId == userId)
            .Select(p => (ParticipantStatus?)p.Status)
            .FirstOrDefaultAsync();

        return Success(new JoinRequestStatusDto
        {
            RoomId = room.Id,
            UserId = userId,
            Status = room.HostId == userId ? JoinRequestStatus.Approved : ToJoinRequestStatus(participant),
            IsPrivate = room.IsPrivate,
            RequireHostApproval = room.RequireHostApproval
        });
    }

    public async Task<Response<AdmittedJoinRequestsDto>> SetHostApprovalAsync(Guid roomId, bool requireHostApproval, Guid callerId, bool callerIsAdmin)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);
        var refusal = RefuseUnlessManageable<AdmittedJoinRequestsDto>(room, callerId, callerIsAdmin);
        if (refusal != null) return refusal;

        if (room!.Status is RoomStatus.Ended or RoomStatus.Cancelled)
            return BadRequest<AdmittedJoinRequestsDto>("This room is no longer available.").WithErrorCode(ErrorCodes.RoomEnded);

        IReadOnlyList<Guid> admitted = Array.Empty<Guid>();
        if (room.RequireHostApproval != requireHostApproval)
        {
            var previous = room.RequireHostApproval;
            room.RequireHostApproval = requireHostApproval;
            await _roomRepo.UpdateAsync(room);

            await _auditLog.RecordAsync(new AuditEntry(
                AuditActions.RoomHostApprovalChanged,
                callerId,
                null,
                room.RoomTitle,
                new { title = room.RoomTitle, isPrivate = true, requireHostApproval })
            {
                Category = AuditCategories.Room,
                EntityType = AuditEntityTypes.Room,
                EntityId = room.Id.ToString(),
                FromState = previous ? "On" : "Off",
                ToState = requireHostApproval ? "On" : "Off"
            });
        }

        if (!requireHostApproval)
            admitted = await AdmitEveryoneWaitingAsync(room, callerId);

        return Success(new AdmittedJoinRequestsDto
        {
            RoomId = room.Id,
            RequireHostApproval = room.RequireHostApproval,
            AdmittedUserIds = admitted
        });
    }

    private Task<Room?> FindRoomAsync(Guid roomId) =>
        _roomRepo.GetTableNoTracking().FirstOrDefaultAsync(r => r.Id == roomId);

    private Response<T>? RefuseUnlessLive<T>(Room room) =>
        room.Status == RoomStatus.Live ? null : BadRequest<T>("This room is not live.").WithErrorCode(ErrorCodes.RoomNotLive);

    private async Task<IReadOnlyList<Guid>> AdmitEveryoneWaitingAsync(Room room, Guid callerId)
    {
        var waitingUserIds = await _roomRepo.GetTableNoTracking()
            .SelectMany(r => r.Participants)
            .Where(p => p.RoomId == room.Id && p.Status == ParticipantStatus.PendingApproval)
            .OrderBy(p => p.JoinedAt)
            .Select(p => p.UserId)
            .ToListAsync();

        var admitted = new List<Guid>();
        foreach (var userId in waitingUserIds)
        {
            if (await TryAdmitAsync(room, userId, callerId))
                admitted.Add(userId);
        }

        return admitted;
    }

    private async Task<bool> TryAdmitAsync(Room room, Guid userId, Guid callerId)
    {
        if (!await _roomRepo.TryChangeParticipantStatusAsync(room.Id, userId, ParticipantStatus.PendingApproval, ParticipantStatus.Active))
            return false;

        var admittedUser = await _userManager.FindByIdAsync(userId.ToString());
        var notification = RoomPresentation.JoinApprovedNotification(room, userId, admittedUser?.PreferredLanguage);
        await _roomRepo.AddNotificationsAsync(new List<Notification> { notification });
        await _roomRepo.SaveChangesAsync();

        if (!string.IsNullOrEmpty(admittedUser?.FcmToken))
        {
            var data = new Dictionary<string, string> { { "type", "room" }, { "roomId", room.Id.ToString() } };
            await _pushService.SendPushNotificationAsync(admittedUser.FcmToken, notification.Title, notification.Message, data);
        }

        _eventTracker.Track(EventTypes.RoomJoinApproved, callerId, new { roomId = room.Id, approvedUserId = userId });

        await _auditLog.RecordAsync(new AuditEntry(
            AuditActions.RoomUserApproved,
            callerId,
            userId,
            RoomPresentation.ResolveFullName(admittedUser, userId.ToString()),
            new { title = room.RoomTitle, isPrivate = true })
        {
            Category = AuditCategories.Room,
            EntityType = AuditEntityTypes.Room,
            EntityId = room.Id.ToString()
        });

        await _mediator.Publish(new UserApprovedToJoinRoomEvent(userId, room.Id));
        await _mediator.Publish(new JoinRequestResolvedEvent(userId, room.Id, Approved: true));
        return true;
    }

    private async Task<bool> TryDeclineAsync(Room room, Guid userId, Guid callerId)
    {
        if (!await _roomRepo.TryChangeParticipantStatusAsync(room.Id, userId, ParticipantStatus.PendingApproval, ParticipantStatus.Rejected))
            return false;

        var declinedUser = await _userManager.FindByIdAsync(userId.ToString());
        await _auditLog.RecordAsync(new AuditEntry(
            AuditActions.RoomJoinRequestRejected,
            callerId,
            userId,
            RoomPresentation.ResolveFullName(declinedUser, userId.ToString()),
            new { title = room.RoomTitle, isPrivate = true })
        {
            Category = AuditCategories.Room,
            EntityType = AuditEntityTypes.Room,
            EntityId = room.Id.ToString()
        });

        await _mediator.Publish(new JoinRequestResolvedEvent(userId, room.Id, Approved: false));
        return true;
    }

    private static JoinRequestStatus ToJoinRequestStatus(ParticipantStatus? status) => status switch
    {
        ParticipantStatus.PendingApproval => JoinRequestStatus.Pending,
        ParticipantStatus.Active or ParticipantStatus.Left => JoinRequestStatus.Approved,
        ParticipantStatus.Rejected => JoinRequestStatus.Rejected,
        ParticipantStatus.Kicked => JoinRequestStatus.Kicked,
        _ => JoinRequestStatus.None
    };
}
