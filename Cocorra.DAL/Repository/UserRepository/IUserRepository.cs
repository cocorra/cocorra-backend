using Cocorra.DAL.DTOS;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.Enums;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Cocorra.DAL.Repository.UserRepository
{
    public sealed record PendingVoiceReviewRecord(
        Guid UserId,
        DateTime SubmittedAtUtc,
        string? VoiceVerificationPath,
        UserStatus Status = UserStatus.Pending,
        int VoiceVerificationVersion = 0);

    public sealed record VoiceReviewTarget(
        Guid UserId,
        string? Email,
        string FirstName,
        string PreferredLanguage,
        string? FcmToken,
        UserStatus Status,
        string? VoiceVerificationPath,
        int VoiceVerificationVersion,
        string? ConcurrencyStamp,
        IReadOnlyList<string> Roles);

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
            int pageSize, AccountFilters? filters = null, bool allowAdminFilters = false);

        Task<List<Guid>> GetPendingVoiceReviewCandidateIdsAsync(
            AccountFilters? filters = null,
            bool allowAdminFilters = false);

        Task<List<PendingVoiceReviewRecord>> GetPendingVoiceReviewsByIdsAsync(
            IReadOnlyCollection<Guid> userIds,
            AccountFilters? filters = null,
            bool allowAdminFilters = false);

        Task<VoiceReviewTarget?> GetVoiceReviewTargetAsync(Guid userId);

        Task<Dictionary<Guid, UserIdentitySummary>> GetUserIdentitiesByIdsAsync(IEnumerable<Guid> userIds);

        Task<string?> GetPreferredLanguageAsync(Guid userId);
        Task<bool> SetPreferredLanguageAsync(Guid userId, string language);
    }
}
