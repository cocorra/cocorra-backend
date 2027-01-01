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
using System.Threading;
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
        public async Task<List<Room>> GetActiveRoomsAsync(Guid viewerId, RoomCategory? categoryId = null, int pageNumber = 1, int pageSize = 20, int? roomCategoryId = null)
        {
            var query = _dbContext.Rooms
                .AsNoTracking()
                .Include(r => r.Host)
                .Include(r => r.Participants)
                .Where(r => r.Status == RoomStatus.Live || r.Status == RoomStatus.Scheduled)
                .Where(r => r.ShowInPublicFeed || r.HostId == viewerId);

            if (roomCategoryId.HasValue)
            {
                query = query.WhereEffectiveCategoryId(roomCategoryId.Value);
            }
            else if (categoryId.HasValue)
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

        public Task UpdateParticipantAsync(RoomParticipant participant)
        {
            if (_dbContext.Entry(participant).State == EntityState.Detached)
                _dbContext.RoomParticipants.Update(participant);

            return Task.CompletedTask;
        }

        public Task ResetParticipantStageStateAsync(RoomParticipant participant)
        {
            participant.IsOnStage = false;
            participant.IsMuted = true;
            participant.IsHandRaised = false;
            participant.LastUnmutedAt = null;

            var entry = _dbContext.Entry(participant);
            if (entry.State == EntityState.Detached)
                _dbContext.RoomParticipants.Attach(participant);

            // Force EF Core to write these reset columns even when they match the loaded
            // snapshot, so a concurrent unmute or stage approval between load and save
            // cannot survive an exit. Leave untouched columns like ExtraMinutesGranted alone.
            entry.Property(p => p.IsOnStage).IsModified = true;
            entry.Property(p => p.IsMuted).IsModified = true;
            entry.Property(p => p.IsHandRaised).IsModified = true;
            entry.Property(p => p.LastUnmutedAt).IsModified = true;

            return Task.CompletedTask;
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
            r.Id, r.RoomTitle, r.Description, r.Category, r.CategoryId, r.DurationHours, r.IsPrivate, r.CreatedAt);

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

            if (query.RoomCategoryId.HasValue)
                rooms = rooms.WhereEffectiveCategoryId(query.RoomCategoryId.Value);
            else if (query.Category.HasValue)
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
            var spacelessSearch = string.Concat(trimmed.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();

            var matchingCategoryIds = _dbContext.RoomCategories
                .AsNoTracking()
                .Where(c =>
                    c.NameAr.ToLower().Contains(lowerSearch)
                    || c.NormalizedNameAr.Contains(lowerSearch)
                    || c.NameEn.ToLower().Contains(lowerSearch)
                    || c.NameEn.Replace(" ", "").ToLower().Contains(spacelessSearch))
                .Select(c => c.Id);

            // Lowercase both sides with string.Contains rather than LIKE so SQLite's default binary
            // collation matches SQL Server and '%', '_', '[' remain literal characters.
            return rooms.WithEffectiveCategory()
                .Where(x =>
                    x.Room.RoomTitle.ToLower().Contains(lowerSearch)
                    || (x.Room.Description != null && x.Room.Description.ToLower().Contains(lowerSearch))
                    || _dbContext.Users
                        .Where(u => u.Id == x.Room.HostId)
                        .Select(HostDisplayNameLower)
                        .Any(name => name.Contains(lowerSearch))
                    || (x.Room.Host != null && x.Room.Host.Email != null && x.Room.Host.Email.ToLower().Contains(lowerSearch))
                    || matchingCategoryIds.Contains(x.EffectiveCategoryId))
                .Select(x => x.Room);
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
                CategorySortName = _dbContext.RoomCategories
                    .Where(c => c.Id == b.EffectiveCategoryId)
                    .Select(c => c.NameEn.ToLower())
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
                AdminRoomSortField.Category => OrderByKey(projected, x => x.CategorySortName, sortDir),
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

        private sealed class ProjectedRoomRow
        {
            public Room Room { get; init; } = null!;
            public ApplicationUser? Host { get; init; }
            public string HostSortName { get; init; } = "";
            public string CategorySortName { get; init; } = "";
            public int ListenersCount { get; init; }
            public RoomCompletion State { get; init; }
            public double? Seconds { get; init; }
            public double? Percent { get; init; }
        }

        public async Task<List<Room>> GetRoomsWithExpiredHostGraceAsync(DateTime disconnectedBefore)
        {
            // Tracked, not AsNoTracking: the caller ends these rooms through the same context.
            return await _dbContext.Rooms
                .Where(HostGraceExpired(disconnectedBefore))
                .OrderBy(r => r.HostDisconnectedAt)
                .ToListAsync();
        }

        public Task<bool> IsHostGraceExpiredAsync(Guid roomId, DateTime disconnectedBefore) =>
            _dbContext.Rooms
                .Where(HostGraceExpired(disconnectedBefore))
                .AnyAsync(r => r.Id == roomId);

        private static Expression<Func<Room, bool>> HostGraceExpired(DateTime disconnectedBefore) =>
            r => r.Status == RoomStatus.Live
                 && r.HostDisconnectedAt != null
                 && r.HostDisconnectedAt < disconnectedBefore;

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

        public async Task<List<ActiveSpeakerTurnRow>> GetActiveUnmutedStageSpeakersAsync(
            CancellationToken ct = default)
        {
            var rows = await (
                    from room in _dbContext.Rooms.AsNoTracking()
                    where room.Status == RoomStatus.Live
                    join participant in _dbContext.RoomParticipants.AsNoTracking()
                        on room.Id equals participant.RoomId
                    where participant.Status == ParticipantStatus.Active
                          && participant.IsOnStage
                          && !participant.IsMuted
                          && participant.LastUnmutedAt != null
                          && participant.UserId != room.HostId
                    join user in _dbContext.Users.AsNoTracking()
                        on participant.UserId equals user.Id into users
                    from user in users.DefaultIfEmpty()
                    orderby participant.LastUnmutedAt
                    select new
                    {
                        room.Id,
                        participant.UserId,
                        room.DefaultSpeakerDurationMinutes,
                        participant.ExtraMinutesGranted,
                        participant.TotalSpokenSeconds,
                        participant.LastUnmutedAt,
                        FirstName = user != null ? user.FirstName : null,
                        LastName = user != null ? user.LastName : null,
                        UserName = user != null ? user.UserName : null,
                        Email = user != null ? user.Email : null
                    })
                .ToListAsync(ct);

            return rows
                .Where(row => row.LastUnmutedAt.HasValue)
                .Select(row => new ActiveSpeakerTurnRow(
                    row.Id,
                    row.UserId,
                    row.DefaultSpeakerDurationMinutes,
                    row.ExtraMinutesGranted,
                    row.TotalSpokenSeconds,
                    row.LastUnmutedAt!.Value,
                    row.FirstName,
                    row.LastName,
                    row.UserName,
                    row.Email))
                .ToList();
        }

        public async Task<bool> TryEndExhaustedSpeakerTurnAsync(
            EndSpeakerTurnRequest request,
            CancellationToken ct = default)
        {
            var updatedRows = await _dbContext.RoomParticipants
                .Where(p => p.RoomId == request.RoomId
                            && p.UserId == request.UserId
                            && p.Status == ParticipantStatus.Active
                            && p.IsOnStage
                            && !p.IsMuted
                            && p.LastUnmutedAt == request.ExpectedLastUnmutedAt
                            && p.ExtraMinutesGranted == request.ExpectedExtraMinutesGranted
                            && _dbContext.Rooms.Any(r => r.Id == p.RoomId && r.Status == RoomStatus.Live))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.IsMuted, true)
                    .SetProperty(p => p.LastUnmutedAt, (DateTime?)null)
                    .SetProperty(p => p.TotalSpokenSeconds, p => p.TotalSpokenSeconds + request.SpokenSecondsToAdd),
                    ct);

            return updatedRows == 1;
        }

        public async Task<bool> TrySelfMuteSpeakerTurnAsync(
            MuteSpeakerTurnRequest request,
            CancellationToken ct = default)
        {
            var updatedRows = await _dbContext.RoomParticipants
                .Where(p => p.RoomId == request.RoomId
                            && p.UserId == request.UserId
                            && !p.IsMuted
                            && p.LastUnmutedAt == request.ExpectedLastUnmutedAt)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.IsMuted, true)
                    .SetProperty(p => p.LastUnmutedAt, (DateTime?)null)
                    .SetProperty(p => p.TotalSpokenSeconds, p => p.TotalSpokenSeconds + request.SpokenSecondsToAdd),
                    ct);

            return updatedRows == 1;
        }

        public async Task<bool> TryUnmuteSpeakerTurnAsync(
            UnmuteSpeakerTurnRequest request,
            CancellationToken ct = default)
        {
            var updatedRows = await _dbContext.RoomParticipants
                .Where(p => p.RoomId == request.RoomId
                            && p.UserId == request.UserId
                            && p.Status == ParticipantStatus.Active
                            && p.IsOnStage
                            && p.IsMuted
                            && p.ExtraMinutesGranted >= request.MinimumExtraMinutesGranted
                            && p.TotalSpokenSeconds == request.ExpectedTotalSpokenSeconds
                            && _dbContext.Rooms.Any(r => r.Id == p.RoomId && r.Status == RoomStatus.Live))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.IsMuted, false)
                    .SetProperty(p => p.LastUnmutedAt, request.UnmutedAtUtc),
                    ct);

            return updatedRows == 1;
        }

        public async Task<SpeakerTurnStateRow?> GetFreshSpeakerTurnStateAsync(
            Guid roomId,
            Guid userId,
            CancellationToken ct = default)
        {
            return await (
                    from room in _dbContext.Rooms.AsNoTracking()
                    where room.Id == roomId
                    join participant in _dbContext.RoomParticipants.AsNoTracking()
                        on room.Id equals participant.RoomId
                    where participant.UserId == userId
                    select new SpeakerTurnStateRow(
                        room.Status,
                        room.DefaultSpeakerDurationMinutes,
                        participant.Status,
                        participant.IsOnStage,
                        participant.IsMuted,
                        participant.ExtraMinutesGranted,
                        participant.TotalSpokenSeconds,
                        participant.LastUnmutedAt))
                .FirstOrDefaultAsync(ct);
        }

        public async Task<int?> TryGrantExtraTimeAsync(
            GrantExtraTimeRequest request,
            CancellationToken ct = default)
        {
            if (_dbContext.Database.CurrentTransaction is not null)
                return await ExecuteGrantExtraTimeUpdateAsync(request, ct);

            // Wrap update and read in one transaction through the execution strategy so two
            // concurrent grants serialize and each receives the exact total it stored.
            var strategy = _dbContext.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);

                var storedTotal = await ExecuteGrantExtraTimeUpdateAsync(request, ct);
                if (!storedTotal.HasValue)
                {
                    await transaction.RollbackAsync(ct);
                    return null;
                }

                await transaction.CommitAsync(ct);
                return storedTotal;
            });
        }

        private async Task<int?> ExecuteGrantExtraTimeUpdateAsync(
            GrantExtraTimeRequest request,
            CancellationToken ct)
        {
            var updatedRows = await _dbContext.RoomParticipants
                .Where(p => p.RoomId == request.RoomId
                            && p.UserId == request.UserId
                            && p.Status == ParticipantStatus.Active
                            && p.IsOnStage
                            && p.IsMuted == request.ExpectedIsMuted)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.ExtraMinutesGranted, p => p.ExtraMinutesGranted + request.MinutesToAdd),
                    ct);

            if (updatedRows != 1)
                return null;

            return await _dbContext.RoomParticipants
                .AsNoTracking()
                .Where(p => p.RoomId == request.RoomId && p.UserId == request.UserId)
                .Select(p => p.ExtraMinutesGranted)
                .SingleAsync(ct);
        }

        public async Task<List<ExhaustedMutedSpeakerRow>> GetExhaustedMutedStageSpeakersAsync(
            CancellationToken ct = default)
        {
            return await (
                    from room in _dbContext.Rooms.AsNoTracking()
                    where room.Status == RoomStatus.Live
                    join participant in _dbContext.RoomParticipants.AsNoTracking()
                        on room.Id equals participant.RoomId
                    where participant.Status == ParticipantStatus.Active
                          && participant.IsOnStage
                          && participant.IsMuted
                          && participant.UserId != room.HostId
                          && (room.DefaultSpeakerDurationMinutes + participant.ExtraMinutesGranted) * 60.0
                             <= participant.TotalSpokenSeconds
                    select new ExhaustedMutedSpeakerRow(room.Id, participant.UserId))
                .ToListAsync(ct);
        }
    }
}