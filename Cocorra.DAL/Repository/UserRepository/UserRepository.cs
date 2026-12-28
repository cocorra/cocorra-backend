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
            int pageSize, AccountFilters? filters = null, bool allowEmail = false)
        {
            var protectedRoleIds = await GetRoleIdsAsync(AppRoles.ProtectedFromModerators);

            // Legacy callers without queue options expect only actionable submissions.
            var includeReRecord = filters?.Status == UserStatus.ReRecord || filters?.IncludeReRecord == true;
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
            if (filters?.From is DateTime from) query = query.Where(u => u.CreatedAt >= from);
            if (filters?.To is DateTime to) query = query.Where(u => u.CreatedAt < to);
            if (filters?.Search?.Trim() is { Length: > 0 } term)
                query = query.Where(u => (u.FirstName + " " + u.LastName).Contains(term)
                    || (allowEmail && u.Email != null && u.Email.Contains(term)));
            var totalCount = await query.CountAsync();

            var rows = await query
                .OrderPage(u => u.CreatedAt, u => u.Id, filters?.SortDir ?? SortDirection.Asc)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .Select(u => new
                {
                    u.Id,
                    u.CreatedAt,
                    u.Status,
                    u.VoiceVerificationPath
                })
                .ToListAsync();

            var items = rows
                .Select(r => new PendingVoiceReviewRecord(
                    r.Id,
                    DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc),
                    r.VoiceVerificationPath, r.Status))
                .ToList();

            return (totalCount, items);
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
