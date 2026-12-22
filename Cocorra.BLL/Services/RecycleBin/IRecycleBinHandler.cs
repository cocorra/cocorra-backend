using System.Collections.Generic;
using System.Threading.Tasks;
using Cocorra.DAL.DTOS.RecycleBinDto;

namespace Cocorra.BLL.Services.RecycleBin
{
    /// <summary>
    /// Recycle Bin access for one <see cref="Cocorra.DAL.Models.ISoftDeletable"/> entity type.
    /// Restore and purge only ever touch rows that are currently deleted.
    /// </summary>
    public interface IRecycleBinHandler
    {
        /// <summary>An <see cref="Cocorra.DAL.Models.AuditEntityTypes"/> value; also the API's type key.</summary>
        string EntityType { get; }

        /// <summary>An <see cref="Cocorra.DAL.Models.AuditCategories"/> value for audit rows.</summary>
        string AuditCategory { get; }

        Task<int> CountAsync();

        Task<RecycleBinPage> ListAsync(string? search, int pageNumber, int pageSize, RecycleBinQueryDto? filters = null);

        Task<RecycleBinOutcome> RestoreAsync(string id);

        Task<RecycleBinOutcome> PurgeAsync(string id);
    }

    public sealed record RecycleBinPage(List<RecycleBinItemDto> Items, int TotalCount);

    public enum RecycleBinOutcomeKind
    {
        Succeeded,
        InvalidId,
        NotInBin,
        Conflict
    }

    /// <param name="Title">The item's title at the time of the action, kept on the audit row.</param>
    /// <param name="Message">Shown to the caller on <see cref="RecycleBinOutcomeKind.Conflict"/>.</param>
    public sealed record RecycleBinOutcome(RecycleBinOutcomeKind Kind, string? Title = null, string? Message = null)
    {
        public static readonly RecycleBinOutcome InvalidId = new(RecycleBinOutcomeKind.InvalidId);
        public static readonly RecycleBinOutcome NotInBin = new(RecycleBinOutcomeKind.NotInBin);

        public static RecycleBinOutcome Succeeded(string title) => new(RecycleBinOutcomeKind.Succeeded, title);

        public static RecycleBinOutcome Conflict(string title, string message) =>
            new(RecycleBinOutcomeKind.Conflict, title, message);
    }
}
