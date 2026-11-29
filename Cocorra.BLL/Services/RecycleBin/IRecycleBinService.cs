using System.Collections.Generic;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.DAL.DTOS.RecycleBinDto;

namespace Cocorra.BLL.Services.RecycleBin
{
    /// <summary>Admin-only listing, restore and permanent delete of soft-deleted rows.</summary>
    public interface IRecycleBinService
    {
        /// <summary>A <see cref="PagedResponse{T}"/> on success, newest deletion first.</summary>
        Task<Response<IEnumerable<RecycleBinItemDto>>> GetPagedAsync(RecycleBinQueryDto query, StaffActor actor);

        Task<Response<List<RecycleBinTypeCountDto>>> GetSummaryAsync(StaffActor actor);

        Task<Response<string>> RestoreAsync(string? entityType, string? id, StaffActor actor);

        /// <summary>Requires a 3–1000 character reason, recorded on the audit row.</summary>
        Task<Response<string>> PurgeAsync(string? entityType, string? id, string? reason, StaffActor actor);
    }
}
