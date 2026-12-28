using System.Collections.Generic;
using System.Threading.Tasks;
using Cocorra.DAL.Models;

namespace Cocorra.DAL.Repository.RoomCategoryRepository;

public interface IRoomCategoryRepository
{
    Task<List<RoomCategoryDefinition>> GetAllOrderedAsync();
    Task<List<RoomCategoryDefinition>> GetActiveOrderedAsync();
    Task<RoomCategoryDefinition?> GetByIdAsync(int id);
    Task<RoomCategoryDefinition?> GetByIdNoTrackingAsync(int id);
    Task<Dictionary<int, RoomCategoryDefinition>> GetLookupAsync();
    Task<Dictionary<int, int>> GetRoomCountsByEffectiveCategoryAsync();
    Task<int> GetRoomCountAsync(int categoryId);
    Task<bool> HasRoomsAsync(int categoryId);
    Task<bool> ExistsWithNormalizedNameAsync(string normalizedNameAr, string normalizedNameEn, int? excludeId = null);
    Task<int> GetMaxSortOrderAsync();
    Task AddAsync(RoomCategoryDefinition category);
    Task SaveChangesAsync();
    Task DeleteAsync(RoomCategoryDefinition category);
}
