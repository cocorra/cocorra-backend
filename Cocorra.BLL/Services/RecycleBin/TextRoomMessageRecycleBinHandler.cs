using System.Linq;
using System.Threading.Tasks;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RecycleBinDto;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.RecycleBin
{
    /// <summary>
    /// Purging is safe for reported messages: report context stores its own copy of the content,
    /// and reports reference message ids without a foreign key.
    /// </summary>
    internal sealed class TextRoomMessageRecycleBinHandler : IRecycleBinHandler
    {
        private const int MaxTitleLength = 120;

        private readonly AppDbContext _db;

        public TextRoomMessageRecycleBinHandler(AppDbContext db)
        {
            _db = db;
        }

        public string EntityType => AuditEntityTypes.TextRoomMessage;

        public string AuditCategory => AuditCategories.TextRoom;

        private IQueryable<TextRoomMessage> Binned => _db.TextRoomMessages.Where(m => m.IsDeleted);

        public Task<int> CountAsync() => Binned.CountAsync();

        public async Task<RecycleBinPage> ListAsync(string? search, int pageNumber, int pageSize, RecycleBinQueryDto? filters = null)
        {
            var query = Binned.AsNoTracking().FilterDeletions(filters);
            if (search is not null)
            {
                var lowered = search.ToLower();
                query = query.Where(m => m.Content.ToLower().Contains(lowered));
            }

            var totalCount = await query.CountAsync();
            var rows = await query
                .DeletedPage(m => m.Id, pageNumber, pageSize, filters)
                .Select(m => new
                {
                    m.Id,
                    m.Content,
                    RoomTitle = m.TextRoom!.Title,
                    SenderFirstName = m.Sender!.FirstName,
                    SenderLastName = m.Sender.LastName,
                    m.DeletedAt,
                    m.DeletedById,
                    m.DeleteReason
                })
                .ToListAsync();

            var items = rows.Select(m => new RecycleBinItemDto
            {
                Id = m.Id.ToString(),
                EntityType = EntityType,
                Title = Truncate(m.Content),
                Subtitle = $"{m.RoomTitle} · {TextRoomMapper.FormatDisplayName(m.SenderFirstName, m.SenderLastName)}",
                DeletedAt = m.DeletedAt ?? default,
                DeletedById = m.DeletedById,
                DeleteReason = m.DeleteReason
            }).ToList();

            return new RecycleBinPage(items, totalCount);
        }

        public async Task<RecycleBinOutcome> RestoreAsync(string id)
        {
            if (!TryParseId(id, out var messageId))
                return RecycleBinOutcome.InvalidId;

            var content = await FindContentAsync(messageId);
            if (content is null)
                return RecycleBinOutcome.NotInBin;

            var restored = await SoftDeleteCommands.RestoreAsync(Binned.Where(m => m.Id == messageId));
            return restored == 0 ? RecycleBinOutcome.NotInBin : RecycleBinOutcome.Succeeded(Truncate(content));
        }

        public async Task<RecycleBinOutcome> PurgeAsync(string id)
        {
            if (!TryParseId(id, out var messageId))
                return RecycleBinOutcome.InvalidId;

            var content = await FindContentAsync(messageId);
            if (content is null)
                return RecycleBinOutcome.NotInBin;

            var purged = await SoftDeleteCommands.PurgeAsync(Binned.Where(m => m.Id == messageId));
            return purged == 0 ? RecycleBinOutcome.NotInBin : RecycleBinOutcome.Succeeded(Truncate(content));
        }

        private static bool TryParseId(string id, out long messageId) =>
            long.TryParse(id, out messageId) && messageId > 0;

        private Task<string?> FindContentAsync(long messageId) =>
            Binned.Where(m => m.Id == messageId).Select(m => (string?)m.Content).FirstOrDefaultAsync();

        private static string Truncate(string content) =>
            content.Length <= MaxTitleLength ? content : content[..MaxTitleLength] + "…";
    }
}
