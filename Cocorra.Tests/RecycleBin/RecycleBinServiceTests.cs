using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.RecycleBin;
using Cocorra.DAL.DTOS.RecycleBinDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cocorra.Tests.RecycleBin;

public class RecycleBinServiceTests : IDisposable
{
    private readonly TextRoomTestHost _host = new();

    [Theory]
    [InlineData(SortDirection.Asc, "firstterm")]
    [InlineData(SortDirection.Desc, "secondterm")]
    public async Task DeletedByAndDateBoundsAreAppliedBeforePaging(SortDirection direction, string expected) =>
        await AssertDeletedByAndDateBoundsAreAppliedBeforePaging(_host, direction, expected);

    internal static async Task AssertDeletedByAndDateBoundsAreAppliedBeforePaging(TextRoomTestHost host,
        SortDirection direction, string expected)
    {
        var admin = TextRoomTestHost.AdminActor(await host.CreateUserAsync(AppRoles.Admin));
        var other = TextRoomTestHost.AdminActor(await host.CreateUserAsync(AppRoles.Admin));
        var start = host.Clock.UtcNow;
        await RecycleBinTestData.BinDictionaryEntryAsync(host, admin, term: "firstterm");
        host.Clock.Set(TextRoomTestHost.DefaultNow.AddHours(1));
        await RecycleBinTestData.BinDictionaryEntryAsync(host, other, term: "hidden");
        await RecycleBinTestData.BinDictionaryEntryAsync(host, admin, term: "secondterm");
        host.Clock.Set(TextRoomTestHost.DefaultNow.AddHours(2));
        await RecycleBinTestData.BinDictionaryEntryAsync(host, admin, term: "excluded");
        var result = await host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
            s.GetPagedAsync(new RecycleBinQueryDto
            {
                Type = AuditEntityTypes.WordDictionaryEntry, DeletedById = admin.UserId,
                From = start, To = start.AddHours(2), SortDir = direction, PageSize = 1
            }, admin));
        Assert.Equal(2, Assert.IsType<PagedResponse<RecycleBinItemDto>>(result).TotalCount);
        Assert.Equal(expected, Assert.Single(result.Data!).Title);
    }

    public void Dispose() => _host.Dispose();

    private async Task<(string Id, string Title)> SeedBinnedItemAsync(string entityType, StaffActor admin)
    {
        switch (entityType)
        {
            case AuditEntityTypes.WordDictionaryEntry:
            {
                var entry = await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "binnedterm");
                return (entry.Id.ToString(), entry.Term);
            }
            case AuditEntityTypes.TextRoomSchedule:
            {
                var schedule = await RecycleBinTestData.BinScheduleAsync(_host, admin, name: "Binned Schedule");
                return (schedule.Id.ToString(), schedule.Name);
            }
            case AuditEntityTypes.TextRoomMessage:
            {
                var sender = await _host.CreateUserAsync(AppRoles.User, "Chat", "Sender");
                var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender, title: "General Room");
                var msg = await RecycleBinTestData.BinMessageAsync(
                    _host, room.RoomId, sender.Id, admin, content: "Binned chat message", reason: "Spam content");
                return (msg.Id.ToString(), msg.Content);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(entityType), entityType, null);
        }
    }

    private Task<ISoftDeletable?> FindEntityIgnoringFiltersAsync(string entityType, string id) =>
        _host.WithDb<ISoftDeletable?>(async db =>
        {
            switch (entityType)
            {
                case AuditEntityTypes.WordDictionaryEntry:
                    return await db.WordDictionaryEntries
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .SingleOrDefaultAsync(e => e.Id == Guid.Parse(id));
                case AuditEntityTypes.TextRoomSchedule:
                    return await db.TextRoomSchedules
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .SingleOrDefaultAsync(s => s.Id == Guid.Parse(id));
                case AuditEntityTypes.TextRoomMessage:
                    return await db.TextRoomMessages
                        .AsNoTracking()
                        .SingleOrDefaultAsync(m => m.Id == long.Parse(id));
                default:
                    throw new ArgumentOutOfRangeException(nameof(entityType), entityType, null);
            }
        });

    [Fact]
    public async Task AllOperations_ModeratorActor_ReturnForbiddenWithoutModifyingDataOrWritingAudit()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var (_, moderator) = await RecycleBinTestData.CreateModeratorAsync(_host);
        var sender = await _host.CreateUserAsync(AppRoles.User, "Room", "Sender");

        var dictEntry = await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "modtestword");
        var schedule = await RecycleBinTestData.BinScheduleAsync(_host, admin, name: "Mod Test Schedule");
        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender);
        var message = await RecycleBinTestData.BinMessageAsync(_host, room.RoomId, sender.Id, admin, reason: "Mod test reason");

        var auditCountBefore = _host.Audit.Entries.Count;

        var list = await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
            s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.WordDictionaryEntry }, moderator));
        var summary = await _host.With<IRecycleBinService, Response<List<RecycleBinTypeCountDto>>>(s =>
            s.GetSummaryAsync(moderator));
        var restoreDict = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(AuditEntityTypes.WordDictionaryEntry, dictEntry.Id.ToString(), moderator));
        var purgeSchedule = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(AuditEntityTypes.TextRoomSchedule, schedule.Id.ToString(), "Moderator purge attempt", moderator));
        var purgeMessage = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(AuditEntityTypes.TextRoomMessage, message.Id.ToString(), "Moderator purge attempt", moderator));

        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.False(list.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, summary.StatusCode);
        Assert.False(summary.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, restoreDict.StatusCode);
        Assert.False(restoreDict.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, purgeSchedule.StatusCode);
        Assert.False(purgeSchedule.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, purgeMessage.StatusCode);
        Assert.False(purgeMessage.Succeeded);

        var persistedDict = await _host.WithDb(db =>
            db.WordDictionaryEntries.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(e => e.Id == dictEntry.Id));
        var persistedSchedule = await _host.WithDb(db =>
            db.TextRoomSchedules.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(s => s.Id == schedule.Id));
        var persistedMessage = await _host.WithDb(db =>
            db.TextRoomMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == message.Id));

        Assert.NotNull(persistedDict);
        Assert.True(persistedDict!.IsDeleted);
        Assert.Equal(admin.UserId, persistedDict.DeletedById);

        Assert.NotNull(persistedSchedule);
        Assert.True(persistedSchedule!.IsDeleted);
        Assert.Equal(admin.UserId, persistedSchedule.DeletedById);

        Assert.NotNull(persistedMessage);
        Assert.True(persistedMessage!.IsDeleted);
        Assert.Equal("Mod test reason", persistedMessage.DeleteReason);

        Assert.Equal(auditCountBefore, _host.Audit.Entries.Count);
    }

    [Fact]
    public async Task AllOperations_ModeratorWithInvalidInputs_ReturnForbiddenBeforeValidation()
    {
        var (_, moderator) = await RecycleBinTestData.CreateModeratorAsync(_host);

        var list = await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
            s.GetPagedAsync(new RecycleBinQueryDto { Type = "User" }, moderator));
        var restore = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync("User", "not-an-id", moderator));
        var purge = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync("User", "not-an-id", "ab", moderator));

        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, restore.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, purge.StatusCode);
        Assert.Empty(_host.Audit.Entries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("User")]
    [InlineData("TextRoom")]
    public async Task GetPagedAsync_MissingOrUnknownType_ReturnsBadRequestWithNoAudit(string? entityType)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);

        var result = await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
            s.GetPagedAsync(new RecycleBinQueryDto { Type = entityType }, admin));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Empty(_host.Audit.Entries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("User")]
    public async Task RestoreAndPurge_MissingOrUnknownType_ReturnBadRequestWithNoAudit(string? entityType)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var id = Guid.NewGuid().ToString();

        var restore = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(entityType, id, admin));
        var purge = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(entityType, id, "Valid purge reason", admin));

        Assert.False(restore.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, restore.StatusCode);
        Assert.False(purge.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, purge.StatusCode);
        Assert.Empty(_host.Audit.Entries);
    }

    [Theory]
    [InlineData(AuditEntityTypes.WordDictionaryEntry, null)]
    [InlineData(AuditEntityTypes.WordDictionaryEntry, "")]
    [InlineData(AuditEntityTypes.WordDictionaryEntry, "not-a-guid")]
    [InlineData(AuditEntityTypes.TextRoomSchedule, null)]
    [InlineData(AuditEntityTypes.TextRoomSchedule, "")]
    [InlineData(AuditEntityTypes.TextRoomSchedule, "not-a-guid")]
    [InlineData(AuditEntityTypes.TextRoomMessage, null)]
    [InlineData(AuditEntityTypes.TextRoomMessage, "")]
    [InlineData(AuditEntityTypes.TextRoomMessage, "abc")]
    [InlineData(AuditEntityTypes.TextRoomMessage, "0")]
    [InlineData(AuditEntityTypes.TextRoomMessage, "-5")]
    public async Task RestoreAndPurge_MalformedId_ReturnBadRequestWithNoAudit(string entityType, string? badId)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);

        var restore = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(entityType, badId, admin));
        var purge = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(entityType, badId, "Valid purge reason", admin));

        Assert.False(restore.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, restore.StatusCode);
        Assert.False(purge.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, purge.StatusCode);
        Assert.Empty(_host.Audit.Entries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ab")]
    [InlineData("OVER_1000")]
    public async Task PurgeAsync_InvalidReason_ReturnsBadRequestAndLeavesItemBinnedWithNoAudit(string? reasonCase)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var entry = await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "keepbinned");
        var auditCountBefore = _host.Audit.Entries.Count;
        var reason = reasonCase == "OVER_1000" ? new string('r', 1001) : reasonCase;

        var result = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(AuditEntityTypes.WordDictionaryEntry, entry.Id.ToString(), reason, admin));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);

        var persisted = await _host.WithDb(db =>
            db.WordDictionaryEntries.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(e => e.Id == entry.Id));
        Assert.NotNull(persisted);
        Assert.True(persisted!.IsDeleted);
        Assert.Equal(auditCountBefore, _host.Audit.Entries.Count);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(1000)]
    public async Task PurgeAsync_ReasonAtMinAndMaxBoundaries_SucceedsAndAuditsReason(int length)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var entry = await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: $"boundary-{length}");
        var reason = new string('p', length);

        var result = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(AuditEntityTypes.WordDictionaryEntry, entry.Id.ToString(), reason, admin));

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);

        var persisted = await _host.WithDb(db =>
            db.WordDictionaryEntries.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(e => e.Id == entry.Id));
        Assert.Null(persisted);

        var audit = Assert.Single(_host.Audit.ByAction(AuditActions.RecycleBinPurged));
        Assert.Equal(reason, audit.Reason);
    }

    [Fact]
    public async Task GetSummaryAsync_EmptyAndPopulated_ReturnsThreeTypesInOrderCountingDeletedOnly()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var sender = await _host.CreateUserAsync(AppRoles.User, "Summary", "Sender");

        var emptySummary = await _host.With<IRecycleBinService, Response<List<RecycleBinTypeCountDto>>>(s =>
            s.GetSummaryAsync(admin));

        Assert.True(emptySummary.Succeeded);
        Assert.Equal(HttpStatusCode.OK, emptySummary.StatusCode);
        Assert.NotNull(emptySummary.Data);
        Assert.Equal(
            new[]
            {
                (AuditEntityTypes.WordDictionaryEntry, 0),
                (AuditEntityTypes.TextRoomSchedule, 0),
                (AuditEntityTypes.TextRoomMessage, 0)
            },
            emptySummary.Data!.Select(x => (x.EntityType, x.Count)).ToArray());

        await RecycleBinTestData.CreateDictionaryEntryAsync(_host, admin, term: "live-dict-1");
        await RecycleBinTestData.CreateDictionaryEntryAsync(_host, admin, term: "live-dict-2");
        await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "bin-dict-1");
        await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "bin-dict-2");
        await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "bin-dict-3");

        await RecycleBinTestData.CreateScheduleAsync(_host, admin, name: "Live Schedule");
        await RecycleBinTestData.BinScheduleAsync(_host, admin, name: "Binned Schedule");

        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender);
        await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, sender.Id, "live-1");
        await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, sender.Id, "live-2");
        await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, sender.Id, "live-3");
        await RecycleBinTestData.BinMessageAsync(_host, room.RoomId, sender.Id, admin, "bin-1", "Reason 1");
        await RecycleBinTestData.BinMessageAsync(_host, room.RoomId, sender.Id, admin, "bin-2", "Reason 2");

        var populatedSummary = await _host.With<IRecycleBinService, Response<List<RecycleBinTypeCountDto>>>(s =>
            s.GetSummaryAsync(admin));

        Assert.True(populatedSummary.Succeeded);
        Assert.Equal(HttpStatusCode.OK, populatedSummary.StatusCode);
        Assert.NotNull(populatedSummary.Data);
        Assert.Equal(
            new[]
            {
                (AuditEntityTypes.WordDictionaryEntry, 3),
                (AuditEntityTypes.TextRoomSchedule, 1),
                (AuditEntityTypes.TextRoomMessage, 2)
            },
            populatedSummary.Data!.Select(x => (x.EntityType, x.Count)).ToArray());
    }

    [Fact]
    public async Task GetPagedAsync_EmptyAndSingleItem_AcceptsCaseInsensitiveTrimmedTypeAndExcludesLiveRows()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);

        var emptyResult = await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
            s.GetPagedAsync(new RecycleBinQueryDto { Type = "  worddictionaryentry  " }, admin));

        Assert.True(emptyResult.Succeeded);
        Assert.Equal(HttpStatusCode.OK, emptyResult.StatusCode);
        var emptyPaged = Assert.IsType<PagedResponse<RecycleBinItemDto>>(emptyResult);
        Assert.Equal(0, emptyPaged.TotalCount);
        Assert.Empty(emptyPaged.Data!);

        await RecycleBinTestData.CreateDictionaryEntryAsync(_host, admin, term: "liveonly");
        var binned = await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "binnedonly");

        var singleResult = await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
            s.GetPagedAsync(new RecycleBinQueryDto { Type = "  wOrDdIcTiOnArYeNtRy  " }, admin));

        Assert.True(singleResult.Succeeded);
        var singlePaged = Assert.IsType<PagedResponse<RecycleBinItemDto>>(singleResult);
        Assert.Equal(1, singlePaged.TotalCount);
        var item = Assert.Single(singlePaged.Data!);
        Assert.Equal(binned.Id.ToString(), item.Id);
        Assert.Equal(AuditEntityTypes.WordDictionaryEntry, item.EntityType);
        Assert.Equal("binnedonly", item.Title);
    }

    [Fact]
    public async Task GetPagedAsync_ManyItemsWithPagingAndClamping_OrdersByDeletedAtDescAndClampsBounds()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);

        for (var i = 1; i <= 25; i++)
        {
            _host.Clock.Advance(TimeSpan.FromMinutes(1));
            await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: $"term-{i:D2}");
        }

        var page1 = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto
                {
                    Type = AuditEntityTypes.WordDictionaryEntry,
                    PageNumber = 1,
                    PageSize = 10
                }, admin)));

        Assert.Equal(25, page1.TotalCount);
        Assert.Equal(1, page1.CurrentPage);
        Assert.Equal(10, page1.PageSize);
        Assert.Equal(
            Enumerable.Range(16, 10).Reverse().Select(i => $"term-{i:D2}").ToArray(),
            page1.Data!.Select(x => x.Title).ToArray());

        var page3 = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto
                {
                    Type = AuditEntityTypes.WordDictionaryEntry,
                    PageNumber = 3,
                    PageSize = 10
                }, admin)));

        Assert.Equal(25, page3.TotalCount);
        Assert.Equal(3, page3.CurrentPage);
        Assert.Equal(10, page3.PageSize);
        Assert.Equal(
            new[] { "term-05", "term-04", "term-03", "term-02", "term-01" },
            page3.Data!.Select(x => x.Title).ToArray());

        var clampedLow = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto
                {
                    Type = AuditEntityTypes.WordDictionaryEntry,
                    PageNumber = 0,
                    PageSize = 0
                }, admin)));

        Assert.Equal(1, clampedLow.CurrentPage);
        Assert.Equal(1, clampedLow.PageSize);
        Assert.Equal(25, clampedLow.TotalCount);
        Assert.Equal("term-25", Assert.Single(clampedLow.Data!).Title);

        var clampedHigh = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto
                {
                    Type = AuditEntityTypes.WordDictionaryEntry,
                    PageNumber = -3,
                    PageSize = 500
                }, admin)));

        Assert.Equal(1, clampedHigh.CurrentPage);
        Assert.Equal(50, clampedHigh.PageSize);
        Assert.Equal(25, clampedHigh.TotalCount);
        Assert.Equal(25, clampedHigh.Data!.Count());
    }

    [Fact]
    public async Task GetPagedAsync_IdenticalDeletedAt_BreaksTiesByIdDesc()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var sender = await _host.CreateUserAsync(AppRoles.User, "Tie", "Sender");
        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender);

        var m1 = await RecycleBinTestData.BinMessageAsync(_host, room.RoomId, sender.Id, admin, "first-msg", "Reason one");
        var m2 = await RecycleBinTestData.BinMessageAsync(_host, room.RoomId, sender.Id, admin, "second-msg", "Reason two");
        var m3 = await RecycleBinTestData.BinMessageAsync(_host, room.RoomId, sender.Id, admin, "third-msg", "Reason three");

        var page = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.TextRoomMessage }, admin)));

        Assert.Equal(3, page.TotalCount);
        Assert.Equal(
            new[] { m3.Id.ToString(), m2.Id.ToString(), m1.Id.ToString() },
            page.Data!.Select(x => x.Id).ToArray());
    }

    [Fact]
    public async Task GetPagedAsync_Search_FiltersTrimmedCaseInsensitiveTitleAcrossAllTypes()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var sender = await _host.CreateUserAsync(AppRoles.User, "Search", "Sender");
        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender);

        await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "AlphaPhrase");
        await RecycleBinTestData.BinDictionaryEntryAsync(_host, admin, term: "UnrelatedTerm");

        await RecycleBinTestData.BinScheduleAsync(_host, admin, name: "Morning Alpha Lounge");
        await RecycleBinTestData.BinScheduleAsync(_host, admin, name: "Night Quiet Lounge");

        await RecycleBinTestData.BinMessageAsync(_host, room.RoomId, sender.Id, admin, "Message about ALPHA topic", "Off topic");
        await RecycleBinTestData.BinMessageAsync(_host, room.RoomId, sender.Id, admin, "Completely different body", "Off topic");

        var dictPage = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.WordDictionaryEntry, Search = "  aLpHa  " }, admin)));
        var schedulePage = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.TextRoomSchedule, Search = "  aLpHa  " }, admin)));
        var messagePage = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.TextRoomMessage, Search = "  aLpHa  " }, admin)));

        Assert.Equal(1, dictPage.TotalCount);
        Assert.Equal("AlphaPhrase", Assert.Single(dictPage.Data!).Title);

        Assert.Equal(1, schedulePage.TotalCount);
        Assert.Equal("Morning Alpha Lounge", Assert.Single(schedulePage.Data!).Title);

        Assert.Equal(1, messagePage.TotalCount);
        Assert.Equal("Message about ALPHA topic", Assert.Single(messagePage.Data!).Title);
    }

    [Fact]
    public async Task GetPagedAsync_AllEntityTypes_MapsSubtitlesDeletedByNameDeleteReasonAndTruncatesLongMessages()
    {
        var (nadia, admin) = await RecycleBinTestData.CreateAdminAsync(_host, firstName: "Nadia", lastName: "Hassan");
        var sender = await _host.CreateUserAsync(AppRoles.User, firstName: "Omar", lastName: "Saleh");

        var dictDeletedAt = _host.Clock.UtcNow;
        var dict = await RecycleBinTestData.BinDictionaryEntryAsync(
            _host,
            admin,
            term: "abusiveterm",
            category: WordCategory.Harassment,
            severity: ModerationSeverity.Critical,
            action: WordAction.BlockMessage);

        _host.Clock.Advance(TimeSpan.FromMinutes(1));
        var enabledSchedule = await RecycleBinTestData.BinScheduleAsync(
            _host, admin, name: "Enabled Schedule", spawnEveryMinutes: 45, isEnabled: true);

        _host.Clock.Advance(TimeSpan.FromMinutes(1));
        var disabledSchedule = await RecycleBinTestData.BinScheduleAsync(
            _host, admin, name: "Disabled Schedule", spawnEveryMinutes: 90, isEnabled: false);

        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender, title: "Coffee Corner");

        var exact120 = new string('a', 120);
        var long150 = new string('b', 120) + new string('c', 30);

        _host.Clock.Advance(TimeSpan.FromMinutes(1));
        var exactDeletedAt = _host.Clock.UtcNow;
        var exactMsg = await RecycleBinTestData.BinMessageAsync(
            _host, room.RoomId, sender.Id, admin, content: exact120, reason: "  Exact boundary reason  ");

        _host.Clock.Advance(TimeSpan.FromMinutes(1));
        var longDeletedAt = _host.Clock.UtcNow;
        var longMsg = await RecycleBinTestData.BinMessageAsync(
            _host, room.RoomId, sender.Id, admin, content: long150, reason: "Long spam message");

        var dictPage = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.WordDictionaryEntry }, admin)));
        var dictItem = Assert.Single(dictPage.Data!);
        Assert.Equal(dict.Id.ToString(), dictItem.Id);
        Assert.Equal(AuditEntityTypes.WordDictionaryEntry, dictItem.EntityType);
        Assert.Equal("abusiveterm", dictItem.Title);
        Assert.Equal("Harassment · Critical · BlockMessage", dictItem.Subtitle);
        Assert.Equal(dictDeletedAt, dictItem.DeletedAt);
        Assert.Equal(nadia.Id, dictItem.DeletedById);
        Assert.Equal("Nadia Hassan", dictItem.DeletedByName);
        Assert.Null(dictItem.DeleteReason);

        var schedulePage = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.TextRoomSchedule }, admin)));
        var schedules = schedulePage.Data!.ToList();
        Assert.Equal(2, schedules.Count);
        Assert.Equal(disabledSchedule.Id.ToString(), schedules[0].Id);
        Assert.Equal("Every 90 min · Disabled", schedules[0].Subtitle);
        Assert.Equal("Nadia Hassan", schedules[0].DeletedByName);
        Assert.Null(schedules[0].DeleteReason);

        Assert.Equal(enabledSchedule.Id.ToString(), schedules[1].Id);
        Assert.Equal("Every 45 min · Enabled", schedules[1].Subtitle);
        Assert.Equal("Nadia Hassan", schedules[1].DeletedByName);
        Assert.Null(schedules[1].DeleteReason);

        var msgPage = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.TextRoomMessage }, admin)));
        var messages = msgPage.Data!.ToList();
        Assert.Equal(2, messages.Count);

        Assert.Equal(longMsg.Id.ToString(), messages[0].Id);
        Assert.Equal(new string('b', 120) + "…", messages[0].Title);
        Assert.Equal("Coffee Corner · Omar Saleh", messages[0].Subtitle);
        Assert.Equal(longDeletedAt, messages[0].DeletedAt);
        Assert.Equal(nadia.Id, messages[0].DeletedById);
        Assert.Equal("Nadia Hassan", messages[0].DeletedByName);
        Assert.Equal("Long spam message", messages[0].DeleteReason);

        Assert.Equal(exactMsg.Id.ToString(), messages[1].Id);
        Assert.Equal(exact120, messages[1].Title);
        Assert.Equal("Coffee Corner · Omar Saleh", messages[1].Subtitle);
        Assert.Equal(exactDeletedAt, messages[1].DeletedAt);
        Assert.Equal("Exact boundary reason", messages[1].DeleteReason);
    }

    [Fact]
    public async Task GetPagedAsync_NullOrNonExistentDeletedById_ReturnsNullDeletedByName()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var unknownUserId = Guid.NewGuid();
        var t1 = _host.Clock.UtcNow;
        var t2 = t1.AddMinutes(1);

        await _host.WithDb(async db =>
        {
            db.WordDictionaryEntries.AddRange(
                new WordDictionaryEntry
                {
                    Term = "null-deleter",
                    NormalizedTerm = "null-deleter",
                    IsDeleted = true,
                    DeletedAt = t1,
                    DeletedById = null
                },
                new WordDictionaryEntry
                {
                    Term = "missing-deleter",
                    NormalizedTerm = "missing-deleter",
                    IsDeleted = true,
                    DeletedAt = t2,
                    DeletedById = unknownUserId
                });
            await db.SaveChangesAsync();
        });

        var page = Assert.IsType<PagedResponse<RecycleBinItemDto>>(
            await _host.With<IRecycleBinService, Response<IEnumerable<RecycleBinItemDto>>>(s =>
                s.GetPagedAsync(new RecycleBinQueryDto { Type = AuditEntityTypes.WordDictionaryEntry }, admin)));

        var items = page.Data!.ToList();
        Assert.Equal(2, items.Count);

        Assert.Equal("missing-deleter", items[0].Title);
        Assert.Equal(unknownUserId, items[0].DeletedById);
        Assert.Null(items[0].DeletedByName);

        Assert.Equal("null-deleter", items[1].Title);
        Assert.Null(items[1].DeletedById);
        Assert.Null(items[1].DeletedByName);
    }

    [Theory]
    [InlineData(AuditEntityTypes.WordDictionaryEntry)]
    [InlineData(AuditEntityTypes.TextRoomSchedule)]
    [InlineData(AuditEntityTypes.TextRoomMessage)]
    public async Task RestoreAndPurge_MissingItem_ReturnNotFoundWithNoAudit(string entityType)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var missingId = entityType == AuditEntityTypes.TextRoomMessage ? "999999" : Guid.NewGuid().ToString();

        var restore = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(entityType, missingId, admin));
        var purge = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(entityType, missingId, "Missing item purge", admin));

        Assert.False(restore.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, restore.StatusCode);
        Assert.False(purge.Succeeded);
        Assert.Equal(HttpStatusCode.NotFound, purge.StatusCode);
        Assert.Empty(_host.Audit.Entries);
    }

    [Fact]
    public async Task RestoreAndPurge_LiveDictionaryEntry_ReturnNotFoundAndLeaveRowUnchanged()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var live = await RecycleBinTestData.CreateDictionaryEntryAsync(
            _host,
            admin,
            term: "LiveTerm",
            matchType: WordMatchType.Contains,
            category: WordCategory.Spam,
            severity: ModerationSeverity.Low,
            action: WordAction.MaskWord,
            isActive: true,
            notes: "Keep intact");
        var auditCountBefore = _host.Audit.Entries.Count;

        var restore = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(AuditEntityTypes.WordDictionaryEntry, live.Id.ToString(), admin));
        var purge = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(AuditEntityTypes.WordDictionaryEntry, live.Id.ToString(), "Must not delete live row", admin));

        Assert.Equal(HttpStatusCode.NotFound, restore.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, purge.StatusCode);

        var persisted = await _host.WithDb(db =>
            db.WordDictionaryEntries.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(e => e.Id == live.Id));
        Assert.NotNull(persisted);
        Assert.Equal("LiveTerm", persisted!.Term);
        Assert.Equal("liveterm", persisted.NormalizedTerm);
        Assert.Equal(WordMatchType.Contains, persisted.MatchType);
        Assert.Equal(WordCategory.Spam, persisted.Category);
        Assert.Equal(ModerationSeverity.Low, persisted.Severity);
        Assert.Equal(WordAction.MaskWord, persisted.Action);
        Assert.True(persisted.IsActive);
        Assert.Equal("Keep intact", persisted.Notes);
        Assert.False(persisted.IsDeleted);
        Assert.Null(persisted.DeletedAt);
        Assert.Null(persisted.DeletedById);
        Assert.Null(persisted.DeleteReason);
        Assert.Equal(auditCountBefore, _host.Audit.Entries.Count);
    }

    [Fact]
    public async Task RestoreAndPurge_LiveSchedule_ReturnNotFoundAndLeaveRowUnchanged()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var firstSpawnAt = _host.Clock.UtcNow.AddHours(2);
        var live = await RecycleBinTestData.CreateScheduleAsync(
            _host, admin, name: "Live Schedule", spawnEveryMinutes: 120, isEnabled: true, firstSpawnAt: firstSpawnAt);
        var auditCountBefore = _host.Audit.Entries.Count;

        var restore = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(AuditEntityTypes.TextRoomSchedule, live.Id.ToString(), admin));
        var purge = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(AuditEntityTypes.TextRoomSchedule, live.Id.ToString(), "Must not delete live schedule", admin));

        Assert.Equal(HttpStatusCode.NotFound, restore.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, purge.StatusCode);

        var persisted = await _host.WithDb(db =>
            db.TextRoomSchedules.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(s => s.Id == live.Id));
        Assert.NotNull(persisted);
        Assert.Equal("Live Schedule", persisted!.Name);
        Assert.True(persisted.IsEnabled);
        Assert.Equal(120, persisted.SpawnEveryMinutes);
        Assert.Equal(firstSpawnAt, persisted.NextSpawnAt);
        Assert.False(persisted.IsDeleted);
        Assert.Null(persisted.DeletedAt);
        Assert.Null(persisted.DeletedById);
        Assert.Null(persisted.DeleteReason);
        Assert.Equal(auditCountBefore, _host.Audit.Entries.Count);
    }

    [Fact]
    public async Task RestoreAndPurge_LiveMessage_ReturnNotFoundAndLeaveRowUnchanged()
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var sender = await _host.CreateUserAsync(AppRoles.User, "Live", "Sender");
        var room = await RecycleBinTestData.CreateRoomWithMemberAsync(_host, admin, sender);
        var live = await RecycleBinTestData.SendMessageAsync(_host, room.RoomId, sender.Id, "Important live message");
        var auditCountBefore = _host.Audit.Entries.Count;

        var restore = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(AuditEntityTypes.TextRoomMessage, live.Id.ToString(), admin));
        var purge = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(AuditEntityTypes.TextRoomMessage, live.Id.ToString(), "Must not delete live message", admin));

        Assert.Equal(HttpStatusCode.NotFound, restore.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, purge.StatusCode);

        var persisted = await _host.WithDb(db =>
            db.TextRoomMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == live.Id));
        Assert.NotNull(persisted);
        Assert.Equal("Important live message", persisted!.Content);
        Assert.Equal(room.RoomId, persisted.TextRoomId);
        Assert.Equal(sender.Id, persisted.SenderId);
        Assert.False(persisted.IsDeleted);
        Assert.Null(persisted.DeletedAt);
        Assert.Null(persisted.DeletedById);
        Assert.Null(persisted.DeleteReason);
        Assert.Equal(auditCountBefore, _host.Audit.Entries.Count);
    }

    [Theory]
    [InlineData(AuditEntityTypes.WordDictionaryEntry, AuditCategories.ContentPolicy)]
    [InlineData(AuditEntityTypes.TextRoomSchedule, AuditCategories.TextRoom)]
    [InlineData(AuditEntityTypes.TextRoomMessage, AuditCategories.TextRoom)]
    public async Task RestoreAsync_BinnedItem_ClearsSoftDeleteFieldsAndWritesAudit(
        string entityType, string expectedCategory)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var (id, title) = await SeedBinnedItemAsync(entityType, admin);

        var result = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(entityType, id, admin));

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);

        var persisted = await FindEntityIgnoringFiltersAsync(entityType, id);
        Assert.NotNull(persisted);
        Assert.False(persisted!.IsDeleted);
        Assert.Null(persisted.DeletedAt);
        Assert.Null(persisted.DeletedById);
        Assert.Null(persisted.DeleteReason);

        var audit = Assert.Single(_host.Audit.ByAction(AuditActions.RecycleBinRestored));
        Assert.Equal(entityType, audit.EntityType);
        Assert.Equal(id, audit.EntityId);
        Assert.Equal(admin.UserId, audit.ActorUserId);
        Assert.Equal(expectedCategory, audit.Category);
        Assert.Contains(title, RecycleBinTestData.SerializeAuditDetails(audit.Details));
    }

    [Theory]
    [InlineData(AuditEntityTypes.WordDictionaryEntry, AuditCategories.ContentPolicy)]
    [InlineData(AuditEntityTypes.TextRoomSchedule, AuditCategories.TextRoom)]
    [InlineData(AuditEntityTypes.TextRoomMessage, AuditCategories.TextRoom)]
    public async Task PurgeAsync_BinnedItem_RemovesRowPermanentlyAndWritesAuditWithTrimmedReason(
        string entityType, string expectedCategory)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var (id, title) = await SeedBinnedItemAsync(entityType, admin);

        var result = await _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(entityType, id, "  Permanent cleanup reason  ", admin));

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);

        var persisted = await FindEntityIgnoringFiltersAsync(entityType, id);
        Assert.Null(persisted);

        var audit = Assert.Single(_host.Audit.ByAction(AuditActions.RecycleBinPurged));
        Assert.Equal(entityType, audit.EntityType);
        Assert.Equal(id, audit.EntityId);
        Assert.Equal(admin.UserId, audit.ActorUserId);
        Assert.Equal(expectedCategory, audit.Category);
        Assert.Equal("Permanent cleanup reason", audit.Reason);
        Assert.Contains(title, RecycleBinTestData.SerializeAuditDetails(audit.Details));
    }

    [Theory]
    [InlineData(AuditEntityTypes.WordDictionaryEntry)]
    [InlineData(AuditEntityTypes.TextRoomSchedule)]
    [InlineData(AuditEntityTypes.TextRoomMessage)]
    public async Task RestoreAndPurge_InParallelOnSameItem_ExactlyOneSucceedsAndDbMatchesWinner(string entityType)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var (id, _) = await SeedBinnedItemAsync(entityType, admin);

        var restoreTask = _host.With<IRecycleBinService, Response<string>>(s =>
            s.RestoreAsync(entityType, id, admin));
        var purgeTask = _host.With<IRecycleBinService, Response<string>>(s =>
            s.PurgeAsync(entityType, id, "Concurrent purge", admin));

        await Task.WhenAll(restoreTask, purgeTask);
        var restore = await restoreTask;
        var purge = await purgeTask;

        var statuses = new[] { restore.StatusCode, purge.StatusCode };
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.NotFound));

        var persisted = await FindEntityIgnoringFiltersAsync(entityType, id);
        if (restore.Succeeded)
        {
            Assert.NotNull(persisted);
            Assert.False(persisted!.IsDeleted);
            Assert.Null(persisted.DeletedAt);
            Assert.Null(persisted.DeletedById);
            Assert.Null(persisted.DeleteReason);
            Assert.Single(_host.Audit.ByAction(AuditActions.RecycleBinRestored));
            Assert.Empty(_host.Audit.ByAction(AuditActions.RecycleBinPurged));
        }
        else
        {
            Assert.True(purge.Succeeded);
            Assert.Null(persisted);
            Assert.Single(_host.Audit.ByAction(AuditActions.RecycleBinPurged));
            Assert.Empty(_host.Audit.ByAction(AuditActions.RecycleBinRestored));
        }
    }

    [Theory]
    [InlineData(AuditEntityTypes.WordDictionaryEntry)]
    [InlineData(AuditEntityTypes.TextRoomSchedule)]
    [InlineData(AuditEntityTypes.TextRoomMessage)]
    public async Task PurgeAndPurge_InParallelOnSameItem_ExactlyOneSucceedsAndWritesOneAudit(string entityType)
    {
        var (_, admin) = await RecycleBinTestData.CreateAdminAsync(_host);
        var (id, _) = await SeedBinnedItemAsync(entityType, admin);

        var results = await Task.WhenAll(
            _host.With<IRecycleBinService, Response<string>>(s =>
                s.PurgeAsync(entityType, id, "First concurrent purge", admin)),
            _host.With<IRecycleBinService, Response<string>>(s =>
                s.PurgeAsync(entityType, id, "Second concurrent purge", admin)));

        Assert.Equal(1, results.Count(r => r.Succeeded && r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => !r.Succeeded && r.StatusCode == HttpStatusCode.NotFound));
        Assert.Null(await FindEntityIgnoringFiltersAsync(entityType, id));
        Assert.Single(_host.Audit.ByAction(AuditActions.RecycleBinPurged));
    }
}
