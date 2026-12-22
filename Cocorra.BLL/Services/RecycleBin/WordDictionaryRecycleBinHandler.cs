using System;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RecycleBinDto;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.RecycleBin
{
    internal sealed class WordDictionaryRecycleBinHandler : IRecycleBinHandler
    {
        private const string DuplicateMessage =
            "An active dictionary entry with this term and match type already exists. Edit or delete it before restoring this one.";

        private readonly AppDbContext _db;
        private readonly IWordFilter _wordFilter;

        public WordDictionaryRecycleBinHandler(AppDbContext db, IWordFilter wordFilter)
        {
            _db = db;
            _wordFilter = wordFilter;
        }

        public string EntityType => AuditEntityTypes.WordDictionaryEntry;

        public string AuditCategory => AuditCategories.ContentPolicy;

        private IQueryable<WordDictionaryEntry> Binned =>
            _db.WordDictionaryEntries.IgnoreQueryFilters().Where(e => e.IsDeleted);

        public Task<int> CountAsync() => Binned.CountAsync();

        public async Task<RecycleBinPage> ListAsync(string? search, int pageNumber, int pageSize, RecycleBinQueryDto? filters = null)
        {
            var query = Binned.AsNoTracking().FilterDeletions(filters);
            if (search is not null)
            {
                var lowered = search.ToLower();
                query = query.Where(e => e.Term.ToLower().Contains(lowered));
            }

            var totalCount = await query.CountAsync();
            var rows = await query.DeletedPage(e => e.Id, pageNumber, pageSize, filters).ToListAsync();

            var items = rows.Select(e => new RecycleBinItemDto
            {
                Id = e.Id.ToString(),
                EntityType = EntityType,
                Title = e.Term,
                Subtitle = $"{e.Category} · {e.Severity} · {e.Action}",
                DeletedAt = e.DeletedAt ?? default,
                DeletedById = e.DeletedById,
                DeleteReason = e.DeleteReason
            }).ToList();

            return new RecycleBinPage(items, totalCount);
        }

        public async Task<RecycleBinOutcome> RestoreAsync(string id)
        {
            if (!Guid.TryParse(id, out var entryId))
                return RecycleBinOutcome.InvalidId;

            var entry = await Binned.AsNoTracking().FirstOrDefaultAsync(e => e.Id == entryId);
            if (entry is null)
                return RecycleBinOutcome.NotInBin;

            var hasLiveDuplicate = await _db.WordDictionaryEntries
                .AnyAsync(e => e.NormalizedTerm == entry.NormalizedTerm && e.MatchType == entry.MatchType);
            return hasLiveDuplicate
                ? RecycleBinOutcome.Conflict(entry.Term, DuplicateMessage)
                : await RestoreRowAsync(entryId, entry.Term);
        }

        private async Task<RecycleBinOutcome> RestoreRowAsync(Guid entryId, string term)
        {
            int restored;
            try
            {
                restored = await SoftDeleteCommands.RestoreAsync(Binned.Where(e => e.Id == entryId));
            }
            catch (Exception ex) when (DbConstraintChecks.IsUniqueViolation(ex))
            {
                // A live duplicate was created after the pre-check.
                return RecycleBinOutcome.Conflict(term, DuplicateMessage);
            }

            if (restored == 0)
                return RecycleBinOutcome.NotInBin;

            _wordFilter.InvalidateCache();
            return RecycleBinOutcome.Succeeded(term);
        }

        public async Task<RecycleBinOutcome> PurgeAsync(string id)
        {
            if (!Guid.TryParse(id, out var entryId))
                return RecycleBinOutcome.InvalidId;

            var term = await Binned.Where(e => e.Id == entryId).Select(e => e.Term).FirstOrDefaultAsync();
            if (term is null)
                return RecycleBinOutcome.NotInBin;

            var purged = await SoftDeleteCommands.PurgeAsync(Binned.Where(e => e.Id == entryId));
            return purged == 0 ? RecycleBinOutcome.NotInBin : RecycleBinOutcome.Succeeded(term);
        }
    }
}
