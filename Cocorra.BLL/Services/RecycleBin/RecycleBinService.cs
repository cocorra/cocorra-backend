using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RecycleBinDto;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.RecycleBin
{
    public sealed class RecycleBinService : ResponseHandler, IRecycleBinService
    {
        public const int MaxPageSize = 50;

        private const string AdminOnlyMessage = "Only admins can use the Recycle Bin.";
        private const string InvalidIdMessage = "Invalid item id.";
        private const string NotInBinMessage = "Item not found in the Recycle Bin.";

        private readonly IReadOnlyList<IRecycleBinHandler> _handlers;
        private readonly AppDbContext _db;
        private readonly IAuditLogService _auditLog;

        public RecycleBinService(IEnumerable<IRecycleBinHandler> handlers, AppDbContext db, IAuditLogService auditLog)
        {
            _handlers = handlers.ToList();
            _db = db;
            _auditLog = auditLog;
        }

        public async Task<Response<IEnumerable<RecycleBinItemDto>>> GetPagedAsync(RecycleBinQueryDto query, StaffActor actor)
        {
            if (!actor.IsAdmin)
                return Forbidden<IEnumerable<RecycleBinItemDto>>(AdminOnlyMessage);

            if (FindHandler(query.Type) is not { } handler)
                return BadRequest<IEnumerable<RecycleBinItemDto>>(UnknownTypeMessage());

            var pageNumber = Math.Max(1, query.PageNumber);
            var pageSize = Math.Clamp(query.PageSize, 1, MaxPageSize);
            var search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();

            var page = await handler.ListAsync(search, pageNumber, pageSize, query);
            await FillDeleterNamesAsync(page.Items);

            return Paginated(page.Items, page.TotalCount, pageNumber, pageSize);
        }

        public async Task<Response<List<RecycleBinTypeCountDto>>> GetSummaryAsync(StaffActor actor)
        {
            if (!actor.IsAdmin)
                return Forbidden<List<RecycleBinTypeCountDto>>(AdminOnlyMessage);

            var counts = new List<RecycleBinTypeCountDto>(_handlers.Count);
            foreach (var handler in _handlers)
                counts.Add(new RecycleBinTypeCountDto { EntityType = handler.EntityType, Count = await handler.CountAsync() });

            return Success(counts);
        }

        public async Task<Response<string>> RestoreAsync(string? entityType, string? id, StaffActor actor)
        {
            if (!actor.IsAdmin)
                return Forbidden<string>(AdminOnlyMessage);

            if (FindHandler(entityType) is not { } handler)
                return BadRequest<string>(UnknownTypeMessage());

            if (string.IsNullOrWhiteSpace(id))
                return BadRequest<string>(InvalidIdMessage);

            var itemId = id.Trim();
            var outcome = await handler.RestoreAsync(itemId);
            if (outcome.Kind != RecycleBinOutcomeKind.Succeeded)
                return ToFailure(outcome);

            await RecordAuditAsync(new BinAuditRecord(AuditActions.RecycleBinRestored, handler, itemId, outcome.Title!, null, actor));
            return Success("Item restored.");
        }

        public async Task<Response<string>> PurgeAsync(string? entityType, string? id, string? reason, StaffActor actor)
        {
            if (!actor.IsAdmin)
                return Forbidden<string>(AdminOnlyMessage);

            if (FindHandler(entityType) is not { } handler)
                return BadRequest<string>(UnknownTypeMessage());

            if (string.IsNullOrWhiteSpace(id))
                return BadRequest<string>(InvalidIdMessage);

            if (!AuditReasonValidator.TryValidateRequired(reason, out var trimmedReason, out var reasonError))
                return BadRequest<string>(reasonError);

            var itemId = id.Trim();
            var outcome = await handler.PurgeAsync(itemId);
            if (outcome.Kind != RecycleBinOutcomeKind.Succeeded)
                return ToFailure(outcome);

            await RecordAuditAsync(new BinAuditRecord(AuditActions.RecycleBinPurged, handler, itemId, outcome.Title!, trimmedReason, actor));
            return Success("Item permanently deleted.");
        }

        private IRecycleBinHandler? FindHandler(string? entityType)
        {
            var key = entityType?.Trim();
            return string.IsNullOrEmpty(key)
                ? null
                : _handlers.FirstOrDefault(h => string.Equals(h.EntityType, key, StringComparison.OrdinalIgnoreCase));
        }

        private string UnknownTypeMessage() =>
            $"Type must be one of: {string.Join(", ", _handlers.Select(h => h.EntityType))}.";

        private Response<string> ToFailure(RecycleBinOutcome outcome) => outcome.Kind switch
        {
            RecycleBinOutcomeKind.InvalidId => BadRequest<string>(InvalidIdMessage),
            RecycleBinOutcomeKind.Conflict => Conflict<string>(outcome.Message ?? "Conflict"),
            _ => NotFound<string>(NotInBinMessage)
        };

        private async Task FillDeleterNamesAsync(List<RecycleBinItemDto> items)
        {
            var deleterIds = items
                .Where(i => i.DeletedById.HasValue)
                .Select(i => i.DeletedById!.Value)
                .Distinct()
                .ToList();

            if (deleterIds.Count == 0)
                return;

            var names = await _db.Users
                .AsNoTracking()
                .Where(u => deleterIds.Contains(u.Id))
                .Select(u => new { u.Id, u.FirstName, u.LastName })
                .ToDictionaryAsync(u => u.Id, u => TextRoomMapper.FormatDisplayName(u.FirstName, u.LastName));

            foreach (var item in items)
            {
                if (item.DeletedById is { } deleterId && names.TryGetValue(deleterId, out var name))
                    item.DeletedByName = name;
            }
        }

        private Task RecordAuditAsync(BinAuditRecord record) =>
            _auditLog.RecordAsync(new AuditEntry(
                record.Action,
                record.Actor.UserId,
                TargetUserId: null,
                TargetDisplay: record.Title,
                Details: new { entityType = record.Handler.EntityType, title = record.Title })
            {
                Category = record.Handler.AuditCategory,
                EntityType = record.Handler.EntityType,
                EntityId = record.ItemId,
                Reason = record.Reason,
                ActorRole = record.Actor.Roles
            });

        private readonly record struct BinAuditRecord(
            string Action,
            IRecycleBinHandler Handler,
            string ItemId,
            string Title,
            string? Reason,
            StaffActor Actor);
    }
}
