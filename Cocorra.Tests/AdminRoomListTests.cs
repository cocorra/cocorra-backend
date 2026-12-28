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
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace Cocorra.Tests;

public class AdminRoomListTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _context;
    private readonly RoomService _service;

    public AdminRoomListTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _context = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        var repo = new RoomRepository(_context);
        _service = CreateService(repo, new RoomCategoryRepository(_context));
    }

    public void Dispose()
    {
        _context.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private static RoomService CreateService(IRoomRepository roomRepository, IRoomCategoryRepository roomCategoryRepository)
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
            roomRepository,
            new Mock<IMediator>().Object,
            new Mock<IUploadImage>().Object,
            configMock.Object,
            new Mock<IPushNotificationService>().Object,
            userManager.Object,
            new Mock<ILiveKitService>().Object,
            Options.Create(liveKitSettings),
            new Mock<IEventTracker>().Object,
            new Mock<ILogger<RoomService>>().Object,
            roomCategoryRepo: roomCategoryRepository);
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
        string? search = null,
        RoomCategory? category = null,
        Guid? hostId = null,
        DateTime? from = null,
        DateTime? to = null,
        bool? hasFeedback = null,
        AdminRoomSortField sortBy = AdminRoomSortField.Status,
        SortDirection sortDir = SortDirection.Asc,
        int pageNumber = 1,
        int pageSize = 20) =>
        new(
            AdminRoomScope.Active,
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

    private static PagedResponse<RoomSummaryDto> AssertOkPaged(Response<IEnumerable<RoomSummaryDto>> response)
    {
        Assert.True(response.Succeeded, response.Message);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var paged = Assert.IsType<PagedResponse<RoomSummaryDto>>(response);
        Assert.NotNull(paged.Data);
        return paged;
    }

    private async Task<ApplicationUser> SeedUserAsync(
        string firstName = "Test",
        string lastName = "User",
        string? userName = null,
        string? email = null,
        string? profilePicturePath = null,
        Guid? id = null)
    {
        var userId = id ?? Guid.NewGuid();
        var resolvedUserName = userName ?? $"user-{userId:N}";
        var resolvedEmail = email ?? $"user-{userId:N}@test.local";

        var user = new ApplicationUser
        {
            Id = userId,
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
            ProfilePicturePath = profilePicturePath,
            SecurityStamp = Guid.NewGuid().ToString()
        };

        _context.Users.Add(user);
        await _context.SaveChangesAsync();
        return user;
    }

    private async Task<Room> SeedRoomAsync(
        Guid hostId,
        RoomStatus status,
        DateTime startDate,
        string title = "Coaching Session",
        string? description = null,
        RoomCategory category = RoomCategory.MentalHealth,
        int durationHours = 2,
        DateTime? updatedAt = null,
        string? imagePath = null,
        Guid? id = null)
    {
        var room = new Room
        {
            Id = id ?? Guid.NewGuid(),
            HostId = hostId,
            Status = status,
            StartDate = startDate,
            RoomTitle = title,
            Description = description,
            Category = category,
            DurationHours = durationHours,
            UpdatedAt = updatedAt,
            ImagePath = imagePath
        };

        _context.Rooms.Add(room);
        await _context.SaveChangesAsync();
        return room;
    }

    private async Task SeedParticipantsAsync(Guid roomId, int count, ParticipantStatus status)
    {
        for (var i = 0; i < count; i++)
        {
            var participantUser = await SeedUserAsync("Listener", $"{status}{i}");
            _context.RoomParticipants.Add(new RoomParticipant
            {
                RoomId = roomId,
                UserId = participantUser.Id,
                Status = status
            });
        }

        await _context.SaveChangesAsync();
    }

    private async Task SeedRemindersAsync(Guid roomId, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var user = await SeedUserAsync("Reminder", $"User{i}");
            _context.RoomReminders.Add(new RoomReminder
            {
                RoomId = roomId,
                UserId = user.Id
            });
        }

        await _context.SaveChangesAsync();
    }

    private async Task SeedFeedbackAsync(Guid roomId, Guid userId, int rating = 5, string? comment = null)
    {
        _context.RoomFeedbacks.Add(new RoomFeedback
        {
            Id = Guid.NewGuid(),
            RoomId = roomId,
            UserId = userId,
            Rating = rating,
            Comment = comment
        });
        await _context.SaveChangesAsync();
    }

    // Regression for Nov 2026 production report: ordering by UpdatedAt placed a Nov 15 room above Nov 28/27.
    [Fact]
    public Task AccountFiltersOnSqlite() => AdminRoomListSqlServerTests.AssertAccountFilters(_context);

    [Fact]
    public Task ModerationFiltersOnSqlite() => AdminRoomListSqlServerTests.AssertModerationFilters(_context);

    [Fact]
    public Task BroadcastBoundariesOnSqlite() =>
        AdminRoomListSqlServerTests.AssertBroadcastBoundaries(_context);

    [Fact]
    public async Task GetAdminRoomsAsync_HistoryWithNewerUpdatedAtOnOlderStartDate_OrdersByStartDateDesc()
    {
        var host = await SeedUserAsync("Host", "One");

        var nov28 = await SeedRoomAsync(
            host.Id,
            RoomStatus.Ended,
            new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc),
            title: "Nov 28 Room",
            updatedAt: new DateTime(2026, 11, 28, 20, 0, 0, DateTimeKind.Utc));
        var nov27 = await SeedRoomAsync(
            host.Id,
            RoomStatus.Ended,
            new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Utc),
            title: "Nov 27 Room",
            updatedAt: new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc));
        var nov15 = await SeedRoomAsync(
            host.Id,
            RoomStatus.Ended,
            new DateTime(2026, 11, 15, 18, 0, 0, DateTimeKind.Utc),
            title: "Nov 15 Room",
            updatedAt: new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc));

        var paged = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery()));

        Assert.Equal(3, paged.TotalCount);
        Assert.Equal(1, paged.CurrentPage);
        Assert.Equal(20, paged.PageSize);
        Assert.Equal(1, paged.TotalPages);
        Assert.False(paged.HasNextPage);
        Assert.False(paged.HasPreviousPage);
        Assert.Equal(
            new[] { nov28.Id, nov27.Id, nov15.Id },
            paged.Data!.Select(r => r.Id).ToArray());
    }

    [Theory]
    [InlineData(AdminRoomSortField.Date)]
    [InlineData(AdminRoomSortField.Listeners)]
    [InlineData(AdminRoomSortField.Duration)]
    [InlineData(AdminRoomSortField.Title)]
    [InlineData(AdminRoomSortField.Category)]
    [InlineData(AdminRoomSortField.Host)]
    [InlineData(AdminRoomSortField.Status)]
    public async Task GetAdminRoomsAsync_FlipSortDirectionWithPrimaryKeyTies_ReturnsExactReverse(AdminRoomSortField sortBy)
    {
        var hostA = await SeedUserAsync("Mona", "Adel");
        var hostB = await SeedUserAsync("Tarek", "Zaki");

        var t1 = new DateTime(2026, 11, 20, 18, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 11, 21, 18, 0, 0, DateTimeKind.Utc);
        var t3 = new DateTime(2026, 11, 22, 18, 0, 0, DateTimeKind.Utc);

        var r1 = await SeedRoomAsync(hostA.Id, RoomStatus.Live, t1, "Alpha", category: RoomCategory.MentalHealth, durationHours: 2);
        var r2 = await SeedRoomAsync(hostA.Id, RoomStatus.Live, t1, "alpha", category: RoomCategory.MentalHealth, durationHours: 2);
        var r3 = await SeedRoomAsync(hostA.Id, RoomStatus.Live, t2, "ALPHA", category: RoomCategory.Others, durationHours: 2);
        var r4 = await SeedRoomAsync(hostB.Id, RoomStatus.Scheduled, t1, "Beta", category: RoomCategory.Relationships, durationHours: 3);
        var r5 = await SeedRoomAsync(hostB.Id, RoomStatus.Scheduled, t1, "beta", category: RoomCategory.Relationships, durationHours: 3);
        var r6 = await SeedRoomAsync(hostB.Id, RoomStatus.Live, t3, "Gamma", category: RoomCategory.MentalHealth, durationHours: 3);

        await SeedParticipantsAsync(r1.Id, 2, ParticipantStatus.Active);
        await SeedParticipantsAsync(r2.Id, 2, ParticipantStatus.Active);
        await SeedParticipantsAsync(r3.Id, 2, ParticipantStatus.Active);
        await SeedRemindersAsync(r4.Id, 2);
        await SeedRemindersAsync(r5.Id, 5);

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(FeedQuery(sortBy: sortBy, sortDir: SortDirection.Asc)));
        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(FeedQuery(sortBy: sortBy, sortDir: SortDirection.Desc)));

        var ascIds = asc.Data!.Select(r => r.Id).ToArray();
        var descIds = desc.Data!.Select(r => r.Id).ToArray();

        Assert.Equal(6, asc.TotalCount);
        Assert.Equal(6, desc.TotalCount);
        Assert.Equal(6, ascIds.Length);
        Assert.Equal(ascIds.Reverse().ToArray(), descIds);
    }

    [Fact]
    public async Task GetAdminRoomsAsync_SearchMatchingPageThreeRoom_ReturnsItOnPageOneWithFilteredTotalCount()
    {
        var host = await SeedUserAsync("Host", "Bulk");
        var baseDate = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        Guid needleId = Guid.Empty;

        for (var i = 0; i < 40; i++)
        {
            var title = i == 2 ? "Needle On Page Three" : $"Ended Room {i:D2}";
            var room = await SeedRoomAsync(host.Id, RoomStatus.Ended, baseDate.AddHours(i), title: title);
            if (i == 2)
                needleId = room.Id;
        }

        var unfilteredPage3 = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(pageNumber: 3, pageSize: 15)));
        Assert.Equal(40, unfilteredPage3.TotalCount);
        Assert.Equal(3, unfilteredPage3.TotalPages);
        Assert.Contains(unfilteredPage3.Data!, r => r.Id == needleId);

        var searched = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(search: "needle on page three", pageNumber: 1, pageSize: 15)));

        Assert.Equal(1, searched.TotalCount);
        Assert.Equal(1, searched.TotalPages);
        Assert.Equal(1, searched.CurrentPage);
        Assert.Equal(15, searched.PageSize);
        Assert.False(searched.HasNextPage);
        Assert.False(searched.HasPreviousPage);
        Assert.Equal(new[] { needleId }, searched.Data!.Select(r => r.Id).ToArray());

        var noMatch = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(search: "no-room-matches-this", pageNumber: 1, pageSize: 15)));

        Assert.Equal(0, noMatch.TotalCount);
        Assert.Equal(0, noMatch.TotalPages);
        Assert.False(noMatch.HasNextPage);
        Assert.False(noMatch.HasPreviousPage);
        Assert.Empty(noMatch.Data!);
    }

    [Fact]
    public async Task GetAdminRoomsAsync_PageBeyondEnd_ReturnsEmptyDataWithTrueTotalCount()
    {
        var host = await SeedUserAsync("Host", "Paging");
        var baseDate = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

        for (var i = 0; i < 40; i++)
            await SeedRoomAsync(host.Id, RoomStatus.Ended, baseDate.AddHours(i), title: $"Ended Room {i:D2}");

        var beyondEnd = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(pageNumber: 4, pageSize: 15)));

        Assert.Empty(beyondEnd.Data!);
        Assert.Equal(40, beyondEnd.TotalCount);
        Assert.Equal(3, beyondEnd.TotalPages);
        Assert.Equal(4, beyondEnd.CurrentPage);
        Assert.Equal(15, beyondEnd.PageSize);
        Assert.False(beyondEnd.HasNextPage);
        Assert.True(beyondEnd.HasPreviousPage);
    }

    [Fact]
    public async Task GetAdminRoomsAsync_SortByListenersDescAcrossFortyRooms_SurfacesEarliestDatedMaxListenerRoomToRowOne()
    {
        var host = await SeedUserAsync("Host", "Popular");
        var baseDate = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        Guid maxListenerRoomId = Guid.Empty;

        for (var i = 0; i < 40; i++)
        {
            var room = await SeedRoomAsync(host.Id, RoomStatus.Ended, baseDate.AddHours(i), title: $"Ended Room {i:D2}");
            if (i == 0)
            {
                maxListenerRoomId = room.Id;
                await SeedParticipantsAsync(room.Id, 5, ParticipantStatus.Left);
            }
            else if (i == 39)
            {
                await SeedParticipantsAsync(room.Id, 2, ParticipantStatus.Active);
            }
        }

        var page1 = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Listeners, sortDir: SortDirection.Desc, pageNumber: 1, pageSize: 15)));

        var items = page1.Data!.ToList();
        Assert.Equal(40, page1.TotalCount);
        Assert.Equal(3, page1.TotalPages);
        Assert.True(page1.HasNextPage);
        Assert.False(page1.HasPreviousPage);
        Assert.Equal(15, items.Count);
        Assert.Equal(maxListenerRoomId, items[0].Id);
        Assert.Equal(5, items[0].ListenersCount);
    }

    [Fact]
    public async Task GetAdminRoomsAsync_EndedListenersSort_CountsAllParticipantsAndMatchesDto()
    {
        var host = await SeedUserAsync("Host", "EndedListeners");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var roomZero = await SeedRoomAsync(host.Id, RoomStatus.Ended, baseDate.AddHours(3), title: "Zero");
        var roomTwo = await SeedRoomAsync(host.Id, RoomStatus.Ended, baseDate.AddHours(2), title: "Two");
        var roomFour = await SeedRoomAsync(host.Id, RoomStatus.Ended, baseDate.AddHours(1), title: "Four");

        await SeedRemindersAsync(roomZero.Id, 4);

        await SeedParticipantsAsync(roomTwo.Id, 2, ParticipantStatus.Active);
        await SeedRemindersAsync(roomTwo.Id, 5);

        await SeedParticipantsAsync(roomFour.Id, 1, ParticipantStatus.Active);
        await SeedParticipantsAsync(roomFour.Id, 2, ParticipantStatus.Left);
        await SeedParticipantsAsync(roomFour.Id, 1, ParticipantStatus.Kicked);

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Listeners, sortDir: SortDirection.Desc)));
        var descItems = desc.Data!.ToList();

        Assert.Equal(new[] { roomFour.Id, roomTwo.Id, roomZero.Id }, descItems.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 4, 2, 0 }, descItems.Select(r => r.ListenersCount).ToArray());

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Listeners, sortDir: SortDirection.Asc)));
        var ascItems = asc.Data!.ToList();

        Assert.Equal(new[] { roomZero.Id, roomTwo.Id, roomFour.Id }, ascItems.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 0, 2, 4 }, ascItems.Select(r => r.ListenersCount).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_ActiveListenersSort_CountsActiveForLiveAndRemindersForScheduled()
    {
        var host = await SeedUserAsync("Host", "ActiveListeners");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var liveLow = await SeedRoomAsync(host.Id, RoomStatus.Live, baseDate.AddHours(4), title: "Live Low");
        var scheduledMid = await SeedRoomAsync(host.Id, RoomStatus.Scheduled, baseDate.AddHours(3), title: "Scheduled Mid");
        var liveHigh = await SeedRoomAsync(host.Id, RoomStatus.Live, baseDate.AddHours(2), title: "Live High");
        var scheduledTop = await SeedRoomAsync(host.Id, RoomStatus.Scheduled, baseDate.AddHours(1), title: "Scheduled Top");

        await SeedParticipantsAsync(liveLow.Id, 1, ParticipantStatus.Active);
        await SeedParticipantsAsync(liveLow.Id, 4, ParticipantStatus.Left);
        await SeedParticipantsAsync(liveLow.Id, 1, ParticipantStatus.PendingApproval);
        await SeedRemindersAsync(liveLow.Id, 6);

        await SeedParticipantsAsync(scheduledMid.Id, 3, ParticipantStatus.Active);
        await SeedRemindersAsync(scheduledMid.Id, 3);

        await SeedParticipantsAsync(liveHigh.Id, 4, ParticipantStatus.Active);
        await SeedParticipantsAsync(liveHigh.Id, 2, ParticipantStatus.Left);

        await SeedRemindersAsync(scheduledTop.Id, 5);

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            FeedQuery(sortBy: AdminRoomSortField.Listeners, sortDir: SortDirection.Desc)));
        var descItems = desc.Data!.ToList();

        Assert.Equal(
            new[] { scheduledTop.Id, liveHigh.Id, scheduledMid.Id, liveLow.Id },
            descItems.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 5, 4, 3, 1 }, descItems.Select(r => r.ListenersCount).ToArray());

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            FeedQuery(sortBy: AdminRoomSortField.Listeners, sortDir: SortDirection.Asc)));
        var ascItems = asc.Data!.ToList();

        Assert.Equal(
            new[] { liveLow.Id, scheduledMid.Id, liveHigh.Id, scheduledTop.Id },
            ascItems.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 1, 3, 4, 5 }, ascItems.Select(r => r.ListenersCount).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_SortByDuration_OrdersByDurationHours()
    {
        var host = await SeedUserAsync("Host", "Duration");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var threeHours = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(1), title: "Three", durationHours: 3);
        var oneHour = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(2), title: "One", durationHours: 1);
        var twoHours = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(3), title: "Two", durationHours: 2);

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Duration, sortDir: SortDirection.Asc)));
        Assert.Equal(new[] { oneHour.Id, twoHours.Id, threeHours.Id }, asc.Data!.Select(r => r.Id).ToArray());

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Duration, sortDir: SortDirection.Desc)));
        Assert.Equal(new[] { threeHours.Id, twoHours.Id, oneHour.Id }, desc.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_SortByTitle_OrdersCaseInsensitively()
    {
        var host = await SeedUserAsync("Host", "Title");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var charlie = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(1), title: "charlie");
        var beta = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(2), title: "Beta");
        var alpha = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(3), title: "alpha");

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Title, sortDir: SortDirection.Asc)));
        Assert.Equal(new[] { alpha.Id, beta.Id, charlie.Id }, asc.Data!.Select(r => r.Id).ToArray());

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Title, sortDir: SortDirection.Desc)));
        Assert.Equal(new[] { charlie.Id, beta.Id, alpha.Id }, desc.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_SortByCategory_OrdersByEnumNameAlphabetically()
    {
        var host = await SeedUserAsync("Host", "Category");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var relationships = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(1), title: "R", category: RoomCategory.Relationships);
        var others = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(2), title: "O", category: RoomCategory.Others);
        var mentalHealth = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(3), title: "M", category: RoomCategory.MentalHealth);

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Category, sortDir: SortDirection.Asc)));
        Assert.Equal(
            new[] { mentalHealth.Id, others.Id, relationships.Id },
            asc.Data!.Select(r => r.Id).ToArray());

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Category, sortDir: SortDirection.Desc)));
        Assert.Equal(
            new[] { relationships.Id, others.Id, mentalHealth.Id },
            desc.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_SortByHost_OrdersByFullNameCaseInsensitively()
    {
        var hostCharlie = await SeedUserAsync("charlie", "Brown");
        var hostBeta = await SeedUserAsync("Beta", "Adams");
        var hostAlpha = await SeedUserAsync("alpha", "Zed");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var charlieRoom = await SeedRoomAsync(hostCharlie.Id, RoomStatus.Ended, startDate.AddHours(1), title: "Room 1");
        var betaRoom = await SeedRoomAsync(hostBeta.Id, RoomStatus.Ended, startDate.AddHours(2), title: "Room 2");
        var alphaRoom = await SeedRoomAsync(hostAlpha.Id, RoomStatus.Ended, startDate.AddHours(3), title: "Room 3");

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Host, sortDir: SortDirection.Asc)));
        Assert.Equal(
            new[] { alphaRoom.Id, betaRoom.Id, charlieRoom.Id },
            asc.Data!.Select(r => r.Id).ToArray());

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Host, sortDir: SortDirection.Desc)));
        Assert.Equal(
            new[] { charlieRoom.Id, betaRoom.Id, alphaRoom.Id },
            desc.Data!.Select(r => r.Id).ToArray());
    }

    // Regression: staff-created hosts with blank names previously sorted by " " ahead of named hosts.
    [Fact]
    public async Task GetAdminRoomsAsync_SortByHostWithBlankNameFallbacks_OrdersByDisplayedNameAscAndDesc()
    {
        var hostAaron = await SeedUserAsync("Aaron", "Ali");
        var hostZaki = await SeedUserAsync("Zaki", "Omar");
        var hostUserNameFallback = await SeedUserAsync(
            "",
            "",
            userName: "amira.staff@cocorra.test",
            email: "z.staff.contact@cocorra.test");
        var hostEmailFallback = await SeedUserAsync(
            "  ",
            "",
            userName: "   ",
            email: "bassem@cocorra.test");
        var hostCharlie = await SeedUserAsync("charlie", "Brown");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var zakiRoom = await SeedRoomAsync(hostZaki.Id, RoomStatus.Ended, startDate.AddHours(1), title: "Zaki Room");
        var emailFallbackRoom = await SeedRoomAsync(hostEmailFallback.Id, RoomStatus.Ended, startDate.AddHours(2), title: "Email Fallback Room");
        var userNameFallbackRoom = await SeedRoomAsync(hostUserNameFallback.Id, RoomStatus.Ended, startDate.AddHours(3), title: "UserName Fallback Room");
        var charlieRoom = await SeedRoomAsync(hostCharlie.Id, RoomStatus.Ended, startDate.AddHours(4), title: "Charlie Room");
        var aaronRoom = await SeedRoomAsync(hostAaron.Id, RoomStatus.Ended, startDate.AddHours(5), title: "Aaron Room");

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Host, sortDir: SortDirection.Asc)));
        Assert.Equal(5, asc.TotalCount);
        Assert.Equal(
            new[] { aaronRoom.Id, userNameFallbackRoom.Id, emailFallbackRoom.Id, charlieRoom.Id, zakiRoom.Id },
            asc.Data!.Select(r => r.Id).ToArray());
        Assert.Equal(
            new[] { "Aaron Ali", "amira.staff@cocorra.test", "bassem@cocorra.test", "charlie Brown", "Zaki Omar" },
            asc.Data!.Select(r => r.HostName).ToArray());

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Host, sortDir: SortDirection.Desc)));
        Assert.Equal(5, desc.TotalCount);
        Assert.Equal(
            new[] { zakiRoom.Id, charlieRoom.Id, emailFallbackRoom.Id, userNameFallbackRoom.Id, aaronRoom.Id },
            desc.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_SortByHostWithTrailingSpaceInFirstName_OrdersConsistentlyWithDisplayedName()
    {
        var hostNadia = await SeedUserAsync("Nadia", "Adel");
        var hostOmarTrailing = await SeedUserAsync("Omar ", "Hassan");
        var hostOmarAli = await SeedUserAsync("Omar", "Ali");
        var hostPaula = await SeedUserAsync("Paula", "Nabil");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var paulaRoom = await SeedRoomAsync(hostPaula.Id, RoomStatus.Ended, startDate.AddHours(1), title: "Paula Room");
        var omarAliRoom = await SeedRoomAsync(hostOmarAli.Id, RoomStatus.Ended, startDate.AddHours(2), title: "Omar Ali Room");
        var omarTrailingRoom = await SeedRoomAsync(hostOmarTrailing.Id, RoomStatus.Ended, startDate.AddHours(3), title: "Omar Trailing Room");
        var nadiaRoom = await SeedRoomAsync(hostNadia.Id, RoomStatus.Ended, startDate.AddHours(4), title: "Nadia Room");

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Host, sortDir: SortDirection.Asc)));
        Assert.Equal(4, asc.TotalCount);
        Assert.Equal(
            new[] { nadiaRoom.Id, omarTrailingRoom.Id, omarAliRoom.Id, paulaRoom.Id },
            asc.Data!.Select(r => r.Id).ToArray());
        Assert.Equal(
            new[] { "Nadia Adel", "Omar  Hassan", "Omar Ali", "Paula Nabil" },
            asc.Data!.Select(r => r.HostName).ToArray());

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(sortBy: AdminRoomSortField.Host, sortDir: SortDirection.Desc)));
        Assert.Equal(4, desc.TotalCount);
        Assert.Equal(
            new[] { paulaRoom.Id, omarAliRoom.Id, omarTrailingRoom.Id, nadiaRoom.Id },
            desc.Data!.Select(r => r.Id).ToArray());
    }

    // Regression: staff-created hosts displaying UserName could not be found by searching that name.
    [Fact]
    public async Task GetAdminRoomsAsync_SearchByHostUserName_MatchesFallbackHostOnlyAndNotNamedHost()
    {
        var blankNameHost = await SeedUserAsync(
            "",
            "",
            userName: "amira.staff@cocorra.test",
            email: "staff.contact@cocorra.test");
        var namedHost = await SeedUserAsync(
            "Nour",
            "Hany",
            userName: "hidden_handle",
            email: "nour.coach@cocorra.test");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var blankNameRoom = await SeedRoomAsync(
            blankNameHost.Id,
            RoomStatus.Ended,
            startDate.AddHours(1),
            title: "Weekly Sync",
            description: "General check-in",
            category: RoomCategory.Others);
        var namedHostRoom = await SeedRoomAsync(
            namedHost.Id,
            RoomStatus.Ended,
            startDate.AddHours(2),
            title: "Evening Reflection",
            description: "Mindfulness practice",
            category: RoomCategory.Others);

        var byFallbackUserName = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(search: "amira.staff")));
        Assert.Equal(1, byFallbackUserName.TotalCount);
        Assert.Equal(new[] { blankNameRoom.Id }, byFallbackUserName.Data!.Select(r => r.Id).ToArray());
        Assert.Equal("amira.staff@cocorra.test", Assert.Single(byFallbackUserName.Data!).HostName);

        var byNamedHostUserName = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(search: "hidden_handle")));
        Assert.Equal(0, byNamedHostUserName.TotalCount);
        Assert.Empty(byNamedHostUserName.Data!);

        var byDisplayedFullName = AssertOkPaged(await _service.GetAdminRoomsAsync(
            HistoryQuery(search: "nour hany")));
        Assert.Equal(1, byDisplayedFullName.TotalCount);
        Assert.Equal(new[] { namedHostRoom.Id }, byDisplayedFullName.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_ScopeIsolation_ExcludesOutOfScopeAndCancelledRooms()
    {
        var host = await SeedUserAsync("Host", "Scopes");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var live = await SeedRoomAsync(host.Id, RoomStatus.Live, startDate.AddHours(1), title: "Live");
        var scheduled = await SeedRoomAsync(host.Id, RoomStatus.Scheduled, startDate.AddHours(2), title: "Scheduled");
        var ended = await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate.AddHours(3), title: "Ended");
        await SeedRoomAsync(host.Id, RoomStatus.Cancelled, startDate.AddHours(4), title: "Cancelled");

        var history = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery()));
        Assert.Equal(1, history.TotalCount);
        Assert.Equal(new[] { ended.Id }, history.Data!.Select(r => r.Id).ToArray());

        var feed = AssertOkPaged(await _service.GetAdminRoomsAsync(FeedQuery()));
        Assert.Equal(2, feed.TotalCount);
        Assert.Equal(new[] { live.Id, scheduled.Id }, feed.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_FeedDefaultStatusSort_OrdersLiveThenScheduledByStartDateAndDescReverses()
    {
        var host = await SeedUserAsync("Host", "FeedOrder");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var liveLate = await SeedRoomAsync(host.Id, RoomStatus.Live, baseDate.AddHours(4), title: "Live Late");
        var liveEarly = await SeedRoomAsync(host.Id, RoomStatus.Live, baseDate.AddHours(1), title: "Live Early");
        var schedLate = await SeedRoomAsync(host.Id, RoomStatus.Scheduled, baseDate.AddHours(5), title: "Scheduled Late");
        var schedEarly = await SeedRoomAsync(host.Id, RoomStatus.Scheduled, baseDate.AddHours(2), title: "Scheduled Early");
        await SeedRoomAsync(host.Id, RoomStatus.Ended, baseDate.AddHours(3), title: "Ended");
        await SeedRoomAsync(host.Id, RoomStatus.Cancelled, baseDate.AddHours(6), title: "Cancelled");

        var asc = AssertOkPaged(await _service.GetAdminRoomsAsync(FeedQuery()));
        Assert.Equal(4, asc.TotalCount);
        Assert.Equal(
            new[] { liveEarly.Id, liveLate.Id, schedEarly.Id, schedLate.Id },
            asc.Data!.Select(r => r.Id).ToArray());

        var desc = AssertOkPaged(await _service.GetAdminRoomsAsync(FeedQuery(sortDir: SortDirection.Desc)));
        Assert.Equal(4, desc.TotalCount);
        Assert.Equal(
            new[] { schedLate.Id, schedEarly.Id, liveLate.Id, liveEarly.Id },
            desc.Data!.Select(r => r.Id).ToArray());
    }

    [Theory]
    [InlineData("  MORNING  ", new[] { "title" })]
    [InlineData("BOUNDARY", new[] { "desc" })]
    [InlineData("rufi 26", new[] { "title" })]
    [InlineData("SARA.MENTOR@COCORRA", new[] { "percent", "mental", "desc" })]
    [InlineData("mental", new[] { "mental" })]
    [InlineData("mental health", new[] { "mental" })]
    [InlineData("MENTALHEALTH", new[] { "mental" })]
    [InlineData("%", new[] { "percent" })]
    [InlineData("_", new string[0])]
    [InlineData("[", new string[0])]
    [InlineData("   \t  ", new[] { "percent", "mental", "desc", "title" })]
    [InlineData("", new[] { "percent", "mental", "desc", "title" })]
    public async Task GetAdminRoomsAsync_SearchTermVariants_MatchExpectedRoomsLiterallyAndCaseInsensitively(
        string search,
        string[] expectedKeys)
    {
        var rufi = await SeedUserAsync("Rufi", "26", email: "coach.rufi@cocorra.test");
        var sara = await SeedUserAsync("Sara", "Nabil", email: "sara.mentor@cocorra.test");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        var titleRoom = await SeedRoomAsync(
            rufi.Id,
            RoomStatus.Ended,
            baseDate.AddHours(1),
            title: "Calm Morning Circle",
            description: "Weekly check-in",
            category: RoomCategory.Others);
        var descRoom = await SeedRoomAsync(
            sara.Id,
            RoomStatus.Ended,
            baseDate.AddHours(2),
            title: "Evening Talk",
            description: "Deep boundary building",
            category: RoomCategory.Relationships);
        var mentalRoom = await SeedRoomAsync(
            sara.Id,
            RoomStatus.Ended,
            baseDate.AddHours(3),
            title: "Quiet Space",
            description: "Breathe and reset",
            category: RoomCategory.MentalHealth);
        var percentRoom = await SeedRoomAsync(
            sara.Id,
            RoomStatus.Ended,
            baseDate.AddHours(4),
            title: "100% focus",
            description: "Zero distractions",
            category: RoomCategory.Others);

        var idsByKey = new Dictionary<string, Guid>
        {
            ["title"] = titleRoom.Id,
            ["desc"] = descRoom.Id,
            ["mental"] = mentalRoom.Id,
            ["percent"] = percentRoom.Id
        };

        var expectedIds = expectedKeys.Select(k => idsByKey[k]).ToArray();

        var paged = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(search: search)));

        Assert.Equal(expectedIds.Length, paged.TotalCount);
        Assert.Equal(expectedIds, paged.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_DateRangeFilter_IncludesExactFromAndExcludesExactTo()
    {
        var host = await SeedUserAsync("Host", "DateBounds");
        var from = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);

        await SeedRoomAsync(host.Id, RoomStatus.Ended, from.AddSeconds(-1), title: "Before From");
        var atFrom = await SeedRoomAsync(host.Id, RoomStatus.Ended, from, title: "At From");
        var inside = await SeedRoomAsync(host.Id, RoomStatus.Ended, from.AddDays(2), title: "Inside");
        await SeedRoomAsync(host.Id, RoomStatus.Ended, to, title: "At To");

        var paged = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(from: from, to: to)));

        Assert.Equal(2, paged.TotalCount);
        Assert.Equal(new[] { inside.Id, atFrom.Id }, paged.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_CategoryHostFeedbackAndCombinedFilters_AndConditionsAndUpdateTotals()
    {
        var hostA = await SeedUserAsync("Nour", "Hany");
        var hostB = await SeedUserAsync("Karim", "Sami");
        var reviewer = await SeedUserAsync("Reviewer", "One");

        var from = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);

        var target = await SeedRoomAsync(hostA.Id, RoomStatus.Ended, from, title: "Target Match", category: RoomCategory.MentalHealth);
        var noFeedback = await SeedRoomAsync(hostA.Id, RoomStatus.Ended, from.AddDays(1), title: "Target Match", category: RoomCategory.MentalHealth);
        var wrongCategory = await SeedRoomAsync(hostA.Id, RoomStatus.Ended, from.AddDays(2), title: "Target Match", category: RoomCategory.Relationships);
        var wrongHost = await SeedRoomAsync(hostB.Id, RoomStatus.Ended, from.AddDays(3), title: "Target Match", category: RoomCategory.MentalHealth);
        var wrongSearch = await SeedRoomAsync(hostA.Id, RoomStatus.Ended, from.AddDays(4), title: "Unrelated Room", category: RoomCategory.MentalHealth);
        var atTo = await SeedRoomAsync(hostA.Id, RoomStatus.Ended, to, title: "Target Match", category: RoomCategory.MentalHealth);

        foreach (var roomWithFeedback in new[] { target, wrongCategory, wrongHost, wrongSearch, atTo })
            await SeedFeedbackAsync(roomWithFeedback.Id, reviewer.Id, rating: 5);

        var byCategory = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(category: RoomCategory.Relationships)));
        Assert.Equal(1, byCategory.TotalCount);
        Assert.Equal(new[] { wrongCategory.Id }, byCategory.Data!.Select(r => r.Id).ToArray());

        var byHost = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(hostId: hostB.Id)));
        Assert.Equal(1, byHost.TotalCount);
        Assert.Equal(new[] { wrongHost.Id }, byHost.Data!.Select(r => r.Id).ToArray());

        var withFeedback = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(hasFeedback: true)));
        Assert.Equal(5, withFeedback.TotalCount);
        Assert.DoesNotContain(withFeedback.Data!, r => r.Id == noFeedback.Id);

        var withoutFeedback = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(hasFeedback: false)));
        Assert.Equal(1, withoutFeedback.TotalCount);
        Assert.Equal(new[] { noFeedback.Id }, withoutFeedback.Data!.Select(r => r.Id).ToArray());

        var combined = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(
            search: "target",
            category: RoomCategory.MentalHealth,
            hostId: hostA.Id,
            from: from,
            to: to,
            hasFeedback: true)));

        Assert.Equal(1, combined.TotalCount);
        Assert.Equal(1, combined.TotalPages);
        Assert.Equal(new[] { target.Id }, combined.Data!.Select(r => r.Id).ToArray());
    }

    [Theory]
    [InlineData(100, 0, true)]
    [InlineData(100, 2, true)]
    [InlineData(101, 0, false)]
    public async Task GetAdminRoomsAsync_SearchLengthBoundary_Accepts100AndRejects101WithExactMessage(
        int coreLength,
        int paddingSpaces,
        bool expectedSucceeded)
    {
        var pad = new string(' ', paddingSpaces);
        var search = $"{pad}{new string('a', coreLength)}{pad}";

        var result = await _service.GetAdminRoomsAsync(HistoryQuery(search: search));

        Assert.Equal(expectedSucceeded, result.Succeeded);
        if (expectedSucceeded)
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.IsType<PagedResponse<RoomSummaryDto>>(result);
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal("Search must be 100 characters or fewer.", result.Message);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GetAdminRoomsAsync_FromEqualOrAfterTo_ReturnsBadRequestWithExactMessage(int fromOffsetMinutesAfterTo)
    {
        var to = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc);
        var from = to.AddMinutes(fromOffsetMinutesAfterTo);

        var result = await _service.GetAdminRoomsAsync(HistoryQuery(from: from, to: to));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal("'from' must be earlier than 'to'.", result.Message);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GetAdminRoomsAsync_OneSidedDateBound_IsAcceptedAndFiltersCorrectly(bool provideFrom, bool provideTo)
    {
        var host = await SeedUserAsync("Host", "OneSided");
        var cutoff = new DateTime(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);

        var earlier = await SeedRoomAsync(host.Id, RoomStatus.Ended, cutoff.AddHours(-2), title: "Earlier");
        var atCutoff = await SeedRoomAsync(host.Id, RoomStatus.Ended, cutoff, title: "At Cutoff");

        var paged = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery(
            from: provideFrom ? cutoff : null,
            to: provideTo ? cutoff : null)));

        var expectedId = provideFrom ? atCutoff.Id : earlier.Id;
        Assert.Equal(1, paged.TotalCount);
        Assert.Equal(new[] { expectedId }, paged.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomHostsAsync_ByScope_CountsRoomsPerScopeAndExcludesCancelledOnlyHosts()
    {
        var hostBoth = await SeedUserAsync("Amira", "Nasser");
        var hostEndedOnly = await SeedUserAsync("Basem", "Adel");
        var hostActiveOnly = await SeedUserAsync("Dina", "Farid");
        var hostCancelledOnly = await SeedUserAsync("Ghost", "Host");
        var baseDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        await SeedRoomAsync(hostBoth.Id, RoomStatus.Ended, baseDate.AddHours(1));
        await SeedRoomAsync(hostBoth.Id, RoomStatus.Ended, baseDate.AddHours(2));
        await SeedRoomAsync(hostBoth.Id, RoomStatus.Live, baseDate.AddHours(3));
        await SeedRoomAsync(hostBoth.Id, RoomStatus.Scheduled, baseDate.AddHours(4));
        await SeedRoomAsync(hostBoth.Id, RoomStatus.Scheduled, baseDate.AddHours(5));
        await SeedRoomAsync(hostBoth.Id, RoomStatus.Cancelled, baseDate.AddHours(6));

        await SeedRoomAsync(hostEndedOnly.Id, RoomStatus.Ended, baseDate.AddHours(7));
        await SeedRoomAsync(hostEndedOnly.Id, RoomStatus.Cancelled, baseDate.AddHours(8));

        await SeedRoomAsync(hostActiveOnly.Id, RoomStatus.Live, baseDate.AddHours(9));

        await SeedRoomAsync(hostCancelledOnly.Id, RoomStatus.Cancelled, baseDate.AddHours(10));
        await SeedRoomAsync(hostCancelledOnly.Id, RoomStatus.Cancelled, baseDate.AddHours(11));

        var endedResponse = await _service.GetAdminRoomHostsAsync(AdminRoomScope.Ended);
        Assert.True(endedResponse.Succeeded);
        Assert.Equal(HttpStatusCode.OK, endedResponse.StatusCode);
        Assert.Equal(
            new[]
            {
                (hostBoth.Id, "Amira Nasser", 2),
                (hostEndedOnly.Id, "Basem Adel", 1)
            },
            endedResponse.Data!.Select(h => (h.HostId, h.HostName, h.RoomCount)).ToArray());

        var activeResponse = await _service.GetAdminRoomHostsAsync(AdminRoomScope.Active);
        Assert.True(activeResponse.Succeeded);
        Assert.Equal(HttpStatusCode.OK, activeResponse.StatusCode);
        Assert.Equal(
            new[]
            {
                (hostBoth.Id, "Amira Nasser", 3),
                (hostActiveOnly.Id, "Dina Farid", 1)
            },
            activeResponse.Data!.Select(h => (h.HostId, h.HostName, h.RoomCount)).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomHostsAsync_NameOrderingAndFallbacks_OrdersCaseInsensitivelyThenById()
    {
        var lowId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var highId = Guid.Parse("00000000-0000-0000-0000-000000000002");

        var hostEmailFallback = await SeedUserAsync("", "", userName: "   ", email: "alpha@cocorra.test");
        var hostTieHigh = await SeedUserAsync("beta", "coach", id: highId);
        var hostTieLow = await SeedUserAsync("Beta", "Coach", id: lowId);
        var hostUserNameFallback = await SeedUserAsync("  ", "", userName: "charlie_handle", email: "z@cocorra.test");
        var hostUnknownFallback = await SeedUserAsync("", "", userName: "", email: "");
        var startDate = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

        foreach (var host in new[] { hostUnknownFallback, hostUserNameFallback, hostTieHigh, hostTieLow, hostEmailFallback })
            await SeedRoomAsync(host.Id, RoomStatus.Ended, startDate);

        var response = await _service.GetAdminRoomHostsAsync(AdminRoomScope.Ended);

        Assert.True(response.Succeeded);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            new[]
            {
                (hostEmailFallback.Id, "alpha@cocorra.test", 1),
                (hostTieLow.Id, "Beta Coach", 1),
                (hostTieHigh.Id, "beta coach", 1),
                (hostUserNameFallback.Id, "charlie_handle", 1),
                (hostUnknownFallback.Id, "Unknown", 1)
            },
            response.Data!.Select(h => (h.HostId, h.HostName, h.RoomCount)).ToArray());
    }

    [Fact]
    public async Task GetAdminRoomsAsync_HistoryRowDtoMapping_MapsCategoryNameHostNameAndReminderFlag()
    {
        var host = await SeedUserAsync(
            "Lina",
            "Kamel",
            profilePicturePath: "Uploads/img/Profiles/lina.jpg");
        var startDate = new DateTime(2026, 11, 28, 19, 0, 0, DateTimeKind.Utc);

        var room = await SeedRoomAsync(
            host.Id,
            RoomStatus.Ended,
            startDate,
            title: "Healing Circle",
            description: "Open reflection",
            category: RoomCategory.MentalHealth,
            durationHours: 3,
            imagePath: "Uploads/img/Rooms/healing.jpg");

        await SeedParticipantsAsync(room.Id, 1, ParticipantStatus.Active);
        await SeedParticipantsAsync(room.Id, 1, ParticipantStatus.Left);
        await SeedRemindersAsync(room.Id, 1);

        var paged = AssertOkPaged(await _service.GetAdminRoomsAsync(HistoryQuery()));
        var dto = Assert.Single(paged.Data!);

        Assert.Equal(room.Id, dto.Id);
        Assert.Equal("Healing Circle", dto.RoomTitle);
        Assert.Equal("Open reflection", dto.Description);
        Assert.Equal(RoomStatus.Ended, dto.Status);
        Assert.Equal(startDate, dto.ScheduledStartDate);
        Assert.Equal(3, dto.DurationHours);
        Assert.Equal(RoomCategory.MentalHealth, dto.Category);
        Assert.Equal(nameof(RoomCategory.MentalHealth), dto.CategoryName);
        Assert.Equal(host.Id, dto.HostId);
        Assert.Equal("Lina Kamel", dto.HostName);
        Assert.Equal("https://api.test.com/Uploads/img/Profiles/lina.jpg", dto.HostProfilePicture);
        Assert.Equal("https://api.test.com/Uploads/img/Rooms/healing.jpg", dto.RoomImage);
        Assert.Equal(2, dto.ListenersCount);
        Assert.False(dto.IsReminderSetByMe);
    }

    [Fact]
    public async Task GetRoomsFeedAsync_MobileFeed_OrdersLiveByActiveParticipantsDescThenScheduledByStartDateAndExcludesEnded()
    {
        var host = await SeedUserAsync("Host", "Mobile");
        var caller = await SeedUserAsync("Caller", "User");
        var baseDate = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

        var liveFewerActive = await SeedRoomAsync(host.Id, RoomStatus.Live, baseDate.AddHours(1), title: "Live Fewer");
        var liveMoreActive = await SeedRoomAsync(host.Id, RoomStatus.Live, baseDate.AddHours(3), title: "Live More");
        var schedLater = await SeedRoomAsync(host.Id, RoomStatus.Scheduled, baseDate.AddHours(5), title: "Scheduled Later");
        var schedEarlier = await SeedRoomAsync(host.Id, RoomStatus.Scheduled, baseDate.AddHours(2), title: "Scheduled Earlier");
        var endedRoom = await SeedRoomAsync(host.Id, RoomStatus.Ended, baseDate.AddHours(1), title: "Ended");
        await SeedRoomAsync(host.Id, RoomStatus.Cancelled, baseDate.AddHours(1), title: "Cancelled");

        await SeedParticipantsAsync(liveFewerActive.Id, 1, ParticipantStatus.Active);
        await SeedParticipantsAsync(liveFewerActive.Id, 5, ParticipantStatus.Left);

        await SeedParticipantsAsync(liveMoreActive.Id, 3, ParticipantStatus.Active);
        await SeedParticipantsAsync(liveMoreActive.Id, 1, ParticipantStatus.Left);

        await SeedParticipantsAsync(endedRoom.Id, 10, ParticipantStatus.Active);

        _context.RoomReminders.Add(new RoomReminder { RoomId = schedEarlier.Id, UserId = caller.Id });
        await _context.SaveChangesAsync();
        await SeedRemindersAsync(schedEarlier.Id, 1);
        await SeedRemindersAsync(schedLater.Id, 4);

        var response = await _service.GetRoomsFeedAsync(caller.Id, categoryId: null, pageNumber: 1, pageSize: 20);

        Assert.True(response.Succeeded, response.Message);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = response.Data!.ToList();

        Assert.Equal(
            new[] { liveMoreActive.Id, liveFewerActive.Id, schedEarlier.Id, schedLater.Id },
            items.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 3, 1, 2, 4 }, items.Select(r => r.ListenersCount).ToArray());
        Assert.Equal(new[] { false, false, true, false }, items.Select(r => r.IsReminderSetByMe).ToArray());
    }
}
