using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cocorra.BLL.Services.RoomService;

public class RoomShareLinkService : PrivateRoomServiceBase, IRoomShareLinkService
{
    private const string InviteNotFound = "Invite link not found.";

    private readonly IRoomRepository _roomRepo;
    private readonly IRoomCategoryRepository _roomCategoryRepo;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IAuditLogService _auditLog;
    private readonly InviteSettings _inviteSettings;
    private readonly string _mediaBaseUrl;

    public RoomShareLinkService(
        IRoomRepository roomRepo,
        IRoomCategoryRepository roomCategoryRepo,
        UserManager<ApplicationUser> userManager,
        IAuditLogService auditLog,
        IOptions<InviteSettings> inviteSettings,
        IConfiguration configuration)
    {
        _roomRepo = roomRepo;
        _roomCategoryRepo = roomCategoryRepo;
        _userManager = userManager;
        _auditLog = auditLog;
        _inviteSettings = inviteSettings.Value;
        _mediaBaseUrl = configuration["AppSettings:BaseUrl"]?.TrimEnd('/') ?? "";
    }

    public async Task<Response<RoomShareLinkDto>> GetShareLinkAsync(Guid roomId, Guid callerId, bool callerIsAdmin)
    {
        var room = await _roomRepo.GetTableNoTracking().FirstOrDefaultAsync(r => r.Id == roomId);
        var refusal = RefuseUnlessManageable<RoomShareLinkDto>(room, callerId, callerIsAdmin);
        if (refusal != null) return refusal;

        if (room!.InviteToken != null)
            return Success(ToShareLink(room.Id, room.InviteToken));

        var issued = InviteCodeGenerator.Generate();
        if (await _roomRepo.TryReplaceInviteTokenAsync(room.Id, expectedToken: null, issued))
            return Success(ToShareLink(room.Id, issued));

        // A concurrent request issued the first token; hand back the one that was stored.
        var stored = await _roomRepo.GetTableNoTracking()
            .Where(r => r.Id == roomId)
            .Select(r => r.InviteToken)
            .FirstOrDefaultAsync();
        return stored == null
            ? Conflict<RoomShareLinkDto>("The share link could not be created. Try again.")
            : Success(ToShareLink(room.Id, stored));
    }

    public async Task<Response<RoomShareLinkDto>> RegenerateShareLinkAsync(Guid roomId, Guid callerId, bool callerIsAdmin)
    {
        var room = await _roomRepo.GetTableNoTracking().FirstOrDefaultAsync(r => r.Id == roomId);
        var refusal = RefuseUnlessManageable<RoomShareLinkDto>(room, callerId, callerIsAdmin);
        if (refusal != null) return refusal;

        if (room!.Status is RoomStatus.Ended or RoomStatus.Cancelled)
            return BadRequest<RoomShareLinkDto>("This room is no longer available.").WithErrorCode(ErrorCodes.RoomEnded);

        var replacement = InviteCodeGenerator.Generate();
        if (!await _roomRepo.TryReplaceInviteTokenAsync(room.Id, room.InviteToken, replacement))
            return Conflict<RoomShareLinkDto>("The share link was just changed. Fetch it again.");

        await _auditLog.RecordAsync(new AuditEntry(
            AuditActions.RoomShareLinkRegenerated,
            callerId,
            null,
            room.RoomTitle,
            new { title = room.RoomTitle, isPrivate = true, rotatedAs = room.HostId == callerId ? "host" : "admin" })
        {
            Category = AuditCategories.Room,
            EntityType = AuditEntityTypes.Room,
            EntityId = room.Id.ToString()
        });

        return Success(ToShareLink(room.Id, replacement), message: "Share link regenerated. The previous link no longer works.");
    }

    public async Task<Response<RoomInvitePreviewDto>> ResolveByInviteTokenAsync(string inviteToken, Guid callerId)
    {
        var caller = await _userManager.FindByIdAsync(callerId.ToString());
        if (caller == null || caller.Status != UserStatus.Active)
            return Forbidden<RoomInvitePreviewDto>("Your account is not active.").WithErrorCode(ErrorCodes.AccountNotActive);

        if (!InviteCodeGenerator.IsWellFormed(inviteToken))
            return NotFound<RoomInvitePreviewDto>(InviteNotFound).WithErrorCode(ErrorCodes.InviteNotFound);

        var room = await _roomRepo.GetByInviteTokenAsync(inviteToken);
        // The lookup runs under SQL Server's case-insensitive collation; the token is case-sensitive.
        if (room == null || !room.IsPrivate || !string.Equals(room.InviteToken, inviteToken, StringComparison.Ordinal))
            return NotFound<RoomInvitePreviewDto>(InviteNotFound).WithErrorCode(ErrorCodes.InviteNotFound);

        var categories = await _roomCategoryRepo.GetLookupAsync();
        var categoryDisplay = RoomPresentation.ResolveCategoryDisplay(room.CategoryId, room.Category, categories);

        return Success(new RoomInvitePreviewDto
        {
            RoomId = room.Id,
            Title = room.RoomTitle,
            Description = room.Description,
            Category = categoryDisplay.Category,
            CategoryName = categoryDisplay.CategoryName,
            CategoryId = categoryDisplay.CategoryId,
            CategoryNameAr = categoryDisplay.CategoryNameAr,
            CategoryNameEn = categoryDisplay.CategoryNameEn,
            HostId = room.HostId,
            HostName = RoomPresentation.ResolveFullName(room.Host),
            CoverImageUrl = RoomPresentation.BuildMediaUrl(_mediaBaseUrl, room.ImagePath),
            Status = room.Status,
            ScheduledAt = room.StartDate,
            DurationHours = room.DurationHours,
            IsPrivate = room.IsPrivate,
            RequireHostApproval = room.RequireHostApproval
        });
    }

    private RoomShareLinkDto ToShareLink(Guid roomId, string token) => new()
    {
        RoomId = roomId,
        InviteToken = token,
        ShareUrl = _inviteSettings.BuildPrivateRoomShareUrl(token)
    };
}
