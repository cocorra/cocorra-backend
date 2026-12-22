using System;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RecycleBinDto;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.RecycleBin
{
    /// <summary>
    /// A restored schedule keeps its old <c>NextSpawnAt</c>; the spawner advances a past value by
    /// whole steps, so it spawns once rather than catching up on every missed interval.
    /// </summary>
    internal sealed class TextRoomScheduleRecycleBinHandler : IRecycleBinHandler
    {
        private readonly AppDbContext _db;

        public TextRoomScheduleRecycleBinHandler(AppDbContext db)
        {
            _db = db;
        }

        public string EntityType => AuditEntityTypes.TextRoomSchedule;

        public string AuditCategory => AuditCategories.TextRoom;

        private IQueryable<TextRoomSchedule> Binned =>
            _db.TextRoomSchedules.IgnoreQueryFilters().Where(s => s.IsDeleted);

        public Task<int> CountAsync() => Binned.CountAsync();

        public async Task<RecycleBinPage> ListAsync(string? search, int pageNumber, int pageSize, RecycleBinQueryDto? filters = null)
        {
            var query = Binned.AsNoTracking().FilterDeletions(filters);
            if (search is not null)
            {
                var lowered = search.ToLower();
                query = query.Where(s => s.Name.ToLower().Contains(lowered));
            }

            var totalCount = await query.CountAsync();
            var rows = await query
                .DeletedPage(s => s.Id, pageNumber, pageSize, filters)
                .Select(s => new
                {
                    s.Id,
                    s.Name,
                    s.SpawnEveryMinutes,
                    s.IsEnabled,
                    s.DeletedAt,
                    s.DeletedById,
                    s.DeleteReason
                })
                .ToListAsync();

            var items = rows.Select(s => new RecycleBinItemDto
            {
                Id = s.Id.ToString(),
                EntityType = EntityType,
                Title = s.Name,
                Subtitle = $"Every {s.SpawnEveryMinutes} min · {(s.IsEnabled ? "Enabled" : "Disabled")}",
                DeletedAt = s.DeletedAt ?? default,
                DeletedById = s.DeletedById,
                DeleteReason = s.DeleteReason
            }).ToList();

            return new RecycleBinPage(items, totalCount);
        }

        public async Task<RecycleBinOutcome> RestoreAsync(string id)
        {
            if (!Guid.TryParse(id, out var scheduleId))
                return RecycleBinOutcome.InvalidId;

            var name = await FindNameAsync(scheduleId);
            if (name is null)
                return RecycleBinOutcome.NotInBin;

            var restored = await SoftDeleteCommands.RestoreAsync(Binned.Where(s => s.Id == scheduleId));
            return restored == 0 ? RecycleBinOutcome.NotInBin : RecycleBinOutcome.Succeeded(name);
        }

        public async Task<RecycleBinOutcome> PurgeAsync(string id)
        {
            if (!Guid.TryParse(id, out var scheduleId))
                return RecycleBinOutcome.InvalidId;

            var name = await FindNameAsync(scheduleId);
            if (name is null)
                return RecycleBinOutcome.NotInBin;

            var purged = await SoftDeleteCommands.PurgeAsync(Binned.Where(s => s.Id == scheduleId));
            return purged == 0 ? RecycleBinOutcome.NotInBin : RecycleBinOutcome.Succeeded(name);
        }

        private Task<string?> FindNameAsync(Guid scheduleId) =>
            Binned.Where(s => s.Id == scheduleId).Select(s => (string?)s.Name).FirstOrDefaultAsync();
    }
}
