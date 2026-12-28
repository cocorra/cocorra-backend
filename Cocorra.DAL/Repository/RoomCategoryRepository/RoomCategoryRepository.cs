using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.DAL.Data;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.DAL.Repository.RoomCategoryRepository;

public class RoomCategoryRepository : IRoomCategoryRepository
{
    private readonly AppDbContext _dbContext;

    public RoomCategoryRepository(AppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task<List<RoomCategoryDefinition>> GetAllOrderedAsync() =>
        _dbContext.RoomCategories
            .AsNoTracking()
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Id)
            .ToListAsync();

    public Task<List<RoomCategoryDefinition>> GetActiveOrderedAsync() =>
        _dbContext.RoomCategories
            .AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Id)
            .ToListAsync();

    public Task<RoomCategoryDefinition?> GetByIdAsync(int id) =>
        _dbContext.RoomCategories.FirstOrDefaultAsync(c => c.Id == id);

    public Task<RoomCategoryDefinition?> GetByIdNoTrackingAsync(int id) =>
        _dbContext.RoomCategories.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);

    public Task<Dictionary<int, RoomCategoryDefinition>> GetLookupAsync() =>
        _dbContext.RoomCategories.AsNoTracking().ToDictionaryAsync(c => c.Id);

    public Task<Dictionary<int, int>> GetRoomCountsByEffectiveCategoryAsync() =>
        _dbContext.Rooms
            .AsNoTracking()
            .Select(RoomCategoryRules.EffectiveIdExpression)
            .GroupBy(id => id)
            .Select(g => new { CategoryId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.CategoryId, x => x.Count);

    public Task<int> GetRoomCountAsync(int categoryId) =>
        _dbContext.Rooms
            .AsNoTracking()
            .WhereEffectiveCategoryId(categoryId)
            .CountAsync();

    public Task<bool> HasRoomsAsync(int categoryId) =>
        _dbContext.Rooms
            .AsNoTracking()
            .WhereEffectiveCategoryId(categoryId)
            .AnyAsync();

    public Task<bool> ExistsWithNormalizedNameAsync(
        string normalizedNameAr,
        string normalizedNameEn,
        int? excludeId = null)
    {
        var query = _dbContext.RoomCategories.AsNoTracking();
        if (excludeId.HasValue)
            query = query.Where(c => c.Id != excludeId.Value);

        return query.AnyAsync(c =>
            c.NormalizedNameAr == normalizedNameAr || c.NormalizedNameEn == normalizedNameEn);
    }

    public async Task<int> GetMaxSortOrderAsync() =>
        await _dbContext.RoomCategories
            .AsNoTracking()
            .Select(c => (int?)c.SortOrder)
            .MaxAsync() ?? 0;

    public async Task AddAsync(RoomCategoryDefinition category)
    {
        _dbContext.RoomCategories.Add(category);
        await _dbContext.SaveChangesAsync();
    }

    public Task SaveChangesAsync() => _dbContext.SaveChangesAsync();

    public async Task DeleteAsync(RoomCategoryDefinition category)
    {
        _dbContext.RoomCategories.Remove(category);
        await _dbContext.SaveChangesAsync();
    }
}
