using System.Net;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Cocorra.Tests;

public sealed class AdminRoomListSqlServerTests : IClassFixture<AdminRoomListSqlServerTests.SqlServerDatabase>
{
    private readonly SqlServerDatabase _database;

    public AdminRoomListSqlServerTests(SqlServerDatabase database) => _database = database;

    [LocalDbFact]
    public async Task BroadcastBoundariesOnMigratedDatabase()
    {
        await _database.ResetAsync();
        await using var context = _database.CreateContext();
        await AssertBroadcastBoundaries(context);
    }

    internal static async Task AssertBroadcastBoundaries(AppDbContext context)
    {
        var host = await SeedUserAsync(context, "Test", "Host");
        var service = CreateService(context);
        var scheduled = await SeedRoomAsync(context, host.Id, RoomStatus.Scheduled, DateTime.UtcNow, "Lifecycle");
        Assert.False((await service.StartScheduledRoomAsync(scheduled.Id, Guid.NewGuid())).Succeeded);
        Assert.True((await service.StartScheduledRoomAsync(scheduled.Id, host.Id)).Succeeded);
        await context.Entry(scheduled).ReloadAsync();
        var started = scheduled.ActualStartedAtUtc;
        Assert.NotNull(started);
        Assert.Equal(scheduled.WentLiveAt, started);
        Assert.Equal(120, scheduled.InitialBookedDurationMinutes);
        scheduled.DurationHours = 3;
        await context.SaveChangesAsync();
        Assert.False((await service.StartScheduledRoomAsync(scheduled.Id, host.Id)).Succeeded);
        Assert.True((await service.EndRoomAsync(scheduled.Id, host.Id)).Succeeded);
        await context.Entry(scheduled).ReloadAsync();
        Assert.Equal(started, scheduled.ActualStartedAtUtc);
        Assert.True(scheduled.ActualEndedAtUtc >= started);
        Assert.Equal(120, scheduled.InitialBookedDurationMinutes);

        var start = new DateTime(2026, 12, 1, 23, 59, 0, DateTimeKind.Utc);
        foreach (var seconds in new[] { -1, 0, 299, 300, 2699, 2700, 5400 })
        {
            var room = await SeedRoomAsync(context, host.Id, RoomStatus.Ended, start, seconds.ToString());
            if (seconds < 0) continue;
            room.InitialBookedDurationMinutes = seconds == 5400 ? 120 : 60;
            room.ActualStartedAtUtc = start;
            room.ActualEndedAtUtc = start.AddSeconds(seconds);
            if (seconds == 299) await SeedParticipantsAsync(context, room.Id, 5, ParticipantStatus.Active);
            if (seconds == 300) await SeedParticipantsAsync(context, room.Id, 2, ParticipantStatus.Active);
        }
        await SeedRoomAsync(context, host.Id, RoomStatus.Scheduled, start, "Scheduled");
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var repository = new RoomRepository(context);
        foreach (var (state, titles) in new Dictionary<RoomCompletion, string[]>
        {
            [RoomCompletion.IncompleteUnder75] = ["0", "299", "300", "2699"],
            [RoomCompletion.Dropped] = ["0", "299"],
            [RoomCompletion.Partial] = ["300", "2699"],
            [RoomCompletion.Completed] = ["2700", "5400"],
            [RoomCompletion.Untracked] = ["-1"]
        })
        {
            var query = HistoryQuery(sortBy: AdminRoomSortField.ActualDuration, sortDir: SortDirection.Asc)
                with { CompletionStatus = state, From = start, To = start.AddDays(1) };
            var (count, rows) = await repository.GetAdminRoomsPageAsync(query);
            Assert.Equal(titles.Length, count);
            Assert.Equal(titles, rows.Select(x => x.Room.RoomTitle));
            var reverse = await repository.GetAdminRoomsPageAsync(query with
            {
                SortBy = AdminRoomSortField.CompletionPercent, SortDir = SortDirection.Desc, PageSize = 1
            });
            Assert.Equal(count, reverse.TotalCount);
            Assert.Equal(rows.Last().Percent, Assert.Single(reverse.Items).Percent);
        }
        var analytics = await new Cocorra.DAL.Repository.AnalyticsRepository.AnalyticsRepository(context)
            .GetRoomAnalyticsAsync(start, start.AddDays(1));
        Assert.Equal(0.4, analytics.AvgParticipantsPerRoom);
        Assert.Equal(2, analytics.CompletedSessions);
        Assert.Equal(4, analytics.IncompleteSessions);
        Assert.Equal(2, analytics.DroppedSessions);
        Assert.Equal(1, analytics.NeverWentLive);

        var live = await SeedRoomAsync(context, host.Id, RoomStatus.Live, start, "Live");
        live.InitialBookedDurationMinutes = 60;
        live.ActualStartedAtUtc = DateTime.UtcNow.AddMinutes(-46);
        var fresh = await SeedRoomAsync(context, host.Id, RoomStatus.Live, start, "Fresh");
        fresh.InitialBookedDurationMinutes = 60;
        fresh.ActualStartedAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await context.SaveChangesAsync();
        var completed = await repository.GetAdminRoomsPageAsync(FeedQuery() with { CompletionStatus = RoomCompletion.Completed });
        Assert.Equal(live.Id, Assert.Single(completed.Items).Room.Id);
        var ongoing = await repository.GetAdminRoomsPageAsync(FeedQuery() with { CompletionStatus = RoomCompletion.InProgress });
        Assert.Equal(fresh.Id, Assert.Single(ongoing.Items).Room.Id);
        var incomplete = await repository.GetAdminRoomsPageAsync(FeedQuery() with { CompletionStatus = RoomCompletion.IncompleteUnder75 });
        Assert.Empty(incomplete.Items);
    }

    [LocalDbFact]
    public async Task GetAdminRoomsAsync_SqlServerSearch_MatchesCaseInsensitivelyCategoryNameAndLiteralPercent()
    {
        await _database.ResetAsync();
        await using var context = _database.CreateContext();
        var service = CreateService(context);

        var rufi = await SeedUserAsync(context, "Rufi", "26", email: "rufi.host@cocorra.test");
        var sara = await SeedUserAsync(context, "Sara", "Nabil", email: "sara.coach@cocorra.test");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var hostMatch = await SeedRoomAsync(
            context,
            rufi.Id,
            RoomStatus.Ended,
            baseDate.AddHours(1),
            title: "Morning Check-In",
            description: "Daily gratitude",
            category: RoomCategory.Others);
        var mentalRoom = await SeedRoomAsync(
            context,
            sara.Id,
            RoomStatus.Ended,
            baseDate.AddHours(2),
            title: "Quiet Space",
            description: "Calm breathing",
            category: RoomCategory.MentalHealth);
        var percentRoom = await SeedRoomAsync(
            context,
            sara.Id,
            RoomStatus.Ended,
            baseDate.AddHours(3),
            title: "100% focus",
            description: "Deep work session",
            category: RoomCategory.Relationships);

        var categoryUpper = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(search: "MENTALHEALTH")));
        Assert.Equal(1, categoryUpper.TotalCount);
        Assert.Equal(new[] { mentalRoom.Id }, categoryUpper.Data!.Select(r => r.Id).ToArray());

        var categorySpaced = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(search: "mental health")));
        Assert.Equal(1, categorySpaced.TotalCount);
        Assert.Equal(new[] { mentalRoom.Id }, categorySpaced.Data!.Select(r => r.Id).ToArray());

        var literalPercent = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(search: "%")));
        Assert.Equal(1, literalPercent.TotalCount);
        Assert.Equal(new[] { percentRoom.Id }, literalPercent.Data!.Select(r => r.Id).ToArray());

        var literalUnderscore = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(search: "_")));
        Assert.Equal(0, literalUnderscore.TotalCount);
        Assert.Empty(literalUnderscore.Data!);

        var literalBracket = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(search: "[")));
        Assert.Equal(0, literalBracket.TotalCount);
        Assert.Empty(literalBracket.Data!);

        var hostSearch = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(search: "  RUFI 26  ")));
        Assert.Equal(1, hostSearch.TotalCount);
        Assert.Equal(new[] { hostMatch.Id }, hostSearch.Data!.Select(r => r.Id).ToArray());

        var emailSearch = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(search: "SARA.COACH@COCORRA")));
        Assert.Equal(2, emailSearch.TotalCount);
        Assert.Equal(new[] { percentRoom.Id, mentalRoom.Id }, emailSearch.Data!.Select(r => r.Id).ToArray());
    }

    [LocalDbFact]
    public async Task GetAdminRoomsAsync_SqlServerCategorySort_OrdersByCategoryNameAndReversesDeterministically()
    {
        await _database.ResetAsync();
        await using var context = _database.CreateContext();
        var service = CreateService(context);

        var host = await SeedUserAsync(context, "Host", "Category");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var relationships = await SeedRoomAsync(context, host.Id, RoomStatus.Ended, baseDate.AddHours(1), "Rel", category: RoomCategory.Relationships);
        var others = await SeedRoomAsync(context, host.Id, RoomStatus.Ended, baseDate.AddHours(2), "Oth", category: RoomCategory.Others);
        var mentalEarly = await SeedRoomAsync(context, host.Id, RoomStatus.Ended, baseDate.AddHours(3), "MH Early", category: RoomCategory.MentalHealth);
        var mentalLate = await SeedRoomAsync(context, host.Id, RoomStatus.Ended, baseDate.AddHours(4), "MH Late", category: RoomCategory.MentalHealth);

        var asc = AssertOkPaged(await service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Category, sortDir: SortDirection.Asc)));
        Assert.Equal(4, asc.TotalCount);
        Assert.Equal(
            new[] { mentalEarly.Id, mentalLate.Id, others.Id, relationships.Id },
            asc.Data!.Select(r => r.Id).ToArray());

        var desc = AssertOkPaged(await service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Category, sortDir: SortDirection.Desc)));
        Assert.Equal(4, desc.TotalCount);
        Assert.Equal(
            new[] { relationships.Id, others.Id, mentalLate.Id, mentalEarly.Id },
            desc.Data!.Select(r => r.Id).ToArray());
    }

    [LocalDbFact]
    public async Task GetAdminRoomsAsync_SqlServerListenersSort_AppliesEndedLiveAndScheduledCountingRules()
    {
        await _database.ResetAsync();
        await using var context = _database.CreateContext();
        var service = CreateService(context);

        var host = await SeedUserAsync(context, "Host", "Listeners");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var endedLow = await SeedRoomAsync(context, host.Id, RoomStatus.Ended, baseDate.AddHours(1), "Ended Low");
        var endedHigh = await SeedRoomAsync(context, host.Id, RoomStatus.Ended, baseDate.AddHours(2), "Ended High");
        await SeedParticipantsAsync(context, endedLow.Id, 1, ParticipantStatus.Active);
        await SeedRemindersAsync(context, endedLow.Id, 5);
        await SeedParticipantsAsync(context, endedHigh.Id, 1, ParticipantStatus.Active);
        await SeedParticipantsAsync(context, endedHigh.Id, 2, ParticipantStatus.Left);
        await SeedParticipantsAsync(context, endedHigh.Id, 1, ParticipantStatus.Kicked);

        var liveLow = await SeedRoomAsync(context, host.Id, RoomStatus.Live, baseDate.AddHours(3), "Live Low");
        var scheduledMid = await SeedRoomAsync(context, host.Id, RoomStatus.Scheduled, baseDate.AddHours(4), "Scheduled Mid");
        var liveHigh = await SeedRoomAsync(context, host.Id, RoomStatus.Live, baseDate.AddHours(5), "Live High");
        var scheduledTop = await SeedRoomAsync(context, host.Id, RoomStatus.Scheduled, baseDate.AddHours(6), "Scheduled Top");

        await SeedParticipantsAsync(context, liveLow.Id, 1, ParticipantStatus.Active);
        await SeedParticipantsAsync(context, liveLow.Id, 3, ParticipantStatus.Left);
        await SeedRemindersAsync(context, liveLow.Id, 4);

        await SeedParticipantsAsync(context, scheduledMid.Id, 2, ParticipantStatus.Active);
        await SeedRemindersAsync(context, scheduledMid.Id, 2);

        await SeedParticipantsAsync(context, liveHigh.Id, 3, ParticipantStatus.Active);
        await SeedParticipantsAsync(context, liveHigh.Id, 1, ParticipantStatus.Left);

        await SeedRemindersAsync(context, scheduledTop.Id, 4);

        var endedDesc = AssertOkPaged(await service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Listeners, sortDir: SortDirection.Desc)));
        Assert.Equal(new[] { endedHigh.Id, endedLow.Id }, endedDesc.Data!.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 4, 1 }, endedDesc.Data!.Select(r => r.ListenersCount).ToArray());

        var activeDesc = AssertOkPaged(await service.GetAdminRoomsAsync(
            FeedQuery(sortBy: AdminRoomSortField.Listeners, sortDir: SortDirection.Desc)));
        Assert.Equal(
            new[] { scheduledTop.Id, liveHigh.Id, scheduledMid.Id, liveLow.Id },
            activeDesc.Data!.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 4, 3, 2, 1 }, activeDesc.Data!.Select(r => r.ListenersCount).ToArray());

        var activeAsc = AssertOkPaged(await service.GetAdminRoomsAsync(
            FeedQuery(sortBy: AdminRoomSortField.Listeners, sortDir: SortDirection.Asc)));
        Assert.Equal(
            new[] { liveLow.Id, scheduledMid.Id, liveHigh.Id, scheduledTop.Id },
            activeAsc.Data!.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4 }, activeAsc.Data!.Select(r => r.ListenersCount).ToArray());

        var activeByStatus = AssertOkPaged(await service.GetAdminRoomsAsync(FeedQuery()));
        Assert.Equal(
            new[] { liveLow.Id, liveHigh.Id, scheduledMid.Id, scheduledTop.Id },
            activeByStatus.Data!.Select(r => r.Id).ToArray());
    }

    [LocalDbFact]
    public async Task GetAdminRoomsAsync_SqlServerFiltersAndPaging_ReturnsFilteredPrePagingTotalCountAndHosts()
    {
        await _database.ResetAsync();
        await using var context = _database.CreateContext();
        var service = CreateService(context);

        var hostA = await SeedUserAsync(context, "Nour", "Hany");
        var hostB = await SeedUserAsync(context, "Karim", "Sami");
        var reviewer = await SeedUserAsync(context, "Reviewer", "Sql");

        var from = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);

        var match1 = await SeedRoomAsync(context, hostA.Id, RoomStatus.Ended, from, "Focus Alpha", category: RoomCategory.MentalHealth);
        var match2 = await SeedRoomAsync(context, hostA.Id, RoomStatus.Ended, from.AddDays(1), "Focus Beta", category: RoomCategory.MentalHealth);
        var match3 = await SeedRoomAsync(context, hostA.Id, RoomStatus.Ended, from.AddDays(2), "Focus Gamma", category: RoomCategory.MentalHealth);
        var noFeedback = await SeedRoomAsync(context, hostA.Id, RoomStatus.Ended, from.AddDays(3), "Focus NoFeedback", category: RoomCategory.MentalHealth);
        var atTo = await SeedRoomAsync(context, hostA.Id, RoomStatus.Ended, to, "Focus AtTo", category: RoomCategory.MentalHealth);
        var otherHost = await SeedRoomAsync(context, hostB.Id, RoomStatus.Ended, from.AddDays(1), "Focus OtherHost", category: RoomCategory.MentalHealth);
        var otherCategory = await SeedRoomAsync(context, hostA.Id, RoomStatus.Ended, from.AddDays(1), "Focus OtherCategory", category: RoomCategory.Others);
        await SeedRoomAsync(context, hostB.Id, RoomStatus.Cancelled, from.AddDays(1), "Cancelled", category: RoomCategory.MentalHealth);

        foreach (var room in new[] { match1, match2, match3, atTo, otherHost, otherCategory })
            await SeedFeedbackAsync(context, room.Id, reviewer.Id);

        var page1 = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(
            search: "focus",
            category: RoomCategory.MentalHealth,
            hostId: hostA.Id,
            from: from,
            to: to,
            hasFeedback: true,
            pageNumber: 1,
            pageSize: 2)));

        Assert.Equal(3, page1.TotalCount);
        Assert.Equal(2, page1.TotalPages);
        Assert.Equal(1, page1.CurrentPage);
        Assert.Equal(2, page1.PageSize);
        Assert.True(page1.HasNextPage);
        Assert.False(page1.HasPreviousPage);
        Assert.Equal(new[] { match3.Id, match2.Id }, page1.Data!.Select(r => r.Id).ToArray());

        var page2 = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(
            search: "focus",
            category: RoomCategory.MentalHealth,
            hostId: hostA.Id,
            from: from,
            to: to,
            hasFeedback: true,
            pageNumber: 2,
            pageSize: 2)));

        Assert.Equal(3, page2.TotalCount);
        Assert.False(page2.HasNextPage);
        Assert.True(page2.HasPreviousPage);
        Assert.Equal(new[] { match1.Id }, page2.Data!.Select(r => r.Id).ToArray());

        var withoutFeedback = AssertOkPaged(await service.GetAdminRoomsAsync(HistoryQuery(
            hostId: hostA.Id,
            hasFeedback: false)));
        Assert.Equal(1, withoutFeedback.TotalCount);
        Assert.Equal(new[] { noFeedback.Id }, withoutFeedback.Data!.Select(r => r.Id).ToArray());

        var hosts = await service.GetAdminRoomHostsAsync(AdminRoomScope.Ended);
        Assert.True(hosts.Succeeded, hosts.Message);
        Assert.Equal(
            new[]
            {
                (hostB.Id, "Karim Sami", 1),
                (hostA.Id, "Nour Hany", 6)
            },
            hosts.Data!.Select(h => (h.HostId, h.HostName, h.RoomCount)).ToArray());
    }

    // Regression: host sort and search must translate HostDisplayNameLower fallback rules on SQL Server.
    [LocalDbFact]
    public async Task GetAdminRoomsAsync_SqlServerHostSortAndFallbackSearch_OrdersByDisplayedNameAndMatchesUserNameFallback()
    {
        await _database.ResetAsync();
        await using var context = _database.CreateContext();
        var service = CreateService(context);

        var hostAaron = await SeedUserAsync(context, "Aaron", "Ali");
        var hostZaki = await SeedUserAsync(context, "Zaki", "Omar");
        var hostUserNameFallback = await SeedUserAsync(
            context,
            "",
            "",
            userName: "amira.staff@cocorra.test",
            email: "z.staff.contact@cocorra.test");
        var hostEmailFallback = await SeedUserAsync(
            context,
            "  ",
            "",
            userName: "   ",
            email: "bassem@cocorra.test");
        var hostCharlie = await SeedUserAsync(
            context,
            "charlie",
            "Brown",
            userName: "hidden_handle",
            email: "charlie.coach@cocorra.test");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var zakiRoom = await SeedRoomAsync(context, hostZaki.Id, RoomStatus.Ended, baseDate.AddHours(1), "Zaki Room", category: RoomCategory.Others);
        var emailFallbackRoom = await SeedRoomAsync(context, hostEmailFallback.Id, RoomStatus.Ended, baseDate.AddHours(2), "Email Fallback Room", category: RoomCategory.Others);
        var userNameFallbackRoom = await SeedRoomAsync(context, hostUserNameFallback.Id, RoomStatus.Ended, baseDate.AddHours(3), "UserName Fallback Room", category: RoomCategory.Others);
        var charlieRoom = await SeedRoomAsync(context, hostCharlie.Id, RoomStatus.Ended, baseDate.AddHours(4), "Charlie Room", category: RoomCategory.Others);
        var aaronRoom = await SeedRoomAsync(context, hostAaron.Id, RoomStatus.Ended, baseDate.AddHours(5), "Aaron Room", category: RoomCategory.Others);

        var asc = AssertOkPaged(await service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Host, sortDir: SortDirection.Asc)));
        Assert.Equal(5, asc.TotalCount);
        Assert.Equal(
            new[] { aaronRoom.Id, userNameFallbackRoom.Id, emailFallbackRoom.Id, charlieRoom.Id, zakiRoom.Id },
            asc.Data!.Select(r => r.Id).ToArray());
        Assert.Equal(
            new[] { "Aaron Ali", "amira.staff@cocorra.test", "bassem@cocorra.test", "charlie Brown", "Zaki Omar" },
            asc.Data!.Select(r => r.HostName).ToArray());

        var desc = AssertOkPaged(await service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Host, sortDir: SortDirection.Desc)));
        Assert.Equal(5, desc.TotalCount);
        Assert.Equal(
            new[] { zakiRoom.Id, charlieRoom.Id, emailFallbackRoom.Id, userNameFallbackRoom.Id, aaronRoom.Id },
            desc.Data!.Select(r => r.Id).ToArray());

        var byFallbackUserName = AssertOkPaged(await service.GetAdminRoomsAsync(
            HistoryQuery(search: "amira.staff")));
        Assert.Equal(1, byFallbackUserName.TotalCount);
        Assert.Equal(new[] { userNameFallbackRoom.Id }, byFallbackUserName.Data!.Select(r => r.Id).ToArray());

        var byNamedHostUserName = AssertOkPaged(await service.GetAdminRoomsAsync(
            HistoryQuery(search: "hidden_handle")));
        Assert.Equal(0, byNamedHostUserName.TotalCount);
        Assert.Empty(byNamedHostUserName.Data!);
    }

    private static RoomService CreateService(AppDbContext context)
    {
        var configMock = new Mock<IConfiguration>();
        configMock.Setup(c => c["AppSettings:BaseUrl"]).Returns("https://api.test.com");

        var store = new Mock<IUserStore<ApplicationUser>>();
        var userManager = new Mock<UserManager<ApplicationUser>>(
            store.Object, null!, null!, null!, null!, null!, null!, null!, null!);

        var liveKitSettings = new LiveKitSettings
        {
            ServerUrl = "wss://test.livekit.dev",
            ApiKey = "testkey",
            ApiSecret = "testsecret"
        };

        return new RoomService(
            new RoomRepository(context),
            new Mock<IMediator>().Object,
            new Mock<IUploadImage>().Object,
            configMock.Object,
            new Mock<IPushNotificationService>().Object,
            userManager.Object,
            new Mock<ILiveKitService>().Object,
            Options.Create(liveKitSettings),
            new Mock<IEventTracker>().Object,
            new Mock<ILogger<RoomService>>().Object);
    }

    private static AdminRoomListQuery HistoryQuery(
        string? search = null,
        RoomCategory? category = null,
        Guid? hostId = null,
        DateTime? from = null,
        DateTime? to = null,
        bool? hasFeedback = null,
        AdminRoomSortField sortBy = AdminRoomSortField.Date,
        SortDirection sortDir = SortDirection.Desc,
        int pageNumber = 1,
        int pageSize = 20) =>
        new(
            AdminRoomScope.Ended,
            search,
            category,
            hostId,
            from,
            to,
            hasFeedback,
            sortBy,
            sortDir,
            pageNumber,
            pageSize);

    private static AdminRoomListQuery FeedQuery(
        AdminRoomSortField sortBy = AdminRoomSortField.Status,
        SortDirection sortDir = SortDirection.Asc,
        int pageNumber = 1,
        int pageSize = 20) =>
        new(
            AdminRoomScope.Active,
            Search: null,
            Category: null,
            HostId: null,
            From: null,
            To: null,
            HasFeedback: null,
            sortBy,
            sortDir,
            pageNumber,
            pageSize);

    private static PagedResponse<RoomSummaryDto> AssertOkPaged(Response<IEnumerable<RoomSummaryDto>> response)
    {
        Assert.True(response.Succeeded, response.Message);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var paged = Assert.IsType<PagedResponse<RoomSummaryDto>>(response);
        Assert.NotNull(paged.Data);
        return paged;
    }

    private static async Task<ApplicationUser> SeedUserAsync(
        AppDbContext context,
        string firstName,
        string lastName,
        string? userName = null,
        string? email = null)
    {
        var id = Guid.NewGuid();
        var resolvedUserName = userName ?? $"user-{id:N}";
        var resolvedEmail = email ?? $"user-{id:N}@test.local";

        var user = new ApplicationUser
        {
            Id = id,
            UserName = resolvedUserName,
            NormalizedUserName = string.IsNullOrWhiteSpace(resolvedUserName)
                ? null
                : resolvedUserName.ToUpperInvariant(),
            Email = resolvedEmail,
            NormalizedEmail = string.IsNullOrWhiteSpace(resolvedEmail)
                ? null
                : resolvedEmail.ToUpperInvariant(),
            FirstName = firstName,
            LastName = lastName,
            SecurityStamp = Guid.NewGuid().ToString()
        };

        context.Users.Add(user);
        await context.SaveChangesAsync();
        return user;
    }

    private static async Task<Room> SeedRoomAsync(
        AppDbContext context,
        Guid hostId,
        RoomStatus status,
        DateTime startDate,
        string title,
        string? description = null,
        RoomCategory category = RoomCategory.MentalHealth)
    {
        var room = new Room
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            Status = status,
            StartDate = startDate,
            RoomTitle = title,
            Description = description,
            Category = category,
            DurationHours = 2
        };

        context.Rooms.Add(room);
        await context.SaveChangesAsync();
        return room;
    }

    private static async Task SeedParticipantsAsync(
        AppDbContext context,
        Guid roomId,
        int count,
        ParticipantStatus status)
    {
        for (var i = 0; i < count; i++)
        {
            var user = await SeedUserAsync(context, "Listener", $"{status}{i}");
            context.RoomParticipants.Add(new RoomParticipant
            {
                RoomId = roomId,
                UserId = user.Id,
                Status = status
            });
        }

        await context.SaveChangesAsync();
    }

    private static async Task SeedRemindersAsync(AppDbContext context, Guid roomId, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var user = await SeedUserAsync(context, "Reminder", $"User{i}");
            context.RoomReminders.Add(new RoomReminder
            {
                RoomId = roomId,
                UserId = user.Id
            });
        }

        await context.SaveChangesAsync();
    }

    private static async Task SeedFeedbackAsync(AppDbContext context, Guid roomId, Guid userId)
    {
        context.RoomFeedbacks.Add(new RoomFeedback
        {
            Id = Guid.NewGuid(),
            RoomId = roomId,
            UserId = userId,
            Rating = 5
        });
        await context.SaveChangesAsync();
    }

    public sealed class SqlServerDatabase : IAsyncLifetime
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _created;

        public string ConnectionString { get; } =
            $@"Server=(localdb)\MSSQLLocalDB;Database=CocorraAdminRoomListIT_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        public DbContextOptions<AppDbContext> Options => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(ConnectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

        public AppDbContext CreateContext() => new(Options);

        public async Task EnsureCreatedAsync()
        {
            await _gate.WaitAsync();
            try
            {
                if (_created)
                    return;

                await using var db = new AppDbContext(Options);
                await db.Database.MigrateAsync();
                _created = true;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task ResetAsync()
        {
            await EnsureCreatedAsync();
            await using var db = CreateContext();
            await db.RoomFeedbacks.ExecuteDeleteAsync();
            await db.RoomReminders.ExecuteDeleteAsync();
            await db.RoomParticipants.ExecuteDeleteAsync();
            await db.Rooms.ExecuteDeleteAsync();
            await db.Users.ExecuteDeleteAsync();
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (!_created)
                return;

            await using var db = new AppDbContext(Options);
            await db.Database.EnsureDeletedAsync();
        }
    }
}
