using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.BLL.Services.RecycleBin;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.DTOS.TextRoomDto;
using Cocorra.DAL.DTOS.WordDictionaryDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.TextRooms;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cocorra.Tests.RecycleBin;

public class RecycleBinSoftDeleteTests : IDisposable
{
    private readonly TextRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task DeleteAsync_WordDictionaryEntry_SoftDeletesWithMetadataAndInvalidatesWordFilter()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var entry = await RecycleBinTestData.CreateDictionaryEntryAsync(
            _host, admin, term: "forbiddenword", matchType: WordMatchType.WholeWord, action: WordAction.BlockMessage);

        var beforeDelete = await _host.With<IWordFilter, WordFilterResult>(f =>
            f.EvaluateAsync("this contains forbiddenword here"));
        Assert.True(beforeDelete.IsBlocked);

        _host.Clock.Advance(TimeSpan.FromMinutes(15));
        var deletedAt = _host.Clock.UtcNow;

        var deleted = await _host.With<IWordDictionaryService, Response<string>>(s =>
            s.DeleteAsync(entry.Id, admin));

        Assert.True(deleted.Succeeded);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        var viaDefaultQuery = await _host.WithDb(db =>
            db.WordDictionaryEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == entry.Id));
        Assert.Null(viaDefaultQuery);

        var persisted = await _host.WithDb(db =>
            db.WordDictionaryEntries.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(e => e.Id == entry.Id));
        Assert.NotNull(persisted);
        Assert.True(persisted!.IsDeleted);
        Assert.Equal(deletedAt, persisted.DeletedAt);
        Assert.Equal(admin.UserId, persisted.DeletedById);
        Assert.Null(persisted.DeleteReason);

        var afterDelete = await _host.With<IWordFilter, WordFilterResult>(f =>
            f.EvaluateAsync("this contains forbiddenword here"));
        Assert.False(afterDelete.IsBlocked);
        Assert.Empty(afterDelete.Hits);
    }

    [Fact]
    public async Task RestoreAsync_BinnedWordDictionaryWithRecreatedLiveDuplicate_ReturnsConflictAndKeepsOldBinned()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var oldEntry = await RecycleBinTestData.BinDictionaryEntryAsync(
            _host, admin, term: "toxicterm", matchType: WordMatchType.WholeWord, action: WordAction.BlockMessage);
        var originalDeletedAt = _host.Clock.UtcNow;

        var recreated = await _host.With<IWordDictionaryService, Response<WordDictionaryEntryDto>>(s =>
            s.CreateAsync(new WordDictionaryUpsertDto
            {
                Term = "TOXICTERM",
                MatchType = WordMatchType.WholeWord,
                Category = WordCategory.Harassment,
                Severity = ModerationSeverity.High,
                Action = WordAction.MaskWord
            }, admin));

        Assert.True(recreated.Succeeded, $"Expected recreating binned term to succeed, got {recreated.StatusCode}: {recreated.Message}");
        Assert.NotEqual(oldEntry.Id, recreated.Data!.Id);

        var auditCountBeforeRestore = _host.Audit.Entries.Count;

        var restoreConflict = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(AuditEntityTypes.WordDictionaryEntry, oldEntry.Id.ToString(), admin));

        Assert.False(restoreConflict.Succeeded);
        Assert.Equal(HttpStatusCode.Conflict, restoreConflict.StatusCode);
        Assert.Equal(auditCountBeforeRestore, _host.Audit.Entries.Count);

        var oldPersisted = await _host.WithDb(db =>
            db.WordDictionaryEntries.IgnoreQueryFilters().AsNoTracking().SingleAsync(e => e.Id == oldEntry.Id));
        Assert.True(oldPersisted.IsDeleted);
        Assert.Equal(originalDeletedAt, oldPersisted.DeletedAt);
        Assert.Equal(admin.UserId, oldPersisted.DeletedById);

        var livePersisted = await _host.WithDb(db =>
            db.WordDictionaryEntries.AsNoTracking().SingleAsync(e => e.Id == recreated.Data.Id));
        Assert.False(livePersisted.IsDeleted);
    }

    [Fact]
    public async Task RestoreAsync_BinnedWordDictionaryWithoutConflict_RestoresRowAndInvalidatesWordFilter()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var entry = await RecycleBinTestData.BinDictionaryEntryAsync(
            _host, admin, term: "restorableterm", matchType: WordMatchType.WholeWord, action: WordAction.BlockMessage, isActive: true);

        var whileBinned = await _host.With<IWordFilter, WordFilterResult>(f =>
            f.EvaluateAsync("using restorableterm now"));
        Assert.False(whileBinned.IsBlocked);

        var restored = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(AuditEntityTypes.WordDictionaryEntry, entry.Id.ToString(), admin));

        Assert.True(restored.Succeeded);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);

        var liveRow = await _host.WithDb(db =>
            db.WordDictionaryEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == entry.Id));
        Assert.NotNull(liveRow);
        Assert.False(liveRow!.IsDeleted);
        Assert.Null(liveRow.DeletedAt);
        Assert.Null(liveRow.DeletedById);
        Assert.Null(liveRow.DeleteReason);

        var afterRestore = await _host.With<IWordFilter, WordFilterResult>(f =>
            f.EvaluateAsync("using restorableterm now"));
        Assert.True(afterRestore.IsBlocked);
        Assert.NotEmpty(afterRestore.Hits);
    }

    [Fact]
    public async Task WordDictionaryOperations_BinnedEntry_ExcludedFromListAndReturnNotFoundOnMutations()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var live = await RecycleBinTestData.CreateDictionaryEntryAsync(_host, admin, term: "liveword");
        var binned = await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "binnedword");
        var auditCountBefore = _host.Audit.Entries.Count;

        var list = await _host.With<IWordDictionaryService, PagedResponse<WordDictionaryEntryDto>>(s =>
            s.GetPagedAsync(new WordDictionaryQueryDto()));

        Assert.Equal(1, list.TotalCount);
        Assert.Equal(live.Id, Assert.Single(list.Data!).Id);

        var update = await _host.With<IWordDictionaryService, Response<WordDictionaryEntryDto>>(s =>
            s.UpdateAsync(binned.Id, new WordDictionaryUpsertDto
            {
                Term = "binnedword",
                MatchType = WordMatchType.WholeWord,
                Category = WordCategory.Spam,
                Severity = ModerationSeverity.Low,
                Action = WordAction.MaskWord
            }, admin));
        var setActive = await _host.With<IWordDictionaryService, Response<WordDictionaryEntryDto>>(s =>
            s.SetActiveAsync(binned.Id, isActive: false, admin));
        var deleteAgain = await _host.With<IWordDictionaryService, Response<string>>(s =>
            s.DeleteAsync(binned.Id, admin));

        Assert.Equal(HttpStatusCode.NotFound, update.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, setActive.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, deleteAgain.StatusCode);
        Assert.Equal(auditCountBefore, _host.Audit.Entries.Count);
    }

    [Fact]
    public async Task DeleteScheduleAsync_DueSchedule_SoftDeletesExcludesFromListAndPreventsSpawning()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var live = await RecycleBinTestData.CreateScheduleAsync(
            _host, admin, name: "Live Schedule", spawnEveryMinutes: 60, firstSpawnAt: _host.Clock.UtcNow.AddHours(5));
        var due = await RecycleBinTestData.CreateScheduleAsync(
            _host, admin, name: "Due Schedule", spawnEveryMinutes: 60, isEnabled: true, firstSpawnAt: _host.Clock.UtcNow);

        _host.Clock.Advance(TimeSpan.FromMinutes(30));
        var deletedAt = _host.Clock.UtcNow;

        var deleted = await _host.With<ITextRoomAdminService, Response<string>>(s =>
            s.DeleteScheduleAsync(due.Id, admin));

        Assert.True(deleted.Succeeded);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        var viaDefaultQuery = await _host.WithDb(db =>
            db.TextRoomSchedules.AsNoTracking().SingleOrDefaultAsync(s => s.Id == due.Id));
        Assert.Null(viaDefaultQuery);

        var persisted = await _host.WithDb(db =>
            db.TextRoomSchedules.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(s => s.Id == due.Id));
        Assert.NotNull(persisted);
        Assert.True(persisted!.IsDeleted);
        Assert.Equal(deletedAt, persisted.DeletedAt);
        Assert.Equal(admin.UserId, persisted.DeletedById);
        Assert.Null(persisted.DeleteReason);

        var schedules = await _host.With<ITextRoomAdminService, Response<List<TextRoomScheduleDto>>>(s =>
            s.GetSchedulesAsync());
        Assert.True(schedules.Succeeded);
        Assert.Equal(live.Id, Assert.Single(schedules.Data!).Id);

        var spawned = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());
        Assert.Equal(0, spawned);
        Assert.Equal(0, await _host.WithDb(db => db.TextRooms.CountAsync(r => r.ScheduleId == due.Id)));
    }

    [Fact]
    public async Task SpawnDueSchedulesAsync_RestoredScheduleAfterManyMissedIntervals_SpawnsExactlyOneRoomWithoutBurst()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var schedule = await RecycleBinTestData.BinScheduleAsync(
            _host,
            admin,
            name: "Delayed Schedule",
            spawnEveryMinutes: 60,
            isEnabled: true,
            firstSpawnAt: _host.Clock.UtcNow,
            closePreviousOnSpawn: false);

        _host.Clock.Advance(TimeSpan.FromHours(10).Add(TimeSpan.FromMinutes(5)));

        Assert.Equal(0, await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync()));

        var restored = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(AuditEntityTypes.TextRoomSchedule, schedule.Id.ToString(), admin));
        Assert.True(restored.Succeeded);

        var visibleSchedules = await _host.With<ITextRoomAdminService, Response<List<TextRoomScheduleDto>>>(s =>
            s.GetSchedulesAsync());
        Assert.Contains(visibleSchedules.Data!, s => s.Id == schedule.Id);

        var firstSpawn = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());
        var secondSpawn = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());

        Assert.Equal(1, firstSpawn);
        Assert.Equal(0, secondSpawn);
        Assert.Equal(1, await _host.WithDb(db => db.TextRooms.CountAsync(r => r.ScheduleId == schedule.Id)));

        var nextSpawnAt = await _host.WithDb(db =>
            db.TextRoomSchedules.AsNoTracking()
                .Where(s => s.Id == schedule.Id)
                .Select(s => s.NextSpawnAt)
                .SingleAsync());
        Assert.True(nextSpawnAt > _host.Clock.UtcNow);
    }

    [Fact]
    public async Task DeleteMessageAsync_ReasonWithPadding_StoresTrimmedDeleteReasonAndSoftDeleteMetadata()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var sender = await _host.CreateUserAsync(AppRoles.User, "Chat", "User");
        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender);
        var msg = await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, sender.Id, "Unsolicited link");

        _host.Clock.Advance(TimeSpan.FromMinutes(2));
        var deletedAt = _host.Clock.UtcNow;

        var result = await _host.With<ITextRoomModerationService, Response<string>>(s =>
            s.DeleteMessageAsync(msg.Id, "   Unsolicited commercial link   ", admin));

        Assert.True(result.Succeeded);

        var persisted = await _host.WithDb(db =>
            db.TextRoomMessages.AsNoTracking().SingleAsync(m => m.Id == msg.Id));
        Assert.True(persisted.IsDeleted);
        Assert.Equal(deletedAt, persisted.DeletedAt);
        Assert.Equal(admin.UserId, persisted.DeletedById);
        Assert.Equal("Unsolicited commercial link", persisted.DeleteReason);
    }

    [Fact]
    public async Task PurgeExpiredMessagesAsync_OldSoftDeletedAndLiveMessages_KeepsSoftDeletedAndDeletesLive()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var sender = await _host.CreateUserAsync(AppRoles.User, "Retention", "Sender");
        var room = await TextRoomTestFixtures.CreateRoomAsync(_host, admin);
        var now = _host.Clock.UtcNow;

        var (liveOldId, binnedOldId) = await _host.WithDb(async db =>
        {
            var liveOld = new TextRoomMessage
            {
                TextRoomId = room.RoomId,
                SenderId = sender.Id,
                Content = "expired-live-message",
                CreatedAt = now.AddHours(-100),
                IsReported = false,
                IsDeleted = false
            };
            var binnedOld = new TextRoomMessage
            {
                TextRoomId = room.RoomId,
                SenderId = sender.Id,
                Content = "expired-binned-message",
                CreatedAt = now.AddHours(-100),
                IsReported = false,
                IsDeleted = true,
                DeletedAt = now.AddHours(-90),
                DeletedById = admin.UserId,
                DeleteReason = "Kept in bin past retention"
            };

            db.TextRoomMessages.AddRange(liveOld, binnedOld);
            await db.SaveChangesAsync();
            return (liveOld.Id, binnedOld.Id);
        });

        var purgedCount = await _host.With<ITextRoomMaintenance, int>(m => m.PurgeExpiredMessagesAsync());

        Assert.Equal(1, purgedCount);

        var remaining = await _host.WithDb(db =>
            db.TextRoomMessages.AsNoTracking().ToListAsync());
        var kept = Assert.Single(remaining);
        Assert.Equal(binnedOldId, kept.Id);
        Assert.NotEqual(liveOldId, kept.Id);
        Assert.True(kept.IsDeleted);
        Assert.Equal("Kept in bin past retention", kept.DeleteReason);
    }

    [Fact]
    public async Task GetMessagesAsync_MessageRestoredFromBin_ReappearsInRoomHistory()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var member = await _host.CreateUserAsync(AppRoles.User, "History", "Member");
        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, member);

        var m1 = await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, member.Id, "first");
        _host.Clock.Advance(TimeSpan.FromSeconds(1));
        var m2 = await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, member.Id, "second");
        _host.Clock.Advance(TimeSpan.FromSeconds(1));
        var m3 = await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, member.Id, "third");

        var deleted = await _host.With<ITextRoomModerationService, Response<string>>(s =>
            s.DeleteMessageAsync(m2.Id, "Accidental moderation delete", admin));
        Assert.True(deleted.Succeeded);

        var whileDeleted = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
            s.GetMessagesAsync(room.RoomId, member.Id, beforeId: null, limit: 50));
        Assert.True(whileDeleted.Succeeded);
        Assert.Equal(new[] { m1.Id, m3.Id }, whileDeleted.Data!.Select(m => m.Id).ToArray());

        var restored = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(AuditEntityTypes.TextRoomMessage, m2.Id.ToString(), admin));
        Assert.True(restored.Succeeded);

        var afterRestore = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
            s.GetMessagesAsync(room.RoomId, member.Id, beforeId: null, limit: 50));
        Assert.True(afterRestore.Succeeded);
        Assert.Equal(new[] { m1.Id, m2.Id, m3.Id }, afterRestore.Data!.Select(m => m.Id).ToArray());
        Assert.Equal(new[] { "first", "second", "third" }, afterRestore.Data!.Select(m => m.Content).ToArray());
    }

    [Fact]
    public async Task PurgeAsync_ReportedTextRoomMessage_LeavesReportAndContextEntriesIntact()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var sender = await _host.CreateUserAsync(AppRoles.User, "Reported", "Sender");
        var reporter = await _host.CreateUserAsync(AppRoles.User, "Room", "Reporter");

        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender, title: "Moderation Room");
        await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, reporter.Id, TextRoomTestFixtures.NewConnectionId());

        var beforeMsg = await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, sender.Id, "context-before");
        var reportedMsg = await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, sender.Id, "reported-harassment");
        var afterMsg = await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, sender.Id, "context-after");

        var reportResult = await _host.With<ITextRoomReportService, Response<TextRoomReportResultDto>>(s =>
            s.ReportMessageAsync(reporter.Id, reportedMsg.Id, new ReportTextRoomMessageDto
            {
                Category = ReportCategory.Harassment,
                Description = "Abusive message in room"
            }));
        Assert.True(reportResult.Succeeded);
        var reportId = reportResult.Data!.ReportId;

        var flagged = await _host.WithDb(db =>
            db.TextRoomMessages.AsNoTracking().SingleAsync(m => m.Id == reportedMsg.Id));
        Assert.True(flagged.IsReported);

        var deleted = await _host.With<ITextRoomModerationService, Response<string>>(s =>
            s.DeleteMessageAsync(reportedMsg.Id, "Confirmed harassment", admin));
        Assert.True(deleted.Succeeded);

        var purged = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(AuditEntityTypes.TextRoomMessage, reportedMsg.Id.ToString(), "Purged after report capture", admin));
        Assert.True(purged.Succeeded);
        Assert.Equal(HttpStatusCode.OK, purged.StatusCode);

        var deletedRow = await _host.WithDb(db =>
            db.TextRoomMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == reportedMsg.Id));
        Assert.Null(deletedRow);

        var (report, contextEntries) = await _host.WithDb(async db =>
        {
            var r = await db.Reports.AsNoTracking().SingleOrDefaultAsync(x => x.Id == reportId);
            var entries = await db.ReportMessageContextEntries
                .AsNoTracking()
                .Where(c => c.ReportId == reportId)
                .OrderBy(c => c.Offset)
                .ToListAsync();
            return (r, entries);
        });

        Assert.NotNull(report);
        Assert.Equal(reportedMsg.Id, report!.ReportedTextRoomMessageId);
        Assert.Equal(ReportCategory.Harassment, report.Category);
        Assert.Equal(
            new[] { beforeMsg.Id, reportedMsg.Id, afterMsg.Id },
            contextEntries.Select(e => e.TextRoomMessageId).ToArray());
        Assert.Equal(
            new[] { "context-before", "reported-harassment", "context-after" },
            contextEntries.Select(e => e.Content).ToArray());

        var contextView = await _host.With<ITextRoomReportService, Response<ReportMessageContextDto>>(s =>
            s.GetReportContextAsync(reportId, admin));
        Assert.True(contextView.Succeeded);
        Assert.Equal(reportedMsg.Id, contextView.Data!.ReportedMessageId);
        Assert.Equal(3, contextView.Data.Messages.Count);
    }
}
