using Cocorra.DAL.DTOS;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AdminDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Cocorra.DAL.Repository.UserRepository
{
    public class UserRepository : IUserRepository
    {
        private readonly AppDbContext _dbContext;

        public UserRepository(AppDbContext dbContext)
        {
            _dbContext = dbContext;
        }

        public async Task<(int TotalCount, IEnumerable<UserDto> Users)> GetPaginatedUsersWithRolesAsync(
            string? search,
            int pageNumber,
            int pageSize,
            bool excludeAdmins = false, AccountFilters? filters = null)
        {
            var query = _dbContext.Users.AsNoTracking().Where(u => u.Status != UserStatus.Deleted);

            if (excludeAdmins)
            {
                var adminRoleIds = await GetRoleIdsAsync(new[] { AppRoles.Admin });
                if (adminRoleIds.Count > 0)
                {
                    query = query.Where(u => !_dbContext.UserRoles
                        .Any(ur => ur.UserId == u.Id && adminRoleIds.Contains(ur.RoleId)));
                }
            }

            search = (search ?? filters?.Search)?.Trim();
            if (!string.IsNullOrEmpty(search))
            {
                // Moderators receive null emails, so restrict their search to names to prevent an email-lookup oracle.
                // Matching "First Last" also covers first-only and last-only searches.
                query = excludeAdmins
                    ? query.Where(u => (u.FirstName + " " + u.LastName).Contains(search))
                    : query.Where(u => u.Email!.Contains(search) ||
                                       (u.FirstName + " " + u.LastName).Contains(search));
            }

            if (filters?.Status is { } status)
                query = query.Where(u => u.Status == status);
            if (filters?.Role is { Length: > 0 } role)
                query = query.Where(u => _dbContext.UserRoles.Any(ur => ur.UserId == u.Id &&
                    _dbContext.Roles.Any(r => r.Id == ur.RoleId && r.Name == role)));
            if (filters?.HasVoice is bool voice)
                query = query.Where(u => (u.VoiceVerificationPath != null && u.VoiceVerificationPath.Trim() != ""
                    && !u.VoiceVerificationPath.StartsWith("Error")) == voice);
            if (filters?.From is DateTime from) query = query.Where(u => u.CreatedAt >= from);
            if (filters?.To is DateTime to) query = query.Where(u => u.CreatedAt < to);

            var direction = filters?.SortDir ?? SortDirection.Desc;
            var ordered = filters?.SortBy switch
            {
                "name" => query.OrderPage(u => u.FirstName + " " + u.LastName, u => u.Id, direction),
                "age" => query.OrderPage(u => u.Age, u => u.Id, direction),
                "status" => query.OrderPage(u => u.Status, u => u.Id, direction),
                _ => query.OrderPage(u => u.CreatedAt, u => u.Id, direction)
            };
            var totalCount = await query.CountAsync();

            var rawUsers = await ordered
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .Select(u => new
                {
                    u.Id,
                    u.FirstName,
                    u.LastName,
                    u.Email,
                    u.Age,
                    u.MBTI,
                    u.Status,
                    u.VoiceVerificationPath,
                    u.CreatedAt,
                    Roles = _dbContext.UserRoles
                        .Where(ur => ur.UserId == u.Id)
                        .Join(_dbContext.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => r.Name)
                        .ToList()
                })
                .ToListAsync();

            var users = rawUsers.Select(u => new UserDto
            {
                Id = u.Id.ToString(),
                FullName = $"{u.FirstName} {u.LastName}",
                Email = excludeAdmins ? null : u.Email ?? "",
                Age = u.Age,
                MBTI = u.MBTI ?? "N/A",
                Status = u.Status.ToString(),
                CreatedAt = u.CreatedAt,
                VoicePath = u.VoiceVerificationPath,
                Roles = u.Roles!
            }).ToList();

            return (totalCount, users);
        }

        public async Task<(int TotalCount, List<PendingVoiceReviewRecord> Items)> GetPendingVoiceReviewsAsync(
            int pageNumber,
            int pageSize, AccountFilters? filters = null, bool allowAdminFilters = false)
        {
            if (HasDisallowedNonAdminQueueFilters(filters, allowAdminFilters))
                return (0, new List<PendingVoiceReviewRecord>());

            var term = filters?.Search?.Trim();
            if (!string.IsNullOrEmpty(term) && !allowAdminFilters)
                return (0, new List<PendingVoiceReviewRecord>());

            var query = await BuildVoiceReviewQueueQueryAsync(filters, allowAdminFilters);

            if (!string.IsNullOrEmpty(term))
            {
                query = query.Where(u => (u.FirstName + " " + u.LastName).Contains(term)
                    || (u.Email != null && u.Email.Contains(term)));
            }

            var totalCount = await query.CountAsync();
            var paged = OrderByVoiceSubmission(query, filters)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize);

            return (totalCount, await ProjectVoiceReviewRecordsAsync(paged));
        }

        public async Task<List<Guid>> GetPendingVoiceReviewCandidateIdsAsync(
            AccountFilters? filters = null,
            bool allowAdminFilters = false)
        {
            if (HasDisallowedNonAdminQueueFilters(filters, allowAdminFilters))
                return new List<Guid>();

            var query = await BuildVoiceReviewQueueQueryAsync(filters, allowAdminFilters);
            return await query
                .Select(u => u.Id)
                .ToListAsync();
        }

        public async Task<List<PendingVoiceReviewRecord>> GetPendingVoiceReviewsByIdsAsync(
            IReadOnlyCollection<Guid> userIds,
            AccountFilters? filters = null,
            bool allowAdminFilters = false)
        {
            if (HasDisallowedNonAdminQueueFilters(filters, allowAdminFilters))
                return new List<PendingVoiceReviewRecord>();

            var distinctIds = userIds.Distinct().ToList();
            if (distinctIds.Count == 0)
                return new List<PendingVoiceReviewRecord>();

            var query = (await BuildVoiceReviewQueueQueryAsync(filters, allowAdminFilters))
                .Where(u => distinctIds.Contains(u.Id));

            return await ProjectVoiceReviewRecordsAsync(OrderByVoiceSubmission(query, filters));
        }

        private static bool HasDisallowedNonAdminQueueFilters(AccountFilters? filters, bool allowAdminFilters) =>
            !allowAdminFilters && filters?.Status is { } status && status != UserStatus.Pending;

        private static IOrderedQueryable<ApplicationUser> OrderByVoiceSubmission(
            IQueryable<ApplicationUser> query,
            AccountFilters? filters) =>
            query.OrderPage(
                u => u.VoiceVerificationSubmittedAtUtc ?? u.CreatedAt,
                u => u.Id,
                filters?.SortDir ?? SortDirection.Asc);

        private static async Task<List<PendingVoiceReviewRecord>> ProjectVoiceReviewRecordsAsync(
            IQueryable<ApplicationUser> query)
        {
            var rows = await query
                .Select(u => new
                {
                    u.Id,
                    SubmittedAtUtc = u.VoiceVerificationSubmittedAtUtc ?? u.CreatedAt,
                    u.Status,
                    u.VoiceVerificationPath,
                    u.VoiceVerificationVersion
                })
                .ToListAsync();

            return rows
                .Select(r => new PendingVoiceReviewRecord(
                    r.Id,
                    DateTime.SpecifyKind(r.SubmittedAtUtc, DateTimeKind.Utc),
                    r.VoiceVerificationPath,
                    r.Status,
                    r.VoiceVerificationVersion))
                .ToList();
        }

        public async Task<VoiceReviewTarget?> GetVoiceReviewTargetAsync(Guid userId)
        {
            var row = await _dbContext.Users
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new
                {
                    u.Id,
                    u.Email,
                    u.FirstName,
                    u.PreferredLanguage,
                    u.FcmToken,
                    u.Status,
                    u.VoiceVerificationPath,
                    u.VoiceVerificationVersion,
                    u.ConcurrencyStamp,
                    Roles = _dbContext.UserRoles
                        .Where(ur => ur.UserId == u.Id)
                        .Join(_dbContext.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => r.Name)
                        .Where(name => name != null)
                        .Select(name => name!)
                        .ToList()
                })
                .SingleOrDefaultAsync();

            if (row == null)
                return null;

            return new VoiceReviewTarget(
                row.Id,
                row.Email,
                row.FirstName,
                row.PreferredLanguage,
                row.FcmToken,
                row.Status,
                row.VoiceVerificationPath,
                row.VoiceVerificationVersion,
                row.ConcurrencyStamp,
                row.Roles);
        }

        private async Task<IQueryable<ApplicationUser>> BuildVoiceReviewQueueQueryAsync(
            AccountFilters? filters,
            bool allowAdminFilters)
        {
            var protectedRoleIds = await GetRoleIdsAsync(AppRoles.ProtectedFromModerators);

            // The dashboard sends IncludeReRecord for every reviewer, so it is ignored for non-Admins, not refused.
            var includeReRecord = allowAdminFilters
                && (filters?.Status == UserStatus.ReRecord || filters?.IncludeReRecord == true);
            var query = _dbContext.Users
                .AsNoTracking()
                .Where(u => (includeReRecord && u.Status == UserStatus.ReRecord)
                    || (u.Status == UserStatus.Pending && u.VoiceVerificationPath != null
                        && u.VoiceVerificationPath.Trim() != "" && !u.VoiceVerificationPath.StartsWith("Error")));

            if (protectedRoleIds.Count > 0)
            {
                query = query.Where(u => !_dbContext.UserRoles
                    .Any(ur => ur.UserId == u.Id && protectedRoleIds.Contains(ur.RoleId)));
            }

            if (filters?.Status is { } status) query = query.Where(u => u.Status == status);
            if (filters?.From is DateTime from) query = query.Where(u => (u.VoiceVerificationSubmittedAtUtc ?? u.CreatedAt) >= from);
            if (filters?.To is DateTime to) query = query.Where(u => (u.VoiceVerificationSubmittedAtUtc ?? u.CreatedAt) < to);

            return query;
        }

        public async Task<Dictionary<Guid, UserIdentitySummary>> GetUserIdentitiesByIdsAsync(IEnumerable<Guid> userIds)
        {
            var distinctIds = userIds.Distinct().ToList();
            if (distinctIds.Count == 0)
                return new Dictionary<Guid, UserIdentitySummary>();

            var rows = await _dbContext.Users
                .AsNoTracking()
                .Where(u => distinctIds.Contains(u.Id))
                .Select(u => new
                {
                    u.Id,
                    u.FirstName,
                    u.LastName,
                    u.Email
                })
                .ToListAsync();

            return rows.ToDictionary(
                r => r.Id,
                r => new UserIdentitySummary(r.Id, $"{r.FirstName} {r.LastName}".Trim(), r.Email));
        }

        public Task<string?> GetPreferredLanguageAsync(Guid userId) =>
            LanguageEligibleUserQuery(userId)
                .AsNoTracking()
                .Select(u => (string?)u.PreferredLanguage)
                .SingleOrDefaultAsync();

        // Touches only PreferredLanguage and deliberately leaves ConcurrencyStamp and SecurityStamp
        // untouched: other endpoints ignore failed UpdateAsync results, so rotating stamps here
        // could silently drop an email confirmation or refresh token.
        public async Task<bool> SetPreferredLanguageAsync(Guid userId, string language)
        {
            var updated = await LanguageEligibleUserQuery(userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.PreferredLanguage, language));

            return updated > 0;
        }

        private IQueryable<ApplicationUser> LanguageEligibleUserQuery(Guid userId) =>
            _dbContext.Users.Where(u => u.Id == userId
                && (u.Status == UserStatus.Active
                    || u.Status == UserStatus.Pending
                    || u.Status == UserStatus.ReRecord));

        private Task<List<Guid>> GetRoleIdsAsync(IEnumerable<string> roleNames)
        {
            var names = roleNames.ToList();
            var normalizedNames = names.Select(n => n.ToUpperInvariant()).ToList();

            return _dbContext.Roles
                .AsNoTracking()
                .Where(r => (r.Name != null && names.Contains(r.Name))
                    || (r.NormalizedName != null && normalizedNames.Contains(r.NormalizedName)))
                .Select(r => r.Id)
                .ToListAsync();
        }
    }
}
