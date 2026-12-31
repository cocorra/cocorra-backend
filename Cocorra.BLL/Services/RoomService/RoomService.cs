using Cocorra.BLL.Events;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.BLL.Base;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Cocorra.BLL.Services.NotificationService;
using Microsoft.AspNetCore.Identity;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.RoomInviteService;
using System.Security.Cryptography;
using System.Text;

namespace Cocorra.BLL.Services.RoomService;

public class RoomService : ResponseHandler, IRoomService
{
    private readonly IRoomRepository _roomRepo;
    private readonly IMediator _mediator;
    private readonly IUploadImage _uploadImage;
    private readonly string _baseUrl;
    private readonly IPushNotificationService _pushService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILiveKitService _liveKitService;
    private readonly LiveKitSettings _liveKitSettings;
    private readonly IEventTracker _eventTracker;
    private readonly ILogger<RoomService> _logger;
    private readonly IAuditLogService? _auditLog;
    private readonly InviteSettings _inviteSettings;
    private readonly IRoomCategoryRepository? _roomCategoryRepo;
    private readonly RoomLifecycleSettings _roomLifecycle;

    private static readonly HashSet<int> AllowedDurations = new() { 2, 3 };

    public RoomService(
        IRoomRepository roomRepo,
        IMediator mediator,
        IUploadImage uploadImage,
        IConfiguration configuration,
        IPushNotificationService pushService,
        UserManager<ApplicationUser> userManager,
        ILiveKitService liveKitService,
        IOptions<LiveKitSettings> liveKitSettings,
        IEventTracker eventTracker,
        ILogger<RoomService> logger,
        // Optional so existing direct callers keep compiling; DI always supplies all four.
        IAuditLogService? auditLog = null,
        IOptions<InviteSettings>? inviteSettings = null,
        IRoomCategoryRepository? roomCategoryRepo = null,
        IOptions<RoomLifecycleSettings>? roomLifecycle = null)
    {
        _roomRepo = roomRepo;
        _mediator = mediator;
        _uploadImage = uploadImage;
        _baseUrl = configuration["AppSettings:BaseUrl"]?.TrimEnd('/') ?? "";
        _pushService = pushService;
        _userManager = userManager;
        _liveKitService = liveKitService;
        _liveKitSettings = liveKitSettings.Value;
        _eventTracker = eventTracker;
        _logger = logger;
        _auditLog = auditLog;
        _inviteSettings = inviteSettings?.Value ?? new InviteSettings();
        _roomCategoryRepo = roomCategoryRepo;
        _roomLifecycle = roomLifecycle?.Value ?? new RoomLifecycleSettings();
    }

    /// <summary>
    /// The Room.HostDisconnectedAt of a room that goes live before its host has entered it.
    /// The sweep ends a room HostReconnectGraceSeconds after that value, so it lies ahead of
    /// <paramref name="wentLiveAt"/> by what the first-entry window is longer.
    /// </summary>
    private DateTime HostAbsentUntilFirstEntry(DateTime wentLiveAt) =>
        wentLiveAt.AddSeconds(Math.Max(
            0, _roomLifecycle.HostFirstEntryGraceSeconds - _roomLifecycle.HostReconnectGraceSeconds));

    private Task RecordAuditAsync(AuditEntry entry) =>
        _auditLog is null ? Task.CompletedTask : _auditLog.RecordAsync(entry);

    private async Task<string?> ResolveActorRoleAsync(Guid userId, ApplicationUser? user)
    {
        user ??= await _userManager.FindByIdAsync(userId.ToString());
        if (user is null) return null;

        var roles = await _userManager.GetRolesAsync(user);
        return roles is { Count: > 0 } ? string.Join(",", roles) : null;
    }

    private string? BuildFullUrl(string? relativePath) => RoomPresentation.BuildMediaUrl(_baseUrl, relativePath);

    private static string? ResolveDisplayNameOrNull(string? firstName, string? lastName, string? userName, string? email) =>
        RoomPresentation.ResolveDisplayNameOrNull(firstName, lastName, userName, email);

    private static string ResolveFullName(ApplicationUser? user, string fallback = "Unknown") =>
        RoomPresentation.ResolveFullName(user, fallback);

    private async Task<IReadOnlyDictionary<int, RoomCategoryDefinition>> LoadCategoryLookupAsync() =>
        _roomCategoryRepo is null
            ? RoomCategoryRules.BuiltInLookup
            : await _roomCategoryRepo.GetLookupAsync();

    private async Task<((int CategoryId, RoomCategory LegacyCategory)? Resolved, Response<Guid>? Error)> ResolveCreateCategoryAsync(CreateRoomDto dto)
    {
        if (dto.CategoryId.HasValue)
        {
            if (dto.CategoryId.Value <= 0)
                return (null, CategoryNotAvailableResponse());

            if (_roomCategoryRepo is null)
                throw new InvalidOperationException("IRoomCategoryRepository is required when CategoryId is supplied.");

            var category = await _roomCategoryRepo.GetByIdNoTrackingAsync(dto.CategoryId.Value);
            if (category is null || !category.IsActive)
                return (null, CategoryNotAvailableResponse());

            return ((category.Id, RoomCategoryRules.ToLegacyCategory(category.Id)), null);
        }

        if (dto.Category.HasValue)
        {
            if (!Enum.IsDefined(dto.Category.Value))
                return (null, BadRequest<Guid>("Invalid room category.").WithErrorCode(ErrorCodes.ValidationFailed));

            return (((int)dto.Category.Value, dto.Category.Value), null);
        }

        return ((RoomCategoryRules.OthersId, RoomCategory.Others), null);
    }

    private Response<Guid> CategoryNotAvailableResponse() =>
        BadRequest<Guid>("Selected room category is not available.")
            .WithErrorCode(ErrorCodes.CategoryNotAvailable);

    private void TryDeleteUploadedImage(string? uploadedImagePath)
    {
        if (string.IsNullOrEmpty(uploadedImagePath))
            return;

        try
        {
            _uploadImage.DeleteImage(uploadedImagePath);
        }
        catch (Exception cleanupEx)
        {
            _logger.LogWarning(cleanupEx, "Failed to delete uploaded room image {ImagePath} after room creation failure.", uploadedImagePath);
        }
    }

    public async Task<Response<Guid>> CreateRoomAsync(CreateRoomDto dto, Guid hostId, IFormFile? roomImage = null)
    {
        string? uploadedImagePath = null;
        try
        {
            // Validate duration
            if (!AllowedDurations.Contains(dto.DurationHours))
            {
                return BadRequest<Guid>("Room duration must be exactly 2 or 3 hours.");
            }

            if (dto.ScheduledStartDate is { Kind: DateTimeKind.Unspecified })
            {
                return BadRequest<Guid>(
                    "ScheduledStartDate must include a time zone offset, for example " +
                    "2026-11-11T20:00:00Z or 2026-11-11T22:00:00+02:00.");
            }

            var (resolvedCategory, categoryError) = await ResolveCreateCategoryAsync(dto);
            if (categoryError is not null)
                return categoryError;

            var now = DateTime.UtcNow;
            var scheduledStartUtc = dto.ScheduledStartDate?.ToUniversalTime();
            // A start time already in the past means "start now": the room goes live immediately.
            var status = scheduledStartUtc > now ? RoomStatus.Scheduled : RoomStatus.Live;

            // Handle room image upload
            string? imagePath = null;
            if (roomImage != null && roomImage.Length > 0)
            {
                var savedPath = await _uploadImage.SaveImageAsync(roomImage, "Rooms");
                if (!savedPath.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                {
                    imagePath = savedPath;
                    uploadedImagePath = savedPath;
                }
            }

            var room = new Room
            {
                RoomTitle = dto.RoomTitle,
                Description = dto.Description,
                TotalCapacity = dto.TotalCapacity,
                StageCapacity = dto.StageCapacity,
                DefaultSpeakerDurationMinutes = dto.DefaultSpeakerDurationMinutes,
                IsPrivate = dto.IsPrivate,
                ShowInPublicFeed = !dto.IsPrivate || dto.ShowInPublicFeed,
                InviteToken = dto.IsPrivate ? InviteCodeGenerator.Generate() : null,
                RequireHostApproval = dto.IsPrivate && (dto.RequireHostApproval ?? true),
                SelectionMode = dto.SelectionMode,
                HostId = hostId,
                StartDate = status == RoomStatus.Scheduled ? scheduledStartUtc!.Value : now,
                Status = status,
                // Go-live path 1 of 2 — created directly as live. StartDate is the scheduled
                // time and is not a substitute: see Room.WentLiveAt.
                WentLiveAt = status == RoomStatus.Live ? now : null,
                HostDisconnectedAt = status == RoomStatus.Live ? HostAbsentUntilFirstEntry(now) : null,
                CreatedAt = now,
                ImagePath = imagePath,
                DurationHours = dto.DurationHours,
                InitialBookedDurationMinutes = dto.DurationHours * 60,
                ActualStartedAtUtc = status == RoomStatus.Live ? now : null,
                Category = resolvedCategory!.Value.LegacyCategory,
                CategoryId = resolvedCategory.Value.CategoryId
            };

            if (status == RoomStatus.Live)
            {
                var hostParticipant = new RoomParticipant
                {
                    RoomId = room.Id,
                    UserId = hostId,
                    Status = ParticipantStatus.Active,
                    IsOnStage = true,
                    IsMuted = false,
                    JoinedAt = DateTime.UtcNow,
                    LastUnmutedAt = DateTime.UtcNow
                };
                room.Participants.Add(hostParticipant);
            }

            await _roomRepo.AddAsync(room);
            uploadedImagePath = null;
            var effectiveCategoryId = RoomCategoryRules.EffectiveId(room);
            _eventTracker.Track(EventTypes.RoomCreated, hostId, new
            {
                roomId = room.Id,
                category = room.Category.ToString(),
                categoryId = effectiveCategoryId,
                isPrivate = room.IsPrivate
            });

            // Go-live path 1 of 2. Claims the room on the media server before any token for it
            // is minted, so it exists rather than being conjured up by whoever connects first.
            if (status == RoomStatus.Live)
            {
                await EnsureLiveKitRoomAsync(room.Id);
            }

            // AN-017 / E-07, path 1 of 2: created directly as live. Emitting from only one of
            // the two start paths would undercount rooms gone live with no visible symptom.
            if (status == RoomStatus.Live && _eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.RoomWentLive, hostId, new
                {
                    roomId = room.Id,
                    category = room.Category.ToString(),
                    categoryId = effectiveCategoryId,
                    isPrivate = room.IsPrivate,
                    startPath = "created_live",
                    scheduledStartUtc = room.StartDate,
                    stageCapacity = room.StageCapacity,
                    selectionMode = room.SelectionMode.ToString()
                });
            }

            await RecordAuditAsync(new AuditEntry(
                AuditActions.RoomCreated,
                hostId,
                null,
                room.RoomTitle,
                new
                {
                    title = room.RoomTitle,
                    isPrivate = room.IsPrivate,
                    showInPublicFeed = room.ShowInPublicFeed,
                    requireHostApproval = room.RequireHostApproval
                })
            {
                Category = AuditCategories.Room,
                EntityType = AuditEntityTypes.Room,
                EntityId = room.Id.ToString()
            });

            var created = Success(room.Id);
            if (room.InviteToken != null)
            {
                created.Meta = new RoomShareLinkDto
                {
                    RoomId = room.Id,
                    InviteToken = room.InviteToken,
                    ShareUrl = _inviteSettings.BuildPrivateRoomShareUrl(room.InviteToken)
                };
            }

            return created;
        }
        catch (DbUpdateException ex) when (DbConstraintChecks.IsForeignKeyViolation(ex))
        {
            TryDeleteUploadedImage(uploadedImagePath);
            return CategoryNotAvailableResponse();
        }
        catch (Exception ex)
        {
            TryDeleteUploadedImage(uploadedImagePath);
            return BadRequest<Guid>($"Failed to create room: {ex.Message}");
        }
    }

    public Task<Response<JoinRoomResultDto>> JoinRoomAsync(Guid roomId, Guid userId) =>
        JoinRoomAsync(roomId, userId, inviteToken: null);

    public async Task<Response<JoinRoomResultDto>> JoinRoomAsync(Guid roomId, Guid userId, string? inviteToken)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);
        if (room == null) return NotFound<JoinRoomResultDto>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);

        // Before the status checks, so a caller without the link learns nothing about the room.
        var admission = PrivateRoomAdmission.Admitted;
        if (room.IsPrivate)
        {
            var (decision, refusal) = await DecidePrivateAdmissionAsync(room, userId, inviteToken);
            if (refusal != null) return refusal;
            admission = decision;
        }

        if (room.Status == RoomStatus.Scheduled)
        {
            return BadRequest<JoinRoomResultDto>("This room has not started yet. You can set a reminder instead.").WithErrorCode(ErrorCodes.RoomNotStarted);
        }
        if (room.Status == RoomStatus.Ended || room.Status == RoomStatus.Cancelled)
        {
            return BadRequest<JoinRoomResultDto>("This room is no longer available.").WithErrorCode(ErrorCodes.RoomEnded);
        }

        var allParticipants = await _roomRepo.GetRoomParticipantsAsync(roomId);
        var activeCount = allParticipants.Count(p => p.Status == ParticipantStatus.Active || p.Status == ParticipantStatus.PendingApproval);

        var existingParticipant = allParticipants.FirstOrDefault(p => p.UserId == userId);
        var mustWaitForHost = admission == PrivateRoomAdmission.AwaitingHost;

        if (existingParticipant != null)
        {
            if (existingParticipant.Status == ParticipantStatus.Active)
                return Success(IssueMediaAccess(room, existingParticipant, ResolveFullName(existingParticipant.User)));

            if (existingParticipant.Status == ParticipantStatus.Kicked) return BadRequest<JoinRoomResultDto>("You are banned from this room.").WithErrorCode(ErrorCodes.RoomBanned);

            // Knocking again changes nothing and must not re-notify the host.
            if (mustWaitForHost && existingParticipant.Status == ParticipantStatus.PendingApproval)
                return Success(AwaitingHostResult(), message: AwaitingHostMessage);

            var holdsSeat = existingParticipant.Status == ParticipantStatus.PendingApproval;
            if (!holdsSeat && activeCount >= room.TotalCapacity) return BadRequest<JoinRoomResultDto>("Room is full.").WithErrorCode(ErrorCodes.RoomFull);

            var isHost = room.HostId == userId;
            if (existingParticipant.Status == ParticipantStatus.Left && !mustWaitForHost)
            {
                existingParticipant.LastJoinedAt = DateTime.UtcNow;
                existingParticipant.RejoinCount++;
                existingParticipant.LeftAt = null;
            }
            else
            {
                existingParticipant.JoinedAt = DateTime.UtcNow;
            }

            existingParticipant.Status = mustWaitForHost ? ParticipantStatus.PendingApproval : ParticipantStatus.Active;
            existingParticipant.IsOnStage = isHost;
            existingParticipant.IsMuted = !isHost;
            existingParticipant.IsHandRaised = false;

            await _roomRepo.UpdateParticipantAsync(existingParticipant);
            await _roomRepo.SaveChangesAsync();

            if (mustWaitForHost)
                return await QueueForHostAsync(room, userId, existingParticipant.User);

            return Success(
                IssueMediaAccess(room, existingParticipant, ResolveFullName(existingParticipant.User)),
                message: "Rejoined successfully.");
        }

        if (activeCount >= room.TotalCapacity)
        {
            return BadRequest<JoinRoomResultDto>("Room is full.").WithErrorCode(ErrorCodes.RoomFull);
        }

        var newIsHost = room.HostId == userId;
        var newParticipant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            JoinedAt = DateTime.UtcNow,
            IsOnStage = newIsHost,
            IsMuted = !newIsHost,
            Status = mustWaitForHost ? ParticipantStatus.PendingApproval : ParticipantStatus.Active
        };

        await _roomRepo.AddParticipantAsync(newParticipant);
        await _roomRepo.SaveChangesAsync();

        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (mustWaitForHost)
            return await QueueForHostAsync(room, userId, user);

        return Success(IssueMediaAccess(room, newParticipant, ResolveFullName(user)), message: "Joined successfully.");
    }

    private const string PrivateRoomRefusal = "This room is private. Join using the invite link.";
    private const string AwaitingHostMessage = "Request sent, waiting for approval.";

    private enum PrivateRoomAdmission
    {
        Admitted,
        AwaitingHost
    }

    /// <summary>
    /// A kick or a declined request outranks everything, the token included. Active or Left
    /// rows were admitted earlier (RoomHub.JoinRoom re-activates Left rows on reconnect without
    /// coming here), so neither a rotated link nor host approval sends them back to the door;
    /// the host kicks anyone who should not be there.
    /// </summary>
    private async Task<(PrivateRoomAdmission Decision, Response<JoinRoomResultDto>? Refusal)> DecidePrivateAdmissionAsync(
        Room room, Guid userId, string? inviteToken)
    {
        var participant = await _roomRepo.GetParticipantAsync(room.Id, userId);
        if (participant?.Status == ParticipantStatus.Kicked)
            return (default, Forbidden<JoinRoomResultDto>("You are banned from this room.").WithErrorCode(ErrorCodes.RoomBanned));
        if (participant?.Status == ParticipantStatus.Rejected)
            return (default, Forbidden<JoinRoomResultDto>("The host declined your request to join this room.").WithErrorCode(ErrorCodes.RoomJoinDeclined));

        if (room.HostId == userId)
            return (PrivateRoomAdmission.Admitted, null);

        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user == null || user.Status != UserStatus.Active)
            return (default, Forbidden<JoinRoomResultDto>("Your account is not active.").WithErrorCode(ErrorCodes.AccountNotActive));

        if (await _userManager.IsInRoleAsync(user, AppRoles.Admin))
            return (PrivateRoomAdmission.Admitted, null);

        if (participant?.Status is ParticipantStatus.Active or ParticipantStatus.Left)
            return (PrivateRoomAdmission.Admitted, null);

        if (!InviteTokenMatches(room.InviteToken, inviteToken))
            return (default, Forbidden<JoinRoomResultDto>(PrivateRoomRefusal).WithErrorCode(ErrorCodes.RoomInviteRequired));

        return (room.RequireHostApproval ? PrivateRoomAdmission.AwaitingHost : PrivateRoomAdmission.Admitted, null);
    }

    private static bool InviteTokenMatches(string? expected, string? supplied) =>
        expected != null
        && InviteCodeGenerator.IsWellFormed(supplied)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied!));

    private JoinRoomResultDto IssueMediaAccess(Room room, RoomParticipant participant, string displayName)
    {
        var canPublish = room.HostId == participant.UserId || participant.IsOnStage;
        return new JoinRoomResultDto
        {
            LiveKitToken = _liveKitService.GenerateToken(room.Id, participant.UserId, displayName, canPublish),
            LiveKitServerUrl = _liveKitSettings.ServerUrl,
            RoomName = room.Id.ToString(),
            IceServers = _liveKitSettings.IceServers
        };
    }

    private static JoinRoomResultDto AwaitingHostResult() => new() { AwaitingHostApproval = true };

    private async Task<Response<JoinRoomResultDto>> QueueForHostAsync(Room room, Guid userId, ApplicationUser? requester)
    {
        var hostUser = await _userManager.FindByIdAsync(room.HostId.ToString());
        var text = NotificationTexts.JoinRequest(hostUser?.PreferredLanguage);
        var notification = new Notification
        {
            UserId = room.HostId,
            Title = text.Title,
            Message = text.Body,
            Type = NotificationType.RoomReminder,
            ReferenceId = room.Id,
            CreatedAt = DateTime.UtcNow,
            IsRead = false
        };
        await _roomRepo.AddNotificationsAsync(new List<Notification> { notification });
        await _roomRepo.SaveChangesAsync();

        await _mediator.Publish(new UserRequestedToJoinRoomEvent(room.HostId, userId, room.Id)
        {
            UserName = ResolveFullName(requester, fallback: "User"),
            ProfilePicture = BuildFullUrl(requester?.ProfilePicturePath)
        });

        if (!string.IsNullOrEmpty(hostUser?.FcmToken))
        {
            var data = new Dictionary<string, string> { { "type", "room" }, { "roomId", room.Id.ToString() } };
            await _pushService.SendPushNotificationAsync(hostUser.FcmToken, notification.Title, notification.Message, data);
        }

        _eventTracker.Track(EventTypes.RoomJoinRequested, userId, new { roomId = room.Id });
        return Success(AwaitingHostResult(), message: AwaitingHostMessage);
    }

    public async Task<Response<bool>> ApproveUserAsync(Guid roomId, Guid targetUserId, Guid hostId)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);
        if (room == null) return NotFound<bool>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);

        if (room.HostId != hostId)
            return BadRequest<bool>("Only the host can approve join requests.").WithErrorCode(ErrorCodes.RoomHostOnly);

        var participant = await _roomRepo.GetParticipantAsync(roomId, targetUserId);
        if (participant == null)
            return NotFound<bool>("User request not found.").WithErrorCode(ErrorCodes.JoinRequestNotFound);

        if (participant.Status == ParticipantStatus.Active)
            return Success(true, message: "User is already active in the room.");

        if (participant.Status != ParticipantStatus.PendingApproval)
            return BadRequest<bool>("This user has no pending join request.").WithErrorCode(ErrorCodes.JoinRequestNotFound);

        if (room.Status != RoomStatus.Live)
            return BadRequest<bool>("This room is not live.").WithErrorCode(ErrorCodes.RoomNotLive);

        participant.Status = ParticipantStatus.Active;
        await _roomRepo.UpdateParticipantAsync(participant);

        var approvedUser = await _userManager.FindByIdAsync(targetUserId.ToString());
        var notification = RoomPresentation.JoinApprovedNotification(room, targetUserId, approvedUser?.PreferredLanguage);
        await _roomRepo.AddNotificationsAsync(new List<Notification> { notification });

        if (!string.IsNullOrEmpty(approvedUser?.FcmToken))
        {
            var data = new Dictionary<string, string> { { "type", "room" }, { "roomId", room.Id.ToString() } };
            await _pushService.SendPushNotificationAsync(approvedUser.FcmToken, notification.Title, notification.Message, data);
        }

        _eventTracker.Track(EventTypes.RoomJoinApproved, hostId, new { roomId, approvedUserId = targetUserId });
        await _roomRepo.SaveChangesAsync();

        await RecordAuditAsync(new AuditEntry(
            AuditActions.RoomUserApproved,
            hostId,
            targetUserId,
            ResolveFullName(approvedUser, targetUserId.ToString()),
            new { title = room.RoomTitle })
        {
            Category = AuditCategories.Room,
            EntityType = AuditEntityTypes.Room,
            EntityId = room.Id.ToString()
        });

        await _mediator.Publish(new UserApprovedToJoinRoomEvent(targetUserId, roomId));
        return Success(true, message: "User approved successfully.");
    }
    public async Task<Response<RoomStateDto>> GetRoomStateAsync(Guid roomId, Guid currentUserId)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);
        if (room == null) return NotFound<RoomStateDto>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);

        // This method mints a LiveKit token, and GET /Room/{id}/Token exists solely to call it,
        // so room status is an authorization check here and not merely a state read. It used to
        // rely on participants being flipped to Left by EndRoomAsync to keep credentials away
        // from a finished room — an indirect guard that any future end path could bypass, as
        // DeleteAccountAsync did. Check the room's own status instead.
        if (room.Status != RoomStatus.Live)
        {
            return BadRequest<RoomStateDto>("This room is not live.").WithErrorCode(ErrorCodes.RoomNotLive);
        }

        var currentParticipant = await _roomRepo.GetParticipantAsync(roomId, currentUserId);
        if (currentParticipant == null || currentParticipant.Status != ParticipantStatus.Active)
        {
            return BadRequest<RoomStateDto>("You are not an active member of this room.").WithErrorCode(ErrorCodes.RoomNotMember);
        }

        var participants = await _roomRepo.GetRoomParticipantsAsync(roomId);
        var activeParticipants = participants.Where(p => p.Status == ParticipantStatus.Active).ToList();

        // Host participant resolution
        var hostParticipant = activeParticipants.FirstOrDefault(p => p.UserId == room.HostId);
        var hostUser = hostParticipant?.User ?? room.Host;
        if (hostUser == null)
        {
            try
            {
                hostUser = await _userManager.FindByIdAsync(room.HostId.ToString());
            }
            catch
            {
                // ignored
            }
        }
        var hostName = ResolveFullName(hostUser, fallback: "Host");
        var hostProfilePicture = BuildFullUrl(hostUser?.ProfilePicturePath);

        // Ensure host is recognized as an active participant on stage
        if (hostParticipant == null)
        {
            hostParticipant = new RoomParticipant
            {
                RoomId = room.Id,
                UserId = room.HostId,
                Status = ParticipantStatus.Active,
                IsOnStage = true,
                IsMuted = false,
                JoinedAt = room.WentLiveAt ?? DateTime.UtcNow,
                User = hostUser
            };
            activeParticipants.Insert(0, hostParticipant);
        }
        else
        {
            hostParticipant.IsOnStage = true;
            if (hostParticipant.User == null && hostUser != null)
            {
                hostParticipant.User = hostUser;
            }
        }

        // Generate a fresh LiveKit token for the requesting user
        var currentName = ResolveFullName(currentParticipant.User, fallback: "User");
        var currentCanPublish = room.HostId == currentUserId || currentParticipant.IsOnStage;
        var liveKitToken = _liveKitService.GenerateToken(roomId, currentUserId, currentName, currentCanPublish);

        var isCallerOnStage = room.HostId == currentUserId || currentParticipant.IsOnStage;
        var callerIsStaff = await IsRoomStaffAsync(room, currentUserId, currentParticipant.User);
        var categories = await LoadCategoryLookupAsync();
        var categoryDisplay = RoomPresentation.ResolveCategoryDisplay(room.CategoryId, room.Category, categories);

        var roomState = new RoomStateDto
        {
            RoomId = room.Id,
            RoomTitle = room.RoomTitle,
            HostId = room.HostId,
            HostName = hostName,
            HostProfilePicture = hostProfilePicture,
            TotalCapacity = room.TotalCapacity,
            StageCapacity = room.StageCapacity,
            Category = categoryDisplay.Category,
            CategoryName = categoryDisplay.CategoryName,
            CategoryId = categoryDisplay.CategoryId,
            CategoryNameAr = categoryDisplay.CategoryNameAr,
            CategoryNameEn = categoryDisplay.CategoryNameEn,
            IsPrivate = room.IsPrivate,
            RequireHostApproval = room.RequireHostApproval,
            IsOnStage = isCallerOnStage,
            Participants = activeParticipants.Select(p =>
            {
                var user = p.UserId == room.HostId ? (p.User ?? hostUser) : p.User;
                // Staff get a subtype that carries mbti; everyone else gets the base shape,
                // so the key never reaches an ordinary user's client at all.
                ParticipantStateDto dto = callerIsStaff
                    ? new StaffParticipantStateDto { Mbti = NormalizeMbti(user?.MBTI) }
                    : new ParticipantStateDto();
                dto.UserId = p.UserId;
                dto.Name = ResolveFullName(user, fallback: p.UserId == room.HostId ? "Host" : "User");
                dto.ProfilePicture = BuildFullUrl(user?.ProfilePicturePath);
                dto.IsOnStage = p.UserId == room.HostId || p.IsOnStage;
                dto.IsMuted = p.UserId == room.HostId ? false : p.IsMuted;
                dto.IsHandRaised = p.UserId == room.HostId ? false : p.IsHandRaised;
                dto.JoinedAt = p.JoinedAt;
                return dto;
            }).ToList(),
            LiveKitToken = liveKitToken,
            LiveKitServerUrl = _liveKitSettings.ServerUrl,
            IceServers = _liveKitSettings.IceServers
        };

        return Success(roomState);
    }

    public async Task<Response<ParticipantMbtiDto>> GetParticipantMbtiAsync(Guid roomId, Guid targetUserId, Guid currentUserId)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);
        if (room == null) return NotFound<ParticipantMbtiDto>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);
        if (room.Status != RoomStatus.Live) return BadRequest<ParticipantMbtiDto>("This room is not live.").WithErrorCode(ErrorCodes.RoomNotLive);

        var caller = await _roomRepo.GetParticipantAsync(roomId, currentUserId);
        if (caller == null || caller.Status != ParticipantStatus.Active)
            return BadRequest<ParticipantMbtiDto>("You are not an active member of this room.").WithErrorCode(ErrorCodes.RoomNotMember);

        if (!await IsRoomStaffAsync(room, currentUserId, caller.User))
            return Forbidden<ParticipantMbtiDto>("Only room staff can view a participant's MBTI.").WithErrorCode(ErrorCodes.RoomHostOnly);

        // Scoped to people actually in this room, so the endpoint cannot be used to look up
        // any user's MBTI by id. The host counts even before their participant row exists.
        var target = await _roomRepo.GetParticipantAsync(roomId, targetUserId);
        var targetUser = target is { Status: ParticipantStatus.Active } ? target.User : null;
        if (targetUser == null && targetUserId == room.HostId)
            targetUser = target?.User ?? room.Host ?? await _userManager.FindByIdAsync(room.HostId.ToString());
        if (targetUser == null)
            return NotFound<ParticipantMbtiDto>("This user is not an active member of this room.").WithErrorCode(ErrorCodes.RoomNotMember);

        return Success(new ParticipantMbtiDto
        {
            UserId = targetUserId,
            Mbti = NormalizeMbti(targetUser.MBTI)
        });
    }

    private static readonly string[] MbtiStaffRoles = { AppRoles.Admin, AppRoles.Coach, AppRoles.Moderator };

    /// <summary>
    /// The room's own host, or anyone holding a staff role. Roles are read from the database
    /// rather than the JWT so a role removed mid-session stops granting access immediately.
    /// </summary>
    private async Task<bool> IsRoomStaffAsync(Room room, Guid userId, ApplicationUser? user)
    {
        if (room.HostId == userId) return true;

        user ??= await _userManager.FindByIdAsync(userId.ToString());
        if (user == null) return false;

        var roles = await _userManager.GetRolesAsync(user);
        return roles != null && roles.Any(r => MbtiStaffRoles.Contains(r, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// MBTI is stored as free text (SubmitMbtiDto only checks it is present), so anything that
    /// is not a valid four-letter type — empty, "N/A", garbage — goes out as null. A trailing
    /// identity suffix such as "INTJ-A" is reduced to the four letters.
    /// </summary>
    internal static string? NormalizeMbti(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim().ToUpperInvariant();
        return System.Text.RegularExpressions.Regex.IsMatch(value, "^[EI][SN][TF][JP](-[AT])?$")
            ? value[..4]
            : null;
    }

    public async Task<Response<IEnumerable<RoomSummaryDto>>> GetRoomsFeedAsync(Guid currentUserId, RoomCategory? categoryId = null, int pageNumber = 1, int pageSize = 20, int? roomCategoryId = null)
    {
        var activeRooms = await _roomRepo.GetActiveRoomsAsync(currentUserId, categoryId, pageNumber, pageSize, roomCategoryId);
        if (!activeRooms.Any())
            return Success<IEnumerable<RoomSummaryDto>>(Enumerable.Empty<RoomSummaryDto>());

        var categories = await LoadCategoryLookupAsync();
        var roomIds = activeRooms.Select(r => r.Id).ToList();

        var liveRoomIds = activeRooms.Where(r => r.Status == RoomStatus.Live).Select(r => r.Id).ToList();
        var scheduledRoomIds = activeRooms.Where(r => r.Status == RoomStatus.Scheduled).Select(r => r.Id).ToList();

        var participantCounts = new Dictionary<Guid, int>();
        if (liveRoomIds.Any())
        {
            var allParticipants = await _roomRepo.GetTableNoTracking()
                .SelectMany(r => r.Participants)
                .Where(p => liveRoomIds.Contains(p.RoomId) && p.Status == ParticipantStatus.Active)
                .GroupBy(p => p.RoomId)
                .Select(g => new { RoomId = g.Key, Count = g.Count() })
                .ToListAsync();

            foreach (var p in allParticipants)
                participantCounts[p.RoomId] = p.Count;
        }

        var reminderCounts = new Dictionary<Guid, int>();
        var userReminders = new HashSet<Guid>();
        if (scheduledRoomIds.Any())
        {
            foreach (var roomId in scheduledRoomIds)
            {
                reminderCounts[roomId] = await _roomRepo.GetRoomRemindersCountAsync(roomId);
                var reminder = await _roomRepo.GetRoomReminderAsync(roomId, currentUserId);
                if (reminder != null) userReminders.Add(roomId);
            }
        }

        var resultList = activeRooms.Select(room =>
        {
            var categoryDisplay = RoomPresentation.ResolveCategoryDisplay(room.CategoryId, room.Category, categories);
            return new RoomSummaryDto
            {
                Id = room.Id,
                RoomTitle = room.RoomTitle,
                Description = room.Description,
                Status = room.Status,
                ScheduledStartDate = room.StartDate,
                DurationHours = room.DurationHours,
                Category = categoryDisplay.Category,
                CategoryName = categoryDisplay.CategoryName,
                CategoryId = categoryDisplay.CategoryId,
                CategoryNameAr = categoryDisplay.CategoryNameAr,
                CategoryNameEn = categoryDisplay.CategoryNameEn,
                HostId = room.HostId,
                HostName = ResolveFullName(room.Host),
                HostProfilePicture = room.Host != null ? BuildFullUrl(room.Host.ProfilePicturePath) : null,
                RoomImage = BuildFullUrl(room.ImagePath),
                ListenersCount = room.Status == RoomStatus.Live
                    ? (participantCounts.TryGetValue(room.Id, out var c) ? c : 0)
                    : (reminderCounts.TryGetValue(room.Id, out var rc) ? rc : 0),
                IsReminderSetByMe = userReminders.Contains(room.Id),
                IsPrivate = room.IsPrivate
            };
        }).ToList();

        return Success<IEnumerable<RoomSummaryDto>>(resultList);
    }

    public async Task<Response<string>> StartScheduledRoomAsync(Guid roomId, Guid hostId)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);
        if (room == null) return NotFound<string>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);

        if (room.HostId != hostId)
            return BadRequest<string>("Only the host can start this room.").WithErrorCode(ErrorCodes.RoomHostOnly);

        if (room.Status == RoomStatus.Live)
            return BadRequest<string>("This room is already live.").WithErrorCode(ErrorCodes.RoomAlreadyLive);

        if (room.Status == RoomStatus.Ended || room.Status == RoomStatus.Cancelled)
            return BadRequest<string>("This room is no longer available.").WithErrorCode(ErrorCodes.RoomEnded);

        room.Status = RoomStatus.Live;
        // Go-live path 2 of 2. This is the path StartDate is wrong for — the host may be
        // starting hours after the scheduled time, and StartDate is never updated to match.
        room.ActualStartedAtUtc ??= DateTime.UtcNow;
        room.WentLiveAt = room.ActualStartedAtUtc;
        room.InitialBookedDurationMinutes ??= room.DurationHours * 60;
        room.HostDisconnectedAt = HostAbsentUntilFirstEntry(DateTime.UtcNow);

        // One save for the live status, the host's countdown and her own row. From here on she
        // can enter while the reminders below are still being sent: a later stamp would count
        // down on a host who is already inside, and a later row would collide with the one
        // JoinRoomAsync adds for her.
        await _roomRepo.AddParticipantAsync(new RoomParticipant
        {
            RoomId = roomId,
            UserId = hostId,
            Status = ParticipantStatus.Active,
            IsOnStage = true,
            IsMuted = false,
            JoinedAt = DateTime.UtcNow,
            LastUnmutedAt = DateTime.UtcNow
        });
        await _roomRepo.UpdateAsync(room);

        // Go-live path 2 of 2.
        await EnsureLiveKitRoomAsync(room.Id);

        // AN-017 / E-07, path 2 of 2: a scheduled room being started. startPath distinguishes
        // the two so "created live" and "scheduled then started" stay separable — they are
        // different host behaviours and likely have different audience outcomes.
        if (_eventTracker.NewEventEmissionEnabled)
        {
            _eventTracker.Track(EventTypes.RoomWentLive, hostId, new
            {
                roomId = room.Id,
                category = room.Category.ToString(),
                categoryId = RoomCategoryRules.EffectiveId(room),
                isPrivate = room.IsPrivate,
                startPath = "scheduled_started",
                scheduledStartUtc = room.StartDate,
                // Negative means the host started early; positive means late. Neither is
                // recoverable later, because StartDate is not updated on start.
                minutesFromScheduledStart = Math.Round((DateTime.UtcNow - room.StartDate).TotalMinutes),
                stageCapacity = room.StageCapacity,
                selectionMode = room.SelectionMode.ToString()
            });
        }

        var reminders = await _roomRepo.GetRemindersByRoomIdAsync(roomId);
        if (reminders.Any())
        {
            var notifications = new List<Notification>(reminders.Count);
            var pushes = new List<(string Token, NotificationText Text)>();

            foreach (var r in reminders)
            {
                var user = await _userManager.FindByIdAsync(r.UserId.ToString());
                var text = NotificationTexts.RoomStarting(user?.PreferredLanguage, room.RoomTitle);
                notifications.Add(new Notification
                {
                    UserId = r.UserId,
                    Title = text.Title,
                    Message = text.Body,
                    Type = NotificationType.RoomReminder,
                    ReferenceId = room.Id,
                    IsRead = false,
                    CreatedAt = DateTime.UtcNow
                });

                if (!string.IsNullOrEmpty(user?.FcmToken))
                    pushes.Add((user.FcmToken, text));
            }

            await _roomRepo.AddNotificationsAsync(notifications);

            var data = new Dictionary<string, string>
            {
                { "type", "room" },
                { "roomId", room.Id.ToString() },
                // Join requests and approvals share the type; the home screen widget must tell them apart.
                { "event", "started" }
            };
            foreach (var (token, text) in pushes)
            {
                await _pushService.SendPushNotificationAsync(token, text.Title, text.Body, data);
            }

            await _roomRepo.RemoveRemindersAsync(reminders);
        }

        await _roomRepo.SaveChangesAsync();

        await RecordAuditAsync(new AuditEntry(
            AuditActions.RoomStarted,
            hostId,
            null,
            room.RoomTitle,
            new { title = room.RoomTitle })
        {
            Category = AuditCategories.Room,
            EntityType = AuditEntityTypes.Room,
            EntityId = room.Id.ToString()
        });

        return Success("Room is now live and notifications have been sent!");
    }
    public async Task<Response<string>> ToggleReminderAsync(Guid roomId, Guid userId)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);
        if (room == null) return NotFound<string>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);

        if (room.Status != RoomStatus.Scheduled)
        {
            var errorCode = room.Status switch
            {
                RoomStatus.Live => ErrorCodes.RoomAlreadyLive,
                RoomStatus.Ended or RoomStatus.Cancelled => ErrorCodes.RoomEnded,
                _ => ErrorCodes.BadRequest
            };
            return BadRequest<string>("You can only set reminders for scheduled rooms.").WithErrorCode(errorCode);
        }

        var existingReminder = await _roomRepo.GetRoomReminderAsync(roomId, userId);

        if (existingReminder != null)
        {
            await _roomRepo.RemoveRoomReminderAsync(existingReminder);

            // AN-026: the row is about to be deleted, so this event is the only surviving
            // record that the reminder ever existed. Without it, reminder-to-join conversion
            // is computed over survivors only and reads optimistically.
            if (_eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.RoomReminderToggled, userId, new
                {
                    roomId,
                    enabled = false,
                    minutesBeforeStart = Math.Round((room.StartDate - DateTime.UtcNow).TotalMinutes),
                    heldForMinutes = Math.Round((DateTime.UtcNow - existingReminder.CreatedAt).TotalMinutes)
                });
            }

            return Success("Reminder removed.");
        }
        else
        {
            var reminder = new RoomReminder
            {
                RoomId = roomId,
                UserId = userId,
                CreatedAt = DateTime.UtcNow
            };
            await _roomRepo.AddRoomReminderAsync(reminder);

            if (_eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.RoomReminderToggled, userId, new
                {
                    roomId,
                    enabled = true,
                    // Negative would mean a reminder set after the scheduled start; the guard
                    // above rules that out, but the value is recorded rather than assumed.
                    minutesBeforeStart = Math.Round((room.StartDate - DateTime.UtcNow).TotalMinutes)
                });
            }

            return Success("Reminder set successfully.");
        }
    }

    public async Task<Response<string>> EndRoomAsync(
        Guid roomId, Guid hostId, string endReason = RoomEndReasons.HostEnded)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);
        if (room == null) return NotFound<string>("Room not found.").WithErrorCode(ErrorCodes.RoomNotFound);

        if (room.HostId != hostId)
            return BadRequest<string>("Only the host can end this room.").WithErrorCode(ErrorCodes.RoomHostOnly);

        if (room.Status == RoomStatus.Ended || room.Status == RoomStatus.Cancelled)
            return BadRequest<string>("This room has already ended.").WithErrorCode(ErrorCodes.RoomEnded);

        if (room.Status == RoomStatus.Live)
        {
            room.ActualStartedAtUtc ??= room.WentLiveAt;
            room.ActualEndedAtUtc ??= DateTime.UtcNow;
        }
        room.InitialBookedDurationMinutes ??= room.DurationHours * 60;
        room.Status = RoomStatus.Ended;

        // The room is terminal now, so the grace window is moot. Cleared so a stale timestamp
        // cannot make an ended room look reapable to HostReconnectGraceService.
        room.HostDisconnectedAt = null;
        await _roomRepo.UpdateAsync(room);

        var participants = await _roomRepo.GetRoomParticipantsAsync(roomId);
        foreach (var p in participants.Where(p => p.Status == ParticipantStatus.Active || p.Status == ParticipantStatus.PendingApproval))
        {
            if (!p.IsMuted && p.LastUnmutedAt.HasValue)
            {
                var spokenSeconds = (DateTime.UtcNow - p.LastUnmutedAt.Value).TotalSeconds;
                p.TotalSpokenSeconds += spokenSeconds;
                p.LastUnmutedAt = null;

                // AN-018 / E-05, close site 4 of 5: the room ended under them. Easy to miss —
                // the blueprint named three close sites, but this one and LeaveRoomCleanupAsync
                // also finalise a segment, and omitting them would under-count every segment
                // that ran to the end of a room.
                if (_eventTracker.HighFrequencyEventsEnabled)
                {
                    _eventTracker.Track(EventTypes.MicDeactivated, p.UserId, new
                    {
                        roomId,
                        segmentSeconds = Math.Round(spokenSeconds, 2),
                        reason = "room_ended",
                        wasInitialHostMic = p.UserId == room.HostId
                    });
                }
            }
            p.Status = ParticipantStatus.Left;
            p.LeftAt = DateTime.UtcNow; // AN-031
            await _roomRepo.ResetParticipantStageStateAsync(p);
        }

        await _roomRepo.SaveChangesAsync();

        // System auto-ends (host grace expiry, duration limit, account deletion) are not host actions.
        if (_auditLog is not null && string.Equals(endReason, RoomEndReasons.HostEnded, StringComparison.Ordinal))
        {
            await _auditLog.RecordAsync(new AuditEntry(
                AuditActions.RoomEnded,
                hostId,
                null,
                room.RoomTitle,
                new { title = room.RoomTitle })
            {
                Category = AuditCategories.Room,
                EntityType = AuditEntityTypes.Room,
                EntityId = room.Id.ToString(),
                ActorRole = await ResolveActorRoleAsync(hostId, room.Host)
            });
        }

        // AN-019: durationHours measures against the SCHEDULED StartDate, so for a room that
        // started late it reports schedule length, not airtime. It is kept unchanged for
        // continuity of the existing series.
        //
        // actualDurationSeconds now measures from WentLiveAt, which is what the name always
        // promised — it was computed from StartDate too, so on late-started rooms it reported
        // the same wrong number as durationHours. Rooms that were already Live before
        // WentLiveAt existed have no go-live stamp and fall back to the old behaviour.
        var airtimeFrom = room.WentLiveAt ?? room.StartDate;
        _eventTracker.Track(
            EventTypes.RoomEnded,
            hostId,
            new
            {
                roomId,
                durationHours = (DateTime.UtcNow - room.StartDate).TotalHours,
                participantCount = participants.Count,
                actualDurationSeconds = Math.Round((DateTime.UtcNow - airtimeFrom).TotalSeconds),
                endReason,
                peakParticipants = participants.Count,
                category = room.Category.ToString(),
                categoryId = RoomCategoryRules.EffectiveId(room)
            },
            schemaVersion: 2);

        foreach (var p in participants)
        {
            if (p.TotalSpokenSeconds > 0)
            {
                _eventTracker.Track(EventTypes.SpeakingTimeLogged, p.UserId, new { roomId, spokenSeconds = p.TotalSpokenSeconds });
            }
        }

        // Tear down the media plane last, once the end is committed. Ending the room in the
        // database and broadcasting RoomEnded only asks clients to leave — anyone who ignores
        // that, or never receives it, stays on the audio bridge and can still be heard. Every
        // end path reaches this method, so this is the one place it needs to happen.
        try
        {
            await _liveKitService.CloseRoomAsync(roomId);
        }
        catch (Exception ex)
        {
            // Logged, not thrown: the room IS ended, and failing the caller here would tell a
            // host their end did not work when it did. LiveKit's own empty-room timeout is the
            // backstop if this call never succeeds.
            _logger.LogError(ex,
                "Room {RoomId} was ended but the LiveKit room could not be deleted. " +
                "Participants may remain on the audio bridge until LiveKit times the room out.",
                roomId);
        }

        return Success("Room has been ended successfully.");
    }

    /// <summary>
    /// Claims the room on the media server as it goes live, so it is not left to LiveKit's
    /// auto_create to conjure one up for whoever connects first. Both go-live paths call this.
    ///
    /// <para>
    /// Deliberately best-effort. While auto_create is still enabled a failure here costs
    /// nothing — the first join creates the room anyway — and failing a host's go-live over a
    /// media-server hiccup would be a far worse outcome than the hardening is worth. The
    /// warning is the signal to check before auto_create is turned off.
    /// </para>
    /// </summary>
    private async Task EnsureLiveKitRoomAsync(Guid roomId)
    {
        var emptyTimeout = TimeSpan.FromMinutes(Math.Max(1, _liveKitSettings.RoomEmptyTimeoutMinutes));

        var created = await _liveKitService.EnsureRoomExistsAsync(roomId, emptyTimeout);

        if (!created)
        {
            _logger.LogWarning(
                "Room {RoomId} went live without being created on the media server. It will " +
                "work only while LiveKit auto_create is enabled.", roomId);
        }
    }

    public async Task<bool> MarkHostDisconnectedAsync(Guid roomId, Guid hostId)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);

        if (room is null || room.HostId != hostId || room.Status != RoomStatus.Live)
            return false;

        // Already counting down. Re-stamping would let a host whose connection is flapping
        // renew the deadline indefinitely, so the audience would never learn the room is dead.
        if (room.HostDisconnectedAt.HasValue)
            return false;

        room.HostDisconnectedAt = DateTime.UtcNow;
        await _roomRepo.UpdateAsync(room);
        await _roomRepo.SaveChangesAsync();

        return true;
    }

    public async Task<bool> ClearHostDisconnectedAsync(Guid roomId, Guid hostId)
    {
        var room = await _roomRepo.GetByIdAsync(roomId);

        if (room is null || room.HostId != hostId || !room.HostDisconnectedAt.HasValue)
            return false;

        room.HostDisconnectedAt = null;
        await _roomRepo.UpdateAsync(room);
        await _roomRepo.SaveChangesAsync();

        return true;
    }

    public async Task<IReadOnlyList<Guid>> EndRoomsWithExpiredHostGraceAsync(DateTime disconnectedBefore)
    {
        var expired = await _roomRepo.GetRoomsWithExpiredHostGraceAsync(disconnectedBefore);
        if (expired.Count == 0)
            return Array.Empty<Guid>();

        var ended = new List<Guid>(expired.Count);

        foreach (var room in expired)
        {
            // Ending the rooms before this one takes time, and these entities are tracked: only
            // the database knows whether the host has come back since the list was read.
            if (!await _roomRepo.IsHostGraceExpiredAsync(room.Id, disconnectedBefore))
                continue;

            // Through EndRoomAsync rather than setting Status directly: it is what closes the
            // open mic segments and emits the speaking-time events, and a second implementation
            // of "end a room" would drift from this one within a release.
            var result = await EndRoomAsync(room.Id, room.HostId, RoomEndReasons.HostDisconnected);

            if (result.Succeeded)
                ended.Add(room.Id);
        }

        return ended;
    }

    public async Task<IReadOnlyList<Guid>> EndRoomsPastScheduledDurationAsync(
        DateTime now, TimeSpan overtimeAllowance)
    {
        // Every bookable duration is at least the shortest one, so nothing can be overdue
        // before this cutoff. Narrowing in SQL keeps the sweep off the whole Live set; the
        // real per-room deadline is applied below, because it depends on that room's own
        // DurationHours and translating that arithmetic is provider-specific.
        var earliestPossibleDeadline = now - TimeSpan.FromHours(AllowedDurations.Min()) - overtimeAllowance;

        var candidates = await _roomRepo.GetLiveRoomsStartedBeforeAsync(earliestPossibleDeadline);
        if (candidates.Count == 0)
            return Array.Empty<Guid>();

        var ended = new List<Guid>();

        foreach (var room in candidates)
        {
            // GetLiveRoomsStartedBeforeAsync filters these out, but the deadline below would
            // silently become "now" rather than "never" if that ever changed.
            if (!room.WentLiveAt.HasValue)
                continue;

            var deadline = room.WentLiveAt.Value
                .AddHours(room.DurationHours)
                .Add(overtimeAllowance);

            if (deadline > now)
                continue;

            // Through EndRoomAsync for the same reason the host-grace sweep does: it is what
            // closes the mic segments, emits room_ended and deletes the LiveKit room.
            var result = await EndRoomAsync(room.Id, room.HostId, RoomEndReasons.DurationElapsed);

            if (result.Succeeded)
                ended.Add(room.Id);
        }

        return ended;
    }

    public async Task LeaveRoomCleanupAsync(Guid roomId, Guid userId)
    {
        var participant = await _roomRepo.GetParticipantAsync(roomId, userId);
        if (participant == null || participant.Status != ParticipantStatus.Active) return;

        if (!participant.IsMuted && participant.LastUnmutedAt.HasValue)
        {
            var spokenSeconds = (DateTime.UtcNow - participant.LastUnmutedAt.Value).TotalSeconds;
            participant.TotalSpokenSeconds += spokenSeconds;
            participant.LastUnmutedAt = null;

            // AN-018 / E-05, close site 5 of 5: the speaker disconnected while unmuted.
            if (_eventTracker.HighFrequencyEventsEnabled)
            {
                _eventTracker.Track(EventTypes.MicDeactivated, userId, new
                {
                    roomId,
                    segmentSeconds = Math.Round(spokenSeconds, 2),
                    reason = "left_or_disconnected",
                    wasInitialHostMic = false
                });
            }
        }

        participant.Status = ParticipantStatus.Left;
        participant.LeftAt = DateTime.UtcNow; // AN-031

        await _roomRepo.ResetParticipantStageStateAsync(participant);
        await _roomRepo.SaveChangesAsync();
    }

    private const int MaxAdminRoomSearchLength = 100;
    private const int MaxAdminRoomPageSize = 50;

    public async Task<Response<IEnumerable<RoomSummaryDto>>> GetAdminRoomsAsync(AdminRoomListQuery query)
    {
        var search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();
        if (search is { Length: > MaxAdminRoomSearchLength })
            return BadRequest<IEnumerable<RoomSummaryDto>>("Search must be 100 characters or fewer.");

        var from = UtcDateTime.Normalize(query.From);
        var to = UtcDateTime.Normalize(query.To);
        if (from.HasValue && to.HasValue && from.Value >= to.Value)
            return BadRequest<IEnumerable<RoomSummaryDto>>("'from' must be earlier than 'to'.");

        var pageNumber = Math.Max(1, query.PageNumber);
        var pageSize = Math.Clamp(query.PageSize, 1, MaxAdminRoomPageSize);
        var normalizedQuery = query with
        {
            Search = search,
            From = from,
            To = to,
            PageNumber = pageNumber,
            PageSize = pageSize
        };

        var (totalCount, rows) = await _roomRepo.GetAdminRoomsPageAsync(normalizedQuery);
        if (rows.Count == 0)
            return Paginated<RoomSummaryDto>(Array.Empty<RoomSummaryDto>(), totalCount, pageNumber, pageSize);

        var categories = await LoadCategoryLookupAsync();
        var summaries = rows.Select(row => ToAdminRoomSummaryDto(row, categories)).ToList();

        return Paginated<RoomSummaryDto>(summaries, totalCount, pageNumber, pageSize);
    }

    public async Task<Response<IEnumerable<AdminRoomHostDto>>> GetAdminRoomHostsAsync(AdminRoomScope scope)
    {
        var rows = await _roomRepo.GetAdminRoomHostsAsync(scope);
        var hosts = rows
            .Select(row => new AdminRoomHostDto
            {
                HostId = row.HostId,
                HostName = ResolveDisplayNameOrNull(row.FirstName, row.LastName, row.UserName, row.Email) ?? "Unknown",
                RoomCount = row.RoomCount
            })
            .OrderBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.HostId)
            .ToList();

        return Success<IEnumerable<AdminRoomHostDto>>(hosts);
    }

    private RoomSummaryDto ToAdminRoomSummaryDto(
        AdminRoomRow row,
        IReadOnlyDictionary<int, RoomCategoryDefinition> categories)
    {
        var categoryDisplay = RoomPresentation.ResolveCategoryDisplay(row.Room.CategoryId, row.Room.Category, categories);
        return new()
        {
            Id = row.Room.Id,
            RoomTitle = row.Room.RoomTitle,
            Description = row.Room.Description,
            Status = row.Room.Status,
            ScheduledStartDate = row.Room.StartDate,
            DurationHours = row.Room.DurationHours,
            InitialBookedDurationMinutes = row.Room.InitialBookedDurationMinutes,
            ActualDurationSeconds = row.Seconds,
            CompletionPercent = row.Percent,
            CompletionStatus = row.State.ToString(),
            Category = categoryDisplay.Category,
            CategoryName = categoryDisplay.CategoryName,
            CategoryId = categoryDisplay.CategoryId,
            CategoryNameAr = categoryDisplay.CategoryNameAr,
            CategoryNameEn = categoryDisplay.CategoryNameEn,
            HostId = row.Room.HostId,
            HostName = ResolveFullName(row.Room.Host),
            HostProfilePicture = row.Room.Host != null ? BuildFullUrl(row.Room.Host.ProfilePicturePath) : null,
            RoomImage = BuildFullUrl(row.Room.ImagePath),
            ListenersCount = row.ListenersCount,
            IsReminderSetByMe = false,
            IsPrivate = row.Room.IsPrivate
        };
    }
}