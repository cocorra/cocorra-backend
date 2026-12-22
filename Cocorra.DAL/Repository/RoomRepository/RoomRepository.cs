using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.GenericRepository;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

namespace Cocorra.DAL.Repository.RoomRepository
{
    public class RoomRepository : GenericRepositoryAsync<Room>, IRoomRepository
    {
        public RoomRepository(AppDbContext dbContext) : base(dbContext)
        {
        }

        public async Task<RoomParticipant?> GetParticipantAsync(Guid roomId, Guid userId)
        {
            return await _dbContext.RoomParticipants
                                 .Include(p => p.User)
                                 .FirstOrDefaultAsync(p => p.RoomId == roomId && p.UserId == userId);
        }

        public async Task<List<RoomParticipant>> GetRoomParticipantsAsync(Guid roomId)
        {
            return await _dbContext.RoomParticipants
                                 .Where(p => p.RoomId == roomId)
                                 .Include(p => p.User)
                                 .OrderByDescending(p => p.IsOnStage)
                                 .ThenBy(p => p.JoinedAt)
                                 .ToListAsync();
        }
        public async Task<List<Room>> GetActiveRoomsAsync(Guid viewerId, RoomCategory? categoryId = null, int pageNumber = 1, int pageSize = 20)
        {
            var query = _dbContext.Rooms
                .AsNoTracking()
                .Include(r => r.Host)
                .Include(r => r.Participants)
                .Where(r => r.Status == RoomStatus.Live || r.Status == RoomStatus.Scheduled)
                .Where(r => r.ShowInPublicFeed || r.HostId == viewerId);

            if (categoryId.HasValue)
            {
                query = query.Where(r => r.Category == categoryId.Value);
            }

            return await query
                .OrderBy(r => r.Status == RoomStatus.Live ? 0 : 1)
                .ThenByDescending(r => r.Participants.Count(p => p.Status == ParticipantStatus.Active))
                .ThenBy(r => r.StartDate)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();
        }

        public async Task<RoomReminder?> GetRoomReminderAsync(Guid roomId, Guid userId)
        {
            return await _dbContext.RoomReminders
                .FirstOrDefaultAsync(rr => rr.RoomId == roomId && rr.UserId == userId);
        }

        public async Task<int> GetRoomRemindersCountAsync(Guid roomId)
        {
            return await _dbContext.RoomReminders
                .CountAsync(rr => rr.RoomId == roomId);
        }
        public async Task<List<RoomReminder>> GetRemindersByRoomIdAsync(Guid roomId)
        {
            return await _dbContext.RoomReminders.Where(rr => rr.RoomId == roomId).ToListAsync();
        }

        public async Task RemoveRemindersAsync(IEnumerable<RoomReminder> reminders)
        {
            _dbContext.RoomReminders.RemoveRange(reminders);
            await Task.CompletedTask; // بنمسحهم بس عشان خلاص الروم بدأت
        }

        public async Task AddNotificationsAsync(IEnumerable<Notification> notifications)
        {
            await _dbContext.Notifications.AddRangeAsync(notifications);
        }
        public async Task AddRoomReminderAsync(RoomReminder reminder)
        {
            await _dbContext.RoomReminders.AddAsync(reminder);
            await _dbContext.SaveChangesAsync(); // ممكن تخلي الـ Save في الـ Service لو حابب
        }

        public async Task RemoveRoomReminderAsync(RoomReminder reminder)
        {
            _dbContext.RoomReminders.Remove(reminder);
            await _dbContext.SaveChangesAsync();
        }

        public async Task<List<RoomParticipant>> GetStageSpeakersAsync(Guid roomId)
        {
            return await _dbContext.RoomParticipants
                                 .Where(p => p.RoomId == roomId && p.IsOnStage == true)
                                 .Include(p => p.User)
                                 .ToListAsync();
        }

        // --- تنفيذ النواقص ---

        public async Task AddParticipantAsync(RoomParticipant participant)
        {
            await _dbContext.RoomParticipants.AddAsync(participant);
        }

        public async Task UpdateParticipantAsync(RoomParticipant participant)
        {
            _dbContext.RoomParticipants.Update(participant);
            await Task.CompletedTask;
        }

        public async Task RemoveParticipantAsync(RoomParticipant participant)
        {
            _dbContext.RoomParticipants.Remove(participant);
            await Task.CompletedTask;
        }

        public Task<Room?> GetByInviteTokenAsync(string inviteToken) =>
            _dbContext.Rooms
                .AsNoTracking()
                .Include(r => r.Host)
                .FirstOrDefaultAsync(r => r.InviteToken == inviteToken);

        public async Task<bool> TryReplaceInviteTokenAsync(Guid roomId, string? expectedToken, string newToken)
        {
            var rooms = _dbContext.Rooms.Where(r => r.Id == roomId && r.IsPrivate);
            rooms = expectedToken == null
                ? rooms.Where(r => r.InviteToken == null)
                : rooms.Where(r => r.InviteToken == expectedToken);

            return await rooms.ExecuteUpdateAsync(s => s.SetProperty(r => r.InviteToken, newToken)) == 1;
        }

        public async Task<bool> TryChangeParticipantStatusAsync(Guid roomId, Guid userId, ParticipantStatus from, ParticipantStatus to) =>
            await _dbContext.RoomParticipants
                .Where(p => p.RoomId == roomId && p.UserId == userId && p.Status == from)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, to)) == 1;

        private static readonly Expression<Func<Room, RoomTemplateRow>> ToTemplateRow = r => new RoomTemplateRow(
            r.Id, r.RoomTitle, r.Description, r.Category, r.DurationHours, r.IsPrivate, r.CreatedAt);

        public async Task<List<RoomTemplateRow>> GetHostRoomTemplateRowsAsync(Guid hostId, bool? isPrivate, int maxRecentRows)
        {
            var hostRooms = _dbContext.Rooms.AsNoTracking().Where(r => r.HostId == hostId);
            if (isPrivate.HasValue)
                hostRooms = hostRooms.Where(r => r.IsPrivate == isPrivate.Value);

            var recent = await hostRooms
                .OrderByDescending(r => r.CreatedAt)
                .ThenByDescending(r => r.Id)
                .Take(maxRecentRows)
                .Select(ToTemplateRow)
                .ToListAsync();

            var first = await hostRooms
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Id)
                .Select(ToTemplateRow)
                .FirstOrDefaultAsync();

            if (first != null && recent.All(r => r.RoomId != first.RoomId))
                recent.Add(first);

            return recent;
        }

        public async Task<(int TotalCount, List<AdminRoomRow> Items)> GetAdminRoomsPageAsync(AdminRoomListQuery query)
        {
            var filtered = Broadcast.Measure(ApplyAdminFilters(_dbContext.Rooms.AsNoTracking(), query), DateTime.UtcNow);
            if (query.CompletionStatus is RoomCompletion state)
                filtered = state == RoomCompletion.IncompleteUnder75
                    ? filtered.Where(x => x.State == RoomCompletion.Dropped || x.State == RoomCompletion.Partial)
                    : filtered.Where(x => x.State == state);
            var totalCount = await filtered.CountAsync();

            if (totalCount == 0 || (long)(query.PageNumber - 1) * query.PageSize >= totalCount)
                return (totalCount, new List<AdminRoomRow>());

            var projected = ProjectAdminRooms(filtered);
            var ordered = ApplySorting(projected, query.SortBy, query.SortDir);

            var rows = await ordered
                .Skip((query.PageNumber - 1) * query.PageSize)
                .Take(query.PageSize)
                .ToListAsync();

            var items = rows.Select(row =>
            {
                row.Room.Host = row.Host;
                return new AdminRoomRow(row.Room, row.ListenersCount)
                {
                    State = row.State, Seconds = row.Seconds, Percent = row.Percent
                };
            }).ToList();

            return (totalCount, items);
        }

        public async Task<List<AdminRoomHostRow>> GetAdminRoomHostsAsync(AdminRoomScope scope)
        {
            var countsByHost = FilterByScope(_dbContext.Rooms.AsNoTracking(), scope)
                .GroupBy(r => r.HostId)
                .Select(g => new { HostId = g.Key, RoomCount = g.Count() });

            var rows = await (
                    from hostGroup in countsByHost
                    join user in _dbContext.Users.AsNoTracking()
                        on hostGroup.HostId equals user.Id into users
                    from user in users.DefaultIfEmpty()
                    select new
                    {
                        hostGroup.HostId,
                        FirstName = user != null ? user.FirstName : null,
                        LastName = user != null ? user.LastName : null,
                        UserName = user != null ? user.UserName : null,
                        Email = user != null ? user.Email : null,
                        hostGroup.RoomCount
                    })
                .ToListAsync();

            return rows
                .Select(r => new AdminRoomHostRow(r.HostId, r.FirstName, r.LastName, r.UserName, r.Email, r.RoomCount))
                .ToList();
        }

        private static IQueryable<Room> FilterByScope(IQueryable<Room> rooms, AdminRoomScope scope) =>
            scope == AdminRoomScope.Ended
                ? rooms.Where(r => r.Status == RoomStatus.Ended)
                : rooms.Where(r => r.Status == RoomStatus.Live || r.Status == RoomStatus.Scheduled);

        private IQueryable<Room> ApplyAdminFilters(IQueryable<Room> rooms, AdminRoomListQuery query)
        {
            rooms = FilterByScope(rooms, query.Scope);

            if (query.Category.HasValue)
                rooms = rooms.Where(r => r.Category == query.Category.Value);

            if (query.HostId.HasValue)
                rooms = rooms.Where(r => r.HostId == query.HostId.Value);

            if (query.IsPrivate.HasValue)
                rooms = rooms.Where(r => r.IsPrivate == query.IsPrivate.Value);

            if (query.From.HasValue)
                rooms = rooms.Where(r => r.StartDate >= query.From.Value);

            if (query.To.HasValue)
                rooms = rooms.Where(r => r.StartDate < query.To.Value);

            if (query.HasFeedback.HasValue)
            {
                rooms = query.HasFeedback.Value
                    ? rooms.Where(r => _dbContext.RoomFeedbacks.Any(f => f.RoomId == r.Id))
                    : rooms.Where(r => !_dbContext.RoomFeedbacks.Any(f => f.RoomId == r.Id));
            }

            if (!string.IsNullOrWhiteSpace(query.Search))
                rooms = ApplySearchFilter(rooms, query.Search);

            return rooms;
        }

        // Mirrors RoomService.ResolveDisplayNameOrNull so Host search and sort follow the name the
        // dashboard shows: staff-created hosts often have blank names and display their UserName.
        private static readonly Expression<Func<ApplicationUser, string>> HostDisplayNameLower = u =>
            (u.FirstName + " " + u.LastName).Trim() != ""
                ? (u.FirstName + " " + u.LastName).Trim().ToLower()
                : u.UserName != null && u.UserName.Trim() != ""
                    ? u.UserName.Trim().ToLower()
                    : u.Email != null ? u.Email.Trim().ToLower() : "";

        private IQueryable<Room> ApplySearchFilter(IQueryable<Room> rooms, string search)
        {
            var trimmed = search.Trim();
            var lowerSearch = trimmed.ToLowerInvariant();
            var categoryTerm = string.Concat(trimmed.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();
            var matchingCategories = Enum.GetValues<RoomCategory>()
                .Where(c => c.ToString().ToLowerInvariant().Contains(categoryTerm, StringComparison.Ordinal))
                .ToArray();

            // Lowercase both sides with string.Contains rather than LIKE so SQLite's default binary
            // collation matches SQL Server and '%', '_', '[' remain literal characters.
            return rooms.Where(r =>
                r.RoomTitle.ToLower().Contains(lowerSearch)
                || (r.Description != null && r.Description.ToLower().Contains(lowerSearch))
                || _dbContext.Users
                    .Where(u => u.Id == r.HostId)
                    .Select(HostDisplayNameLower)
                    .Any(name => name.Contains(lowerSearch))
                || (r.Host != null && r.Host.Email != null && r.Host.Email.ToLower().Contains(lowerSearch))
                || matchingCategories.Contains(r.Category));
        }

        private IQueryable<ProjectedRoomRow> ProjectAdminRooms(IQueryable<Broadcast> rooms) =>
            // Ended rooms count lifetime participants, Live rooms count active listeners, and
            // Scheduled rooms count reminders; projecting once shares the SQL expression with OrderBy.
            rooms.Select(b => new ProjectedRoomRow
            {
                Room = b.Room,
                State = b.State, Seconds = b.Seconds, Percent = b.Percent,
                Host = b.Room.Host,
                HostSortName = _dbContext.Users
                    .Where(u => u.Id == b.Room.HostId)
                    .Select(HostDisplayNameLower)
                    .FirstOrDefault() ?? "",
                ListenersCount = b.Room.Status == RoomStatus.Ended
                    ? _dbContext.RoomParticipants.Count(p => p.RoomId == b.Room.Id)
                    : b.Room.Status == RoomStatus.Live
                        ? _dbContext.RoomParticipants.Count(p => p.RoomId == b.Room.Id && p.Status == ParticipantStatus.Active)
                        : b.Room.Status == RoomStatus.Scheduled
                            ? _dbContext.RoomReminders.Count(rr => rr.RoomId == b.Room.Id)
                            : 0
            });

        private static IOrderedQueryable<ProjectedRoomRow> ApplySorting(
            IQueryable<ProjectedRoomRow> projected,
            AdminRoomSortField sortBy,
            SortDirection sortDir) =>
            sortBy switch
            {
                AdminRoomSortField.Date => sortDir == SortDirection.Asc
                    ? projected.OrderBy(x => x.Room.StartDate).ThenBy(x => x.Room.Id)
                    : projected.OrderByDescending(x => x.Room.StartDate).ThenByDescending(x => x.Room.Id),
                AdminRoomSortField.Listeners => OrderByKey(projected, x => x.ListenersCount, sortDir),
                AdminRoomSortField.Duration => OrderByKey(projected, x => x.Room.InitialBookedDurationMinutes ?? x.Room.DurationHours * 60, sortDir),
                AdminRoomSortField.ActualDuration => OrderByKey(projected, x => x.Seconds, sortDir),
                AdminRoomSortField.CompletionPercent => OrderByKey(projected, x => x.Percent, sortDir),
                AdminRoomSortField.Title => OrderByKey(projected, x => x.Room.RoomTitle.ToLower(), sortDir),
                AdminRoomSortField.Category => OrderByKey(projected, CategoryRankExpression, sortDir),
                AdminRoomSortField.Host => OrderByKey(projected, x => x.HostSortName, sortDir),
                AdminRoomSortField.Status => OrderByKey(projected, StatusRankExpression, sortDir),
                _ => throw new ArgumentOutOfRangeException(nameof(sortBy), sortBy, null)
            };

        private static IOrderedQueryable<ProjectedRoomRow> OrderByKey<TKey>(
            IQueryable<ProjectedRoomRow> source,
            Expression<Func<ProjectedRoomRow, TKey>> keySelector,
            SortDirection sortDir) =>
            sortDir == SortDirection.Asc
                ? source.OrderBy(keySelector).ThenBy(x => x.Room.StartDate).ThenBy(x => x.Room.Id)
                : source.OrderByDescending(keySelector).ThenByDescending(x => x.Room.StartDate).ThenByDescending(x => x.Room.Id);

        // RoomStatus has Scheduled = 0 and Live = 1, whereas the contract orders Live(0) first.
        private static readonly Expression<Func<ProjectedRoomRow, int>> StatusRankExpression =
            x => x.Room.Status == RoomStatus.Live ? 0
                : x.Room.Status == RoomStatus.Scheduled ? 1
                : x.Room.Status == RoomStatus.Ended ? 2
                : 3;

        private static readonly Expression<Func<ProjectedRoomRow, int>> CategoryRankExpression = BuildCategoryRankExpression();

        private static Expression<Func<ProjectedRoomRow, int>> BuildCategoryRankExpression()
        {
            // Category is stored numerically in non-alphabetical order; build a CASE expression
            // from Enum.GetValues so alphabetical sorting translates on both SQL Server and SQLite.
            var orderedCategories = Enum.GetValues<RoomCategory>()
                .OrderBy(c => c.ToString(), StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.ToString(), StringComparer.Ordinal)
                .ToArray();

            var rowParam = Expression.Parameter(typeof(ProjectedRoomRow), "x");
            var roomProp = Expression.Property(rowParam, nameof(ProjectedRoomRow.Room));
            var categoryAsInt = Expression.Convert(
                Expression.Property(roomProp, nameof(Room.Category)),
                typeof(int));

            Expression body = Expression.Constant(orderedCategories.Length);
            for (var i = orderedCategories.Length - 1; i >= 0; i--)
            {
                body = Expression.Condition(
                    Expression.Equal(categoryAsInt, Expression.Constant((int)orderedCategories[i])),
                    Expression.Constant(i),
                    body);
            }

            return Expression.Lambda<Func<ProjectedRoomRow, int>>(body, rowParam);
        }

        private sealed class ProjectedRoomRow
        {
            public Room Room { get; init; } = null!;
            public ApplicationUser? Host { get; init; }
            public string HostSortName { get; init; } = "";
            public int ListenersCount { get; init; }
            public RoomCompletion State { get; init; }
            public double? Seconds { get; init; }
            public double? Percent { get; init; }
        }

        public async Task<List<Room>> GetRoomsWithExpiredHostGraceAsync(DateTime disconnectedBefore)
        {
            // Tracked, not AsNoTracking: the caller ends these rooms through the same context.
            return await _dbContext.Rooms
                .Where(r => r.Status == RoomStatus.Live
                            && r.HostDisconnectedAt != null
                            && r.HostDisconnectedAt < disconnectedBefore)
                .OrderBy(r => r.HostDisconnectedAt)
                .ToListAsync();
        }

        public async Task<List<Room>> GetLiveRoomsStartedBeforeAsync(DateTime wentLiveBefore)
        {
            // Tracked, not AsNoTracking: the caller ends these rooms through the same context.
            return await _dbContext.Rooms
                .Where(r => r.Status == RoomStatus.Live
                            && r.WentLiveAt != null
                            && r.WentLiveAt < wentLiveBefore)
                .OrderBy(r => r.WentLiveAt)
                .ToListAsync();
        }
    }
}