using Cocorra.DAL.DTOS;
using Cocorra.DAL.DTOS.ReportDto;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.DAL.Repository.SupportRepository
{
    public class SupportRepository : ISupportRepository
    {
        private readonly AppDbContext _dbContext;

        public SupportRepository(AppDbContext dbContext)
        {
            _dbContext = dbContext;
        }

        public async Task AddTicketAsync(SupportTicket ticket)
        {
            await _dbContext.SupportTickets.AddAsync(ticket);
            await _dbContext.SaveChangesAsync();
        }

        public async Task AddReportAsync(Report report)
        {
            await _dbContext.Reports.AddAsync(report);
            await _dbContext.SaveChangesAsync();
        }

        private Task<List<Guid>> GetAdminRoleIdsAsync()
        {
            var normalizedAdmin = AppRoles.Admin.ToUpperInvariant();
            return _dbContext.Roles
                .AsNoTracking()
                .Where(r => r.Name == AppRoles.Admin || r.NormalizedName == normalizedAdmin)
                .Select(r => r.Id)
                .ToListAsync();
        }

        public Task<(int TotalCount, List<Report> Items)> GetPagedReportsAsync(
            ReportCategory? category, string? status, int pageNumber, int pageSize, bool excludeAdmins = false) =>
            GetPagedReportsAsync(
                new ReportListQuery(category, status, Severity: null, PrioritySort: false, pageNumber, pageSize),
                excludeAdmins);

        public async Task<(int TotalCount, List<Report> Items)> GetPagedReportsAsync(
            ReportListQuery listQuery, bool excludeAdmins)
        {
            var (category, status, severity, prioritySort, pageNumber, pageSize) = listQuery;
            var query = _dbContext.Reports.AsNoTracking().AsQueryable();

            if (excludeAdmins)
            {
                var adminRoleIds = await GetAdminRoleIdsAsync();
                if (adminRoleIds.Count > 0)
                {
                    query = query.Where(r =>
                        !_dbContext.UserRoles.Any(ur => ur.UserId == r.ReporterId && adminRoleIds.Contains(ur.RoleId))
                        && (r.ReportedUserId == null || !_dbContext.UserRoles.Any(ur => ur.UserId == r.ReportedUserId.Value && adminRoleIds.Contains(ur.RoleId)))
                        && (r.ReportedRoomId == null || !_dbContext.Rooms.Any(room =>
                            room.Id == r.ReportedRoomId
                            && _dbContext.UserRoles.Any(ur => ur.UserId == room.HostId && adminRoleIds.Contains(ur.RoleId)))));
                }
            }

            if (category.HasValue)
            {
                query = query.Where(r => r.Category == category.Value);
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                query = query.Where(r => r.Status == status);
            }

            if (severity.HasValue)
            {
                query = query.Where(r => r.Severity == severity.Value);
            }

            var filters = listQuery.Filters;
            if (filters?.Source is { } source) query = query.Where(r => r.Source == source);
            if (filters?.From is DateTime from) query = query.Where(r => r.CreatedAt >= from);
            if (filters?.To is DateTime to) query = query.Where(r => r.CreatedAt < to);
            if (filters?.Search?.Trim() is { Length: > 0 } term)
                query = query.Where(r => r.Description.Contains(term)
                    || (r.Reporter!.FirstName + " " + r.Reporter.LastName).Contains(term)
                    || (r.ReportedUser!.FirstName + " " + r.ReportedUser.LastName).Contains(term)
                    || r.ReportedRoom!.RoomTitle.Contains(term) || r.ReportedTextRoom!.Title.Contains(term));
            query = filters?.TargetType switch
            {
                "audio" => query.Where(r => r.ReportedRoomId != null),
                "text" => query.Where(r => r.ReportedTextRoomId != null),
                "privateChat" => query.Where(r => r.IsPrivateChat == true),
                "user" => query.Where(r => r.IsPrivateChat != true && r.ReportedUserId != null && r.ReportedRoomId == null && r.ReportedTextRoomId == null),
                null or "" => query,
                _ => query.Where(r => false)
            };
            var totalCount = await query.CountAsync();

            var included = query
                .Include(r => r.Reporter)
                .Include(r => r.ReportedUser)
                .Include(r => r.ReportedRoom)
                    .ThenInclude(room => room!.Host)
                .Include(r => r.ReportedTextRoom);

            var direction = filters?.SortDir ?? SortDirection.Desc;
            var ordered = prioritySort || filters?.SortBy == "priority"
                ? direction == SortDirection.Asc
                    ? included.OrderByDescending(r => r.Severity.HasValue).ThenBy(r => r.Severity).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id)
                    : included.OrderByDescending(r => r.Severity.HasValue).ThenByDescending(r => r.Severity).ThenByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
                : filters?.SortBy == "count"
                    ? included.OrderPage(r => query.Count(other =>
                        r.ReportedTextRoomMessageId != null ? other.ReportedTextRoomMessageId == r.ReportedTextRoomMessageId
                        : r.ReportedTextRoomId != null ? other.ReportedTextRoomId == r.ReportedTextRoomId && other.ReportedTextRoomMessageId == null
                        : r.ReportedRoomId != null ? other.ReportedRoomId == r.ReportedRoomId
                        : r.ReportedUserId != null && other.ReportedUserId == r.ReportedUserId
                            && (other.IsPrivateChat ?? false) == (r.IsPrivateChat ?? false) && other.ReportedRoomId == null && other.ReportedTextRoomId == null),
                        r => r.Id, direction)
                    : included.OrderPage(r => r.CreatedAt, r => r.Id, direction);

            var items = await ordered
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return (totalCount, items);
        }

        public async Task<ReportContextSummary> GetReportContextSummaryAsync(
            IReadOnlyCollection<Guid> reportIds,
            IReadOnlyCollection<long> textRoomMessageIds)
        {
            var reportIdsWithContext = reportIds.Count == 0
                ? new HashSet<Guid>()
                : (await _dbContext.ReportMessageContextEntries
                    .AsNoTracking()
                    .Where(e => reportIds.Contains(e.ReportId))
                    .Select(e => e.ReportId)
                    .Distinct()
                    .ToListAsync())
                    .ToHashSet();

            var sameMessageCounts = textRoomMessageIds.Count == 0
                ? new Dictionary<long, int>()
                : (await _dbContext.Reports
                    .AsNoTracking()
                    .Where(r => r.ReportedTextRoomMessageId != null
                        && textRoomMessageIds.Contains(r.ReportedTextRoomMessageId.Value)
                        && r.Source == ReportSource.User)
                    .GroupBy(r => r.ReportedTextRoomMessageId!.Value)
                    .Select(g => new
                    {
                        MessageId = g.Key,
                        Count = g.Select(x => x.ReporterId).Distinct().Count()
                    })
                    .ToListAsync())
                    .ToDictionary(x => x.MessageId, x => x.Count);

            return new ReportContextSummary(reportIdsWithContext, sameMessageCounts);
        }

        public async Task<Report?> GetReportByIdAsync(Guid reportId)
        {
            return await _dbContext.Reports.FindAsync(reportId);
        }

        public async Task<Report?> GetReportDetailsByIdAsync(Guid reportId)
        {
            return await _dbContext.Reports
                .AsNoTracking()
                .Include(r => r.Reporter)
                .Include(r => r.ReportedUser)
                .Include(r => r.ReportedRoom)
                    .ThenInclude(room => room!.Host)
                .Include(r => r.ReportedTextRoom)
                .FirstOrDefaultAsync(r => r.Id == reportId);
        }

        public Task<Guid?> GetRoomHostIdAsync(Guid roomId)
        {
            return _dbContext.Rooms
                .AsNoTracking()
                .Where(r => r.Id == roomId)
                .Select(r => (Guid?)r.HostId)
                .FirstOrDefaultAsync();
        }

        public async Task<Dictionary<Guid, List<string>>> GetRoleNamesByUserIdsAsync(IReadOnlyCollection<Guid> userIds)
        {
            if (userIds.Count == 0)
                return new Dictionary<Guid, List<string>>();

            var rows = await (
                    from userRole in _dbContext.UserRoles
                    join role in _dbContext.Roles on userRole.RoleId equals role.Id
                    where userIds.Contains(userRole.UserId) && role.Name != null
                    select new { userRole.UserId, RoleName = role.Name! })
                .AsNoTracking()
                .ToListAsync();

            return rows
                .GroupBy(row => row.UserId)
                .ToDictionary(group => group.Key, group => group.Select(row => row.RoleName).ToList());
        }

        public async Task<SupportTicket?> GetTicketByIdAsync(Guid ticketId)
        {
            return await _dbContext.SupportTickets.FindAsync(ticketId);
        }

        public async Task<SupportTicket?> GetTicketDetailsByIdAsync(Guid ticketId)
        {
            return await _dbContext.SupportTickets
                .AsNoTracking()
                .Include(t => t.User)
                .FirstOrDefaultAsync(t => t.Id == ticketId);
        }

        public async Task<(int TotalCount, List<SupportTicket> Items)> GetPagedTicketsAsync(
            SupportTicketType? type, SupportTicketStatus? status, int pageNumber, int pageSize, bool excludeAdmins = false, ListFilters? filters = null)
        {
            var query = _dbContext.SupportTickets.AsNoTracking().AsQueryable();

            if (excludeAdmins)
            {
                var adminRoleIds = await GetAdminRoleIdsAsync();
                if (adminRoleIds.Count > 0)
                {
                    query = query.Where(t =>
                        t.UserId == null || !_dbContext.UserRoles.Any(ur => ur.UserId == t.UserId.Value && adminRoleIds.Contains(ur.RoleId)));
                }
            }

            if (type.HasValue)
                query = query.Where(t => t.Type == type.Value);

            // Filters on the typed StatusCode: the string Status column is free-form.
            if (status.HasValue)
                query = query.Where(t => t.StatusCode == status.Value);

            if (filters?.From is DateTime from) query = query.Where(t => t.CreatedAt >= from);
            if (filters?.To is DateTime to) query = query.Where(t => t.CreatedAt < to);
            if (filters?.Search?.Trim() is { Length: > 0 } term)
                query = query.Where(t => t.Message.Contains(term)
                    || (t.User!.FirstName + " " + t.User.LastName).Contains(term));
            var totalCount = await query.CountAsync();

            var items = await query
                .Include(t => t.User)
                .OrderPage(t => t.CreatedAt, t => t.Id, filters?.SortDir ?? SortDirection.Desc)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return (totalCount, items);
        }

        public async Task UpdateTicketAsync(SupportTicket ticket)
        {
            _dbContext.SupportTickets.Update(ticket);
            await _dbContext.SaveChangesAsync();
        }

        public async Task UpdateReportAsync(Report report)
        {
            _dbContext.Reports.Update(report);
            await _dbContext.SaveChangesAsync();
        }

        // Chat Support Methods
        public async Task<SupportChat?> GetUserOpenChatAsync(string userId)
        {
            return await _dbContext.SupportChats
                .Include(c => c.Messages)
                .Where(c => c.UserId == userId && (c.Status == SupportChatStatus.Pending || c.Status == SupportChatStatus.Active))
                .FirstOrDefaultAsync();
        }

        public async Task<SupportChat?> GetChatByIdAsync(Guid chatId)
        {
            return await _dbContext.SupportChats
                .Include(c => c.Messages)
                .FirstOrDefaultAsync(c => c.Id == chatId);
        }

        public async Task<int> GetPendingUserMessageCountAsync(Guid chatId)
        {
            return await _dbContext.SupportMessages
                .CountAsync(m => m.SupportChatId == chatId && !m.IsFromAdmin);
        }

        public async Task AddChatAsync(SupportChat chat)
        {
            await _dbContext.SupportChats.AddAsync(chat);
            await _dbContext.SaveChangesAsync();
        }

        public async Task AddMessageAsync(SupportMessage message)
        {
            await _dbContext.SupportMessages.AddAsync(message);
            await _dbContext.SaveChangesAsync();
        }

        public async Task UpdateChatAsync(SupportChat chat)
        {
            try
            {
                _dbContext.SupportChats.Update(chat);
                await _dbContext.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                throw; // Let the service layer handle it
            }
        }

        public Task ReleaseActiveChatsForStaffAsync(string adminId) =>
            ReleaseActiveChatsForStaffAsync(_dbContext, adminId);

        public static async Task ReleaseActiveChatsForStaffAsync(AppDbContext dbContext, string adminId)
        {
            var activeChats = await dbContext.SupportChats
                .Where(c => c.AdminId == adminId && c.Status == SupportChatStatus.Active)
                .ToListAsync();

            if (activeChats.Count == 0)
                return;

            foreach (var chat in activeChats)
            {
                chat.AdminId = null;
                chat.Status = SupportChatStatus.Pending;
            }

            try
            {
                await dbContext.SaveChangesAsync();
            }
            catch
            {
                // Chats left modified would make the caller's next, unrelated save fail as well.
                foreach (var chat in activeChats)
                    dbContext.Entry(chat).State = EntityState.Detached;
                throw;
            }
        }

        public async Task<List<SupportChat>> GetPendingChatsAsync(int pageNumber, int pageSize)
        {
            return await _dbContext.SupportChats
                .Include(c => c.Messages)
                .Where(c => c.Status == SupportChatStatus.Pending && c.AdminId == null)
                .OrderByDescending(c => c.CreatedAt)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();
        }

        public async Task<int> GetPendingChatsCountAsync()
        {
            return await _dbContext.SupportChats
                .CountAsync(c => c.Status == SupportChatStatus.Pending && c.AdminId == null);
        }

        public async Task<List<SupportChat>> GetAdminActiveChatsAsync(string adminId, int pageNumber, int pageSize)
        {
            return await _dbContext.SupportChats
                .Include(c => c.Messages)
                .Where(c => c.AdminId == adminId && c.Status == SupportChatStatus.Active)
                .OrderByDescending(c => c.CreatedAt)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();
        }

        public async Task<int> GetAdminActiveChatsCountAsync(string adminId)
        {
            return await _dbContext.SupportChats
                .CountAsync(c => c.AdminId == adminId && c.Status == SupportChatStatus.Active);
        }

        public async Task<List<SupportChat>> GetUserChatHistoryAsync(string userId, int pageNumber, int pageSize)
        {
            return await _dbContext.SupportChats
                .Include(c => c.Messages)
                .Where(c => c.UserId == userId && c.Status == SupportChatStatus.Closed)
                .OrderByDescending(c => c.ClosedAt)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();
        }

        public async Task<int> GetUserChatHistoryCountAsync(string userId)
        {
            return await _dbContext.SupportChats
                .CountAsync(c => c.UserId == userId && c.Status == SupportChatStatus.Closed);
        }
    }
}
