using Cocorra.DAL.DTOS;
using Cocorra.DAL.DTOS.AdminDto;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Cocorra.DAL.Repository.UserRepository
{
    public sealed record PendingVoiceReviewRecord(Guid UserId, DateTime SubmittedAtUtc, string? VoiceVerificationPath, Cocorra.DAL.Enums.UserStatus Status = Cocorra.DAL.Enums.UserStatus.Pending);

    public sealed record UserIdentitySummary(Guid UserId, string FullName, string? Email);

    public interface IUserRepository
    {
        Task<(int TotalCount, IEnumerable<UserDto> Users)> GetPaginatedUsersWithRolesAsync(
            string? search,
            int pageNumber,
            int pageSize,
            bool excludeAdmins = false, AccountFilters? filters = null);

        Task<(int TotalCount, List<PendingVoiceReviewRecord> Items)> GetPendingVoiceReviewsAsync(
            int pageNumber,
            int pageSize, AccountFilters? filters = null, bool allowEmail = false);

        Task<Dictionary<Guid, UserIdentitySummary>> GetUserIdentitiesByIdsAsync(IEnumerable<Guid> userIds);

        Task<string?> GetPreferredLanguageAsync(Guid userId);
        Task<bool> SetPreferredLanguageAsync(Guid userId, string language);
    }
}
